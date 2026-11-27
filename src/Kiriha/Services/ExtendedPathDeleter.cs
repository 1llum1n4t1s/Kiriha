using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kiriha.Services;

/// <summary>完全削除で消せなかった項目 1 件。<paramref name="Win32Error"/> は Win32 エラー番号。</summary>
internal readonly record struct ExtendedDeleteFailure(string Path, int Win32Error);

/// <summary>完全削除の結果。<see cref="Failures"/> が空なら、渡した対象は全て消えている。</summary>
internal sealed record ExtendedDeleteResult(IReadOnlyList<ExtendedDeleteFailure> Failures)
{
    public bool IsSuccess => Failures.Count == 0;
}

/// <summary>事前の列挙の結果。<paramref name="Paths"/> は葉の名前が NUL の項目のパス。
/// <paramref name="LimitReached"/> が true なら、上限で打ち切ったので、それより先の NUL は含まれない。</summary>
internal sealed record NulScanResult(IReadOnlyList<string> Paths, bool LimitReached);

/// <summary>NUL のディレクトリの数（<paramref name="Directories"/>）と、その中身の件数（<paramref name="Items"/>）。
/// <paramref name="LimitReached"/> が true なら、件数は上限までで、実際はそれ以上ある。</summary>
internal sealed record NulContents(int Directories, int Items, bool LimitReached);

/// <summary>
/// Shell（IFileOperation）で消せなかった項目を、<c>\\?\</c> 接頭辞付きの Win32 API で完全に削除する。
/// 葉の名前が NUL の項目（Shell は削除できない。AUX・CON などは Shell でも消える）や 260 文字を超えるパスは、
/// Shell を通る正規化では扱えないが、<c>\\?\</c> では通常の名前として扱える。ごみ箱へは送らないので元に戻せない。
/// 安全規則:
/// <list type="bullet">
/// <item>再解析点（Junction・シンボリックリンク・マウントポイント）の中へは入らない。リンク自体だけを消す。
/// 判定は列挙時の属性ではなく、<c>FILE_FLAG_OPEN_REPARSE_POINT</c> で開いたハンドルの属性で行う。
/// 展開するディレクトリは、中身を処理し終えるまで <c>FILE_SHARE_DELETE</c> なしで開いたままにし、
/// 判定の後に Junction へ差し替えられないようにする。</item>
/// <item>削除はハンドル基準（<c>FileDispositionInfoEx</c>、POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE）で行う。
/// 通常の流れでは ReadOnly 属性を触らないので、木の外にあるハードリンクの属性も変わらない
/// （POSIX 削除が使えない環境の代わりの処理だけが属性を外し、リンク数が 2 以上なら外さず失敗にする）。</item>
/// <item>ドライブのルート、Windows・System・Program Files・ProgramData の自身と配下、
/// ユーザープロファイルとその親（<c>C:\Users</c> など）は拒否する（プロファイルの配下は拒否しない）。
/// 判定は渡されたパスと、ハンドルから求めた実パス（8.3 短縮名・Junction・subst を解決した形）の両方で行い、
/// 実パスを求められなければ拒否する。</item>
/// <item>失敗した項目は集めて返し、消せる分は続ける。例外は外へ出さない。</item>
/// </list>
/// 残る競合: 対象の親（渡されたパスの途中）の差し替えは、OS が途中の Junction を辿るため防げない
/// （対象の中のディレクトリは、上記のとおり保持したハンドルで差し替えを防ぐ）。
/// </summary>
internal static partial class ExtendedPathDeleter
{
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint AttributeReadOnly = 0x1;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeNormal = 0x80;
    private const uint AttributeReparsePoint = 0x400;

    private const int ErrorInvalidFunction = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    /// <summary>保護された場所を拒否したときに失敗として返すエラー番号（<see cref="DeleteAll"/> と同じ）。</summary>
    internal const int ProtectedErrorCode = ErrorAccessDenied;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidName = 123;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorDirNotEmpty = 145;

    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FindFirstExLargeFetch = 2;

    private const uint FileReadAttributes = 0x80;
    private const uint FileWriteAttributes = 0x100;
    private const uint DeleteAccess = 0x10000;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint ShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;

    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileStandardInfoClass = 1;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;

    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>パスを <c>\\?\</c> 形式へ直す（<see cref="NormalizeFullPath"/> で正規化してから接頭辞を付ける）。
    /// 認識できない形のときは null。</summary>
    internal static string? ToExtendedPath(string path)
    {
        var full = NormalizeFullPath(path);
        if (full is null)
        {
            return null;
        }

        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? ExtendedUncPrefix + full[2..]
            : ExtendedPrefix + full;
    }

    /// <summary>
    /// 完全パス（<c>C:\a\b</c> / <c>\\server\share\a</c>、<c>\\?\C:\…</c> / <c>\\?\UNC\…</c> も可）を、区切りを <c>\</c> に揃え、
    /// <c>.</c> / <c>..</c> と末尾の区切りを解決した形にする（ルートの区切りだけ残す）。
    /// <see cref="Path.GetFullPath(string)"/> は最後の名前が NUL などの予約名だと別の名前空間へ変換し得るため、
    /// 文字列として自前で正規化する。認識できない形（相対パス、<c>C:foo</c>・<c>C:</c>、<c>\\.\…</c>、
    /// <c>\\?\Volume{GUID}\…</c>、<c>\\?\GLOBALROOT\…</c>）は null を返し、呼び出し側は拒否する。
    /// </summary>
    internal static string? NormalizeFullPath(string path)
    {
        var text = path.Replace('/', '\\');
        if (text.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal))
        {
            text = @"\\" + text[ExtendedUncPrefix.Length..];
        }
        else if (text.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            text = text[ExtendedPrefix.Length..];
            if (!IsDriveAbsolute(text))
            {
                return null;
            }
        }
        else if (text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return null;
        }

        string root;
        string[] segments;
        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split('\\');
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0 || parts[0] is "?" or ".")
            {
                return null;
            }

            root = @"\\" + parts[0] + "\\" + parts[1];
            segments = parts[2..];
        }
        else if (IsDriveAbsolute(text))
        {
            root = text[..2];
            segments = text.Length > 3 ? text[3..].Split('\\') : [];
        }
        else
        {
            return null;
        }

        var resolved = new List<string>();
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                continue;
            }

            resolved.Add(segment);
        }

        return root + "\\" + string.Join('\\', resolved);
    }

    private static bool IsDriveAbsolute(string text)
        => text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\';

    /// <summary>項目が存在するか。名前が NUL でも <c>\\?\</c> で確認する。
    /// 「無い」と確認できたとき（ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND）だけ false。
    /// アクセス拒否など確認できない場合や、認識できないパスは、消えたと見なさず true を返す。
    /// リンク切れのリンクも存在する扱い。</summary>
    internal static bool Exists(string path)
    {
        try
        {
            if (ToExtendedPath(path) is not { } extended)
            {
                return true;
            }

            if (GetFileAttributesW(extended) != InvalidFileAttributes)
            {
                return true;
            }

            return Marshal.GetLastPInvokeError() is not (ErrorFileNotFound or ErrorPathNotFound);
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>完全削除を拒否する場所か（ドライブのルート、Windows・System・Program Files・ProgramData の自身と配下、
    /// ユーザープロファイルとその親）。認識できないパスや判定で例外が出たものは拒否側に倒す。</summary>
    internal static bool IsProtected(string path)
    {
        try
        {
            return IsProtected(path, CriticalFolders(), ProtectedTrees());
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// <paramref name="criticalFolders"/>（重要な場所）と <paramref name="protectedTrees"/>（配下ごと拒否する場所）に対する判定。
    /// ルート、Windows フォルダー配下、<paramref name="protectedTrees"/> の自身・配下、
    /// <paramref name="criticalFolders"/> の自身とそれを含む親（例: <c>C:\Users</c>）を拒否する。
    /// 認識できない形のパスは拒否する。
    /// </summary>
    internal static bool IsProtected(
        string path,
        IReadOnlyList<string> criticalFolders,
        IReadOnlyList<string>? protectedTrees = null)
    {
        if (NormalizeFullPath(path) is not { } full)
        {
            return true;
        }

        if (WindowsPathIdentity.IsRoot(full))
        {
            return true;
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(windows, full))
        {
            return true;
        }

        foreach (var folder in criticalFolders)
        {
            if (folder.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(full, folder))
            {
                return true;
            }
        }

        foreach (var tree in protectedTrees ?? [])
        {
            if (tree.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(tree, full))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>配下ごと拒否する場所（ユーザープロファイルは配下に利用者のファイルがあるので含めない）。</summary>
    private static List<string> ProtectedTrees()
    {
        var folders = new List<string>();
        foreach (var special in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (folder.Length > 0)
            {
                folders.Add(Path.TrimEndingDirectorySeparator(folder));
            }
        }

        return folders;
    }

    /// <summary>
    /// 対象それぞれについて、<c>\\?\</c> の列挙で葉の名前が NUL の項目のパスをすべて集める（Shell に渡す前の事前の列挙）。
    /// 対象自身が NUL ならそれも含める。NUL の項目の中へは入らない（消すときにまとめて消える）。
    /// 再解析点の中へは入らない。列挙中のアクセス拒否などは飛ばす。
    /// 上限（<paramref name="limit"/> 件）は全対象で共有する残り件数で、<see cref="ListChildren"/> にも渡し、
    /// 上限に達したらその場で打ち切る（直下に大量の項目があるディレクトリでも全件を読み込まない）。
    /// 打ち切った場合は <see cref="NulScanResult.LimitReached"/> が true（それより先の NUL は見つからない）。
    /// </summary>
    internal static NulScanResult FindNulLeaves(IReadOnlyList<string> targets, int limit = NulScanLimit)
    {
        var found = new List<string>();
        var remaining = limit;
        var limitReached = false;
        foreach (var target in targets)
        {
            try
            {
                ScanTargetForNul(target, found, ref remaining, ref limitReached);
            }
            catch (Exception)
            {
                // 列挙できない対象は飛ばす（Shell の通常削除の流れへ任せる）。
            }
        }

        return new NulScanResult(found.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), limitReached);
    }

    /// <summary><see cref="FindNulLeaves"/> が調べる項目数の上限（全対象で共有）。</summary>
    internal const int NulScanLimit = 10000;

    private static void ScanTargetForNul(string target, List<string> found, ref int remaining, ref bool limitReached)
    {
        if (ToExtendedPath(target) is not { } root)
        {
            return;
        }

        if (PermanentDeleteFlow.IsNulLeaf(target))
        {
            if (Exists(target))
            {
                found.Add(target);
            }

            return;
        }

        var attributes = GetFileAttributesW(root);
        if (attributes == InvalidFileAttributes
            || (attributes & AttributeDirectory) == 0
            || (attributes & AttributeReparsePoint) != 0)
        {
            return;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        var ignored = new List<ExtendedDeleteFailure>();
        while (pending.Count > 0)
        {
            // 残り 0 件でも列挙して、読み残しがあるか（本当に打ち切ったか）を確かめる。
            var children = ListChildren(pending.Pop(), ignored, out var truncated, remaining);
            remaining -= children.Count;
            foreach (var child in children)
            {
                if (PermanentDeleteFlow.IsNulLeaf(child.Path))
                {
                    found.Add(DisplayPath(child.Path));
                }
                else if ((child.Hint & AttributeDirectory) != 0 && (child.Hint & AttributeReparsePoint) == 0)
                {
                    pending.Push(child.Path);
                }
            }

            if (truncated)
            {
                limitReached = true;
                return;
            }
        }
    }

    /// <summary>再解析点でないディレクトリか（中へ入ってよいか）。</summary>
    private static bool IsPlainDirectory(string extendedPath)
    {
        var attributes = GetFileAttributesW(extendedPath);
        return attributes != InvalidFileAttributes
            && (attributes & AttributeDirectory) != 0
            && (attributes & AttributeReparsePoint) == 0;
    }

    /// <summary><see cref="CountNulContents"/> が数える項目数の上限（全対象で共有）。</summary>
    internal const int ContentsCountLimit = 10000;

    /// <summary>
    /// NUL の項目の完全削除の確認に出す、NUL のディレクトリの数と、その中身（配下の全項目）の件数。
    /// <see cref="DeleteAll"/> と同じく再解析点の中へは入らない（リンク自身は 1 件と数える）。
    /// 件数は <paramref name="limit"/> までで、超える分があれば <see cref="NulContents.LimitReached"/> が true。
    /// 列挙できない項目は飛ばす。
    /// </summary>
    internal static NulContents CountNulContents(IReadOnlyList<string> nulPaths, int limit = ContentsCountLimit)
    {
        var directories = 0;
        var remaining = limit;
        var limitReached = false;
        var ignored = new List<ExtendedDeleteFailure>();
        foreach (var path in nulPaths)
        {
            try
            {
                if (ToExtendedPath(path) is not { } root || !IsPlainDirectory(root))
                {
                    continue;
                }

                directories++;
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0 && !limitReached)
                {
                    var children = ListChildren(pending.Pop(), ignored, out var truncated, remaining);
                    remaining -= children.Count;
                    limitReached |= truncated;
                    foreach (var child in children.Where(c => (c.Hint & AttributeDirectory) != 0 && (c.Hint & AttributeReparsePoint) == 0))
                    {
                        pending.Push(child.Path);
                    }
                }
            }
            catch (Exception)
            {
                // 数えられない項目は飛ばす（件数は目安で、削除の可否には使わない）。
            }
        }

        return new NulContents(directories, limit - remaining, limitReached);
    }

    private static List<string> CriticalFolders()
    {
        var folders = new List<string>();
        foreach (var special in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.UserProfile,
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (folder.Length > 0)
            {
                folders.Add(Path.TrimEndingDirectorySeparator(folder));
            }
        }

        return folders;
    }

    /// <summary>
    /// 対象を再帰的に完全削除する。再解析点は中へ入らずリンクだけを消す。
    /// 失敗した項目はパスと Win32 エラーを <see cref="ExtendedDeleteResult.Failures"/> へ集め、消せる分は続ける。
    /// <paramref name="isProtected"/>（テスト用の差し替え口。既定は <see cref="IsProtected(string)"/>）は、
    /// 渡されたパスとハンドルから求めた実パスの両方に適用し、どちらかが当たれば拒否する。
    /// </summary>
    internal static ExtendedDeleteResult DeleteAll(
        IReadOnlyList<string> paths,
        Func<string, bool>? isProtected = null,
        bool forceClassicDisposition = false)
    {
        var context = new DeleteContext(isProtected ?? IsProtected, forceClassicDisposition);
        var failures = new List<ExtendedDeleteFailure>();
        foreach (var path in paths)
        {
            try
            {
                DeleteOne(path, context, failures);
            }
            catch (Exception)
            {
                // 例外は外へ出さず、この対象の失敗として扱う（可能な範囲は他の対象で続ける）。
                failures.Add(new ExtendedDeleteFailure(path, ErrorAccessDenied));
            }
        }

        return new ExtendedDeleteResult(failures);
    }

    /// <summary>1 回の削除の設定。<paramref name="ForceClassicDisposition"/> は、POSIX 削除が使えない環境の
    /// 代わりの処理をテストで通すための指定。</summary>
    private sealed record DeleteContext(Func<string, bool> Guard, bool ForceClassicDisposition);

    private static void DeleteOne(string path, DeleteContext context, List<ExtendedDeleteFailure> failures)
    {
        if (ToExtendedPath(path) is not { } extended)
        {
            failures.Add(new ExtendedDeleteFailure(path, ErrorInvalidName));
            return;
        }

        if (context.Guard(path))
        {
            failures.Add(new ExtendedDeleteFailure(path, ErrorAccessDenied));
            return;
        }

        // 実パス（8.3 短縮名・Junction・subst を解決した形）での保護の判定は、DeleteTree が最初に開いた
        // ルートのハンドルから求め、そのハンドルをそのまま削除にも使う（判定と削除の間の差し替えを防ぐ）。
        DeleteTree(extended, path, context, failures);
    }

    /// <summary>開いたハンドルから実パス（<c>\\?\</c> 付き）を求める。リンクは辿らず、リンク自身の位置を返す。
    /// 求められなければ null を返し、<paramref name="error"/> に Win32 エラーを入れる（0 は原因不明）。</summary>
    private static unsafe string? FinalPath(SafeFileHandle handle, out int error)
    {
        var buffer = new char[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint length;
            fixed (char* pointer = buffer)
            {
                length = GetFinalPathNameByHandleW(handle, pointer, (uint)buffer.Length, 0);
            }

            if (length == 0)
            {
                error = Marshal.GetLastPInvokeError();
                return null;
            }

            if (length < buffer.Length)
            {
                error = 0;
                return new string(buffer, 0, (int)length);
            }

            buffer = new char[length + 1];
        }

        error = 0;
        return null;
    }

    /// <summary>木の 1 項目。展開済みのディレクトリは、中身を処理し終えるまで <see cref="Handle"/> を開いたまま持つ。</summary>
    private sealed class Entry(string path, uint hint, bool isRoot = false)
    {
        public string Path { get; } = path;

        /// <summary>列挙時の属性（ハンドルを開く共有モードを選ぶ手掛かりだけに使い、判定には使わない）。</summary>
        public uint Hint { get; } = hint;

        /// <summary>対象の根か。根のハンドルから求めた実パスで保護の判定をする。</summary>
        public bool IsRoot { get; } = isRoot;

        public SafeFileHandle? Handle { get; set; }

        /// <summary><see cref="Open"/> が返した、ハンドルの属性（再解析点・読み取り専用の判定に使う）。</summary>
        public uint Attributes { get; set; }

        /// <summary><see cref="Open"/> が返した、ハンドルが DELETE 付きで開けたか。</summary>
        public bool HasDelete { get; set; }

        public bool Expanded { get; set; }
    }

    /// <summary>1 つの対象の木を、明示的なスタックで後順に消す（深い木でもスタックを使い切らない）。</summary>
    private static void DeleteTree(string rootExtended, string rootDisplay, DeleteContext context, List<ExtendedDeleteFailure> failures)
    {
        // 対象ごとの開始時点の件数。親の「空でない」を、この対象の中の失敗が原因のときだけ省くために使う。
        var baseline = failures.Count;
        var rootHint = GetFileAttributesW(rootExtended);
        if (rootHint == InvalidFileAttributes)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                failures.Add(new ExtendedDeleteFailure(rootDisplay, error));
            }

            return;
        }

        var stack = new Stack<Entry>();
        try
        {
            stack.Push(new Entry(rootExtended, rootHint, isRoot: true));
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                if (entry.Expanded)
                {
                    using (entry.Handle)
                    {
                        RemoveOpened(
                            entry.Path, entry.Handle!, isDirectory: true, entry.HasDelete, entry.Attributes, failures, baseline, context);
                    }

                    continue;
                }

                var opened = Open(entry.Path, entry.Hint, out var handle, out var attributes, out var hasDelete, out var openError);
                if (!opened)
                {
                    if (openError is not (ErrorFileNotFound or ErrorPathNotFound))
                    {
                        failures.Add(new ExtendedDeleteFailure(DisplayPath(entry.Path), openError));
                    }

                    continue;
                }

                entry.Handle = handle;
                entry.Attributes = attributes;
                entry.HasDelete = hasDelete;
                if (entry.IsRoot && !IsRootAllowed(handle!, rootDisplay, context, failures))
                {
                    handle!.Dispose();
                    continue;
                }

                var isDirectory = (attributes & AttributeDirectory) != 0;
                if (isDirectory && (attributes & AttributeReparsePoint) == 0)
                {
                    // ハンドルで再解析点でないと確かめたディレクトリだけ展開する。ハンドルは中身の処理が終わるまで保持する。
                    entry.Expanded = true;
                    stack.Push(entry);
                    foreach (var child in ListChildren(entry.Path, failures, out _))
                    {
                        stack.Push(child);
                    }

                    continue;
                }

                using (handle)
                {
                    RemoveOpened(entry.Path, handle!, isDirectory, hasDelete, attributes, failures, baseline, context);
                }
            }
        }
        finally
        {
            // 途中で例外が出ても、保持している展開済みディレクトリのハンドルを必ず閉じる。
            foreach (var remaining in stack)
            {
                remaining.Handle?.Dispose();
            }
        }
    }

    /// <summary>対象の根のハンドルから実パスを求めて保護の判定をする。実パスを求められなければ、
    /// 「既に無い」とは区別して失敗として記録し、拒否側に倒す（ハンドルは既に開けているので、無いことはあり得ない）。</summary>
    private static bool IsRootAllowed(
        SafeFileHandle handle,
        string rootDisplay,
        DeleteContext context,
        List<ExtendedDeleteFailure> failures)
    {
        var real = FinalPath(handle, out var error);
        if (real is null)
        {
            failures.Add(new ExtendedDeleteFailure(rootDisplay, error == 0 ? ErrorAccessDenied : error));
            return false;
        }

        if (context.Guard(real))
        {
            failures.Add(new ExtendedDeleteFailure(rootDisplay, ErrorAccessDenied));
            return false;
        }

        return true;
    }

    /// <summary>
    /// 項目を再解析点のまま（<c>FILE_FLAG_OPEN_REPARSE_POINT</c>）開き、ハンドルの属性を返す。
    /// 展開するディレクトリ（列挙時の手掛かりがディレクトリ）は <c>FILE_SHARE_DELETE</c> なしで開き、
    /// 差し替えを防ぐ。手掛かりと実際が食い違ったときは、共有モードを変えて 1 回だけ開き直す。
    /// 読み取り専用のファイルで DELETE 付きで開けないときだけ、DELETE なし・FILE_WRITE_ATTRIBUTES 付きで開き
    /// （hasDelete = false）、属性を外してパス基準で消す代わりの処理にフォールバックする。
    /// 通常の（POSIX 削除を使う）流れは FILE_WRITE_ATTRIBUTES を要求しない。
    /// </summary>
    private static bool Open(
        string path,
        uint hint,
        out SafeFileHandle? handle,
        out uint attributes,
        out bool hasDelete,
        out int error)
    {
        var holdAsDirectory = (hint & AttributeDirectory) != 0 && (hint & AttributeReparsePoint) == 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var share = ShareRead | ShareWrite | (holdAsDirectory ? 0 : ShareDelete);
            hasDelete = true;
            var candidate = CreateFileW(
                path,
                FileReadAttributes | DeleteAccess,
                share,
                0,
                OpenExisting,
                FlagBackupSemantics | FlagOpenReparsePoint,
                0);
            if (candidate.IsInvalid && Marshal.GetLastPInvokeError() == ErrorAccessDenied)
            {
                hasDelete = false;
                candidate.Dispose();
                candidate = CreateFileW(
                    path,
                    FileReadAttributes | FileWriteAttributes,
                    share,
                    0,
                    OpenExisting,
                    FlagBackupSemantics | FlagOpenReparsePoint,
                    0);
            }

            if (candidate.IsInvalid)
            {
                error = Marshal.GetLastPInvokeError();
                candidate.Dispose();
                handle = null;
                attributes = 0;
                return false;
            }

            if (!GetFileInformationByHandleEx(candidate, FileAttributeTagInfoClass, out var info, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
            {
                error = Marshal.GetLastPInvokeError();
                candidate.Dispose();
                handle = null;
                attributes = 0;
                return false;
            }

            var isHeldDirectory = (info.FileAttributes & AttributeDirectory) != 0
                && (info.FileAttributes & AttributeReparsePoint) == 0;
            if (isHeldDirectory && !holdAsDirectory)
            {
                // 手掛かりがファイルだったのに、実際は展開するディレクトリ。差し替えを防げる共有モードで開き直す。
                candidate.Dispose();
                holdAsDirectory = true;
                continue;
            }

            handle = candidate;
            attributes = info.FileAttributes;
            error = 0;
            return true;
        }

        handle = null;
        attributes = 0;
        hasDelete = false;
        error = ErrorAccessDenied;
        return false;
    }

    /// <summary>開いたハンドルの項目（ファイル・リンク・空にしたディレクトリ）を消す。
    /// ディレクトリのリンク（Junction 等）もリンク自身だけが消える。</summary>
    private static void RemoveOpened(
        string path,
        SafeFileHandle handle,
        bool isDirectory,
        bool hasDelete,
        uint attributes,
        List<ExtendedDeleteFailure> failures,
        int baseline,
        DeleteContext context)
    {
        int error;
        if (hasDelete)
        {
            if (DeleteByHandle(handle, context.ForceClassicDisposition, out error))
            {
                return;
            }

            // 属性を読み取り専用のまま消せない古い環境だけ、属性を外して消し、失敗したら戻す。
            if (error == ErrorAccessDenied && (attributes & AttributeReadOnly) != 0 && (attributes & AttributeReparsePoint) == 0)
            {
                error = DeleteAfterClearingReadOnly(handle, attributes);
                if (error == 0)
                {
                    return;
                }
            }
        }
        else
        {
            // DELETE 付きで開けなかった読み取り専用ファイル。属性を外してパス基準で消し、失敗したら戻す。
            // 属性は他のハードリンクの名前にも及ぶので、リンク数が 2 以上なら外さず失敗として返す。
            // ディレクトリは、自分の開いたハンドル（FILE_SHARE_DELETE なし）のせいで RemoveDirectoryW が必ず共有違反で
            // 失敗するため試さず、DELETE 権限が無かった本来のエラー（アクセス拒否）を返す。
            if (isDirectory || ((attributes & AttributeReadOnly) != 0 && HasOtherLinks(handle)))
            {
                error = ErrorAccessDenied;
            }
            else
            {
                var cleared = attributes & ~AttributeReadOnly;
                SetAttributes(handle, cleared == 0 ? AttributeNormal : cleared);
                if (isDirectory ? RemoveDirectoryW(path) : DeleteFileW(path))
                {
                    return;
                }

                error = Marshal.GetLastPInvokeError();
                SetAttributes(handle, attributes);
            }
        }

        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            return;
        }

        // 配下で失敗した項目は既に記録済み。親の「空でない」まで重ねて記録すると一覧が冗長になる。
        if (isDirectory && error == ErrorDirNotEmpty && failures.Count > baseline)
        {
            return;
        }

        failures.Add(new ExtendedDeleteFailure(DisplayPath(path), error));
    }

    /// <summary>ハンドル基準で削除する。POSIX 意味論と読み取り専用の無視を使い、
    /// 使えない環境（ERROR_INVALID_PARAMETER など）では従来の削除指定にフォールバックする。</summary>
    private static bool DeleteByHandle(SafeFileHandle handle, bool forceClassic, out int error)
    {
        if (!forceClassic)
        {
            var extended = new FileDispositionInfoEx
            {
                Flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly,
            };
            if (SetFileInformationByHandleEx(handle, FileDispositionInfoExClass, in extended, (uint)Marshal.SizeOf<FileDispositionInfoEx>()))
            {
                error = 0;
                return true;
            }

            error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction))
            {
                return false;
            }
        }

        var classic = new FileDispositionInfo { DeleteFile = 1 };
        if (SetFileInformationByHandleClassic(handle, FileDispositionInfoClass, in classic, (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastPInvokeError();
        return false;
    }

    /// <summary>
    /// POSIX 削除が使えない環境の代わりの処理。読み取り専用の属性を外して従来の削除指定で消し、失敗したら属性を戻す。
    /// 属性は同じ実体を指す他のハードリンクの名前にも及ぶので、リンク数が 2 以上なら属性を外さず失敗として返す。
    /// 属性の書き込みには FILE_WRITE_ATTRIBUTES が要るが、通常の流れでは要求しないため、この処理のときだけ
    /// 開いたハンドルから開き直す（<c>ReOpenFile</c>。パスを引き直さないので、別の実体にはならない）。
    /// </summary>
    private static int DeleteAfterClearingReadOnly(SafeFileHandle handle, uint attributes)
    {
        if (HasOtherLinks(handle))
        {
            return ErrorAccessDenied;
        }

        using var writer = ReOpenFile(
            handle,
            FileReadAttributes | FileWriteAttributes,
            ShareRead | ShareWrite | ShareDelete,
            FlagBackupSemantics | FlagOpenReparsePoint);
        if (writer.IsInvalid)
        {
            return Marshal.GetLastPInvokeError();
        }

        var cleared = attributes & ~AttributeReadOnly;
        SetAttributes(writer, cleared == 0 ? AttributeNormal : cleared);
        var classic = new FileDispositionInfo { DeleteFile = 1 };
        if (SetFileInformationByHandleClassic(handle, FileDispositionInfoClass, in classic, (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            return 0;
        }

        var error = Marshal.GetLastPInvokeError();
        SetAttributes(writer, attributes);
        return error;
    }

    /// <summary>同じ実体を指すハードリンクが 2 つ以上あるか。調べられないときも、安全側に true を返す。</summary>
    private static bool HasOtherLinks(SafeFileHandle handle)
        => !GetStandardInfo(handle, FileStandardInfoClass, out var info, (uint)Marshal.SizeOf<FileStandardInfo>())
            || info.NumberOfLinks >= 2;

    private static void SetAttributes(SafeFileHandle handle, uint attributes)
    {
        var info = new FileBasicInfo { FileAttributes = attributes };
        SetFileInformationByHandleBasic(handle, FileBasicInfoClass, in info, (uint)Marshal.SizeOf<FileBasicInfo>());
    }

    private static string DisplayPath(string extendedPath)
        => extendedPath.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal)
            ? @"\\" + extendedPath[ExtendedUncPrefix.Length..]
            : extendedPath.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
                ? extendedPath[ExtendedPrefix.Length..]
                : extendedPath;

    /// <summary>直下の項目を列挙する（. と .. は除く）。削除では、列挙の後に削除するため全て読み切る。
    /// <paramref name="limit"/> 件を読んだ後にまだ項目があれば、残りを読まずに打ち切る（事前の列挙の上限。削除では指定しない）。
    /// <paramref name="truncated"/> は、実際に読み残しがあって打ち切ったときだけ true
    /// （ちょうど <paramref name="limit"/> 件で読み終えたときは false）。</summary>
    private static unsafe List<Entry> ListChildren(
        string directory,
        List<ExtendedDeleteFailure> failures,
        out bool truncated,
        int limit = int.MaxValue)
    {
        truncated = false;
        var children = new List<Entry>();
        var handle = FindFirstFileExW(
            directory + @"\*",
            FindExInfoBasic,
            out var data,
            FindExSearchNameMatch,
            0,
            FindFirstExLargeFetch);
        if (handle == -1)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                failures.Add(new ExtendedDeleteFailure(DisplayPath(directory), error));
            }

            return children;
        }

        try
        {
            do
            {
                var name = new string(data.FileName);
                if (name is not ("." or ".."))
                {
                    if (children.Count >= limit)
                    {
                        // 上限ぶんを読んだ後に、さらに項目があった。
                        truncated = true;
                        break;
                    }

                    children.Add(new Entry(directory + "\\" + name, data.Attributes));
                }
            }
            while (FindNextFileW(handle, out data));

            // 打ち切ったときは FindNextFileW が終わっていないので、エラー番号を見ない。
            var last = Marshal.GetLastPInvokeError();
            if (!truncated && last != ErrorNoMoreFiles)
            {
                failures.Add(new ExtendedDeleteFailure(DisplayPath(directory), last));
            }
        }
        finally
        {
            FindClose(handle);
        }

        return children;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        public uint Padding;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct Win32FindData
    {
        public uint Attributes;
        public uint CreationLow;
        public uint CreationHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetFileAttributesW(string fileName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string fileName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDirectoryW(string path);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        out FileAttributeTagInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetStandardInfo(
        SafeFileHandle handle,
        int informationClass,
        out FileStandardInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle ReOpenFile(
        SafeFileHandle original,
        uint desiredAccess,
        uint shareMode,
        uint flagsAndAttributes);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        in FileDispositionInfoEx info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleClassic(
        SafeFileHandle handle,
        int informationClass,
        in FileDispositionInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleBasic(
        SafeFileHandle handle,
        int informationClass,
        in FileBasicInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        SafeFileHandle handle,
        char* filePath,
        uint filePathLength,
        uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstFileExW(
        string fileName,
        int infoLevel,
        out Win32FindData data,
        int searchOp,
        nint searchFilter,
        int additionalFlags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFileW(nint handle, out Win32FindData data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);
}

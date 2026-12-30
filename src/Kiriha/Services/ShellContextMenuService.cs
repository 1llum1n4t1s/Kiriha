using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

/// <summary>
/// シェルコンテキストメニューの末尾へ足すアプリ独自の項目。
/// シェル側の verb ではないので、選択時は <see cref="Invoke"/> をそのまま呼ぶ。
/// </summary>
/// <param name="Text">メニューに出す表示名（ローカライズ済みの文字列。「&amp;」はアクセスキーとして解釈される）。</param>
/// <param name="Invoke">選択されたときに実行する処理。<see cref="Children"/> を持つ項目では呼ばれない。</param>
/// <param name="StockIconId">項目の左に出すシェル標準アイコン（SIID_*）。</param>
internal sealed record ShellMenuExtraItem(string Text, Action Invoke, uint StockIconId)
{
    /// <summary>区切り線。<see cref="Children"/> の中の区切りに使う。</summary>
    public static ShellMenuExtraItem Separator { get; } = new(string.Empty, static () => { }, 0) { IsSeparator = true };

    /// <summary>
    /// この項目が肩代わりするシェル verb。同じ機能が 2 行並ばないよう、メニューから取り除く。
    /// 判定は表示名ではなく正規 verb 名で行う（表示名は Windows の UI 言語で変わる）。
    /// </summary>
    public IReadOnlyCollection<string> ReplacesShellVerbs { get; init; } = [];

    /// <summary>子の項目。1 件以上あればサブメニューとして出す。</summary>
    public IReadOnlyList<ShellMenuExtraItem> Children { get; init; } = [];

    /// <summary>
    /// 先頭ドット付きの拡張子（例: ".md"）。指定すると、その拡張子に登録された Windows のアイコンを使い、
    /// 取れなかったときだけ <see cref="StockIconId"/> へ戻す。
    /// </summary>
    public string? IconExtension { get; init; }

    /// <summary>
    /// アイコン用の Segoe Fluent Icons の字形。指定すると <see cref="GlyphColor"/> で描いた字形を使い、
    /// 描けなかったときだけ <see cref="StockIconId"/> へ戻す。シェルの標準アイコンに合う色付きの絵が無い項目
    /// （「新規ファイル作成」）を、ツールバーと同じ絵で出すために使う。
    /// </summary>
    public string? Glyph { get; init; }

    /// <summary><see cref="Glyph"/> の色（0xRRGGBB）。</summary>
    public uint GlyphColor { get; init; }

    /// <summary>選べる状態か。false なら灰色で出す。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>区切り線か。</summary>
    public bool IsSeparator { get; init; }
}

/// <summary>
/// Windows 標準のシェルコンテキストメニュー（IContextMenu）を表示する。
/// Windows 11 の新デザインメニューは Explorer 内部実装で公開 API が無いため、
/// 機能同一の OS 標準メニュー（「その他のオプションを確認」相当）を使用する。
/// </summary>
internal static partial class ShellContextMenuService
{
    private static readonly Guid IidIShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IidIContextMenu = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid IidIDataObject = new("0000010E-0000-0000-C000-000000000046");

    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;

    private const uint CmfNormal = 0x0000;
    private const uint CmfCanRename = 0x0010;
    private const uint CmfExtendedVerbs = 0x0100;

    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint MfByPosition = 0x0400;
    private const uint MfGrayed = 0x0001;
    private const uint MfPopup = 0x0010;
    private const uint MiimBitmap = 0x0080;
    private const uint MiimId = 0x0002;
    private const uint MiimFType = 0x0100;
    private const uint MftSeparator = 0x0800;

    /// <summary>Windows の「新規作成」サブメニューの正規 verb（実測）。Kiriha の「新規ファイル作成」と重なるので落とす。</summary>
    public const string NewMenuVerb = "New";

    private const uint FileAttributeNormal = 0x0080;
    private const uint ShgfiIcon = 0x0000_0100;
    private const uint ShgfiSmallIcon = 0x0000_0001;
    private const uint ShgfiUseFileAttributes = 0x0000_0010;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const uint DiNormal = 0x0003;

    /// <summary>SIID_FOLDER。エクスプローラーと同じ標準のフォルダーアイコン。</summary>
    public const uint StockIconFolder = 3;
    private const uint ShgsiIcon = 0x0000_0100;
    private const uint ShgsiSmallIcon = 0x0000_0001;

    /// <summary>アプリ独自項目のコマンド ID。シェル項目は 1〜0x7FFF を使うので、その外側を割り当てる。</summary>
    internal const int ExtraItemCommandId = 0x8000;

    /// <summary>CMIC_MASK_UNICODE。立てると *W フィールドが使われる。</summary>
    private const uint CmicMaskUnicode = 0x0000_4000;

    /// <summary>Shell の機能へ渡せなかった項目を知らせる先。第 2 引数は認証の拒否のエラー番号（拒否でなければ 0）。</summary>
    internal static Action<IReadOnlyList<string>, int>? ReportProblem { get; set; }

    /// <summary>解析名の解決。テストが認証の拒否を起こすためだけに差し替える。</summary>
    internal delegate int ShellPathParser(string path, out nint pidl);

    /// <summary>解析の結果。<paramref name="Pidls"/> は呼び出し側が解放する。認証の拒否なら空。</summary>
    internal sealed record ShellParseResult(
        List<nint> Pidls, List<string> Parsed, List<string> Skipped, int DenialCode);

    /// <summary>
    /// 複数パスを PIDL にする。別の項目になる名前はその項目だけを飛ばし、認証の拒否は残りを解析せずに打ち切る。
    /// </summary>
    internal static ShellParseResult ParsePaths(IReadOnlyList<string> paths, ShellPathParser? parse = null)
    {
        parse ??= ParseDisplayName;
        var pidls = new List<nint>(paths.Count);
        var parsed = new List<string>(paths.Count);
        var skipped = new List<string>();
        var checkedRoots = new HashSet<string>(WindowsPathIdentity.Instance);
        var denial = 0;
        foreach (var path in paths)
        {
            if (NetworkAuthenticationError.HasRecentAccessDenial(path))
            {
                denial = ProbeDenial(path);
                if (denial != 0)
                {
                    break;
                }
            }

            if (!FileOperationService.IsExactPath(path))
            {
                skipped.Add(path);
                continue;
            }

            var hr = parse(path, out var pidl);
            if (hr >= 0 && pidl != 0)
            {
                if (FileOperationService.HasTrimmableFolder(path) && !PidlMatchesPath(pidl, path))
                {
                    Marshal.FreeCoTaskMem(pidl);
                    skipped.Add(path);
                    continue;
                }

                pidls.Add(pidl);
                parsed.Add(path);
                continue;
            }

            Logger.Log($"Shell の項目を解決できません: HRESULT=0x{hr:X8}, path={path}", LogLevel.Warning);
            var code = FileOperationService.ToErrorCode(hr);
            if (NetworkAuthenticationError.IsDenialCode(code))
            {
                NetworkAuthenticationError.RecordAccessDenial(path, new IOException(path, hr));
                denial = code;
                break;
            }

            if (NetworkAuthenticationError.GetAccessRoot(path) is { } root && checkedRoots.Add(root)
                && (denial = ProbeDenial(path)) != 0)
            {
                break;
            }
        }

        if (denial != 0)
        {
            foreach (var pidl in pidls)
            {
                Marshal.FreeCoTaskMem(pidl);
            }

            pidls.Clear();
            parsed.Clear();
        }

        if (denial != 0 || skipped.Count > 0)
        {
            ReportProblem?.Invoke(denial != 0 ? paths : skipped, denial);
        }

        return new ShellParseResult(pidls, parsed, skipped, denial);
    }

    private static int ProbeDenial(string path)
    {
        try
        {
            NetworkAuthenticationError.ThrowIfAccessDenied(path, automatic: true);
            return 0;
        }
        catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
        {
            return code;
        }
    }

    /// <summary>Shell の項目やメニューを出せる対象が 1 件でもあるか。共有へは触れない。</summary>
    internal static bool HasShellTarget(IReadOnlyList<string> paths)
        => paths.Count > 0
           && !NetworkAuthenticationError.HasRecentAccessDenial(paths[0])
           && paths.Any(FileOperationService.IsExactPath);

    /// <summary>Shell へ渡した解析名が、書いたとおりの項目を指すか。</summary>
    internal static bool IsExactTarget(string path)
    {
        if (!FileOperationService.IsExactPath(path))
        {
            return false;
        }

        if (!FileOperationService.HasTrimmableFolder(path) || ParseDisplayName(path, out var pidl) < 0 || pidl == 0)
        {
            return true;
        }

        try
        {
            return PidlMatchesPath(pidl, path);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    /// <summary>単独の項目を Shell へ渡さなかったことを知らせる。</summary>
    internal static void ReportUnavailable(string path)
    {
        var denial = NetworkAuthenticationError.HasRecentAccessDenial(path) ? ProbeDenial(path) : 0;
        Logger.Log($"Shell の機能を実行しませんでした: code={denial}, path={path}", LogLevel.Warning);
        ReportProblem?.Invoke([path], denial);
    }

    private static int ParseDisplayName(string path, out nint pidl)
        => SHParseDisplayName(path, 0, out pidl, 0, out _);

    private static bool PidlMatchesPath(nint pidl, string path)
    {
        const uint SigdnFileSystemPath = 0x80058000;
        if (SHGetNameFromIDList(pidl, SigdnFileSystemPath, out var name) < 0 || name == 0)
        {
            return false;
        }

        try
        {
            return WindowsPathIdentity.Instance.Equals(
                Path.TrimEndingDirectorySeparator(Marshal.PtrToStringUni(name) ?? string.Empty),
                Path.TrimEndingDirectorySeparator(path.Replace('/', '\\')));
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetNameFromIDList(nint idList, uint nameKind, out nint name);

    /// <summary>表示するシェルメニューに渡す QueryContextMenu フラグを作る。</summary>
    internal static uint CreateQueryContextMenuFlags(bool extendedVerbs)
        => CmfNormal | CmfCanRename | (extendedVerbs ? CmfExtendedVerbs : 0);

    /// <summary>
    /// lpDirectory（作業ディレクトリ）を渡して IContextMenu.InvokeCommand を実行する。
    /// これを省くと、起動されるプログラムのカレントディレクトリが Kiriha のプロセスのものになる。
    /// 「管理者として実行」では昇格した別プロセスとして起動されるため、そのカレントは
    /// C:\Windows\System32 になり、`ESETUninstaller.exe /force` のように自分と同じフォルダーの
    /// ファイルを相対参照するバッチが「認識されていません」で失敗する。エクスプローラーは
    /// 対象フォルダーを lpDirectory として渡しており、それに合わせる。
    /// </summary>
    /// <param name="verbName">verb 名。メニュー項目をコマンド ID で実行するときは null。</param>
    /// <param name="commandId">MAKEINTRESOURCE 相当のコマンド ID（verbName が null のときに使う）。</param>
    internal static unsafe int InvokeCommandInDirectory(
        IContextMenu menu,
        nint hwnd,
        string? verbName,
        nint commandId,
        string? workingDirectory)
    {
        var verbAnsi = verbName is null ? 0 : Marshal.StringToHGlobalAnsi(verbName);
        var verbUnicode = verbName is null ? 0 : Marshal.StringToHGlobalUni(verbName);
        var directoryAnsi = workingDirectory is null ? 0 : Marshal.StringToHGlobalAnsi(workingDirectory);
        var directoryUnicode = workingDirectory is null ? 0 : Marshal.StringToHGlobalUni(workingDirectory);
        try
        {
            var info = new CmInvokeCommandInfoEx
            {
                Size = (uint)sizeof(CmInvokeCommandInfoEx),
                Mask = CmicMaskUnicode,
                Hwnd = hwnd,
                Verb = verbName is null ? commandId : verbAnsi,
                VerbW = verbName is null ? commandId : verbUnicode,
                Directory = directoryAnsi,
                DirectoryW = directoryUnicode,
                Show = 1,
            };
            return menu.InvokeCommand((nint)(&info));
        }
        finally
        {
            if (verbAnsi != 0) Marshal.FreeHGlobal(verbAnsi);
            if (verbUnicode != 0) Marshal.FreeHGlobal(verbUnicode);
            if (directoryAnsi != 0) Marshal.FreeHGlobal(directoryAnsi);
            if (directoryUnicode != 0) Marshal.FreeHGlobal(directoryUnicode);
        }
    }

    /// <summary>シェル実行の作業ディレクトリ。背景は表示中フォルダー自身、項目はその親を使う。
    /// ドライブ直下などで親が取れない場合はそのパス自身を使う。</summary>
    internal static string? ResolveWorkingDirectory(string path, bool isBackground = false)
    {
        try
        {
            if (path.Length == 0 || path == FileSystemService.ComputerPath)
            {
                return null;
            }

            if (isBackground)
            {
                return path;
            }

            var parent = Path.GetDirectoryName(path);
            return parent is { Length: > 0 } ? parent : path;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 指定パスに対してシェル verb を直接実行する（例: "unpinfromhome" = クイックアクセスから外す、
    /// "pintohome" = クイックアクセスにピン留め）。
    /// </summary>
    public static bool InvokeVerb(nint hwnd, string path, string verb)
    {
        if (!IsExactTarget(path))
        {
            ReportUnavailable(path);
            return false;
        }

        if (SHParseDisplayName(path, 0, out var pidl, 0, out _) < 0 || pidl == 0)
        {
            LogVerbFailure(verb, path, "SHParseDisplayName");
            return false;
        }

        try
        {
            return InvokeVerbForPidl(hwnd, pidl, verb, path);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    /// <summary>仮想名前空間上の項目を、その絶対 PIDL の親フォルダー経由で実行する。</summary>
    internal static bool InvokeVerbForPidl(nint hwnd, nint pidl, string verb, string pathForLog)
        => InvokeVerbForPidls(hwnd, [pidl], verb, pathForLog);

    /// <summary>同じ親を持つ複数の絶対 PIDL をまとめて対象にし、その親フォルダー経由で verb を実行する。</summary>
    private static bool InvokeVerbForPidls(nint hwnd, IReadOnlyList<nint> pidls, string verb, string pathForLog)
    {
        if (!TryBindContextMenu(hwnd, pidls, isBackground: false, out var folder, out var menu, out _))
        {
            LogVerbFailure(verb, pathForLog, "GetUIObjectOf(IContextMenu)");
            return false;
        }

        try
        {
            var hmenu = CreatePopupMenu();
            if (hmenu == 0)
            {
                LogVerbFailure(verb, pathForLog, "CreatePopupMenu");
                return false;
            }

            try
            {
                if (menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, 0) < 0)
                {
                    LogVerbFailure(verb, pathForLog, "QueryContextMenu");
                    return false;
                }

                var commandId = FindCommandIdByVerb(menu, hmenu, verb);
                var hr = InvokeCommandInDirectory(
                    menu,
                    hwnd,
                    commandId > 0 ? null : verb,
                    commandId > 0 ? commandId - 1 : 0,
                    ResolveWorkingDirectory(pathForLog));
                if (hr < 0)
                {
                    LogVerbFailure(verb, pathForLog, $"InvokeCommand (hr=0x{hr:X8})");
                }

                return hr >= 0;
            }
            finally
            {
                DestroyMenu(hmenu);
            }
        }
        finally
        {
            ComRelease.Release(menu);
            ComRelease.Release(folder);
        }
    }

    /// <summary>
    /// 指定フォルダーの背景コンテキストメニューにある Shell verb を実行する。
    /// RDP の FileGroupDescriptorW / FileContents など、パスを持たない仮想ファイルの
    /// 貼り付けは Explorer と同じ "paste" verb に処理を任せる。
    /// </summary>
    public static bool InvokeDirectoryBackgroundVerb(nint hwnd, string directoryPath, string verb)
    {
        if (hwnd == 0)
        {
            hwnd = GetActiveWindow();
        }

        if (!IsExactTarget(directoryPath))
        {
            ReportUnavailable(directoryPath);
            return false;
        }

        var result = SHParseDisplayName(directoryPath, 0, out var pidl, 0, out _);
        if (result < 0 || pidl == 0)
        {
            return LogBackgroundVerbFailure("SHParseDisplayName", result);
        }

        try
        {
            result = SHBindToParent(pidl, IidIShellFolder, out var parentPtr, out var childPidl);
            if (result < 0 || parentPtr == 0)
            {
                return LogBackgroundVerbFailure("SHBindToParent", result);
            }

            var parent = ComRelease.Wrap<IShellFolder>(parentPtr);

            IShellFolder? folder = null;
            IContextMenu? menu = null;
            try
            {
                result = parent.BindToObject(childPidl, 0, IidIShellFolder, out var folderPtr);
                if (result < 0 || folderPtr == 0)
                {
                    return LogBackgroundVerbFailure("IShellFolder.BindToObject", result);
                }

                folder = ComRelease.Wrap<IShellFolder>(folderPtr);

                result = folder.CreateViewObject(hwnd, IidIContextMenu, out var contextMenuPtr);
                if (result < 0 || contextMenuPtr == 0)
                {
                    return LogBackgroundVerbFailure("IShellFolder.CreateViewObject", result);
                }

                menu = ComRelease.Wrap<IContextMenu>(contextMenuPtr);
                return InvokeVerb(menu, hwnd, verb, directoryPath);
            }
            finally
            {
                ComRelease.Release(menu);
                ComRelease.Release(folder);
                ComRelease.Release(parent);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static bool InvokeVerb(IContextMenu menu, nint hwnd, string verb, string? workingDirectory)
    {
        var hmenu = CreatePopupMenu();
        if (hmenu == 0)
        {
            return false;
        }

        try
        {
            var result = menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, 0);
            if (result < 0)
            {
                return LogBackgroundVerbFailure("IContextMenu.QueryContextMenu", result);
            }

            result = InvokeCommandInDirectory(menu, hwnd, verb, commandId: 0, workingDirectory);
            return result >= 0 || LogBackgroundVerbFailure("IContextMenu.InvokeCommand", result);
        }
        finally
        {
            DestroyMenu(hmenu);
        }
    }

    private static bool LogBackgroundVerbFailure(string step, int result)
    {
        Logger.Log($"フォルダー背景の Shell verb 実行失敗: {step}, HRESULT=0x{result:X8}", LogLevel.Warning);
        return false;
    }

    private static void LogVerbFailure(string verb, string path, string step)
        => Logger.Log($"Shell verb \"{verb}\" の実行失敗: {step}, path={path}", LogLevel.Warning);

    /// <summary>指定パスのシェルコンテキストメニューをスクリーン座標 (x, y) に表示する。コマンド実行時 true。</summary>
    public static bool Show(nint hwnd, string path, int x, int y, params ShellMenuExtraItem?[] extraItems)
        => Show(hwnd, [path], x, y, extraItems);

    /// <summary>
    /// 複数パス（同一フォルダー内の複数選択）のシェルコンテキストメニューを表示する。
    /// Explorer と同じく、削除・コピー・送る等の verb は選択全体に対して実行される。
    /// <paramref name="extraItems"/> を渡すと、区切り線を挟んでアプリ独自の項目を末尾に足す
    /// （渡した順に並ぶ）。null 要素は無視するので、条件付きの項目はそのまま並べてよい。
    /// </summary>
    public static bool Show(nint hwnd, IReadOnlyList<string> paths, int x, int y, params ShellMenuExtraItem?[] extraItems)
        => Show(
            hwnd,
            paths,
            x,
            y,
            onShellCommandInvoked: null,
            extendedVerbs: false,
            tryHandleShellCommand: null,
            isBackground: false,
            extraItems);

    /// <summary>実行されたシェル項目の正規 verb を呼び出し側へ返す版。
    /// Kiriha 独自の追加項目では callback を呼ばない。</summary>
    public static bool Show(
        nint hwnd,
        IReadOnlyList<string> paths,
        int x,
        int y,
        Action<string?>? onShellCommandInvoked,
        bool extendedVerbs,
        Func<string?, bool>? tryHandleShellCommand,
        bool isBackground,
        params ShellMenuExtraItem?[] extraItems)
    {
        if ((isBackground && paths.Count != 1) || !WindowsPathIdentity.HaveSameParentDirectory(paths))
        {
            return false;
        }

        var targets = ParsePaths(paths);
        var pidls = targets.Pidls;
        try
        {
            return pidls.Count > 0
                   && ShowForPidls(
                       hwnd, pidls, x, y,
                         [.. extraItems.Where(item => item is not null).Select(item => item!)],
                         ResolveWorkingDirectory(targets.Parsed[0], isBackground),
                         extendedVerbs,
                         isBackground,
                         onShellCommandInvoked,
                         tryHandleShellCommand);
        }
        finally
        {
            foreach (var pidl in pidls)
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
    }

    private static bool ShowForPidls(
        nint hwnd,
        IReadOnlyList<nint> pidls,
        int x,
        int y,
        IReadOnlyList<ShellMenuExtraItem> extraItems,
        string? workingDirectory,
        bool extendedVerbs,
        bool isBackground,
        Action<string?>? onShellCommandInvoked,
        Func<string?, bool>? tryHandleShellCommand)
    {
        ShellMenuSession.WaitForWarmUp();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!TryBindContextMenu(hwnd, pidls, isBackground, out var folder, out var menu, out var children))
        {
            return false;
        }
        var uiObjectMs = sw.ElapsedMilliseconds;

        var hmenu = CreatePopupMenu();
        if (hmenu == 0)
        {
            ComRelease.Release(menu);
            ComRelease.Release(folder);
            return false;
        }

        var extraBitmaps = new List<nint>();
        try
        {
            if (menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, CreateQueryContextMenuFlags(extendedVerbs)) < 0)
            {
                return false;
            }

            if (sw.ElapsedMilliseconds > 1000)
            {
                Logger.Log(
                    $"シェルメニューの構築が遅延: GetUIObjectOf まで {uiObjectMs}ms, QueryContextMenu まで {sw.ElapsedMilliseconds}ms"
                    + " (シェル拡張の不調の可能性。クラウドストレージや AV の常駐プロセス再起動で直ることがあります)",
                    LogLevel.Warning);
            }

            RemoveOwnVerbItems(menu, hmenu, extraItems);

            var extraActions = new List<Action>();
            if (extraItems.Count > 0)
            {
                AppendMenu(hmenu, MfSeparator, 0, string.Empty);
                AppendExtraItems(hmenu, extraItems, extraActions, extraBitmaps);
            }

            SetForegroundWindow(hwnd);
            int cmd;
            using (var hook = ShellMenuMessageHook.Attach(hwnd, menu))
            {
                cmd = TrackPopupMenuEx(hmenu, TpmReturnCmd | TpmRightButton, x, y, hwnd, 0);
            }
            if (cmd <= 0)
            {
                return false;
            }

            if (cmd >= ExtraItemCommandId && cmd < ExtraItemCommandId + extraActions.Count)
            {
                extraActions[cmd - ExtraItemCommandId]();
                return true;
            }

            unsafe
            {
                if (pidls.Count > 1 && IsVerb(menu, cmd, "properties"))
                {
                    fixed (nint* pChildren2 = children)
                    {
                        if (folder.GetUIObjectOf(hwnd, (uint)children.Length, (nint)pChildren2, IidIDataObject, 0, out var dataPtr) >= 0
                            && dataPtr != 0)
                        {
                            var mfHr = SHMultiFileProperties(dataPtr, 0);
                            Marshal.Release(dataPtr);
                            if (mfHr < 0)
                            {
                                Logger.Log($"複数選択のプロパティ表示に失敗: HRESULT=0x{mfHr:X8}", LogLevel.Warning);
                            }
                            return mfHr >= 0;
                        }
                    }
                }

                Logger.Log($"シェルメニュー項目を実行: cmd={cmd}", LogLevel.Debug);
                var invokedVerb = TryGetVerb(menu, cmd);
                if (tryHandleShellCommand?.Invoke(invokedVerb) == true)
                {
                    return true;
                }

                var invokeStart = sw.ElapsedMilliseconds;
                var hr = InvokeCommandInDirectory(
                    menu, hwnd, verbName: null, commandId: cmd - 1, workingDirectory);
                var invokeMs = sw.ElapsedMilliseconds - invokeStart;
                if (invokeMs > 1000 || hr < 0)
                {
                    Logger.Log(
                        $"シェルメニュー項目の実行結果: cmd={cmd}, HRESULT=0x{hr:X8}, 所要 {invokeMs}ms"
                        + (invokeMs > 1000 ? " (シェル拡張の不調の可能性)" : string.Empty),
                        LogLevel.Warning);
                }
                if (hr >= 0)
                {
                    onShellCommandInvoked?.Invoke(invokedVerb);
                    return true;
                }
                return false;
            }
        }
        finally
        {
            DestroyMenu(hmenu);
            foreach (var bitmap in extraBitmaps)
            {
                DeleteObject(bitmap);
            }

            ComRelease.Release(menu);
            ComRelease.Release(folder);
        }
    }

    /// <summary>
    /// Kiriha 自身が登録したエクスプローラー用の verb（「Kiriha で開く」）をメニューから取り除く。
    /// 自分の中で自分を開き直す項目は意味が無いため。判定は表示名ではなく正規 verb 名で行う
    /// （表示名は 17 言語で変わるが、verb 名はレジストリのキー名で固定）。
    /// </summary>
    private static void RemoveOwnVerbItems(
        IContextMenu menu, nint hmenu, IReadOnlyList<ShellMenuExtraItem> extraItems)
    {
        var removable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            WindowsIntegrationService.ContextMenuVerb,
        };
        foreach (var item in extraItems)
        {
            removable.UnionWith(item.ReplacesShellVerbs);
        }

        for (var i = GetMenuItemCount(hmenu) - 1; i >= 0; i--)
        {
            var id = GetCommandIdAt(hmenu, i);
            if (id is > 0 and <= 0x7FFF && TryGetVerb(menu, id) is { Length: > 0 } verb && removable.Contains(verb))
            {
                DeleteMenu(hmenu, (uint)i, MfByPosition);
            }
        }

        CollapseSeparators(hmenu);
    }

    /// <summary>
    /// 項目を取り除いた跡に残る、先頭と連続の区切り線を畳む（Win32 のメニューは自動では畳まない）。
    /// 末尾の区切り線は、この後ろに独自項目を足すので残す。
    /// </summary>
    internal static unsafe void CollapseSeparators(nint hmenu)
    {
        var previousIsSeparator = true;
        for (var i = 0; i < GetMenuItemCount(hmenu);)
        {
            var info = new MenuItemInfoW { Size = (uint)sizeof(MenuItemInfoW), Mask = MiimFType };
            var isSeparator = GetMenuItemInfo(hmenu, (uint)i, true, ref info) && (info.Type & MftSeparator) != 0;
            if (isSeparator && previousIsSeparator)
            {
                DeleteMenu(hmenu, (uint)i, MfByPosition);
                continue;
            }

            previousIsSeparator = isSeparator;
            i++;
        }
    }

    /// <summary>
    /// 位置 <paramref name="position"/> の項目のコマンド ID。サブメニューの項目も含める
    /// （GetMenuItemID はサブメニューに -1 を返すが、Windows の「新規作成」はサブメニューの項目自体に
    /// ID と verb "New" を持つ —— 実測で確認）。
    /// </summary>
    private static unsafe int GetCommandIdAt(nint hmenu, int position)
    {
        var info = new MenuItemInfoW { Size = (uint)sizeof(MenuItemInfoW), Mask = MiimId };
        return GetMenuItemInfo(hmenu, (uint)position, true, ref info) ? (int)info.Id : 0;
    }

    /// <summary>
    /// アプリ独自の項目を <paramref name="hmenu"/> の末尾へ足す。子を持つ項目はサブメニューにする（再帰）。
    /// 選べる項目には <c>ExtraItemCommandId + actions の添字</c> をコマンド ID として割り当てる。
    /// </summary>
    /// <param name="bitmaps">作成したアイコンの HBITMAP。メニューを破棄した後に呼び出し側が解放する。</param>
    internal static void AppendExtraItems(
        nint hmenu, IReadOnlyList<ShellMenuExtraItem> items, List<Action> actions, List<nint> bitmaps)
    {
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                AppendMenu(hmenu, MfSeparator, 0, string.Empty);
                continue;
            }

            var flags = MfString | (item.IsEnabled ? 0 : MfGrayed);
            if (item.Children.Count > 0)
            {
                var submenu = CreatePopupMenu();
                if (submenu == 0)
                {
                    continue;
                }

                AppendExtraItems(submenu, item.Children, actions, bitmaps);

                if (!AppendMenu(hmenu, flags | MfPopup, (nuint)submenu, item.Text))
                {
                    DestroyMenu(submenu);
                    continue;
                }
            }
            else
            {
                AppendMenu(hmenu, flags, (nuint)(ExtraItemCommandId + actions.Count), item.Text);
                actions.Add(item.Invoke);
            }

            var bitmap = SetMenuItemIcon(hmenu, GetMenuItemCount(hmenu) - 1, item);
            if (bitmap != 0)
            {
                bitmaps.Add(bitmap);
            }
        }
    }

    /// <summary>
    /// 位置 <paramref name="position"/> のメニュー項目の左へアイコンを付ける。戻り値は作成した HBITMAP
    /// （メニューを破棄した後に <c>DeleteObject</c> する。0 なら付けられなかった）。
    /// </summary>
    /// <remarks>サブメニューの項目はコマンド ID を持たないので、位置で指定する。</remarks>
    private static unsafe nint SetMenuItemIcon(nint hmenu, int position, ShellMenuExtraItem item)
    {
        var bitmap = item.Glyph is { Length: > 0 } glyph ? CreateGlyphBitmap(glyph, item.GlyphColor) : 0;
        if (bitmap == 0 && item.IconExtension is { Length: > 0 } extension)
        {
            bitmap = CreateExtensionIconBitmap(extension);
        }

        if (bitmap == 0)
        {
            bitmap = CreateStockIconBitmap(item.StockIconId);
        }

        if (bitmap == 0)
        {
            return 0;
        }

        var info = new MenuItemInfoW
        {
            Size = (uint)sizeof(MenuItemInfoW),
            Mask = MiimBitmap,
            BitmapItem = bitmap,
        };
        if (!SetMenuItemInfo(hmenu, (uint)position, true, ref info))
        {
            DeleteObject(bitmap);
            return 0;
        }

        return bitmap;
    }

    /// <summary>シェルの標準アイコンを、メニューが扱える 32bpp のビットマップへ描き起こす。</summary>
    private static unsafe nint CreateStockIconBitmap(uint stockIconId)
    {
        var icon = new ShStockIconInfo { Size = (uint)sizeof(ShStockIconInfo) };
        if (SHGetStockIconInfo(stockIconId, ShgsiIcon | ShgsiSmallIcon, ref icon) < 0 || icon.Icon == 0)
        {
            return 0;
        }

        return CreateIconBitmap(icon.Icon);
    }

    /// <summary>
    /// 拡張子に登録されたアイコン（小）を描き起こす。ファイルは実在しなくてよい（SHGFI_USEFILEATTRIBUTES）。
    /// </summary>
    private static unsafe nint CreateExtensionIconBitmap(string extension)
    {
        var info = new ShFileInfoW();
        if (SHGetFileInfo(extension, FileAttributeNormal, ref info, (uint)sizeof(ShFileInfoW),
                ShgfiIcon | ShgfiSmallIcon | ShgfiUseFileAttributes) == 0
            || info.Icon == 0)
        {
            return 0;
        }

        return CreateIconBitmap(info.Icon);
    }

    /// <summary>
    /// 字形 1 文字を色 <paramref name="rgb"/>（0xRRGGBB）で、アルファ付き 32bpp のビットマップへ描く。
    /// GDI の文字描画はアルファを書かないので、黒地に白で描いた明るさをそのまま不透明度に使う
    /// （ClearType の色にじみを避けるため、グレースケールのアンチエイリアスで描く）。
    /// </summary>
    private static unsafe nint CreateGlyphBitmap(string glyph, uint rgb)
    {
        var cx = GetSystemMetrics(SmCxSmIcon);
        var cy = GetSystemMetrics(SmCySmIcon);
        var hdc = CreateCompatibleDC(0);
        if (hdc == 0)
        {
            return 0;
        }

        nint bitmap = 0;
        nint font = 0;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = (uint)sizeof(BitmapInfoHeader),
                Width = cx,
                Height = -cy,
                Planes = 1,
                BitCount = 32,
            };
            bitmap = CreateDIBSection(hdc, ref header, 0, out var bits, 0, 0);
            if (bitmap == 0 || bits == 0)
            {
                return 0;
            }

            font = CreateInstalledFont(hdc, cy, "Segoe Fluent Icons", "Segoe MDL2 Assets");
            if (font == 0)
            {
                return 0;
            }

            var previousBitmap = SelectObject(hdc, bitmap);
            var previousFont = SelectObject(hdc, font);
            try
            {
                SetBkMode(hdc, Transparent);
                SetTextColor(hdc, 0x00FFFFFF);
                var rect = new Rect { Right = cx, Bottom = cy };
                DrawText(hdc, glyph, glyph.Length, ref rect, DtCenter | DtVCenter | DtSingleLine | DtNoPrefix);
                GdiFlush();
            }
            finally
            {
                SelectObject(hdc, previousFont);
                SelectObject(hdc, previousBitmap);
            }

            var r = (rgb >> 16) & 0xFF;
            var g = (rgb >> 8) & 0xFF;
            var b = rgb & 0xFF;
            var pixels = new Span<uint>((void*)bits, cx * cy);
            for (var i = 0; i < pixels.Length; i++)
            {
                var alpha = pixels[i] & 0xFF;
                pixels[i] = alpha << 24 | (r * alpha / 255) << 16 | (g * alpha / 255) << 8 | (b * alpha / 255);
            }

            var result = bitmap;
            bitmap = 0;
            return result;
        }
        finally
        {
            if (bitmap != 0)
            {
                DeleteObject(bitmap);
            }

            if (font != 0)
            {
                DeleteObject(font);
            }

            DeleteDC(hdc);
        }
    }

    /// <summary>
    /// <paramref name="faces"/> のうち最初に使える書体のフォントを作る。どれも無ければ 0。
    /// 戻り値は呼び出し側が <c>DeleteObject</c> する。
    /// </summary>
    internal static nint CreateInstalledFont(nint hdc, int height, params string[] faces)
    {
        foreach (var face in faces)
        {
            var font = CreateFont(-height, 0, 0, 0, FwNormal, 0, 0, 0, DefaultCharset, 0, 0, AntialiasedQuality, 0, face);
            if (font == 0)
            {
                continue;
            }

            var previous = SelectObject(hdc, font);
            var actual = GetSelectedFaceName(hdc);
            SelectObject(hdc, previous);
            if (string.Equals(actual, face, StringComparison.OrdinalIgnoreCase))
            {
                return font;
            }

            DeleteObject(font);
        }

        return 0;
    }

    private static unsafe string GetSelectedFaceName(nint hdc)
    {
        const int faceSize = 32;
        var buffer = stackalloc char[faceSize];
        return GetTextFace(hdc, faceSize, buffer) > 0 ? new string(buffer) : string.Empty;
    }

    /// <summary>HICON をメニューが扱える 32bpp のビットマップへ描き起こし、HICON は破棄する。</summary>
    private static unsafe nint CreateIconBitmap(nint hicon)
    {
        try
        {
            var cx = GetSystemMetrics(SmCxSmIcon);
            var cy = GetSystemMetrics(SmCySmIcon);
            var hdc = CreateCompatibleDC(0);
            if (hdc == 0)
            {
                return 0;
            }

            try
            {
                var header = new BitmapInfoHeader
                {
                    Size = (uint)sizeof(BitmapInfoHeader),
                    Width = cx,
                    Height = -cy,
                    Planes = 1,
                    BitCount = 32,
                };
                var bitmap = CreateDIBSection(hdc, ref header, 0, out _, 0, 0);
                if (bitmap == 0)
                {
                    return 0;
                }

                var previous = SelectObject(hdc, bitmap);
                DrawIconEx(hdc, 0, 0, hicon, cx, cy, 0, 0, DiNormal);
                SelectObject(hdc, previous);
                return bitmap;
            }
            finally
            {
                DeleteDC(hdc);
            }
        }
        finally
        {
            DestroyIcon(hicon);
        }
    }

    /// <summary>メニュー項目 cmd の正規 verb 名が指定の名前と一致するかを調べる。</summary>
    private static bool IsVerb(IContextMenu menu, int cmd, string verb)
        => string.Equals(TryGetVerb(menu, cmd), verb, StringComparison.OrdinalIgnoreCase);

    private static int FindCommandIdByVerb(IContextMenu menu, nint hmenu, string verb)
    {
        for (var i = 0; i < GetMenuItemCount(hmenu); i++)
        {
            var commandId = GetMenuItemID(hmenu, i);
            if (commandId > 0 && IsVerb(menu, commandId, verb))
            {
                return commandId;
            }
        }

        return 0;
    }

    /// <summary>メニュー項目 cmd の正規 verb 名。取得できなければ null（シェル拡張は大半が null）。</summary>
    private static string? TryGetVerb(IContextMenu menu, int cmd)
    {
        unsafe
        {
            const uint GcsVerbW = 4;
            var buffer = stackalloc char[260];
            if (menu.GetCommandString((nuint)(cmd - 1), GcsVerbW, 0, (nint)buffer, 260) < 0)
            {
                return null;
            }

            var length = 0;
            while (length < 260 && buffer[length] != '\0')
            {
                length++;
            }

            return length == 0 ? null : new string(buffer, 0, length);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHMultiFileProperties(nint pdtobj, uint flags);

    /// <summary>CMINVOKECOMMANDINFOEX。Unicode 版のフィールド（*W）まで持つ拡張版で、
    /// 作業ディレクトリを Unicode で渡すために使う（ANSI の lpDirectory だけだと、
    /// システム ANSI コードページで表せないフォルダー名が壊れる）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CmInvokeCommandInfoEx
    {
        public uint Size;
        public uint Mask;
        public nint Hwnd;
        public nint Verb;
        public nint Parameters;
        public nint Directory;
        public int Show;
        public uint HotKey;
        public nint Icon;
        public nint Title;
        public nint VerbW;
        public nint ParametersW;
        public nint DirectoryW;
        public nint TitleW;
        public int InvokeX;
        public int InvokeY;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(string pszName, nint pbc, out nint ppidl, uint sfgaoIn, out uint psfgaoOut);

    [LibraryImport("shell32.dll")]
    private static partial int SHBindToParent(nint pidl, in Guid riid, out nint ppv, out nint ppidlLast);


    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint hMenu, uint flags, nuint idNewItem, string item);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemCount(nint hMenu);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemID(nint hMenu, int pos);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteMenu(nint hMenu, uint position, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SetMenuItemInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuItemInfo(nint hMenu, uint item,
        [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfoW info);

    [LibraryImport("user32.dll", EntryPoint = "GetMenuItemInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMenuItemInfo(nint hMenu, uint item,
        [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfoW info);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(nint hdc, int x, int y, nint icon,
        int width, int height, uint step, nint brush, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    private const int FwNormal = 400;
    private const uint DefaultCharset = 1;
    private const uint AntialiasedQuality = 4;
    private const int Transparent = 1;
    private const uint DtCenter = 0x0001;
    private const uint DtVCenter = 0x0004;
    private const uint DtSingleLine = 0x0020;
    private const uint DtNoPrefix = 0x0800;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFont(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string faceName);

    [LibraryImport("gdi32.dll", EntryPoint = "GetTextFaceW")]
    private static unsafe partial int GetTextFace(nint hdc, int count, char* name);

    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();

    [LibraryImport("user32.dll", EntryPoint = "DrawTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DrawText(nint hdc, string text, int count, ref Rect rect, uint format);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint hdc, ref BitmapInfoHeader header, uint usage,
        out nint bits, nint section, uint offset);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetStockIconInfo(uint stockIconId, uint flags, ref ShStockIconInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuItemInfoW
    {
        public uint Size;
        public uint Mask;
        public uint Type;
        public uint State;
        public uint Id;
        public nint SubMenu;
        public nint BitmapChecked;
        public nint BitmapUnchecked;
        public nuint ItemData;
        public nint TypeData;
        public uint Cch;
        public nint BitmapItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint fileAttributes, ref ShFileInfoW info, uint infoSize, uint flags);

    /// <summary>SHFILEINFOW。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShFileInfoW
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShStockIconInfo
    {
        public uint Size;
        public nint Icon;
        public int SysImageIndex;
        public int IconIndex;
        public fixed char Path[260];
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint hMenu);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint hMenu, uint flags, int x, int y, nint hwnd, nint lptpm);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetActiveWindow();
}

[GeneratedComInterface]
[Guid("000214E6-0000-0000-C000-000000000046")]
internal partial interface IShellFolder
{
    [PreserveSig]
    int ParseDisplayName(nint hwnd, nint pbc, nint pszDisplayName, nint pchEaten, out nint ppidl, nint pdwAttributes);

    [PreserveSig]
    int EnumObjects(nint hwnd, uint grfFlags, out nint ppenumIDList);

    [PreserveSig]
    int BindToObject(nint pidl, nint pbc, in Guid riid, out nint ppv);

    [PreserveSig]
    int BindToStorage(nint pidl, nint pbc, in Guid riid, out nint ppv);

    [PreserveSig]
    int CompareIDs(nint lParam, nint pidl1, nint pidl2);

    [PreserveSig]
    int CreateViewObject(nint hwndOwner, in Guid riid, out nint ppv);

    [PreserveSig]
    int GetAttributesOf(uint cidl, nint apidl, ref uint rgfInOut);

    [PreserveSig]
    int GetUIObjectOf(nint hwndOwner, uint cidl, nint apidl, in Guid riid, nint rgfReserved, out nint ppv);

    [PreserveSig]
    int GetDisplayNameOf(nint pidl, uint uFlags, nint pName);

    [PreserveSig]
    int SetNameOf(nint hwnd, nint pidl, nint pszName, uint uFlags, out nint ppidlOut);
}

[GeneratedComInterface]
[Guid("000214E4-0000-0000-C000-000000000046")]
internal partial interface IContextMenu
{
    [PreserveSig]
    int QueryContextMenu(nint hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

    [PreserveSig]
    int InvokeCommand(nint pici);

    [PreserveSig]
    int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
}

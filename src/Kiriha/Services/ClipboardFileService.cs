using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// Win32 クリップボードの CF_HDROP + "Preferred DropEffect" を直接読み書きし、
/// エクスプローラーとの切り取り / コピー / 貼り付け完全互換を実現する。
/// </summary>
internal static partial class ClipboardFileService
{
    private const uint CfHdrop = 15;
    private const uint GmemMoveable = 0x0002;

    private const uint DropEffectCopy = 1;
    private const uint DropEffectMove = 2;
    private const int OpenClipboardAttempts = 6;
    private const int OpenClipboardRetryDelayMs = 10;

    private const string FileGroupDescriptorW = "FileGroupDescriptorW";

    /// <summary>この プロセスで切り取り中のパス集合（エクスプローラー同様の半透明表示用）。</summary>
    private static HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>切り取り状態の変化通知（各タブが表示を更新する）。</summary>
    public static event EventHandler? CutStateChanged;

    public static bool IsCutPath(string path) => _cutPaths.Contains(path);

    /// <summary>OS クリップボードの実状態から切り取り集合を再同期する。エクスプローラー側で別の
    /// 切り取り/コピーが行われたときに、Kiriha 側の半透明表示が古いまま残らないようにする
    /// （Kiriha がフォアグラウンドに戻ったタイミングで呼ぶ）。内容が変わったときだけ
    /// CutStateChanged を発火する（自プロセスの操作での無駄な再描画を避ける）。</summary>
    public static void SyncFromClipboard()
    {
        HashSet<string> current;
        try
        {
            if (!TryGetFiles(out var files, out var isCut))
            {
                return;
            }

            current = isCut
                ? new HashSet<string>(files, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        if (!current.SetEquals(_cutPaths))
        {
            _cutPaths = current;
            CutStateChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>クリップボードにファイルがあるか（貼り付けボタンの活性制御用）。
    /// 通常のパス一覧に加え、RDP や Outlook が提供する仮想ファイルも対象にする。</summary>
    public static bool HasFiles() => IsClipboardFormatAvailable(CfHdrop) || HasVirtualFiles();

    /// <summary>RDP のファイル転送で使われる OLE 仮想ファイル形式があるか。</summary>
    public static bool HasVirtualFiles()
    {
        var format = RegisterClipboardFormatW(FileGroupDescriptorW);
        return format != 0 && IsClipboardFormatAvailable(format);
    }

    /// <summary>ファイル一覧をクリップボードへ設定する（cut = true で切り取り）。</summary>
    public static bool SetFiles(IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0 || !TryOpenClipboard())
        {
            return false;
        }

        try
        {
            // 確保は EmptyClipboard より先に済ませる。先に空にしてしまうと、確保に失敗して
            // false を返したときには利用者が前に入れていた内容まで消えている。
            var hDrop = CreateHDrop(paths);
            if (hDrop == 0)
            {
                return false;
            }

            var effectFormat = RegisterClipboardFormatW("Preferred DropEffect");
            var hEffect = effectFormat == 0 ? 0 : CreateDword(cut ? DropEffectMove : DropEffectCopy);
            if (hEffect == 0 && cut)
            {
                // 切り取りは "Preferred DropEffect" が無いとエクスプローラーにコピーとして
                // 解釈される。半透明表示だけ切り取りになって実際はコピー、という食い違いは
                // 「貼り付けたので元を消す」を誘発するため、操作ごと失敗させる。
                _ = GlobalFree(hDrop);
                return false;
            }

            EmptyClipboard();
            if (SetClipboardData(CfHdrop, hDrop) == 0)
            {
                // 設定に失敗したときは所有権がクリップボードへ移らないので、こちらで解放する
                _ = GlobalFree(hDrop);
                if (hEffect != 0)
                {
                    _ = GlobalFree(hEffect);
                }

                return false;
            }

            if (hEffect != 0 && SetClipboardData(effectFormat, hEffect) == 0)
            {
                _ = GlobalFree(hEffect);
                if (cut)
                {
                    // 上と同じ理由。パス一覧だけが載った中途半端な状態を残さない。
                    EmptyClipboard();
                    return false;
                }

                // コピーは効果指定が無くても既定でコピー扱いになるので、記録だけ残して続行する。
                Logger.Log("クリップボードへ Preferred DropEffect を設定できませんでした（コピーとして続行）", LogLevel.Warning);
            }

            _cutPaths = cut
                ? new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CutStateChanged?.Invoke(null, EventArgs.Empty);
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// クリップボードからファイル一覧を取得する。戻り値が false の場合は、CF_HDROP があるのに
    /// クリップボードを開けないかデータを取得できなかった状態であり、空とは区別する。
    /// </summary>
    public static bool TryGetFiles(out List<string> files, out bool isCut)
        => TryGetFiles(out files, out isCut, out _);

    /// <summary>読み取った内容の世代も控え、貼り付け中の別のコピーを消さないようにする。</summary>
    public static bool TryGetFiles(out List<string> files, out bool isCut, out uint sequence)
    {
        files = [];
        isCut = false;
        sequence = 0;

        if (!IsClipboardFormatAvailable(CfHdrop))
        {
            return true;
        }

        if (!TryOpenClipboard())
        {
            return false;
        }

        try
        {
            var hDrop = GetClipboardData(CfHdrop);
            if (hDrop == 0)
            {
                return false;
            }

            var count = DragQueryFileW(hDrop, 0xFFFFFFFF, 0, 0);
            for (uint i = 0; i < count; i++)
            {
                // 固定長バッファ（旧実装は 520 文字）だと、それを超えるパスが黙って切り詰められ、
                // 存在しない別のパスとして扱われてしまう（\\?\ 付きや深いクラウド同期のパスは
                // 32767 文字まであり得る）。項目ごとに必要な長さを問い合わせてから確保する。
                var needed = DragQueryFileW(hDrop, i, 0, 0);
                if (needed == 0)
                {
                    continue;
                }

                var buffer = new char[needed + 1]; // 終端 NUL の分
                uint len;
                unsafe
                {
                    fixed (char* p = buffer)
                    {
                        len = DragQueryFileW(hDrop, i, (nint)p, (uint)buffer.Length);
                    }
                }

                if (len > 0)
                {
                    files.Add(new string(buffer, 0, (int)Math.Min(len, needed)));
                }
            }

            var effectFormat = RegisterClipboardFormatW("Preferred DropEffect");
            var hEffect = GetClipboardData(effectFormat);
            if (hEffect != 0)
            {
                var ptr = GlobalLock(hEffect);
                if (ptr != 0)
                {
                    isCut = (Marshal.ReadInt32(ptr) & DropEffectMove) != 0;
                    GlobalUnlock(hEffect);
                }
            }

            sequence = GetClipboardSequenceNumber();
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>切り取り → 貼り付け完了後にクリップボードを空にする（エクスプローラーと同じ挙動）。</summary>
    public static bool ClearIfUnchanged(uint sequence)
    {
        if (sequence == 0 || !TryOpenClipboard())
        {
            return false;
        }

        var cleared = false;
        try
        {
            // 確認から削除まで同じ OpenClipboard の間に行い、外部の書き換えを挟ませない。
            cleared = GetClipboardSequenceNumber() == sequence && EmptyClipboard();
        }
        finally
        {
            CloseClipboard();
        }

        // 内容が変わっていた場合も、半透明表示は現在のクリップボードへ揃える。
        SyncFromClipboard();
        return cleared;
    }

    private static nint CreateHDrop(IReadOnlyList<string> paths)
    {
        // DROPFILES (20 bytes) + 各パス (NUL 終端) + 終端 NUL
        var joined = string.Join('\0', paths) + "\0\0";
        var bytes = 20 + joined.Length * 2;
        var handle = GlobalAlloc(GmemMoveable, (nuint)bytes);
        if (handle == 0)
        {
            return 0;
        }

        var ptr = GlobalLock(handle);
        if (ptr == 0)
        {
            _ = GlobalFree(handle);
            return 0;
        }

        Marshal.WriteInt32(ptr, 0, 20);      // pFiles
        Marshal.WriteInt32(ptr, 4, 0);       // pt.x
        Marshal.WriteInt32(ptr, 8, 0);       // pt.y
        Marshal.WriteInt32(ptr, 12, 0);      // fNC
        Marshal.WriteInt32(ptr, 16, 1);      // fWide
        unsafe
        {
            fixed (char* src = joined)
            {
                Buffer.MemoryCopy(src, (void*)(ptr + 20), joined.Length * 2, joined.Length * 2);
            }
        }

        GlobalUnlock(handle);
        return handle;
    }

    private static nint CreateDword(uint value)
    {
        var handle = GlobalAlloc(GmemMoveable, 4);
        if (handle == 0)
        {
            return 0;
        }

        var ptr = GlobalLock(handle);
        if (ptr == 0)
        {
            _ = GlobalFree(handle);
            return 0;
        }

        Marshal.WriteInt32(ptr, (int)value);
        GlobalUnlock(handle);
        return handle;
    }

    /// <summary>他プロセスが一時的にクリップボードを開いている場合だけ短時間再試行する。</summary>
    private static bool TryOpenClipboard()
        => OpenClipboardWithRetry(static () => OpenClipboard(0), Thread.Sleep);

    /// <summary>ネイティブAPIを触らず再試行回数と待機を検証するための内部実装。</summary>
    internal static bool OpenClipboardWithRetry(Func<bool> tryOpen, Action<int> wait)
    {
        for (var attempt = 0; attempt < OpenClipboardAttempts; attempt++)
        {
            if (tryOpen())
            {
                return true;
            }

            if (attempt + 1 < OpenClipboardAttempts)
            {
                wait(OpenClipboardRetryDelayMs);
            }
        }

        return false;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint handle);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("shell32.dll")]
    private static partial uint DragQueryFileW(nint hDrop, uint index, nint buffer, uint cch);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    /// <summary>クリップボードへ所有権が移らなかったときだけ呼ぶ（移った後に呼ぶと二重解放になる）。</summary>
    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint handle);
}

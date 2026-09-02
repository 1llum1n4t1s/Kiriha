using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

/// <summary>
/// Windows 標準のクイックアクセス（エクスプローラー左ペイン）のフォルダー一覧を
/// Shell COM（IShellItem / IEnumShellItems、Native AOT 対応の source-generated COM）で取得する。
/// </summary>
internal static partial class QuickAccessService
{
    internal sealed record Snapshot(
        List<(string Name, string Path)> Folders,
        List<(string Name, string Path)> RecentFiles,
        bool IsLive);
    /// <summary>クイックアクセスの Shell 仮想フォルダー CLSID。</summary>
    private const string QuickAccessParsingName = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";

    private static readonly Guid BhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
    private static readonly Guid IidIEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const int SigdnNormalDisplay = 0;
    private const int SigdnFilesysPath = unchecked((int)0x80058000);
    private const uint SfgaoStream = 0x00400000;
    private const uint SfgaoFolder = 0x20000000;
    private const uint SfgaoFileSystem = 0x40000000;
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(3);
    private static readonly object SnapshotLock = new();
    private static Snapshot? _lastSuccessfulSnapshot;

    internal enum ItemKind
    {
        Unsupported,
        Folder,
        File,
    }

    /// <summary>
    /// クイックアクセスのフォルダー一覧（表示名, パス）を返す。
    /// COM 取得に失敗した場合は標準ユーザーフォルダーへフォールバックする。
    /// </summary>
    public static List<(string Name, string Path)> GetFolders()
        => GetSnapshot().Folders;

    /// <summary>フォルダーと最近使ったファイルを1回のShell列挙で取得する。</summary>
    public static Snapshot GetSnapshot()
    {
        try
        {
            var snapshot = EnumerateQuickAccess();
            lock (SnapshotLock)
            {
                _lastSuccessfulSnapshot = CloneSnapshot(snapshot, isLive: true);
            }

            return snapshot;
        }
        catch (Exception ex)
        {
            Logger.LogException("クイックアクセスの列挙に失敗", ex);
        }

        lock (SnapshotLock)
        {
            if (_lastSuccessfulSnapshot is { } previous)
            {
                return CloneSnapshot(previous, isLive: false);
            }
        }

        return GetFallbackSnapshot();
    }

    public static Snapshot GetFallbackSnapshot()
    {
        var folders = new List<(string Name, string Path)>();
        AddFallbackFolders(folders);
        return new Snapshot(folders, [], IsLive: false);
    }

    /// <summary>クイックアクセスの「最近使用したファイル」一覧（最大 10 件）。</summary>
    public static List<(string Name, string Path)> GetRecentFiles()
        => GetSnapshot().RecentFiles;

    /// <summary>
    /// クイックアクセス名前空間にある項目の Shell verb を実行する。
    /// 元のファイルシステムパスのメニューには <c>unpinfromhome</c> が無いため、
    /// ピン解除は名前空間項目自身の絶対 PIDL からコンテキストメニューを取得する必要がある。
    /// </summary>
    public static bool InvokeItemVerb(nint hwnd, string path, string verb)
    {
        var result = ExecuteOnStaThread(
            () => InvokeItemVerbCore(hwnd, path, verb),
            EnumerationTimeout,
            "Kiriha-QuickAccessVerb");
        if (!result.Completed)
        {
            Logger.Log(
                $"クイックアクセス項目の Shell verb が {EnumerationTimeout.TotalSeconds:0} 秒以内に完了しませんでした: {path}",
                LogLevel.Warning);
            return false;
        }

        if (result.Error is not null)
        {
            Logger.LogException(
                $"クイックアクセス項目の Shell verb を実行できませんでした: {path}",
                result.Error);
            return false;
        }

        return result.Value;
    }

    private static bool InvokeItemVerbCore(nint hwnd, string path, string verb)
    {
        var hr = SHCreateItemFromParsingName(QuickAccessParsingName, 0, IidIShellItem, out var rootPtr);
        if (hr < 0 || rootPtr == 0)
        {
            return false;
        }

        var wrappers = new StrategyBasedComWrappers();
        var root = (IShellItem)wrappers.GetOrCreateObjectForComInstance(rootPtr, CreateObjectFlags.None);
        Marshal.Release(rootPtr);
        IEnumShellItems? enumItems = null;
        try
        {
            hr = root.BindToHandler(0, BhidEnumItems, IidIEnumShellItems, out var enumPtr);
            if (hr < 0 || enumPtr == 0)
            {
                return false;
            }

            enumItems = (IEnumShellItems)wrappers.GetOrCreateObjectForComInstance(enumPtr, CreateObjectFlags.None);
            Marshal.Release(enumPtr);
            while (true)
            {
                hr = enumItems.Next(1, out var itemPtr, out var fetched);
                if (hr == 1)
                {
                    return false;
                }

                if (hr < 0 || fetched != 1 || itemPtr == 0)
                {
                    return false;
                }

                var item = (IShellItem)wrappers.GetOrCreateObjectForComInstance(itemPtr, CreateObjectFlags.None);
                try
                {
                    var itemPath = GetDisplayName(item, SigdnFilesysPath);
                    if (!WindowsPathIdentity.Instance.Equals(itemPath, path))
                    {
                        continue;
                    }

                    hr = SHGetIDListFromObject(itemPtr, out var pidl);
                    if (hr < 0 || pidl == 0)
                    {
                        return false;
                    }

                    try
                    {
                        return ShellContextMenuService.InvokeVerbForPidl(hwnd, pidl, verb, path);
                    }
                    finally
                    {
                        ILFree(pidl);
                    }
                }
                finally
                {
                    Marshal.Release(itemPtr);
                    ComRelease.Release(item);
                }
            }
        }
        finally
        {
            ComRelease.Release(enumItems);
            ComRelease.Release(root);
        }
    }

    private static Snapshot EnumerateQuickAccess()
    {
        // クイックアクセスの namespace extension は列挙に STA を要求することがあり、
        // Task.Run の ThreadPool（MTA）から呼ぶと SHCreateItemFromParsingName / BindToHandler が
        // 環境・タイミング依存で失敗して「時々フォールバック 6 項目になる」という再現しづらい
        // 不具合になる（MTA での CoInitializeEx だけでは不十分だった）。専用 STA スレッドで列挙する。
        var result = ExecuteOnStaThread(
            EnumerateQuickAccessCore,
            EnumerationTimeout,
            "Kiriha-QuickAccessEnum");
        if (!result.Completed)
        {
            throw new TimeoutException($"クイックアクセスの列挙が {EnumerationTimeout.TotalSeconds:0} 秒以内に完了しませんでした");
        }

        if (result.Error is not null)
        {
            throw result.Error;
        }

        return result.Value ?? throw new InvalidOperationException("クイックアクセスの列挙結果を取得できませんでした");
    }

    internal readonly record struct StaOperationResult<T>(
        bool Completed,
        T Value,
        Exception? Error);

    /// <summary>Quick Access 名前空間へ触る処理を専用 STA で実行し、Shell 停止時は期限内に戻す。</summary>
    internal static StaOperationResult<T> ExecuteOnStaThread<T>(
        Func<T> operation,
        TimeSpan timeout,
        string threadName)
    {
        T value = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                value = operation();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = threadName,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(timeout))
        {
            return new StaOperationResult<T>(Completed: false, default!, Error: null);
        }

        return new StaOperationResult<T>(Completed: true, value, error);
    }

    private static Snapshot EnumerateQuickAccessCore()
    {
        var folders = new List<(string Name, string Path)>();
        var recent = new List<(string Name, string Path)>();
        var hr = SHCreateItemFromParsingName(QuickAccessParsingName, 0, IidIShellItem, out var rootPtr);
        if (hr < 0 || rootPtr == 0)
        {
            throw new COMException("クイックアクセスの Shell 項目を取得できませんでした", hr);
        }

        var wrappers = new StrategyBasedComWrappers();
        var root = (IShellItem)wrappers.GetOrCreateObjectForComInstance(rootPtr, CreateObjectFlags.None);
        Marshal.Release(rootPtr);

        // 列挙で作った RCW は、この専用 STA スレッドが生きているうちに手放す
        IEnumShellItems? enumItems = null;
        try
        {
            hr = root.BindToHandler(0, BhidEnumItems, IidIEnumShellItems, out var enumPtr);
            if (hr < 0 || enumPtr == 0)
            {
                throw new COMException("クイックアクセスの列挙子を取得できませんでした", hr);
            }

            enumItems = (IEnumShellItems)wrappers.GetOrCreateObjectForComInstance(enumPtr, CreateObjectFlags.None);
            Marshal.Release(enumPtr);

            // 重複排除はリスト線形照合だと O(m²) になるため HashSet で行う（フォルダーとファイルで別集合）
            var seenFolders = new HashSet<string>(WindowsPathIdentity.Instance);
            var seenRecent = new HashSet<string>(WindowsPathIdentity.Instance);

            while (true)
            {
                hr = enumItems.Next(1, out var itemPtr, out var fetched);
                if (hr == 1)
                {
                    break;
                }

                if (hr < 0)
                {
                    throw new COMException("クイックアクセス項目の列挙中に失敗しました", hr);
                }

                if (fetched != 1 || itemPtr == 0)
                {
                    throw new InvalidOperationException("クイックアクセスの列挙子が不正な結果を返しました");
                }

                var item = (IShellItem)wrappers.GetOrCreateObjectForComInstance(itemPtr, CreateObjectFlags.None);
                Marshal.Release(itemPtr);

                try
                {
                    // クイックアクセスの列挙にはフォルダーと「最近使用したファイル」が混ざる
                    var kind = GetItemKind(item);
                    if (kind == ItemKind.Unsupported)
                    {
                        continue;
                    }

                    var path = GetDisplayName(item, SigdnFilesysPath);
                    if (path is null)
                    {
                        continue;
                    }

                    var (target, seen) = kind == ItemKind.Folder
                        ? (folders, seenFolders)
                        : (recent, seenRecent);
                    if (!seen.Add(path))
                    {
                        continue;
                    }

                    var name = GetDisplayName(item, SigdnNormalDisplay) ?? Path.GetFileName(path);
                    target.Add((name, path));
                }
                finally
                {
                    ComRelease.Release(item);
                }
            }
        }
        finally
        {
            ComRelease.Release(enumItems);
            ComRelease.Release(root);
        }

        return new Snapshot(folders, recent.Take(10).ToList(), IsLive: true);
    }

    private static ItemKind GetItemKind(IShellItem item)
    {
        var mask = SfgaoStream | SfgaoFolder | SfgaoFileSystem;
        var hr = item.GetAttributes(mask, out var attributes);
        return hr < 0 ? ItemKind.Unsupported : ClassifyAttributes(attributes);
    }

    internal static ItemKind ClassifyAttributes(uint attributes)
    {
        if ((attributes & SfgaoFileSystem) == 0)
        {
            return ItemKind.Unsupported;
        }

        // ZIP などは FOLDER と STREAM を同時に持つ。Kiriha のタブで直接列挙できる
        // 実フォルダーだけをフォルダー扱いし、コンテナー型ファイルは最近使ったファイルへ回す。
        return (attributes & SfgaoFolder) != 0 && (attributes & SfgaoStream) == 0
            ? ItemKind.Folder
            : ItemKind.File;
    }

    internal static Snapshot CreateSuccessfulSnapshotForTests(
        IEnumerable<(string Name, string Path)> folders,
        IEnumerable<(string Name, string Path)> recentFiles)
        => new(folders.ToList(), recentFiles.Take(10).ToList(), IsLive: true);

    private static Snapshot CloneSnapshot(Snapshot source, bool isLive)
        => new([.. source.Folders], [.. source.RecentFiles], isLive);

    private static string? GetDisplayName(IShellItem item, int sigdn)
    {
        if (item.GetDisplayName(sigdn, out var ptr) < 0 || ptr == 0)
        {
            return null;
        }

        var value = Marshal.PtrToStringUni(ptr);
        Marshal.FreeCoTaskMem(ptr);
        return value;
    }

    private static void AddFallbackFolders(List<(string Name, string Path)> result)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new (string Name, string Path)[]
        {
            (LocalizationService.Text("Text.Folder.Desktop"), Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
            (LocalizationService.Text("Text.Folder.Downloads"), Path.Combine(profile, "Downloads")),
            (LocalizationService.Text("Text.Folder.Documents"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            (LocalizationService.Text("Text.Folder.Pictures"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            (LocalizationService.Text("Text.Folder.Music"), Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            (LocalizationService.Text("Text.Folder.Videos"), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
        };

        foreach (var (name, path) in candidates)
        {
            if (Directory.Exists(path))
            {
                result.Add((name, path));
            }
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out nint ppv);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetIDListFromObject(nint punk, out nint ppidl);

    [LibraryImport("shell32.dll")]
    private static partial void ILFree(nint pidl);
}

[GeneratedComInterface]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
internal partial interface IShellItem
{
    [PreserveSig]
    int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);

    [PreserveSig]
    int GetParent(out nint ppsi);

    [PreserveSig]
    int GetDisplayName(int sigdnName, out nint ppszName);

    [PreserveSig]
    int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

    [PreserveSig]
    int Compare(nint psi, uint hint, out int piOrder);
}

[GeneratedComInterface]
[Guid("70629033-e363-4a28-a567-0db78006e6d7")]
internal partial interface IEnumShellItems
{
    [PreserveSig]
    int Next(uint celt, out nint rgelt, out uint pceltFetched);

    [PreserveSig]
    int Skip(uint celt);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out nint ppenum);
}

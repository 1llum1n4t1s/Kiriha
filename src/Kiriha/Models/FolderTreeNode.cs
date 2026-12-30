using Avalonia.Collections;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Services;

namespace Kiriha.Models;

/// <summary>サイドバーのツリービュー 1 ノード。ルートの PC からドライブ、その配下の実フォルダーへと
/// 物理パスのとおりに降りる構成（PC > C: > Users > IMT > Desktop）で、フォルダーのみを展開時に遅延列挙する。
/// 以前は XP 風に「デスクトップ > マイ ドキュメント / マイ コンピュータ」という仮想ルートを挟んでいたが、
/// ツリーの階層とアドレスバーのパスが一致しないため 2026-08-05 に実パス構成へ変更した。
/// （sealed でないのは、インライン新規作成の入力行 <see cref="NewTreeItemNode"/> が継承するため）</summary>
public partial class FolderTreeNode : ObservableObject
{
    /// <summary>ノードの種別（子の列挙方法が変わる）。</summary>
    public enum NodeKind
    {
        /// <summary>通常フォルダー（サブフォルダーを列挙）。</summary>
        Folder,

        /// <summary>ルートの PC（ドライブを列挙）。</summary>
        Computer,
    }

    public required string Name { get; init; }

    /// <summary>ナビゲーション先パス。PC は FileSystemService.ComputerPath（空文字）。</summary>
    public required string Path { get; init; }

    /// <summary>絵文字アイコン。<see cref="IconImage"/> が無いときに表示する。</summary>
    public required string Icon { get; init; }

    public NodeKind Kind { get; init; } = NodeKind.Folder;

    /// <summary>ドライブ直下のノードか（Material には対応アイコンが無いため絵文字のまま出す）。</summary>
    public bool IsDrive { get; init; }

    /// <summary>アイコンセット設定に応じた画像アイコン（Material / Windows Shell）。null なら絵文字で描画する。
    /// 複数のノードで共有する画像なので、ノードは解放しない。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIconImage))]
    private IImage? _iconImage;

    public bool HasIconImage => IconImage is not null;

    /// <summary>再列挙でツリーから外れたか。外れたノードは画像を受け取らない。</summary>
    public bool IsDiscarded { get; private set; }

    /// <summary>ルートを 0 とする深さ（行の字下げ用）。表示する行へ並べるときに
    /// <see cref="ViewModels.FolderTreeRows"/> が設定する。</summary>
    public int Depth { get; internal set; }

    /// <summary>画像アイコンを要求したときの世代（0 は未要求）。現在の世代と違えば次の要求で解決し直す。</summary>
    internal int IconGeneration { get; set; }

    /// <summary>列挙結果を UI スレッドで反映する手段。テストはディスパッチャーを回せないため差し替える。</summary>
    internal static Func<Action, Task> RunOnUi = action => Dispatcher.UIThread.InvokeAsync(action).GetTask();

    private Task? _loadTask;
    private int _loadGeneration;
    private bool _retryLoad;

    /// <summary>直近の列挙が失敗した時刻（<see cref="Environment.TickCount64"/>）。成功していれば null。</summary>
    internal long? FailedAt { get; set; }

    /// <summary>列挙が失敗してから30秒以内か。失敗の直後に自動で列挙し直さないために見る。
    /// 共有が戻った後も止め続けないよう、認証の拒否の控えと同じ時間で解く。</summary>
    internal bool LoadFailed => FailedAt is { } at && Environment.TickCount64 - at < 30_000;

    /// <summary>「隠しファイルを表示する」の現在値。子ノードへ引き継ぐ。</summary>
    internal Func<bool> ShowHidden { get; set; } = static () => false;

    public AvaloniaList<FolderTreeNode> Children { get; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            _ = EnsureChildrenAsync();
        }
    }

    /// <summary>展開矢印を出すためのプレースホルダー。実際の子は展開時に置き換える。</summary>
    public void AddPlaceholder()
        => Children.Add(_placeholder = CreatePlaceholder());

    private FolderTreeNode? _placeholder;

    private static FolderTreeNode CreatePlaceholder()
        => new() { Name = LocalizationService.Text("Text.Tree.Loading"), Path = "", Icon = "" };

    partial void OnIsExpandedChanging(bool value)
    {
        if (value && _placeholder is { } old && Children.IndexOf(old) is var index and >= 0
            && old.Name != LocalizationService.Text("Text.Tree.Loading"))
        {
            Children[index] = _placeholder = CreatePlaceholder();
        }
    }

    /// <summary>子の列挙を開始し、完了を待てるようにする（初回のみ実列挙、以降は同じ Task を返す）。
    /// UI スレッドから呼ぶこと。</summary>
    public Task EnsureChildrenAsync()
    {
        if (_loadTask is not null && !_retryLoad)
        {
            return _loadTask;
        }

        _retryLoad = false;
        var generation = ++_loadGeneration;
        return _loadTask = LoadChildrenAsync(generation);
    }

    /// <summary>子を一度でも列挙し始めたか（「最新の情報に更新」で再列挙すべきノードの判定に使う）。</summary>
    public bool HasLoadedChildren => _loadTask is not null && !_retryLoad;

    /// <summary>子フォルダーを列挙し直す（「最新の情報に更新」用。キャッシュ済みでもやり直す）。
    /// UI スレッドから呼ぶこと。</summary>
    public Task ReloadChildrenAsync()
    {
        _retryLoad = false;
        var generation = ++_loadGeneration;
        _loadTask = LoadChildrenAsync(generation);
        return _loadTask;
    }

    private async Task LoadChildrenAsync(int generation)
    {
        var kind = Kind;
        var path = Path;
        var showHidden = ShowHidden();
        List<FolderTreeNode> children;
        var failed = false;
        try
        {
            children = await Task.Run(() => BuildChildren(kind, path, showHidden));
        }
        catch (Exception ex)
        {
            Logger.LogException($"ツリーの子フォルダーを列挙できませんでした: {path}", ex);
            children = [];
            failed = true;
        }

        await RunOnUi(() =>
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            FailedAt = failed ? Environment.TickCount64 : null;
            if (failed)
            {
                if (!Children.Any(child => child is not NewTreeItemNode && !ReferenceEquals(child, _placeholder)))
                {
                    _retryLoad = true;
                    if (Children.Count == 0)
                    {
                        AddPlaceholder();
                    }

                    if (!Children.Any(child => child is NewTreeItemNode))
                    {
                        IsExpanded = false;
                    }
                }

                return;
            }

            var inputs = Children.TakeWhile(child => child is NewTreeItemNode).Count();
            var removed = Children.Skip(inputs).ToArray();
            if (inputs == 0)
            {
                Children.Clear();
            }
            else if (removed.Length > 0)
            {
                Children.RemoveRange(inputs, removed.Length);
            }

            foreach (var old in removed)
            {
                old.Discard();
            }

            foreach (var child in children)
            {
                child.IsDiscarded = IsDiscarded;
                child.ShowHidden = ShowHidden;
            }

            Children.AddRange(children);
        });
    }

    /// <summary>ツリーから外した部分木に印を付け、以後のアイコン解決の対象から外す。
    /// 子の一覧は再列挙時の展開状態の引き継ぎに使うため残す。</summary>
    internal void Discard()
    {
        IsDiscarded = true;
        foreach (var child in Children)
        {
            child.Discard();
        }
    }

    /// <summary>列挙に失敗したとき、再列挙前の同じ場所のノードが持っていた子を引き継ぐ。</summary>
    internal bool TryAdoptChildren(FolderTreeNode previous)
    {
        var kept = previous.Children
            .Where(child => child is not NewTreeItemNode && !ReferenceEquals(child, previous._placeholder))
            .ToArray();
        if (FailedAt is null || kept.Length == 0)
        {
            return false;
        }

        foreach (var child in kept)
        {
            child.Restore(IsDiscarded);
        }

        Children.Clear();
        Children.AddRange(kept);
        _loadTask = Task.CompletedTask;
        _retryLoad = false;
        return true;
    }

    /// <summary><see cref="Discard"/> した部分木をツリーへ戻す。外れている間のアイコンは届かないので要求し直す。</summary>
    private void Restore(bool discarded)
    {
        IsDiscarded = discarded;
        IconGeneration = 0;
        foreach (var child in Children)
        {
            child.Restore(discarded);
        }
    }

    private static List<FolderTreeNode> BuildChildren(NodeKind kind, string path, bool showHidden)
        => kind switch
        {
            NodeKind.Computer => BuildDriveChildren(),
            _ => EnumerateSubfolderNodes(path, showHidden),
        };

    private static List<FolderTreeNode> BuildDriveChildren()
    {
        var children = new List<FolderTreeNode>();
        foreach (var drive in FileSystemService.GetReadyDrives())
        {
            try
            {
                children.Add(CreateFolderNode(
                    drive.RootDirectory.FullName,
                    FileSystemService.GetDriveLabel(drive),
                    "💾",
                    isDrive: true));
            }
            catch (Exception ex)
            {
                Logger.LogException($"ドライブをツリーに追加できませんでした: {drive.Name}", ex);
            }
        }

        return children;
    }

    private static List<FolderTreeNode> EnumerateSubfolderNodes(string path, bool showHidden)
    {
        var children = new List<FolderTreeNode>();
        if (path.Length == 0)
        {
            return children;
        }

        NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        try
        {
            foreach (var dir in new DirectoryInfo(path).EnumerateDirectories("*", options)
                         .Where(d => FileSystemService.IsListed(d.Attributes, showHidden))
                         .OrderBy(d => Services.NameSortKey.Create(d.Name)))
            {
                children.Add(CreateFolderNode(dir.FullName, dir.Name, "📁"));
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            throw;
        }

        return children;
    }

    private static FolderTreeNode CreateFolderNode(string path, string name, string icon, bool isDrive = false)
    {
        var node = new FolderTreeNode { Name = name, Path = path, Icon = icon, IsDrive = isDrive };
        node.AddPlaceholder();
        return node;
    }
}

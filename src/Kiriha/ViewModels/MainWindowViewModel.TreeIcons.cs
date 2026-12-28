using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>サイドバーのフォルダーツリーの画像アイコンを、表示中の行だけアイコンセット設定に合わせて解決する。</summary>
public partial class MainWindowViewModel
{
    /// <summary>画像アイコンを一度に解決して反映するノード数。</summary>
    private const int TreeIconBatchSize = 64;

    private FolderTreeIconQueue? _treeIconQueue;

    private FolderTreeIconQueue TreeIconQueue => _treeIconQueue ??= new FolderTreeIconQueue(
        TreeIconBatchSize,
        // レイアウトと描画の後に実行し、1 回の描画で実体化した行をまとめる
        drain => Dispatcher.UIThread.Post(() => _ = drain(), DispatcherPriority.Background),
        ApplyTreeIconsAsync);

    /// <summary>ツリーのアイコンの世代。アイコンセットの切り替えと「最新の情報に更新」で変わり、変更を通知する。
    /// 画面側は変化したら、実体化中の行のノードで <see cref="RequestTreeIcon"/> を呼び直す。</summary>
    public int TreeIconGeneration => TreeIconQueue.Generation;

    /// <summary>ノードへ現在のアイコンセットの画像を付けるよう要求する。画面側が行を実体化（再利用を含む）する
    /// たびに UI スレッドから呼ぶ。現在の世代で要求済みのノードや、画像の無いノードは何もしない。
    /// 絵文字セットではその場で画像を外す。</summary>
    public void RequestTreeIcon(FolderTreeNode node)
    {
        if (Options.IconSet == FileIconSet.Original)
        {
            node.IconImage = null;
            return;
        }

        TreeIconQueue.Request(node);
    }

    /// <summary>解決済みの画像を古い世代にして、画面側へ要求し直しを知らせる。</summary>
    private void RefreshTreeIcons()
    {
        TreeIconQueue.Advance();
        OnPropertyChanged(nameof(TreeIconGeneration));
    }

    private Task ApplyTreeIconsAsync(
        IReadOnlyList<FolderTreeNode> nodes,
        Dictionary<int, Bitmap> windowsIcons,
        Func<bool> isStale)
    {
        var iconSet = Options.IconSet;
        var preferLight = iconSet == FileIconSet.Material && MaterialIconService.IsLightTheme();
        return ApplyTreeIconsAsync(
            nodes,
            iconSet,
            node => ResolveTreeIconImage(node, iconSet, preferLight, windowsIcons),
            isStale);
    }

    /// <summary>PC・読み込み中の行・入力行（いずれも Path が空）は絵文字のままにする。
    /// <paramref name="resolve"/> は UI スレッド外で、渡されたノードの順に実行する。<paramref name="isStale"/> が true になったら打ち切る。
    /// 画像は複数のノードで共有するため解放せず、参照が無くなったら GC に任せる。</summary>
    internal static async Task ApplyTreeIconsAsync(
        IReadOnlyList<FolderTreeNode> nodes,
        FileIconSet iconSet,
        Func<FolderTreeNode, IImage?> resolve,
        Func<bool> isStale)
    {
        var targets = nodes.Where(n => n.Path.Length > 0).ToList();
        if (iconSet == FileIconSet.Original)
        {
            targets.ForEach(n => n.IconImage = null);
            return;
        }

        try
        {
            foreach (var batch in targets.Chunk(TreeIconBatchSize))
            {
                var live = batch.Where(n => !n.IsDiscarded).ToArray();
                var images = await Task.Run(() => Array.ConvertAll(live, n => resolve(n)));
                if (isStale())
                {
                    return;
                }

                for (var i = 0; i < live.Length; i++)
                {
                    live[i].IconImage = images[i];
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("ツリーのアイコンを読み込めませんでした", ex);
        }
    }

    /// <summary>UI スレッド外で実行する部分。ドライブは一覧と同じく Material の対象外。</summary>
    internal static IImage? ResolveTreeIconImage(
        FolderTreeNode node,
        FileIconSet iconSet,
        bool preferLight,
        Dictionary<int, Bitmap> windowsIcons)
        => iconSet switch
        {
            // Shell は拒否を控えられないので、引く直前に確かめる
            FileIconSet.Windows => IsShareDenied(node.Path)
                ? null
                : ShellThumbnailService.TryGetFolderIcon(node.Path, 32, windowsIcons),
            FileIconSet.Material when node.IsDrive => null,
            _ => ResolveIconImage(node.Path, node.Name, isDirectory: true, iconSet, preferLight),
        };
}

/// <summary>行の実体化ごとに届くアイコン要求を親フォルダーごとにまとめて解決する。UI スレッドから使うこと。
/// 応答の遅い場所（UNC やオフラインのフォルダー）が他の場所の行を止めないよう、別の親の分は並行して解決する。
/// 同じ親の分は同時に 1 件だけにして、遅い 1 か所が同時実行の枠を使い切らないようにする。</summary>
/// <param name="batchSize">一度に解決へ渡すノード数。</param>
/// <param name="schedule">まとめた要求の処理を後で実行する。</param>
/// <param name="apply">ノードへ画像を付ける。第 2 引数は世代内で Windows のフォルダー画像を共有する表
/// （並行して使うので、触る側で排他する）、第 3 引数は世代が変わって結果を捨てるべきかの判定。</param>
internal sealed class FolderTreeIconQueue(
    int batchSize,
    Action<Func<Task>> schedule,
    Func<IReadOnlyList<FolderTreeNode>, Dictionary<int, Bitmap>, Func<bool>, Task> apply)
{
    /// <summary>1 つの世代で同時に解決する数の上限。</summary>
    internal const int MaxConcurrency = 4;

    private Round _round = new();

    public int Generation { get; private set; } = 1;

    /// <summary>前の世代で解決中のものは待たず、新しい世代はすぐに解決を始める。</summary>
    public void Advance()
    {
        Generation++;
        _round = new Round();
    }

    public void Request(FolderTreeNode node)
    {
        if (node.Path.Length == 0 || node.IsDiscarded || node.IconGeneration == Generation)
        {
            return;
        }

        node.IconGeneration = Generation;
        _round.Pending.Add(node);
        ScheduleDrain(_round);
    }

    private void ScheduleDrain(Round round)
    {
        if (!round.IsScheduled && round.Pending.Count > 0 && round.BusyPlaces.Count < MaxConcurrency)
        {
            round.IsScheduled = true;
            schedule(() => DrainAsync(round));
        }
    }

    /// <summary>空いている枠の分だけ解決を始める。</summary>
    private Task DrainAsync(Round round)
    {
        round.IsScheduled = false;
        var started = new List<Task>();
        while (round == _round && round.BusyPlaces.Count < MaxConcurrency && FindNextPlace(round) is { } place)
        {
            started.Add(ResolveAsync(round, place));
        }

        return Task.WhenAll(started);
    }

    /// <summary>速いスクロールで要求が溜まっても、いま見えている行を待たせないよう新しい要求の場所を選ぶ。</summary>
    private static string? FindNextPlace(Round round)
    {
        var node = round.Pending.FindLast(n => !round.BusyPlaces.Contains(PlaceOf(n)));
        return node is null ? null : PlaceOf(node);
    }

    private async Task ResolveAsync(Round round, string place)
    {
        var batch = round.Pending
            .Where(n => string.Equals(PlaceOf(n), place, StringComparison.OrdinalIgnoreCase))
            .TakeLast(batchSize)
            .ToList();
        var taken = batch.ToHashSet();
        round.Pending.RemoveAll(taken.Contains);
        round.BusyPlaces.Add(place);
        try
        {
            await apply(batch, round.WindowsIcons, () => round != _round);
        }
        finally
        {
            round.BusyPlaces.Remove(place);
            if (round == _round)
            {
                ScheduleDrain(round);
            }
        }
    }

    /// <summary>親フォルダー。ドライブや共有のルートのように親が無いものは、まとめて 1 つの場所にし、
    /// 応答しないルートが並んでも同時実行の枠を 1 つしか使わないようにする。</summary>
    private static string PlaceOf(FolderTreeNode node) => Path.GetDirectoryName(node.Path) ?? string.Empty;

    /// <summary>1 つの世代の待ち行列と実行状況。</summary>
    private sealed class Round
    {
        public List<FolderTreeNode> Pending { get; } = [];

        public HashSet<string> BusyPlaces { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>世代ごとに作り直し、アイコンの変化を拾えるようにする。</summary>
        public Dictionary<int, Bitmap> WindowsIcons { get; } = [];

        public bool IsScheduled { get; set; }
    }
}

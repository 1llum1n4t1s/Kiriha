using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public partial class MainWindowViewModel
{
    private const int TreeIconBatchSize = 64;

    private FolderTreeIconQueue? _treeIconQueue;

    private FolderTreeIconQueue TreeIconQueue => _treeIconQueue ??= new FolderTreeIconQueue(
        TreeIconBatchSize,
        drain => Dispatcher.UIThread.Post(() => _ = drain(), DispatcherPriority.Background),
        ApplyTreeIconsAsync);

    public int TreeIconGeneration => TreeIconQueue.Generation;

    public void RequestTreeIcon(FolderTreeNode node)
    {
        if (Options.IconSet == FileIconSet.Original)
        {
            node.IconImage = null;
            return;
        }

        TreeIconQueue.Request(node);
    }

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

    internal static IImage? ResolveTreeIconImage(
        FolderTreeNode node,
        FileIconSet iconSet,
        bool preferLight,
        Dictionary<int, Bitmap> windowsIcons)
        => iconSet switch
        {
            FileIconSet.Windows => IsShareDenied(node.Path)
                ? null
                : ShellThumbnailService.TryGetFolderIcon(node.Path, 32, windowsIcons),
            FileIconSet.Material when node.IsDrive => null,
            _ => ResolveIconImage(node.Path, node.Name, isDirectory: true, iconSet, preferLight),
        };
}

internal sealed class FolderTreeIconQueue(
    int batchSize,
    Action<Func<Task>> schedule,
    Func<IReadOnlyList<FolderTreeNode>, Dictionary<int, Bitmap>, Func<bool>, Task> apply)
{
    internal const int MaxConcurrency = 4;

    private Round _round = new();

    public int Generation { get; private set; } = 1;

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

    private static string PlaceOf(FolderTreeNode node) => Path.GetDirectoryName(node.Path) ?? string.Empty;

    private sealed class Round
    {
        public List<FolderTreeNode> Pending { get; } = [];

        public HashSet<string> BusyPlaces { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<int, Bitmap> WindowsIcons { get; } = [];

        public bool IsScheduled { get; set; }
    }
}

using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

/// <summary>左ペインの一覧に並ぶ要素（見出しと項目）の共通部分。</summary>
public interface ISidebarItem
{
    /// <summary>画面の表示名と同じ、UI オートメーション向けの名前。</summary>
    string AccessibleName { get; }
}

/// <summary>左ペインのセクション見出し（クイックアクセス / PC）。</summary>
public sealed partial class SidebarHeader : ObservableObject, ISidebarItem
{
    public required string Title { get; init; }

    public string AccessibleName => Title;

    /// <summary>ピンが0件のクイックアクセスへドロップするとき、見出し直下へ出す挿入線。</summary>
    [ObservableProperty]
    private bool _isDropAfter;
}

/// <summary>左ペインのナビゲーション項目。</summary>
public sealed partial class SidebarLink : ObservableObject, ISidebarItem
{
    public required string Name { get; init; }

    public string AccessibleName => Name;

    public required string Path { get; init; }

    public required string Icon { get; init; }

    /// <summary>アイコンセット設定に応じた画像アイコン（Material / Windows Shell）。null なら絵文字で描画する。</summary>
    public Avalonia.Media.IImage? IconImage { get; init; }

    /// <summary>IconImage をこの項目が所有するか（Windows Shell アイコンは所有、Material はキャッシュ共有で解放禁止）。</summary>
    public bool OwnsIconImage { get; init; }

    public bool HasIconImage => IconImage is not null;

    /// <summary>クイックアクセス項目かどうか（ピン留め解除メニューの表示可否）。</summary>
    public bool IsQuickAccess { get; init; }

    /// <summary>クイックアクセスのドラッグ中に、この項目の前後どちらへ挿入するかの目印。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDropBefore))]
    [NotifyPropertyChangedFor(nameof(IsDropAfter))]
    private BookmarkDropMark _dropMark;

    public bool IsDropBefore => DropMark == BookmarkDropMark.Before;

    public bool IsDropAfter => DropMark == BookmarkDropMark.After;

    /// <summary>ホバー時のツールチップ（パスやドライブ空き容量）。</summary>
    public string? Tooltip { get; init; }

    /// <summary>shell: コマンド項目（ごみ箱など。エクスプローラーに委譲して開く）。</summary>
    public bool IsShellCommand { get; init; }

    /// <summary>ファイル項目（最近使用したファイル。関連付けで起動する）。</summary>
    public bool IsFile { get; init; }
}

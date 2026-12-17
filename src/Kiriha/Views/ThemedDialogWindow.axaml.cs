using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Microsoft.Win32;

namespace Kiriha.Views;

/// <summary>アクリル設定と現在のカラーテーマに追従する共通ダイアログ。タイトルバー・本体の面・操作領域の枠を持つ。</summary>
public partial class ThemedDialogWindow : Window
{
    private const int SmRemoteSession = 0x1000;
    private readonly bool _useAcrylic;

    public ThemedDialogWindow() : this(useAcrylic: false)
    {
    }

    public ThemedDialogWindow(bool useAcrylic)
    {
        InitializeComponent();
        _useAcrylic = useAcrylic;

        TransparencyLevelHint = useAcrylic
            ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
            : [WindowTransparencyLevel.None];
        UpdateBackdrop();
        Opened += (_, _) => UpdateBackdrop();
        // 設定アプリで透過効果を切り替えて戻ってきた場合に追従する。
        Activated += (_, _) => UpdateBackdrop();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ActualTransparencyLevelProperty)
            {
                UpdateBackdrop();
            }
        };

        Caption.Bind(TextBlock.TextProperty, this.GetObservable(TitleProperty));
        CloseButton.Click += (_, _) => Close();
        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        Surface.SizeChanged += (_, _) => Surface.Clip = new RectangleGeometry(new Rect(Surface.Bounds.Size), 14, 14);
    }

    /// <summary>本体の面に表示するダイアログ内容。</summary>
    public object? DialogContent
    {
        get => DialogContentPresenter.Content;
        set => DialogContentPresenter.Content = value;
    }

    /// <summary>操作領域のボタン（単体またはパネル）。寸法は共通スタイルに揃える。</summary>
    public Control? DialogActions
    {
        get => DialogActionsPresenter.Content as Control;
        set
        {
            if (value is not null)
            {
                var buttons = value is Button single ? [single] : value.GetLogicalDescendants().OfType<Button>();
                foreach (var button in buttons)
                {
                    button.ClearValue(PaddingProperty);
                    button.ClearValue(CornerRadiusProperty);
                    button.Classes.Add("dialogAction");
                }
            }

            DialogActionsPresenter.Content = value;
            ActionArea.IsVisible = value is not null;
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void UpdateBackdrop()
    {
        var useFallback = !_useAcrylic || ShouldUseOpaqueBackground();
        AcrylicBackdrop.IsVisible = !useFallback;
        OpaqueFallback.IsVisible = useFallback;
    }

    // Windows は透過効果 OFF やリモート接続でも AcrylicBlur を適用済みと報告するので、OS 側の状態も見る。
    private bool ShouldUseOpaqueBackground()
        => ActualTransparencyLevel != WindowTransparencyLevel.AcrylicBlur
            || (OperatingSystem.IsWindows() && (IsRemoteSession() || !IsTransparencyEnabled()));

    private static bool IsRemoteSession()
    {
        try
        {
            return GetSystemMetrics(SmRemoteSession) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTransparencyEnabled()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "EnableTransparency",
                1);
            return value is not int enabled || enabled != 0;
        }
        catch
        {
            return true;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);
}

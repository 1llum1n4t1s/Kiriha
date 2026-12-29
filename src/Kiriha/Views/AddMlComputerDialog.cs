using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Kiriha.Services;

namespace Kiriha.Views;

/// <summary>
/// 超解像の演算を任せる PC を登録するダイアログ。同じネットワークの PC を一覧に出し、選ぶか名前を入力して接続し、
/// 相手と同じ番号が出ていることを確かめてもらう。登録できたら <see cref="RemoteMlPeer"/>、やめたら null を返す。
/// </summary>
internal sealed class AddMlComputerDialog : ThemedDialogWindow
{
    private readonly CancellationTokenSource _closed = new();
    private readonly Func<RemoteMlIdentity> _getIdentity;
    private readonly TextBlock _message = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _found = new() { MaxHeight = 180, IsVisible = false };
    private readonly TextBox _address = new() { CornerRadius = new CornerRadius(10) };
    private readonly TextBlock _code = new()
    {
        FontSize = 34, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false,
    };
    private readonly Button _accept = new() { MinWidth = 100, IsDefault = true };
    private TaskCompletionSource<bool>? _decision;
    private IReadOnlyList<RemoteMlPeer> _peers = [];
    private readonly HashSet<Key> _heldKeys = [];
    private bool _connectionTried;

    internal AddMlComputerDialog(bool useAcrylic, Func<RemoteMlIdentity> getIdentity) : base(useAcrylic)
    {
        _getIdentity = getIdentity;
        Title = LocalizationService.Text("Text.MlPair.Title");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _address.PlaceholderText = LocalizationService.Text("Text.MlPair.Address");
        AutomationProperties.SetName(_address, LocalizationService.Text("Text.MlPair.Address"));
        AutomationProperties.SetName(_found, LocalizationService.Text("Text.MlPair.Title"));
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        var cancel = new Button { Content = LocalizationService.Text("Text.Common.Cancel"), MinWidth = 100, IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        _accept.Click += (_, _) => Accept();
        _address.TextChanged += (_, _) => UpdateAccept();
        _found.SelectionChanged += (_, _) =>
        {
            if (_found.SelectedIndex >= 0 && _found.SelectedIndex < _peers.Count) _address.Text = _peers[_found.SelectedIndex].Address;
        };

        DialogContent = new StackPanel { Spacing = 12, Children = { _message, _code, _found, _address } };
        DialogActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { _accept, cancel },
        };
        ShowInput(LocalizationService.Text("Text.MlPair.Searching"));
        // 押し続けたキーの繰り返しで、接続のやり直しや許可が勝手に進まないようにする。
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // 空白は入力欄へ打つ分には繰り返してよい。
            if ((e.Key == Key.Enter || (e.Key == Key.Space && e.Source is Button)) && !_heldKeys.Add(e.Key)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => _heldKeys.Remove(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _heldKeys.Clear();
        Opened += (_, _) =>
        {
            _address.Focus();
            _ = SearchAsync();
        };
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _decision?.TrySetResult(false);
        };
    }

    private async Task SearchAsync()
    {
        try
        {
            var ownId = await Task.Run(() => _getIdentity().Id);
            var peers = await RemoteMlClient.FindPeersAsync(_closed.Token);
            _peers = peers.Where(peer => peer.Id != ownId).ToList();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // 探せなくても、名前の入力で登録できる。
            Logger.LogException("超解像を任せる PC を探せませんでした", ex);
        }

        _found.ItemsSource = _peers.Select(peer => $"{peer.Name}  ({peer.Address})").ToList();
        // 探している間に接続を始めていたら、その表示を上書きしない。
        if (!_address.IsVisible || !_address.IsEnabled) return;
        // 接続に失敗した理由が出ていれば残し、見つかった一覧だけを足す。
        ShowInput(_connectionTried ? _message.Text ?? "" : LocalizationService.Text("Text.MlPair.SearchDone"));
    }

    private void ShowInput(string message)
    {
        _message.Text = message;
        _code.IsVisible = false;
        _found.IsVisible = _peers.Count > 0;
        _found.IsEnabled = true;
        _address.IsVisible = true;
        _address.IsEnabled = true;
        _accept.Content = LocalizationService.Text("Text.MlPair.Connect");
        _accept.IsDefault = true;
        UpdateAccept();
    }

    private void UpdateAccept() => _accept.IsEnabled = _address.IsEnabled && !string.IsNullOrWhiteSpace(_address.Text);

    private void Accept()
    {
        if (_decision is { } decision)
        {
            _accept.IsEnabled = false;
            decision.TrySetResult(true);
            return;
        }

        _ = PairAsync((_address.Text ?? "").Trim());
    }

    private async Task PairAsync(string address)
    {
        if (address.Length == 0) return;
        _connectionTried = true;
        _address.Text = address;
        _address.IsEnabled = false;
        _found.IsEnabled = false;
        _accept.IsEnabled = false;
        _message.Text = LocalizationService.Text("Text.Status.MlConnecting", address);
        try
        {
            var identity = await Task.Run(_getIdentity);
            Close(await RemoteMlClient.PairAsync(identity, address, ConfirmAsync, _closed.Token));
        }
        catch (OperationCanceledException)
        {
            // 閉じた。
        }
        catch (Exception ex)
        {
            Logger.LogException("超解像を任せる PC を登録できませんでした", ex);
            _decision = null;
            if (!_closed.IsCancellationRequested) ShowInput(ex.Message);
        }
    }

    private async Task<bool> ConfirmAsync(string computer, string code, CancellationToken cancellationToken)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => decision.TrySetResult(false));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _decision = decision;
            _message.Text = LocalizationService.Text("Text.MlPair.Compare", computer);
            _code.Text = code;
            _code.IsVisible = true;
            _found.IsVisible = false;
            _address.IsVisible = false;
            _accept.Content = LocalizationService.Text("Text.MlPair.Allow");
            // 番号を見比べる前に Enter で許可されないようにする。キャンセルへ移すと同じ繰り返しで中止されるので、
            // フォーカスはどのボタンでもない番号に置く。
            _accept.IsDefault = false;
            _accept.IsEnabled = true;
            _code.Focusable = true;
            _code.Focus();
        });
        var accepted = await decision.Task.ConfigureAwait(false);
        if (accepted)
            await Dispatcher.UIThread.InvokeAsync(() => _message.Text = LocalizationService.Text("Text.MlPair.Waiting", computer));
        return accepted;
    }
}

using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>設定画面の「演算する PC」の選択肢。Id が空ならこの PC。</summary>
public sealed record MlComputerItem(string Id, string Name)
{
    public override string ToString() => Name;
}

public partial class MainWindowViewModel
{
    private RemoteMlHost? _mlHost;
    private bool _applyingMlLending;
    private bool _mlShutdown;
    private string? _mlLendError;
    private bool _refreshingMlComputers;

    /// <summary>許可した PC の識別子。受付のスレッドから読むので、変えるたびに丸ごと差し替える。</summary>
    private volatile HashSet<string> _mlAllowedIds = [];

    public ObservableCollection<MlComputerItem> MlComputers { get; } = [];

    /// <summary>この PC の GPU を使うことを許可した PC。</summary>
    public ObservableCollection<RemoteMlPeer> MlLendClients { get; } = [];

    public bool HasMlLendClients => MlLendClients.Count > 0;

    /// <summary>相手の名前と番号を見せて許可を求める。画面側が設定する。</summary>
    internal Func<string, string, CancellationToken, Task<bool>>? ApproveMlPairing { get; set; }

    public bool IsMlRemoteSelected => SelectedMlPeer is not null;

    private RemoteMlPeer? SelectedMlPeer => _settings.GalleryMlHosts.Find(peer => peer.Id == _settings.GalleryMlRemoteId);

    public MlComputerItem? SelectedMlComputer
    {
        get => MlComputers.FirstOrDefault(item => item.Id == (SelectedMlPeer?.Id ?? ""));
        set
        {
            if (_refreshingMlComputers || value is null) return;
            SelectMlComputer(value.Id);
        }
    }

    public bool OptGalleryMlFallbackToLocal
    {
        get => _settings.GalleryMlFallbackToLocal;
        set
        {
            if (_settings.GalleryMlFallbackToLocal == value) return;
            _settings.GalleryMlFallbackToLocal = value;
            GalleryMlService.FallbackToLocal = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptGalleryMlLend
    {
        get => _settings.GalleryMlLend;
        set
        {
            if (_settings.GalleryMlLend == value) return;
            _settings.GalleryMlLend = value;
            SaveSettings();
            OnPropertyChanged();
            _ = ApplyMlLendingAsync();
        }
    }

    public string MlLendStatusText => _mlLendError is not null
        ? LocalizationService.Text("Text.Settings.MlLendFailed", _mlLendError)
        : LocalizationService.Text(_mlHost is null ? "Text.Settings.MlOff" : "Text.Settings.MlLendReady", Environment.MachineName);

    private void InitializeRemoteMl()
    {
        GalleryMlService.FallbackToLocal = _settings.GalleryMlFallbackToLocal;
        ApplyMlRemote();
        _mlAllowedIds = _settings.GalleryMlClients.Select(peer => peer.Id).ToHashSet();
        foreach (var peer in _settings.GalleryMlClients) MlLendClients.Add(peer);
        RefreshMlComputers();
        RemoteMlClient.AddressChanged += OnMlAddressChanged;
        if (_settings.GalleryMlLend) _ = ApplyMlLendingAsync();
    }

    private void ShutdownRemoteMl()
    {
        _mlShutdown = true;
        RemoteMlClient.AddressChanged -= OnMlAddressChanged;
        VideoEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
        ImageEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
        ImageEnhanceViewModel.Shared.NoticeRequested = null;
        _mlHost?.Dispose();
        _mlHost = null;
        GalleryMlService.ReleaseRemoteIdentity();
    }

    /// <summary>選択肢を作り直す。「この PC」の表示は言語で変わる。</summary>
    private void RefreshMlComputers()
    {
        _refreshingMlComputers = true;
        try
        {
            MlComputers.Clear();
            MlComputers.Add(new MlComputerItem("", LocalizationService.Text("Text.Settings.MlThisPc")));
            foreach (var peer in _settings.GalleryMlHosts) MlComputers.Add(new MlComputerItem(peer.Id, peer.Name));
        }
        finally
        {
            _refreshingMlComputers = false;
        }

        OnPropertyChanged(nameof(SelectedMlComputer));
        OnPropertyChanged(nameof(IsMlRemoteSelected));
    }

    private void SelectMlComputer(string id)
    {
        if ((SelectedMlPeer?.Id ?? "") == id) return;
        _settings.GalleryMlRemoteId = id;
        SaveSettings();
        ApplyMlRemote();
        OnPropertyChanged(nameof(SelectedMlComputer));
        OnPropertyChanged(nameof(IsMlRemoteSelected));
        if (_mlEnableRequested) _ = PrepareGalleryMlAsync();
    }

    /// <summary>登録した PC を選択肢へ足して選ぶ。同じ PC を登録し直したら、名前と住所を新しくする。</summary>
    internal void AddMlComputer(RemoteMlPeer peer)
    {
        _settings.GalleryMlHosts.RemoveAll(existing => existing.Id == peer.Id);
        _settings.GalleryMlHosts.Add(peer);
        _settings.GalleryMlFoundAddresses.Remove(peer.Id);
        SaveSettings();
        SelectMlComputer(peer.Id);
        ApplyMlRemote();
        RefreshMlComputers();
    }

    /// <summary>選んでいる PC を、超解像の実行側へ渡す。</summary>
    private void ApplyMlRemote()
    {
        var peer = SelectedMlPeer;
        GalleryMlService.Remote = peer;
        GalleryMlService.RemoteFoundAddress = peer is null ? null : _settings.GalleryMlFoundAddresses.GetValueOrDefault(peer.Id);
    }

    [RelayCommand]
    private void RemoveMlComputer()
    {
        if (SelectedMlPeer is not { } peer) return;
        SelectMlComputer("");
        _settings.GalleryMlHosts.Remove(peer);
        _settings.GalleryMlFoundAddresses.Remove(peer.Id);
        SaveSettings();
        RefreshMlComputers();
    }

    private void OnMlAddressChanged(string id, string address) => Dispatcher.UIThread.Post(() => SaveMlFoundAddress(id, address));

    internal void SaveMlFoundAddress(string id, string address)
    {
        if (_mlShutdown || !_settings.GalleryMlHosts.Exists(peer => peer.Id == id)) return;
        _settings.GalleryMlFoundAddresses[id] = address;
        SaveSettings();
        ApplyMlRemote();
    }

    /// <summary>この PC の GPU を使うことを許可する。</summary>
    internal void AddMlClient(RemoteMlPeer peer)
    {
        _settings.GalleryMlClients.RemoveAll(existing => existing.Id == peer.Id);
        _settings.GalleryMlClients.Add(peer);
        OnMlClientsChanged();
    }

    [RelayCommand]
    private void RemoveMlClient(RemoteMlPeer? peer)
    {
        if (peer is null || _settings.GalleryMlClients.RemoveAll(existing => existing.Id == peer.Id) == 0) return;
        OnMlClientsChanged();
        _mlHost?.Revoke(peer.Id);
    }

    private void OnMlClientsChanged()
    {
        _mlAllowedIds = _settings.GalleryMlClients.Select(peer => peer.Id).ToHashSet();
        SaveSettings();
        MlLendClients.Clear();
        foreach (var peer in _settings.GalleryMlClients) MlLendClients.Add(peer);
        OnPropertyChanged(nameof(HasMlLendClients));
    }

    /// <summary>受付を設定の状態へ合わせる。切り替えが続いても 1 つずつ行い、前の受付が番号を放す前に次を始めない。</summary>
    private async Task ApplyMlLendingAsync()
    {
        if (_applyingMlLending) return;
        _applyingMlLending = true;
        _mlLendError = null;
        try
        {
            while (!_mlShutdown && _settings.GalleryMlLend != (_mlHost is not null))
            {
                _mlLendError = null;
                if (_mlHost is { } running)
                {
                    _mlHost = null;
                    running.Dispose();
                    continue;
                }

                try
                {
                    var host = await Task.Run(() => new RemoteMlHost(GalleryMlService.GetRemoteIdentity(), CreateMlHostOptions()));
                    if (_mlShutdown) host.Dispose();
                    else _mlHost = host;
                }
                catch (Exception ex)
                {
                    Logger.LogException("超解像の受付を始められませんでした", ex);
                    if (!_settings.GalleryMlLend) continue;
                    _mlLendError = ex.Message;
                    break;
                }
            }
        }
        finally
        {
            _applyingMlLending = false;
            OnPropertyChanged(nameof(MlLendStatusText));
        }
    }

    private RemoteMlHostOptions CreateMlHostOptions() => new()
    {
        IsAllowed = id => _mlAllowedIds.Contains(id),
        ApproveAsync = (name, code, token) => ApproveMlPairing is { } approve
            ? Dispatcher.UIThread.InvokeAsync(() => approve(name, code, token))
            : Task.FromResult(false),
        PairedAsync = async peer => await Dispatcher.UIThread.InvokeAsync(() => AddMlClient(peer)),
        AcquireAsync = GalleryMlService.AcquireComputeAsync,
        ComputeAsync = GalleryMlService.ComputeForRemoteAsync,
        AcquireVideoAsync = VideoEnhanceService.AcquireConversionAsync,
        PlanVideoAsync = VideoEnhanceService.PlanForRemoteAsync,
        ConvertVideoAsync = VideoEnhanceService.ConvertForRemoteAsync,
    };
}

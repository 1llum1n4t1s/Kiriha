using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 動画 1 本ぶんの再生と操作部の状態。ギャラリー（<see cref="TabViewModel"/>）と
/// 別ウィンドウのビューアー（<see cref="MediaViewerViewModel"/>）がそれぞれ 1 つ持つ。
///
/// Media Foundation の frame-server 再生（<see cref="VideoPlaybackSession"/>）を、描画フレーム同期の
/// ループで駆動する（<see cref="StartPump"/> 参照）。フレームは 2 枚のバッファを交互に差し替えて見せる。
///
/// 音量・ミュート・ループ・速度は全画面共通の設定として静的に持ち回り、ループ以外は settings.json へも
/// 保存する（起動のたびに音量や速度が既定へ戻ると使いづらいため）。ループはファイル単位の一時的な指定。
/// </summary>
public sealed partial class VideoPlayerViewModel : ObservableObject, IDisposable
{
    private static double s_volume = 0.7;
    private static bool s_muted;
    private static bool s_looping;
    private static double s_rate = 1.0;

    /// <summary>速度ドロップダウンに並べる倍率。</summary>
    private static readonly double[] Rates = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 4.0];

    private static readonly string[] s_rateOptions = [.. Rates.Select(rate => $"{rate:0.##}x")];

    /// <summary>
    /// 共通の設定を片方の画面で変えたことを、もう片方へ伝える（引数は変更元とプロパティ名）。
    /// static なので、購読するのは <see cref="Start"/> から <see cref="Stop"/> / <see cref="Dispose"/> の間だけにする。
    /// </summary>
    private static event Action<VideoPlayerViewModel, string>? SharedPreferenceChanged;

    /// <summary>音量・ミュート・速度が変わったときに呼ばれる。永続化は MainWindowViewModel が担う
    /// （再生側は AppSettings を持たないため、保存経路をコールバックで受け取る）。</summary>
    internal static Action<double, bool, double>? VideoPreferencesChanged;

    /// <summary>保存済みの音量・ミュート・速度を起動時に流し込む。</summary>
    internal static void LoadVideoPreferences(double volume, bool muted, double rate)
    {
        s_volume = double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 0.7;
        s_muted = muted;
        s_rate = Rates.Contains(rate) ? rate : 1.0;
    }

    private static void SaveVideoPreferences()
        => VideoPreferencesChanged?.Invoke(s_volume, s_muted, s_rate);

    /// <summary>早送り・巻き戻しの 1 回あたりの秒数（設定 &gt; 表示 で変更。全画面共通）。</summary>
    public static double SeekStepSeconds { get; set; } = 1.0;

    /// <summary>
    /// 一時停止中のコマ送り幅（秒）。Media Engine には「1 フレーム進める」API が無いので、
    /// 一般的な 30fps 相当の時間だけ動かす（＝実フレーム境界には合わせない）。
    /// 一時停止中のシークは EventSeeked で強制的に絵を取り直すので、止まったまま絵だけが変わる。
    /// </summary>
    public const double FrameStepSeconds = 1.0 / 30.0;

    /// <summary>次の描画フレームでコールバックを呼ぶ予約。供給元のウィンドウが無ければ false。</summary>
    private readonly Func<Action<TimeSpan>, bool> _requestAnimationFrame;

    private VideoPlaybackSession? _session;
    private bool _started;
    private bool _suppressSeek;

    /// <summary>描画フレームごとの取り出しループが回っているか。</summary>
    private bool _pumpActive;

    /// <summary>取り出しループの世代。止めるたびに進め、予約済みの古いコールバックがループをつなぎ直さないようにする。</summary>
    private int _pumpGeneration;

    /// <summary>再生位置をスライダーへ書き戻した最後の時刻（Stopwatch のタイムスタンプ）。</summary>
    private long _lastUiSync;

    public VideoPlayerViewModel(Func<Action<TimeSpan>, bool> requestAnimationFrame)
        => _requestAnimationFrame = requestAnimationFrame;

    /// <summary>末尾まで再生し終えた。</summary>
    public event EventHandler? Ended;

    /// <summary>映像の大きさが変わった（最初の 1 枚と、映像が消えたときを含む）。</summary>
    public event EventHandler? FrameSizeChanged;

    /// <summary>動画を表示中（操作部の表示条件）。</summary>
    [ObservableProperty]
    private bool _isVideoPreview;

    /// <summary>コーデックが無い等で再生できなかった。</summary>
    [ObservableProperty]
    private bool _isVideoUnavailable;

    /// <summary>音声だけを再生していて、映像を出せない（映像が無いか、コーデックが無い）。</summary>
    [ObservableProperty]
    private bool _isPictureMissing;

    /// <summary>いま画面に出すフレーム。</summary>
    [ObservableProperty]
    private VideoFrame? _videoFrame;

    partial void OnVideoFrameChanged(VideoFrame? oldValue, VideoFrame? newValue)
    {
        if ((oldValue?.Size ?? default) != (newValue?.Size ?? default))
        {
            FrameSizeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [ObservableProperty]
    private bool _isVideoPlaying;

    private SleepBlocker? _awake;

    partial void OnIsVideoPlayingChanged(bool value) => KeepAwake(value);

    private void KeepAwake(bool playing)
    {
        _awake?.Dispose();
        _awake = playing ? new SleepBlocker("Kiriha: video playback", display: true) : null;
    }

    [ObservableProperty]
    private double _videoDurationSeconds;

    [ObservableProperty]
    private double _videoPositionSeconds;

    [ObservableProperty]
    private string _videoPositionText = "0:00";

    [ObservableProperty]
    private string _videoDurationText = "0:00";

    /// <summary>再生できる状態のセッションを持っている。</summary>
    internal bool HasSession => _session is not null;

    /// <summary>一度再生が始まり、位置を動かせる。読み込み中と再生できない動画では false。</summary>
    internal bool IsPlaybackReady => CanSeek(HasSession, _started, IsVideoUnavailable);

    internal static bool CanSeek(bool hasSession, bool started, bool unavailable)
        => hasSession && started && !unavailable;

    /// <summary>再生できる動画が止まっている（一時停止・再生終了後）。</summary>
    internal bool IsSessionPaused => IsPlaybackReady && _session is { IsPlaying: false };

    public double VideoVolume
    {
        get => s_volume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - s_volume) < 0.0001) return;
            s_volume = clamped;
            PublishPreference(nameof(VideoVolume));
            SaveVideoPreferences();
        }
    }

    public bool IsVideoMuted
    {
        get => s_muted;
        set
        {
            if (s_muted == value) return;
            s_muted = value;
            PublishPreference(nameof(IsVideoMuted));
            SaveVideoPreferences();
        }
    }

    public bool IsVideoLooping
    {
        get => s_looping;
        set
        {
            if (s_looping == value) return;
            s_looping = value;
            PublishPreference(nameof(IsVideoLooping));
        }
    }

    /// <summary>再生速度。ドロップダウン（<see cref="VideoRateOptions"/>）から選ぶ。</summary>
    public double VideoRate
    {
        get => s_rate;
        set
        {
            if (Math.Abs(s_rate - value) < 0.0001) return;
            s_rate = value;
            PublishPreference(nameof(VideoRate));
            SaveVideoPreferences();
        }
    }

    /// <summary>速度ドロップダウンの選択肢。ComboBox へ直接流せるよう表示文字列で持つ
    /// （数値のまま流すとコンパイル済みバインディングで項目テンプレートの型指定が要るため）。</summary>
    public IReadOnlyList<string> VideoRateOptions => s_rateOptions;

    /// <summary>ドロップダウンで選択中の速度（<see cref="VideoRateOptions"/> の添字）。
    /// ComboBox とは SelectedIndex でつなぐ。SelectedItem（object 型）へ string の
    /// プロパティを双方向で結ぶと選択が書き戻らなかったため。</summary>
    public int VideoRateIndex
    {
        get
        {
            var index = Array.FindIndex(Rates, r => Math.Abs(r - VideoRate) < 0.0001);
            return index >= 0 ? index : Array.IndexOf(Rates, 1.0);
        }
        set
        {
            if (value >= 0 && value < Rates.Length)
            {
                VideoRate = Rates[value];
            }
        }
    }

    private void PublishPreference(string name)
    {
        ApplyPreference(name);
        SharedPreferenceChanged?.Invoke(this, name);
    }

    private void OnSharedPreferenceChanged(VideoPlayerViewModel source, string name)
    {
        if (!ReferenceEquals(source, this))
        {
            ApplyPreference(name);
        }
    }

    /// <summary>共通の設定を自分の再生と操作部の表示へ反映する。</summary>
    private void ApplyPreference(string name)
    {
        switch (name)
        {
            case nameof(VideoVolume):
                _session?.SetVolume(s_volume);
                break;
            case nameof(IsVideoMuted):
                _session?.SetMuted(s_muted);
                break;
            case nameof(IsVideoLooping):
                _session?.SetLoop(s_looping);
                break;
            case nameof(VideoRate):
                _session?.SetRate(s_rate);
                OnPropertyChanged(nameof(VideoRateIndex));
                break;
        }

        OnPropertyChanged(name);
    }

    /// <summary>再生 / 一時停止の切り替え（Space とボタンの両方から呼ぶ）。</summary>
    [RelayCommand]
    public void ToggleVideoPlayback()
    {
        if (_session is null) return;
        if (_session.IsPlaying)
        {
            _session.Pause();
        }
        else
        {
            if (VideoDurationSeconds > 0 && VideoPositionSeconds >= VideoDurationSeconds - 0.05)
            {
                _session.Seek(0);
            }

            _session.Play();
        }

        IsVideoPlaying = _session.IsPlaying;
    }

    [RelayCommand]
    private void ToggleVideoMute() => IsVideoMuted = !IsVideoMuted;

    [RelayCommand]
    private void ToggleVideoLoop() => IsVideoLooping = !IsVideoLooping;

    /// <summary>現在位置を相対移動する（Shift+← / →）。</summary>
    public void SeekVideoBy(double deltaSeconds)
    {
        if (_session is null) return;
        _session.Seek(_session.Position + deltaSeconds);
        SyncPosition();
    }

    /// <summary>コントロールバーの「巻き戻し」。設定の秒数だけ戻す。</summary>
    [RelayCommand]
    private void SeekVideoBackward() => SeekVideoBy(-SeekStepSeconds);

    /// <summary>コントロールバーの「早送り」。設定の秒数だけ進める。</summary>
    [RelayCommand]
    private void SeekVideoForward() => SeekVideoBy(SeekStepSeconds);

    /// <summary>一時停止中のコマ送り。<paramref name="direction"/> は -1 で戻る、+1 で進む。</summary>
    public void StepVideoFrame(int direction)
    {
        _session?.Pause();
        SeekVideoBy(direction * FrameStepSeconds);
    }

    /// <summary>スライダー操作での明示シーク。タイマー由来の書き戻しでは走らせない。</summary>
    partial void OnVideoPositionSecondsChanged(double value)
    {
        if (_suppressSeek || _session is null) return;
        _session.Seek(value);
        VideoPositionText = FormatDuration(value);
    }

    /// <summary>指定ファイルの再生を始める。構築できなければ <see cref="IsVideoUnavailable"/> になる。</summary>
    public void Start(string path)
    {
        Open(path);

        SharedPreferenceChanged -= OnSharedPreferenceChanged;
        SharedPreferenceChanged += OnSharedPreferenceChanged;

        OnPropertyChanged(nameof(VideoVolume));
        OnPropertyChanged(nameof(IsVideoMuted));
        OnPropertyChanged(nameof(IsVideoLooping));
        OnPropertyChanged(nameof(VideoRate));
        OnPropertyChanged(nameof(VideoRateIndex));
    }

    private void Open(string path)
    {
        var session = _session;
        if (session is not null)
        {
            ResetUiState();
            IsVideoPreview = true;
            if (session.Open(path))
            {
                return;
            }

            Stop();
        }

        session = VideoPlaybackSession.TryCreate(path);
        IsVideoPreview = true;
        if (session is null)
        {
            IsVideoUnavailable = true;
            return;
        }

        _session = session;
        IsVideoUnavailable = false;
        session.Changed += OnSessionChanged;
        session.Ended += OnSessionEnded;
        session.SetVolume(s_volume);
        session.SetMuted(s_muted);
        session.SetLoop(s_looping);

        StartPump();
    }

    /// <summary>再生を畳み、操作部の表示値を初期状態へ戻す。</summary>
    public void Stop()
    {
        Dispose();
        ResetUiState();
        IsVideoPreview = false;
    }

    /// <summary>
    /// 再生の後始末だけを行い、表示値は戻さない。順序は、フレーム取得ループの停止 → イベント解除 →
    /// セッションの破棄。
    /// </summary>
    public void Dispose()
    {
        SharedPreferenceChanged -= OnSharedPreferenceChanged;
        KeepAwake(false);

        _pumpActive = false;
        _pumpGeneration++;

        if (_session is not null)
        {
            _session.Changed -= OnSessionChanged;
            _session.Ended -= OnSessionEnded;
            _session.Dispose();
            _session = null;
        }
    }

    /// <summary>コントロールバーの表示値を初期状態へ戻す（セッション自体は畳まない）。</summary>
    private void ResetUiState()
    {
        VideoFrame = null;
        IsVideoPlaying = false;
        IsVideoUnavailable = false;
        IsPictureMissing = false;
        _started = false;
        VideoDurationSeconds = 0;
        VideoDurationText = FormatDuration(0);
        _suppressSeek = true;
        VideoPositionSeconds = 0;
        _suppressSeek = false;
        VideoPositionText = FormatDuration(0);
    }

    /// <summary>
    /// フレームの取り出しをコンポジターの描画フレーム（＝垂直同期）に合わせて回す。
    ///
    /// 以前は 16ms 間隔の DispatcherTimer で回していたが、Win32 のディスパッチャーは
    /// タイマーを WM_TIMER で実装しているためシステムのタイマー分解能（約 15.6ms）へ丸められ、
    /// 実測で毎秒 35 回前後（約 28ms 間隔）しか回らなかった。30fps の動画を 28ms 間隔で取りに行くと、
    /// 1 枚を 1 回分だけ出したり 2 回分続けて出したりする（＝28ms と 57ms が混ざる）ため、
    /// 毎秒 30 枚を取れていても表示間隔がばらついてカクついて見える。
    /// 描画フレームへ同期させると毎秒 60 回まで上がり、30fps なら常に 2 フレーム保持で揃う。
    ///
    /// なお <see cref="VideoPlaybackSession.TryRenderNextFrame"/> は色変換と転送で 1 枚あたり
    /// 3ms 前後かかるため、描画パスの都合で毎秒 数フレームは 1 描画分ずれる。ここを詰めるには
    /// 転送を UI スレッド外へ出す必要があり、engine の生成スレッドと apartment の問題を伴う。
    /// </summary>
    private void StartPump()
    {
        if (_pumpActive) return;
        _pumpActive = true;
        RequestFrame();
    }

    private void RequestFrame()
    {
        var generation = _pumpGeneration;
        if (!_requestAnimationFrame(_ => OnAnimationFrame(generation)))
        {
            _pumpActive = false;
        }
    }

    private void OnAnimationFrame(int generation)
    {
        if (generation != _pumpGeneration)
        {
            return;
        }

        if (!_pumpActive || _session is null)
        {
            _pumpActive = false;
            return;
        }

        if (_session.TryRenderNextFrame())
        {
            VideoFrame = _session.CurrentFrame;
        }

        var now = Stopwatch.GetTimestamp();
        if (now - _lastUiSync >= Stopwatch.Frequency / 10)
        {
            _lastUiSync = now;
            SyncPosition();
            IsVideoPlaying = _session.IsPlaying;
        }

        RequestFrame();
    }

    private void SyncPosition()
    {
        if (_session is null) return;

        _suppressSeek = true;
        VideoPositionSeconds = _session.Position;
        _suppressSeek = false;
        VideoPositionText = FormatDuration(_session.Position);
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (_session is null || !ReferenceEquals(sender, _session)) return;

        if (_session.State == VideoPlaybackState.Failed)
        {
            IsVideoUnavailable = true;
            IsPictureMissing = false;
            IsVideoPlaying = false;
            return;
        }

        if (Math.Abs(VideoDurationSeconds - _session.Duration) > 0.001)
        {
            VideoDurationSeconds = _session.Duration;
            VideoDurationText = FormatDuration(_session.Duration);
        }

        if (_session.State == VideoPlaybackState.Ready && !_started)
        {
            _started = true;
            IsPictureMissing = !_session.HasPicture;
            _session.SetRate(s_rate);
            _session.Play();
        }

        IsVideoPlaying = _session.IsPlaying;
    }

    private void OnSessionEnded(object? sender, EventArgs e)
    {
        if (_session is null || !ReferenceEquals(sender, _session)) return;
        IsVideoPlaying = _session.IsPlaying;
        Ended?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>秒数を m:ss / h:mm:ss へ整形する。</summary>
    internal static string FormatDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }
}

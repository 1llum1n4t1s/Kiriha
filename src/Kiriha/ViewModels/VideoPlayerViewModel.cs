using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public sealed partial class VideoPlayerViewModel : ObservableObject, IDisposable
{
    private static double s_volume = 0.7;
    private static bool s_muted;
    private static bool s_looping;
    private static double s_rate = 1.0;

    private static readonly double[] Rates = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 4.0];

    private static readonly string[] s_rateOptions = [.. Rates.Select(rate => $"{rate:0.##}x")];

    private static event Action<VideoPlayerViewModel, string>? SharedPreferenceChanged;

    internal static Action<double, bool, double>? VideoPreferencesChanged;

    internal static void LoadVideoPreferences(double volume, bool muted, double rate)
    {
        s_volume = double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 0.7;
        s_muted = muted;
        s_rate = Rates.Contains(rate) ? rate : 1.0;
    }

    private static void SaveVideoPreferences()
        => VideoPreferencesChanged?.Invoke(s_volume, s_muted, s_rate);

    public static double SeekStepSeconds { get; set; } = 1.0;

    public const double FrameStepSeconds = 1.0 / 30.0;

    private readonly Func<Action<TimeSpan>, bool> _requestAnimationFrame;

    private VideoPlaybackSession? _session;
    private bool _started;
    private bool _suppressSeek;

    private bool _pumpActive;

    private int _pumpGeneration;

    private long _lastUiSync;

    public VideoPlayerViewModel(Func<Action<TimeSpan>, bool> requestAnimationFrame)
        => _requestAnimationFrame = requestAnimationFrame;

    public event EventHandler? Ended;

    public event EventHandler? FrameSizeChanged;

    [ObservableProperty]
    private bool _isVideoPreview;

    [ObservableProperty]
    private bool _isVideoUnavailable;

    [ObservableProperty]
    private bool _isPictureMissing;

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

    internal bool HasSession => _session is not null;

    internal bool IsPlaybackReady => CanSeek(HasSession, _started, IsVideoUnavailable);

    internal static bool CanSeek(bool hasSession, bool started, bool unavailable)
        => hasSession && started && !unavailable;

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

    public IReadOnlyList<string> VideoRateOptions => s_rateOptions;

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

    public void SeekVideoBy(double deltaSeconds)
    {
        if (_session is null) return;
        _session.Seek(_session.Position + deltaSeconds);
        SyncPosition();
    }

    [RelayCommand]
    private void SeekVideoBackward() => SeekVideoBy(-SeekStepSeconds);

    [RelayCommand]
    private void SeekVideoForward() => SeekVideoBy(SeekStepSeconds);

    public void StepVideoFrame(int direction)
    {
        _session?.Pause();
        SeekVideoBy(direction * FrameStepSeconds);
    }

    partial void OnVideoPositionSecondsChanged(double value)
    {
        if (_suppressSeek || _session is null) return;
        _session.Seek(value);
        VideoPositionText = FormatDuration(value);
    }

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

    public void Stop()
    {
        Dispose();
        ResetUiState();
        IsVideoPreview = false;
    }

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

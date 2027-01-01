using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Kiriha.Services;

internal enum VideoPlaybackState
{
    Loading,
    Ready,
    Failed,
}

internal sealed partial class VideoPlaybackSession : IDisposable
{
    private static readonly string[] PlayableExtensions =
        [".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".mpg", ".mpeg", ".mts", ".m2ts"];

    private const int MaxFrameWidth = 2560;

    private static readonly StrategyBasedComWrappers ComWrappers = new();
    private static readonly Lock MediaFoundationLock = new();

    private static bool s_mediaFoundationStarted;

    private readonly EngineNotify _notify;
    private readonly nint _notifyComPointer;
    private readonly IMFMediaEngine _engine;
    private readonly IWICImagingFactory _wicFactory;

    private IWICBitmap? _wicFrame;
    private nint _wicFramePointer;
    private VideoFrame? _frontBuffer;
    private VideoFrame? _backBuffer;

    private PixelSize _frameSize;
    private bool _disposed;

    private bool _forceNextFrame;

    private bool _transferFailureLogged;

    private bool _seekInFlight;

    private double _pendingSeek;
    private bool _hasPendingSeek;

    private long _seekIssuedAt;

    private int _sourceGeneration;

    private double _seekTarget;

    private static readonly long SeekWatchdogTicks = Stopwatch.Frequency * 3;

    private int _stallTicks;
    private bool _stallLogged;
    private int _lastTickResult;
    private long _framesRendered;

    private void ReportStall(string reason)
    {
        if (_stallLogged || ++_stallTicks < 120)
        {
            return;
        }

        _stallLogged = true;
        _engine.GetNativeVideoSize(out var width, out var height);
        Logger.Log(
            $"動画の映像が出ません（{reason}）: hasVideo={_engine.HasVideo()}, hasAudio={_engine.HasAudio()}, "
            + $"native={width}x{height}, readyState={_engine.GetReadyState()}, buffer={_frameSize.Width}x{_frameSize.Height}, "
            + $"tick=0x{_lastTickResult:X8}, rendered={_framesRendered}, paused={_engine.IsPaused()}",
            LogLevel.Warning);
    }

    private VideoPlaybackSession(IMFMediaEngine engine, IWICImagingFactory wicFactory, EngineNotify notify, nint notifyComPointer)
    {
        _engine = engine;
        _wicFactory = wicFactory;
        _notify = notify;
        _notifyComPointer = notifyComPointer;
        _notify.Owner = this;
    }

    public static bool IsPlayable(string extension)
        => PlayableExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    public bool HasPicture => !_disposed && _engine.HasVideo() != 0;

    public VideoPlaybackState State { get; private set; } = VideoPlaybackState.Loading;

    public VideoFrame? CurrentFrame { get; private set; }

    public double Duration { get; private set; }

    public event EventHandler? Changed;

    public event EventHandler? Ended;

    public static VideoPlaybackSession? TryCreate(string path)
    {
        if (!EnsureMediaFoundation())
        {
            return null;
        }

        nint notifyComPointer = 0;
        IWICImagingFactory? wicFactory = null;
        IMFMediaEngine? engine = null;
        IMFMediaEngineClassFactory? factory = null;
        IMFAttributes? attributes = null;
        VideoPlaybackSession? session = null;
        var wicFactoryOwnedBySession = false;
        try
        {
            if (MediaEngineInterop.CoCreateInstance(
                    MediaEngineInterop.ClsidWicImagingFactory,
                    0,
                    1 ,
                    MediaEngineInterop.IidIWicImagingFactory,
                    out var wicPointer) < 0 || wicPointer == 0)
            {
                return null;
            }

            wicFactory = ComRelease.Wrap<IWICImagingFactory>(wicPointer);

            if (MediaEngineInterop.CoCreateInstance(
                    MediaEngineInterop.ClsidMfMediaEngineClassFactory,
                    0,
                    1,
                    MediaEngineInterop.IidIMFMediaEngineClassFactory,
                    out var factoryPointer) < 0 || factoryPointer == 0)
            {
                return null;
            }

            factory = ComRelease.Wrap<IMFMediaEngineClassFactory>(factoryPointer);

            if (MediaEngineInterop.MFCreateAttributes(out var attributesPointer, 3) < 0 || attributesPointer == 0)
            {
                if (attributesPointer != 0)
                {
                    Marshal.Release(attributesPointer);
                }

                return null;
            }

            attributes = ComRelease.Wrap<IMFAttributes>(attributesPointer);

            var notify = new EngineNotify();
            notifyComPointer = ComWrappers.GetOrCreateComInterfaceForObject(notify, CreateComInterfaceFlags.None);

            if (attributes.SetUnknown(MediaEngineInterop.AttributeMediaEngineCallback, notifyComPointer) < 0
                || attributes.SetUINT32(MediaEngineInterop.AttributeVideoOutputFormat, MediaEngineInterop.DxgiFormatB8G8R8A8Unorm) < 0
                || attributes.SetUINT32(MediaEngineInterop.AttributeSynchronousClose, 1) < 0)
            {
                Marshal.Release(notifyComPointer);
                return null;
            }

            if (factory.CreateInstance(0, attributes, out var enginePointer) < 0 || enginePointer == 0)
            {
                if (enginePointer != 0)
                {
                    Marshal.Release(enginePointer);
                }

                Marshal.Release(notifyComPointer);
                return null;
            }

            engine = ComRelease.Wrap<IMFMediaEngine>(enginePointer);

            session = new VideoPlaybackSession(engine, wicFactory, notify, notifyComPointer);
            wicFactoryOwnedBySession = true;
            notifyComPointer = 0;
            if (!session.Open(path))
            {
                session.Dispose();
                return null;
            }

            return session;
        }
        catch (Exception ex)
        {
            Logger.LogException($"動画再生セッションを作成できませんでした: {path}", ex);
            if (session is not null)
            {
                session.Dispose();
            }
            else
            {
                ComRelease.Release(engine);
                if (notifyComPointer != 0)
                {
                    Marshal.Release(notifyComPointer);
                }
            }
            return null;
        }
        finally
        {
            ComRelease.Release(attributes);
            ComRelease.Release(factory);
            if (!wicFactoryOwnedBySession)
            {
                ComRelease.Release(wicFactory);
            }
        }
    }

    public bool Open(string path)
    {
        if (_disposed)
        {
            return false;
        }

        DisposeBuffers();
        State = VideoPlaybackState.Loading;
        Duration = 0;
        _forceNextFrame = false;
        _transferFailureLogged = false;
        _stallLogged = false;
        _stallTicks = 0;
        _framesRendered = 0;
        ResetSeekState();

        Interlocked.Increment(ref _sourceGeneration);
        var url = Marshal.StringToBSTR(path);
        try
        {
            return _engine.SetSource(url) >= 0;
        }
        finally
        {
            Marshal.FreeBSTR(url);
        }
    }

    public void Play()
    {
        if (_disposed) return;
        _ = _engine.Play();
    }

    public void Pause()
    {
        if (_disposed) return;
        _ = _engine.Pause();
    }

    public bool IsPlaying => !_disposed && State != VideoPlaybackState.Failed && _engine.IsPaused() == 0 && _engine.IsEnded() == 0;

    public double Position
        => _disposed ? 0 : (IsSeekOutstanding() ? _seekTarget : Sanitize(_engine.GetCurrentTime()));

    private bool IsSeekOutstanding()
    {
        if (_seekInFlight && Stopwatch.GetTimestamp() - _seekIssuedAt >= SeekWatchdogTicks)
        {
            _seekInFlight = false;
            if (_hasPendingSeek)
            {
                IssueSeek(_pendingSeek);
            }
        }

        return _seekInFlight || _hasPendingSeek;
    }

    public void Seek(double seconds)
    {
        if (_disposed) return;
        var clamped = Duration > 0 ? Math.Clamp(seconds, 0, Duration) : Math.Max(0, seconds);
        _seekTarget = clamped;

        if (_seekInFlight && Stopwatch.GetTimestamp() - _seekIssuedAt < SeekWatchdogTicks)
        {
            _pendingSeek = clamped;
            _hasPendingSeek = true;
            return;
        }

        IssueSeek(clamped);
    }

    private void IssueSeek(double seconds)
    {
        _hasPendingSeek = false;
        _seekInFlight = true;
        _seekIssuedAt = Stopwatch.GetTimestamp();
        if (_engine.SetCurrentTime(seconds) < 0)
        {
            _seekInFlight = false;
        }
    }

    private void CompleteSeek()
    {
        _seekInFlight = false;
        if (_hasPendingSeek)
        {
            IssueSeek(_pendingSeek);
        }
    }

    private void ResetSeekState()
    {
        _seekInFlight = false;
        _hasPendingSeek = false;
        _pendingSeek = 0;
        _seekTarget = 0;
    }

    public void SetVolume(double volume)
    {
        if (_disposed) return;
        _ = _engine.SetVolume(Math.Clamp(volume, 0, 1));
    }

    public void SetMuted(bool muted)
    {
        if (_disposed) return;
        _ = _engine.SetMuted(muted ? 1 : 0);
    }

    public void SetLoop(bool loop)
    {
        if (_disposed) return;
        _ = _engine.SetLoop(loop ? 1 : 0);
    }

    public void SetRate(double rate)
    {
        if (_disposed) return;
        _ = _engine.SetPlaybackRate(Math.Clamp(rate, 0.25, 4.0));
    }

    public bool TryRenderNextFrame()
    {
        if (_disposed)
        {
            return false;
        }

        if (_frameSize.Width <= 0)
        {
            PrepareBuffers();
            if (_frameSize.Width <= 0)
            {
                ReportStall("転送先バッファを用意できていない");
                return false;
            }
        }

        var forced = _forceNextFrame;
        if (!forced)
        {
            _lastTickResult = _engine.OnVideoStreamTick(out _);
            if (_lastTickResult != 0)
            {
                ReportStall("engine が新しいフレームを出していない");
                return false;
            }
        }

        _forceNextFrame = false;
        _stallTicks = 0;

        if (_wicFramePointer == 0 || _backBuffer is null)
        {
            return false;
        }

        var destination = new MediaEngineInterop.NativeRect
        {
            Left = 0,
            Top = 0,
            Right = _frameSize.Width,
            Bottom = _frameSize.Height,
        };

        var transfer = _engine.TransferVideoFrame(_wicFramePointer, 0, destination, 0);
        if (transfer < 0 || !CopyToBackBuffer())
        {
            if (!_transferFailureLogged)
            {
                _transferFailureLogged = true;
                Logger.Log(
                    $"動画フレームを取得できませんでした: hr=0x{transfer:X8}, size={_frameSize.Width}x{_frameSize.Height}",
                    LogLevel.Warning);
            }

            return false;
        }

        (_frontBuffer, _backBuffer) = (_backBuffer, _frontBuffer);
        CurrentFrame = _frontBuffer;
        _framesRendered++;
        return true;
    }

    private bool CopyToBackBuffer()
    {
        if (_wicFrame is null || _backBuffer is null)
        {
            return false;
        }

        var stride = (uint)_backBuffer.Stride;
        unsafe
        {
            fixed (byte* buffer = _backBuffer.Pixels)
            {
                return _wicFrame.CopyPixels(0, stride, stride * (uint)_frameSize.Height, (nint)buffer) >= 0;
            }
        }
    }

    private void PrepareBuffers()
    {
        if (_disposed || _engine.HasVideo() == 0)
        {
            return;
        }

        if (_engine.GetNativeVideoSize(out var nativeWidth, out var nativeHeight) < 0
            || nativeWidth == 0
            || nativeHeight == 0)
        {
            return;
        }

        var width = MakeEven((int)Math.Min(nativeWidth, MaxFrameWidth));
        var height = MakeEven((int)Math.Round(width * (double)nativeHeight / nativeWidth));
        var size = new PixelSize(width, height);
        if (size == _frameSize && _wicFrame is not null)
        {
            return;
        }

        DisposeBuffers();

        if (_wicFactory.CreateBitmap(
                (uint)size.Width,
                (uint)size.Height,
                MediaEngineInterop.PixelFormat32bppPBGRA,
                MediaEngineInterop.WicBitmapCacheOnLoad,
                out var wicPointer) < 0
            || wicPointer == 0)
        {
            if (wicPointer != 0)
            {
                Marshal.Release(wicPointer);
            }

            return;
        }

        IWICBitmap wicBitmap;
        try
        {
            wicBitmap = ComRelease.WrapBorrowed<IWICBitmap>(wicPointer);
        }
        catch (Exception ex)
        {
            Logger.LogException("動画フレームの転送先ビットマップを準備できませんでした", ex);
            Marshal.Release(wicPointer);
            return;
        }

        _wicFrame = wicBitmap;
        _wicFramePointer = wicPointer;
        _frameSize = size;
        _frontBuffer = new VideoFrame(size);
        _backBuffer = new VideoFrame(size);
    }

    private void DisposeBuffers()
    {
        if (_wicFramePointer != 0)
        {
            Marshal.Release(_wicFramePointer);
            _wicFramePointer = 0;
        }

        ComRelease.Release(_wicFrame);
        _wicFrame = null;
        _frontBuffer = null;
        _backBuffer = null;
        CurrentFrame = null;
        _frameSize = default;
    }

    private static int MakeEven(int value) => Math.Max(2, value - (value % 2));

    private static double Sanitize(double value)
        => double.IsFinite(value) && value > 0 ? value : 0;

    private void HandleEvent(uint mediaEvent, int generation)
    {
        if (_disposed || generation != _sourceGeneration)
        {
            return;
        }

        switch (mediaEvent)
        {
            case MediaEngineInterop.EventError:
                State = VideoPlaybackState.Failed;
                break;
            case MediaEngineInterop.EventLoadedMetadata:
            case MediaEngineInterop.EventFormatChange:
                PrepareBuffers();
                Duration = Sanitize(_engine.GetDuration());
                break;
            case MediaEngineInterop.EventCanPlay:
                PrepareBuffers();
                Duration = Sanitize(_engine.GetDuration());
                State = VideoPlaybackState.Ready;
                _forceNextFrame = true;
                break;
            case MediaEngineInterop.EventSeeked:
                CompleteSeek();
                _forceNextFrame = true;
                break;
            case MediaEngineInterop.EventFirstFrameReady:
                _forceNextFrame = true;
                break;
            case MediaEngineInterop.EventDurationChange:
                Duration = Sanitize(_engine.GetDuration());
                break;
            case MediaEngineInterop.EventEnded when _engine.IsEnded() != 0:
                Ended?.Invoke(this, EventArgs.Empty);
                break;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notify.Owner = null;

        try
        {
            _ = _engine.Shutdown();
        }
        catch (Exception ex)
        {
            Logger.LogException("動画再生セッションの終了に失敗しました", ex);
        }

        DisposeBuffers();

        ComRelease.Release(_engine);
        ComRelease.Release(_wicFactory);

        if (_notifyComPointer != 0)
        {
            Marshal.Release(_notifyComPointer);
        }
    }

    private static bool EnsureMediaFoundation()
    {
        lock (MediaFoundationLock)
        {
            if (s_mediaFoundationStarted)
            {
                return true;
            }

            if (MediaEngineInterop.MFStartup(MediaEngineInterop.MfVersion, MediaEngineInterop.MfStartupLite) < 0)
            {
                return false;
            }

            s_mediaFoundationStarted = true;
            return true;
        }
    }

    [GeneratedComClass]
    internal sealed partial class EngineNotify : IMFMediaEngineNotify
    {
        public VideoPlaybackSession? Owner { get; set; }

        public int EventNotify(uint mediaEvent, nuint param1, uint param2)
        {
            var owner = Owner;
            if (owner is not null)
            {
                var generation = Volatile.Read(ref owner._sourceGeneration);
                Dispatcher.UIThread.Post(() => owner.HandleEvent(mediaEvent, generation), DispatcherPriority.Background);
            }

            return 0;
        }
    }
}

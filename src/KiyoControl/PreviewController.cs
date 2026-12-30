using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kiyo.Core;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace KiyoControl;

/// <summary>
/// Live preview of the Kiyo so changes can be judged before saving. Uses Windows.Media.Capture with a
/// frame reader, so the camera stays shared through the Windows camera service.
///
/// Camera work runs on background threads, one operation at a time, and never waits for the UI thread. That lets
/// <see cref="WhileStopped"/> block the UI thread until the video has stopped. The public state is only
/// changed on the UI thread.
/// </summary>
public sealed class PreviewController(Image target, AppSettings settings)
{
    public List<VideoMode> Modes { get; private set; } = [];
    public VideoMode? Mode { get; private set; }
    public string Status { get; private set; } = "";
    public bool Running { get; private set; }
    /// <summary>True when another app holds the camera, so this preview can't choose the format.</summary>
    public bool Shared { get; private set; }

    /// <summary>Device path of the camera the settings control, so the preview shows the same one when several Kiyos are plugged in.</summary>
    public string? CameraId { get; set; }

    /// <summary>Raised on the UI thread when modes, status or running state change.</summary>
    public event Action? StateChanged;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    // Used by one operation at a time, under the gate.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MediaCapture? _capture;
    private volatile MediaFrameReader? _reader;

    // Drawing
    private WriteableBitmap? _bitmap;
    private byte[] _buffer = [];
    private int _width, _height;
    private int _pending;

    private Task? _photo;
    private CancellationTokenSource? _photoCancel;

    public Task StartAsync() => LockedAsync(StartLockedAsync);

    public Task StopAsync() => LockedAsync(async () =>
    {
        await StopLockedAsync();
        SetStatus("");
    });

    /// <summary>Re-opens the camera, e.g. after a replug changed the formats it offers.</summary>
    public Task RestartAsync() => LockedAsync(async () =>
    {
        await StopLockedAsync();
        await StartLockedAsync();
    });

    public async Task SelectAsync(VideoMode mode)
    {
        settings.PreviewMode = mode.Stored;
        settings.Save();
        await RestartAsync();
    }

    /// <summary>
    /// Stops the video, runs <paramref name="body"/> and starts the video again, for settings the camera only accepts
    /// while it is not streaming. Returns once <paramref name="body"/> has run, so a SAVE right after includes the new
    /// setting; returns false, without running it, when the video does not stop in time. Call on the UI thread.
    /// </summary>
    public bool WhileStopped(Action body)
    {
        if (_photo is { IsCompleted: false } photo)
        {
            _photoCancel?.Cancel();
            try { if (!photo.Wait(StopTimeout)) return false; } catch (AggregateException) { }
        }
        if (!_gate.Wait(StopTimeout)) return false;
        var wasRunning = _reader is not null;
        var stop = wasRunning ? Task.Run(StopLockedAsync) : Task.CompletedTask;
        if (!stop.Wait(StopTimeout))
        {
            // Still stopping: leave the camera to it, and show the picture again after.
            stop.ContinueWith(_ => { _gate.Release(); return StartAsync(); }, TaskScheduler.Default);
            return false;
        }
        try { body(); }
        finally
        {
            _gate.Release();
            if (wasRunning) _ = StartAsync();
        }
        return true;
    }

    /// <summary>A photo with measurements, also when the preview is off. One at a time. Call on the UI thread.</summary>
    public async Task<Photo> TakePhotoAsync()
    {
        if (_photo is { IsCompleted: false }) throw new PhotoException("Another photo is being taken.");
        using var cancel = new CancellationTokenSource();
        var id = CameraId;
        var photo = Task.Run(() => KiyoCapture.TakePhotoAsync(id, cancel.Token));
        (_photo, _photoCancel) = (photo, cancel);
        try { return await photo; }
        finally { _photoCancel = null; }
    }

    private Task LockedAsync(Func<Task> work) => Task.Run(async () =>
    {
        await _gate.WaitAsync();
        try { await work(); }
        finally { _gate.Release(); }
    });

    /// <summary>Changes the public state on the UI thread, in order, without waiting for it.</summary>
    private void Publish(Action change) => target.Dispatcher.BeginInvoke(() =>
    {
        change();
        StateChanged?.Invoke();
    });

    private async Task StartLockedAsync()
    {
        if (_reader is not null) return;
        SetStatus("Starting preview…");
        try
        {
            if (await KiyoCapture.FindAsync(CameraId) is not { } group)
            {
                SetStatus("Camera not found");
                return;
            }

            // Exclusive control lets the preview pick its format; when another app has it, share read-only.
            _capture = await KiyoCapture.OpenAsync(group, MediaCaptureSharingMode.ExclusiveControl);
            var shared = _capture is null;
            _capture ??= await KiyoCapture.OpenAsync(group, MediaCaptureSharingMode.SharedReadOnly);
            if (_capture is null)
            {
                SetStatus("The camera is in use by another app that does not share it.");
                return;
            }

            if (KiyoCapture.ColorSource(_capture) is not { } source)
            {
                await StopLockedAsync();
                SetStatus("The camera offers no color stream.");
                return;
            }

            var formats = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.FrameRate.Denominator > 0)
                .ToList();
            var modes = VideoMode.Options(formats.Select(f => ((int)f.VideoFormat.Width, (int)f.VideoFormat.Height,
                (double)f.FrameRate.Numerator / f.FrameRate.Denominator)));

            if (!shared && VideoMode.Preferred(modes, VideoMode.Parse(settings.PreviewMode)) is VideoMode wanted)
            {
                var format = formats
                    .Where(f => Matches(f, wanted))
                    .OrderBy(f => SubtypeRank(f.Subtype))
                    .FirstOrDefault();
                if (format is not null) await source.SetFormatAsync(format);
            }
            var current = source.CurrentFormat;
            VideoMode? mode = current?.VideoFormat is { } vf && current.FrameRate.Denominator > 0
                ? new VideoMode((int)vf.Width, (int)vf.Height, (int)Math.Round((double)current.FrameRate.Numerator / current.FrameRate.Denominator))
                : null;

            var reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnFrameArrived;
            _reader = reader;
            var started = await reader.StartAsync();
            if (started != MediaFrameReaderStartStatus.Success)
            {
                await StopLockedAsync();
                SetStatus(started == MediaFrameReaderStartStatus.ExclusiveControlNotAvailable
                    ? "The camera is in use by another app." : $"Preview could not start ({started}).");
                return;
            }
            Publish(() =>
            {
                (Modes, Mode, Shared, Running, Status) = (modes, mode, shared, true, "");
            });
        }
        catch (UnauthorizedAccessException)
        {
            await StopLockedAsync();
            SetStatus(KiyoCapture.AccessOff);
        }
        catch (Exception e)
        {
            await StopLockedAsync();
            SetStatus($"Preview failed: {e.Message}");
        }
    }

    private static bool Matches(MediaFrameFormat f, VideoMode m) =>
        f.VideoFormat.Width == m.Width && f.VideoFormat.Height == m.Height &&
        (int)Math.Round((double)f.FrameRate.Numerator / f.FrameRate.Denominator) == m.Fps;

    /// <summary>Uncompressed formats convert to BGRA cheaply; MJPG needs a decode.</summary>
    private static int SubtypeRank(string subtype) => subtype.ToUpperInvariant() switch
    {
        "NV12" => 0,
        "YUY2" => 1,
        "MJPG" => 2,
        _ => 3,
    };

    private async Task StopLockedAsync()
    {
        var reader = _reader;
        _reader = null;
        if (reader is not null)
        {
            reader.FrameArrived -= OnFrameArrived;
            try { await reader.StopAsync(); } catch (Exception) { }
            reader.Dispose();
        }
        _capture?.Dispose();
        _capture = null;
        Publish(() =>
        {
            Mode = null;
            Running = false;
            // Free the last frame (a 4K frame is 33 MB) while the preview is off or the app sits in the tray.
            _bitmap = null;
            target.Source = null;
        });
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        // Drop frames while the UI is still drawing the previous one.
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return;
        var handed = false;
        try
        {
            if (!KiyoCapture.TryRead(sender, ref _buffer, out var w, out var h)) return;
            handed = true;
            target.Dispatcher.BeginInvoke(() =>
            {
                try { Draw(w, h); }
                finally { Volatile.Write(ref _pending, 0); }
            });
        }
        catch (Exception) { }
        finally
        {
            if (!handed) Volatile.Write(ref _pending, 0);
        }
    }

    private void Draw(int w, int h)
    {
        if (_reader is null) return;
        if (_bitmap is null || _width != w || _height != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            _width = w;
            _height = h;
        }
        // Starting the preview clears the image while "Starting preview…" shows, so attach it again
        // even when the frame size is unchanged (e.g. reopening the window from the tray).
        if (!ReferenceEquals(target.Source, _bitmap)) target.Source = _bitmap;
        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), _buffer, w * 4, 0);
    }

    private void SetStatus(string status) => Publish(() =>
    {
        Status = status;
        if (status.Length > 0 && !Running) target.Source = null;
    });
}

using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kiyo.Core;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using BitmapEncoder = System.Windows.Media.Imaging.BitmapEncoder;
using BitmapFrame = System.Windows.Media.Imaging.BitmapFrame;

namespace KiyoControl;

/// <summary>Opening the Kiyo's video through Windows.Media.Capture, for the preview and for photos.</summary>
internal static class KiyoCapture
{
    public const string AccessOff =
        "Camera access is off. Turn on Settings › Privacy & security › Camera › Let desktop apps access your camera.";

    /// <summary>The camera with this device path; otherwise the first supported Kiyo.</summary>
    public static async Task<MediaFrameSourceGroup?> FindAsync(string? cameraId)
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync();
        static IEnumerable<string> Ids(MediaFrameSourceGroup g) => g.SourceInfos.Select(i => i.DeviceInformation?.Id ?? "");
        return groups.FirstOrDefault(g => Ids(g).Any(id => CameraDiscovery.SameDevice(id, cameraId)))
               ?? groups.FirstOrDefault(g => Ids(g).Any(id =>
                   KiyoDevice.All.Any(d => id.Contains(d.UsbIdFragment, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>Opens the camera, or returns null when it can't be opened this way. Throws when camera access is off.</summary>
    public static async Task<MediaCapture?> OpenAsync(MediaFrameSourceGroup group, MediaCaptureSharingMode mode)
    {
        var capture = new MediaCapture();
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                SharingMode = mode,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video,
            });
            return capture;
        }
        catch (UnauthorizedAccessException)
        {
            capture.Dispose();
            throw;
        }
        catch (Exception)
        {
            capture.Dispose();
            return null;
        }
    }

    public static MediaFrameSource? ColorSource(MediaCapture capture) => capture.FrameSources.Values
        .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
        .OrderBy(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1)
        .FirstOrDefault();

    /// <summary>Copies the latest frame as BGRA into <paramref name="buffer"/>, resizing it when needed. False if there is none.</summary>
    public static bool TryRead(MediaFrameReader reader, ref byte[] buffer, out int width, out int height)
    {
        width = height = 0;
        using var frame = reader.TryAcquireLatestFrame();
        using var input = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (input is null) return false;
        using var converted = input.BitmapPixelFormat == BitmapPixelFormat.Bgra8
            ? null : SoftwareBitmap.Convert(input, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        var bitmap = converted ?? input;
        (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
        if (buffer.Length != width * height * 4) buffer = new byte[width * height * 4];
        bitmap.CopyToBuffer(buffer.AsBuffer());
        return true;
    }

    /// <summary>
    /// Takes one photo, and measures a second of video, with its own capture, so it also works with the window closed
    /// or the preview off. Shares the camera, so it leaves the preview and other apps alone.
    /// </summary>
    public static async Task<Photo> TakePhotoAsync(string? cameraId, CancellationToken cancel)
    {
        MediaCapture? capture = null;
        MediaFrameReader? reader = null;
        var done = new TaskCompletionSource<Photo>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var group = await FindAsync(cameraId) ?? throw new PhotoException("Kiyo not found.");
            capture = await OpenAsync(group, MediaCaptureSharingMode.SharedReadOnly) ?? throw new PhotoException("Could not open the camera.");
            var source = ColorSource(capture) ?? throw new PhotoException("The camera offers no color stream.");
            reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

            var stats = new VideoStats();
            var buffer = Array.Empty<byte>();
            var clock = new System.Diagnostics.Stopwatch();
            var busy = 0;
            reader.FrameArrived += (sender, _) =>
            {
                if (done.Task.IsCompleted || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
                try
                {
                    if (!TryRead(sender, ref buffer, out var width, out var height)) return;
                    clock.Start();
                    // Auto exposure needs a moment to settle after the stream starts or a setting changes.
                    if (clock.Elapsed.TotalSeconds < 2) return;
                    stats.Add(VideoStats.Sample(buffer, width, height));
                    if (stats.Frames >= 24 && clock.Elapsed.TotalSeconds >= 3) done.TrySetResult(new Photo(Jpeg(buffer, width, height), stats));
                }
                catch (Exception e) { done.TrySetException(new PhotoException(e.Message)); }
                finally { Volatile.Write(ref busy, 0); }
            };
            if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success)
                throw new PhotoException("The camera is in use by an app that does not share it.");
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(15), cancel);
        }
        catch (UnauthorizedAccessException) { throw new PhotoException(AccessOff); }
        catch (TimeoutException) { throw new PhotoException("The camera sent no picture. Another app may be blocking it."); }
        catch (OperationCanceledException) { throw new PhotoException("A setting that restarts the video was changed meanwhile. Try again."); }
        catch (Exception e) when (e is not PhotoException) { throw new PhotoException(e.Message); }
        finally
        {
            if (reader is not null)
            {
                try { await reader.StopAsync(); } catch (Exception) { }
                reader.Dispose();
            }
            capture?.Dispose();
        }
    }

    private static byte[] Jpeg(byte[] bgra, int width, int height)
    {
        BitmapSource picture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgra, width * 4);
        var scale = Math.Min(1, 1280.0 / width);
        if (scale < 1) picture = new TransformedBitmap(picture, new ScaleTransform(scale, scale));
        BitmapEncoder encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}

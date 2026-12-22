using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace PcAgent;

public sealed class CameraService : IDisposable
{
    private readonly object _lock = new();
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private Func<ushort, ushort, byte[], Task>? _onFrame;
    private long _lastFrameTick;
    private int _encoding;
    private bool _running;

    public bool IsRunning => _running;
    public string CameraName { get; private set; } = "";

    public async Task<(bool Ok, string? Error)> StartAsync(Func<ushort, ushort, byte[], Task> onFrame)
    {
        if (_running) return (true, null);

        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            var dev = devices.FirstOrDefault();
            if (dev is null)
                return (false, "No webcam found on PC.");

            CameraName = dev.Name;
            _onFrame = onFrame;

            var capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = dev.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            });

            var colorSource = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                ?? capture.FrameSources.Values.FirstOrDefault();

            if (colorSource is null)
            {
                capture.Dispose();
                return (false, "No camera video stream available.");
            }

            var reader = await capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8);
            reader.FrameArrived += OnFrameArrived;

            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                reader.Dispose();
                capture.Dispose();
                return (false, $"Camera start failed: {status}");
            }

            lock (_lock)
            {
                _capture = capture;
                _reader = reader;
                _running = true;
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (!_running) return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFrameTick) < 85) return; // ~12 fps cap
        if (Interlocked.CompareExchange(ref _encoding, 1, 0) != 0) return;

        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (sb is null) return;

            Interlocked.Exchange(ref _lastFrameTick, now);

            using var bgra = sb.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && sb.BitmapAlphaMode == BitmapAlphaMode.Ignore
                ? sb
                : SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);

            var outW = (uint)Math.Min(640, bgra.PixelWidth);
            var outH = (uint)Math.Max(2, (int)Math.Round(bgra.PixelHeight * (outW / (double)bgra.PixelWidth)) & ~1);

            using var ras = new InMemoryRandomAccessStream();
            var propSet = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.65f, Windows.Foundation.PropertyType.Single) }
            };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, propSet);
            encoder.SetSoftwareBitmap(bgra);
            if (outW < bgra.PixelWidth)
            {
                encoder.BitmapTransform.ScaledWidth = outW;
                encoder.BitmapTransform.ScaledHeight = outH;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
            }
            await encoder.FlushAsync();

            var len = (int)ras.Size;
            var buf = new byte[len];
            ras.Seek(0);
            await ras.ReadAsync(buf.AsBuffer(), (uint)len, InputStreamOptions.None);

            var cb = _onFrame;
            if (cb is not null && _running)
            {
                await cb((ushort)outW, (ushort)outH, buf);
            }
        }
        catch
        {
            // Ignore transient frame errors on stop
        }
        finally
        {
            Interlocked.Exchange(ref _encoding, 0);
        }
    }

    public async Task StopAsync()
    {
        _running = false;
        MediaFrameReader? reader;
        MediaCapture? capture;
        lock (_lock)
        {
            reader = _reader;
            capture = _capture;
            _reader = null;
            _capture = null;
        }

        if (reader is not null)
        {
            try
            {
                reader.FrameArrived -= OnFrameArrived;
                await reader.StopAsync();
            }
            catch { }
            reader.Dispose();
        }
        capture?.Dispose();
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }
}

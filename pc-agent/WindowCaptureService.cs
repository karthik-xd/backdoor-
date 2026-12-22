using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace PcAgent;

public sealed class WindowCaptureService
{
    private const uint PwRenderFullContent = 0x00000002;
    private const int DwmwaExtendedFrameBounds = 9;

    private static readonly HashSet<string> DesktopShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW"
    };

    private static readonly HashSet<string> HiddenShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "LockApp"
    };

    private readonly ImageCodecInfo? _jpegCodec = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private System.Drawing.Rectangle _lastCapturedRect;
    public System.Drawing.Rectangle LastCapturedRect => _lastCapturedRect;

    private ulong _lastFrameHash;

    public ForegroundWindowInfo? GetForegroundInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return null;

        var className = GetWindowClass(hwnd);
        if (DesktopShellClasses.Contains(className))
            return new ForegroundWindowInfo(hwnd, "explorer", "Desktop", className, Rectangle.Empty, IsDesktopShell: true, IsFullscreen: false);

        GetWindowThreadProcessId(hwnd, out var pid);
        var processName = "";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch { }

        if (HiddenShellProcesses.Contains(processName))
            return new ForegroundWindowInfo(hwnd, processName, "Shell", className, Rectangle.Empty, IsDesktopShell: true, IsFullscreen: false);

        var title = GetWindowTitle(hwnd);
        var rect = GetAccurateRect(hwnd);
        if (rect.Width < 40 || rect.Height < 30)
            return null;

        var monitorRect = GetMonitorRect(hwnd);
        var isFullscreen = monitorRect.Width > 0 && rect.Width >= monitorRect.Width - 4 && rect.Height >= monitorRect.Height - 4;
        return new ForegroundWindowInfo(hwnd, processName, title, className, rect, IsDesktopShell: false, isFullscreen, monitorRect);
    }

    public CaptureOutput CaptureWindow(
        ForegroundWindowInfo info,
        int maxWidth,
        int quality,
        bool forceSend)
    {
        if (info.IsDesktopShell || info.Rect.Width <= 0 || info.Rect.Height <= 0)
            return CaptureOutput.Idle("desktop_hidden");

        var canvasRect = info.MonitorRect is { Width: > 0, Height: > 0 } ? info.MonitorRect : info.Rect;
        _lastCapturedRect = canvasRect;

        using var raw = new Bitmap(canvasRect.Width, canvasRect.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(raw))
        {
            g.Clear(Color.Black);

            var hdc = g.GetHdc();
            var screenDc = GetDC(IntPtr.Zero);
            var winCaptured = false;
            try
            {
                // 1. Fast BitBlt of active window region (3ms, includes Chromium/DirectX/games, zero wallpaper around small windows)
                winCaptured = BitBlt(
                    hdc,
                    info.Rect.Left - canvasRect.Left,
                    info.Rect.Top - canvasRect.Top,
                    info.Rect.Width,
                    info.Rect.Height,
                    screenDc,
                    info.Rect.Left,
                    info.Rect.Top,
                    0x00CC0020 /* SRCCOPY */);

                if (!info.IsFullscreen)
                {
                    // 2. Always draw Taskbar
                    DrawWindowRegion(hdc, screenDc, FindWindow("Shell_TrayWnd", null), canvasRect);

                    // 3. Draw any visible context/popup menus or taskbar previews on top
                    DrawPopupMenus(hdc, screenDc, canvasRect);
                }
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                g.ReleaseHdc(hdc);
            }

            if (!winCaptured)
                return CaptureOutput.Idle("capture_failed");
        }

        var (outW, outH) = ComputeScaledSize(raw.Width, raw.Height, maxWidth);
        Bitmap? ownedScaled = null;
        try
        {
            var target = (outW == raw.Width && outH == raw.Height)
                ? raw
                : (ownedScaled = ScaleBitmap(raw, outW, outH));

            var hash = ComputeSampleHash(target);
            if (!forceSend && hash == _lastFrameHash)
                return CaptureOutput.Unchanged();

            _lastFrameHash = hash;

            var jpegBytes = EncodeJpeg(target, Math.Clamp(quality, 20, 95));
            return new CaptureOutput(CaptureStatus.Frame, null, (ushort)outW, (ushort)outH, jpegBytes);
        }
        finally
        {
            ownedScaled?.Dispose();
        }
    }

    private static bool IsMostlyBlack(Bitmap bmp)
    {
        var stepX = Math.Max(1, bmp.Width / 8);
        var stepY = Math.Max(1, bmp.Height / 8);
        for (var y = stepY / 2; y < bmp.Height; y += stepY)
        {
            for (var x = stepX / 2; x < bmp.Width; x += stepX)
            {
                var p = bmp.GetPixel(x, y);
                if (p.R > 4 || p.G > 4 || p.B > 4)
                    return false;
            }
        }
        return true;
    }

    public void ResetHash() => _lastFrameHash = 0;

    private static (int W, int H) ComputeScaledSize(int srcW, int srcH, int maxWidth)
    {
        if (maxWidth <= 0 || srcW <= maxWidth)
            return (srcW, srcH);

        var ratio = (double)maxWidth / srcW;
        var w = Math.Max(2, (int)Math.Round(srcW * ratio) & ~1);
        var h = Math.Max(2, (int)Math.Round(srcH * ratio) & ~1);
        return (w, h);
    }

    private static Bitmap ScaleBitmap(Bitmap src, int width, int height)
    {
        var dest = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dest);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.SmoothingMode = SmoothingMode.HighSpeed;
        g.DrawImage(src, 0, 0, width, height);
        return dest;
    }

    private byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        using var ms = new MemoryStream();
        if (_jpegCodec is not null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            bmp.Save(ms, _jpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }

    private static ulong ComputeSampleHash(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offset;

            var rowBytes = bmp.Width * 3;
            var buf = new byte[rowBytes];
            var stepY = Math.Max(1, bmp.Height / 48);
            var stepX = Math.Max(3, (rowBytes / 64) / 3 * 3);

            for (var y = 0; y < bmp.Height; y += stepY)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, 0, rowBytes);
                for (var x = 0; x + 2 < rowBytes; x += stepX)
                {
                    hash = (hash ^ buf[x]) * prime;
                    hash = (hash ^ buf[x + 1]) * prime;
                    hash = (hash ^ buf[x + 2]) * prime;
                }
            }
            return hash;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static Rectangle GetAccurateRect(IntPtr hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
        {
            return Rectangle.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
        }
        GetWindowRect(hwnd, out var rect);
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static Rectangle GetMonitorRect(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor == IntPtr.Zero) return Rectangle.Empty;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi)) return Rectangle.Empty;
        return Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
    }

    private static readonly HashSet<string> PopupClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768",
        "TaskListThumbnailWnd",
        "Xaml_WindowedPopupClass",
        "Shell_InputSwitchTopLevelWindow",
        "Windows.UI.Core.CoreWindow",
        "DropDown"
    };

    private static void DrawWindowRegion(IntPtr dstHdc, IntPtr screenDc, IntPtr hwnd, Rectangle canvasRect)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return;
        var rect = GetAccurateRect(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0 || !rect.IntersectsWith(canvasRect)) return;

        BitBlt(
            dstHdc,
            rect.Left - canvasRect.Left,
            rect.Top - canvasRect.Top,
            rect.Width,
            rect.Height,
            screenDc,
            rect.Left,
            rect.Top,
            0x00CC0020 /* SRCCOPY */);
    }

    private static void DrawPopupMenus(IntPtr dstHdc, IntPtr screenDc, Rectangle canvasRect)
    {
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = GetWindowClass(hwnd);
            if (PopupClasses.Contains(cls))
            {
                DrawWindowRegion(dstHdc, screenDc, hwnd, canvasRect);
            }
            return true;
        }, IntPtr.Zero);
    }

    private static string GetWindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
}

public sealed record ForegroundWindowInfo(
    IntPtr Hwnd,
    string ProcessName,
    string Title,
    string ClassName,
    Rectangle Rect,
    bool IsDesktopShell,
    bool IsFullscreen,
    Rectangle MonitorRect = default);

public enum CaptureStatus { Idle, Unchanged, Frame }

public sealed record CaptureOutput(
    CaptureStatus Status,
    string? Reason,
    ushort Width,
    ushort Height,
    byte[] JpegBytes)
{
    public static CaptureOutput Idle(string reason) => new(CaptureStatus.Idle, reason, 0, 0, []);
    public static CaptureOutput Unchanged() => new(CaptureStatus.Unchanged, null, 0, 0, []);
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcAgent;

public sealed class AppControlService
{
    private readonly AgentConfig _config;
    private readonly HashSet<string> _autoStreamProcesses = new(StringComparer.OrdinalIgnoreCase);

    public AppControlService(AgentConfig config)
    {
        _config = config;
        foreach (var app in config.Apps.Where(a => a.AutoStream && !string.IsNullOrWhiteSpace(a.ProcessName)))
        {
            _autoStreamProcesses.Add(app.ProcessName);
        }
    }

    public bool ShouldAutoStream(ForegroundWindowInfo info)
    {
        if (info.IsDesktopShell) return false;
        if (info.IsFullscreen) return true;
        if (!_config.Stream.OnlyStreamAllowedAppsOrGames) return true;
        return _autoStreamProcesses.Contains(info.ProcessName);
    }

    public bool LaunchApp(string appId, out bool autoStream)
    {
        autoStream = false;
        var app = _config.Apps.FirstOrDefault(a => a.Id.Equals(appId, StringComparison.OrdinalIgnoreCase));
        if (app is null) return false;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = app.Executable,
                Arguments = app.Arguments,
                UseShellExecute = true
            });
            if (app.AutoStream && !string.IsNullOrWhiteSpace(app.ProcessName))
            {
                _autoStreamProcesses.Add(app.ProcessName);
                autoStream = true;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RunMacro(string macroId)
    {
        var macro = _config.Macros.FirstOrDefault(m => m.Id.Equals(macroId, StringComparison.OrdinalIgnoreCase));
        if (macro is null) return false;

        foreach (var step in macro.Steps)
        {
            Win32InputService.HandleKey(step.VkCode, step.Ctrl, step.Alt, step.Shift, step.Win, "press", null);
        }
        return true;
    }

    private static readonly HashSet<string> IgnoreRememberProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PcAgent", "SearchHost", "SearchApp", "StartMenuExperienceHost",
        "ShellExperienceHost", "TextInputHost", "LockApp", "ApplicationFrameHost",
        "AWCCOverlay", "explorer"
    };

    public bool RememberOpenedApps(List<OpenWindowEntry> open, string configPath)
    {
        var added = false;
        foreach (var win in open)
        {
            if (string.IsNullOrWhiteSpace(win.ExePath) || IgnoreRememberProcesses.Contains(win.ProcessName))
                continue;

            var exists = _config.Apps.Any(a =>
                a.Executable.Equals(win.ExePath, StringComparison.OrdinalIgnoreCase) ||
                a.ProcessName.Equals(win.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (exists) continue;

            var id = $"app-{Guid.NewGuid().ToString("N")[..6]}";
            var display = char.ToUpperInvariant(win.ProcessName[0]) + win.ProcessName[1..];
            _config.Apps.Add(new AppEntry(id, display, win.ExePath, "", win.ProcessName, true));
            _autoStreamProcesses.Add(win.ProcessName);
            added = true;
        }

        if (added) _config.Save(configPath);
        return added;
    }

    public bool UnpinApp(string appId, string configPath)
    {
        var removed = _config.Apps.RemoveAll(a => a.Id.Equals(appId, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            _config.Save(configPath);
            return true;
        }
        return false;
    }

    public bool PinApp(string name, string exePath, string processName, string configPath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        var cleanName = string.IsNullOrWhiteSpace(name) ? processName : name;
        var id = $"app-{Guid.NewGuid().ToString("N")[..6]}";
        if (_config.Apps.Any(a => a.Executable.Equals(exePath, StringComparison.OrdinalIgnoreCase)))
            return false;

        _config.Apps.Add(new AppEntry(id, cleanName, exePath, "", processName, true));
        _config.Save(configPath);
        return true;
    }

    public List<OpenWindowEntry> GetOpenWindows()
    {
        var fg = GetForegroundWindow();
        var list = new List<OpenWindowEntry>();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            if ((exStyle & WsExToolWindow) != 0) return true;

            if (DwmGetWindowAttributeInt(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var sb = new StringBuilder(256);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0) return true;
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            var clsSb = new StringBuilder(128);
            GetClassName(hwnd, clsSb, clsSb.Capacity);
            var cls = clsSb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
                return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            var procName = "";
            var exePath = "";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
                try { exePath = proc.MainModule?.FileName ?? ""; } catch { }
            }
            catch { }

            if (string.IsNullOrEmpty(procName) || procName is "TextInputHost" or "ApplicationFrameHost" && title == "")
                return true;

            list.Add(new OpenWindowEntry(
                Hwnd: hwnd.ToInt64(),
                ProcessName: procName,
                Title: title,
                ExePath: exePath,
                Active: hwnd == fg,
                Minimized: IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);

        list.Sort((a, b) =>
        {
            var act = b.Active.CompareTo(a.Active);
            return act != 0 ? act : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
        });
        return list;
    }

    public static bool FocusWindow(long hwndVal)
    {
        var hwnd = new IntPtr(hwndVal);
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }
        else
        {
            ShowWindow(hwnd, SwShow);
        }

        var fg = GetForegroundWindow();
        var fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        var curThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(hwnd, out _);

        var attachedFg = false;
        var attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attachedFg = AttachThreadInput(curThread, fgThread, true);
            if (targetThread != 0 && targetThread != curThread)
                attachedTarget = AttachThreadInput(curThread, targetThread, true);

            BringWindowToTop(hwnd);
            return SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) AttachThreadInput(curThread, fgThread, false);
        }
    }

    public static bool CloseWindow(long hwndVal)
    {
        var hwnd = new IntPtr(hwndVal);
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

        SendNotifyMessage(hwnd, WmSysCommand, new IntPtr(ScClose), IntPtr.Zero);
        PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                proc.CloseMainWindow();
            }
        }
        catch { }

        return true;
    }

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const int DwmwaCloaked = 14;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint WmClose = 0x0010;
    private const uint WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SendNotifyMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public List<AppContextAction> GetContextActions(string processName)
    {
        return processName.ToLowerInvariant() switch
        {
            "chrome" or "msedge" or "firefox" =>
            [
                new("New Tab", 0x54, Ctrl: true),
                new("Close Tab", 0x57, Ctrl: true),
                new("Reopen Tab", 0x54, Ctrl: true, Shift: true),
                new("Next Tab", 0x09, Ctrl: true),
                new("Back", 0x25, Alt: true),
                new("Refresh", 0x74)
            ],
            "vlc" or "mpv" or "wmplayer" =>
            [
                new("Play / Pause", 0x20),
                new("Fullscreen", 0x46),
                new("Back 10s", 0x25),
                new("Forward 10s", 0x27),
                new("Mute", 0x4D)
            ],
            "spotify" =>
            [
                new("Play / Pause", 0x20),
                new("Next Track", 0x27, Ctrl: true),
                new("Prev Track", 0x25, Ctrl: true),
                new("Vol Up", 0x26, Ctrl: true),
                new("Vol Down", 0x28, Ctrl: true)
            ],
            "explorer" =>
            [
                new("New Folder", 0x4E, Ctrl: true, Shift: true),
                new("Back", 0x25, Alt: true),
                new("Up", 0x26, Alt: true),
                new("Address Bar", 0x4C, Ctrl: true)
            ],
            _ =>
            [
                new("Enter", 0x0D),
                new("Esc", 0x1B),
                new("Fullscreen", 0x7A),
                new("Switch App", 0x09, Alt: true),
                new("Close", 0x73, Alt: true)
            ]
        };
    }
}

public sealed record OpenWindowEntry(
    long Hwnd,
    string ProcessName,
    string Title,
    string ExePath,
    bool Active,
    bool Minimized);

public sealed record AppContextAction(
    string Label,
    ushort VkCode,
    bool Ctrl = false,
    bool Alt = false,
    bool Shift = false,
    bool Win = false);

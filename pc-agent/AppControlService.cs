using System.Diagnostics;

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

public sealed record AppContextAction(
    string Label,
    ushort VkCode,
    bool Ctrl = false,
    bool Alt = false,
    bool Shift = false,
    bool Win = false);

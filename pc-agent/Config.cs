using System.Text.Json;

namespace PcAgent;

public sealed class AgentConfig
{
    public string DeviceId { get; set; } = $"pc-{Guid.NewGuid().ToString("N")[..8]}";
    public string DeviceName { get; set; } = Environment.MachineName;
    public string RelayUrl { get; set; } = "ws://localhost:8080/ws";
    public bool AutoInternetTunnel { get; set; } = false;
    public string PcIdentityPrivatePkcs8 { get; set; } = "";
    public string PcIdentityPublicSpki { get; set; } = "";

    public AgentPermissions Permissions { get; set; } = new();
    public StreamSettings Stream { get; set; } = new();
    public List<PairedPhone> PairedPhones { get; set; } = [];
    public List<AppEntry> Apps { get; set; } = DefaultApps();
    public List<MacroEntry> Macros { get; set; } = DefaultMacros();

    public static string DefaultConfigPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcRemoteControl");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "config.json");
    }

    public static AgentConfig LoadOrCreate(string path)
    {
        AgentConfig config;
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            config = JsonSerializer.Deserialize<AgentConfig>(json, JsonOptions) ?? new AgentConfig();
        }
        else
        {
            config = new AgentConfig();
        }

        CryptoService.EnsureIdentityKeys(config);
        config.Save(path);
        return config;
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static List<AppEntry> DefaultApps() =>
    [
        new("notepad", "Notepad", "notepad.exe", "", "notepad", false),
        new("calc", "Calculator", "calc.exe", "", "CalculatorApp", false),
        new("explorer", "File Explorer", "explorer.exe", "", "explorer", false),
        new("edge", "Microsoft Edge", "msedge.exe", "", "msedge", true),
        new("chrome", "Google Chrome", "chrome.exe", "", "chrome", true),
        new("steam", "Steam", "steam://open/main", "", "steam", true),
        new("vlc", "VLC Media Player", "vlc.exe", "", "vlc", true)
    ];

    private static List<MacroEntry> DefaultMacros() =>
    [
        new("alt_tab", "Switch Window", [new MacroStep(0x09, Alt: true)]),
        new("close_win", "Close Window", [new MacroStep(0x73, Alt: true)]),
        new("fullscreen", "Toggle Fullscreen (F11)", [new MacroStep(0x7A)]),
        new("task_mgr", "Task Manager", [new MacroStep(0x1B, Ctrl: true, Shift: true)]),
        new("screenshot", "Snipping Tool", [new MacroStep(0x53, Win: true, Shift: true)])
    ];
}

public sealed class AgentPermissions
{
    public bool Input { get; set; } = true;
    public bool ScreenView { get; set; } = true;
    public bool PowerControl { get; set; } = true;
    public bool AppLauncher { get; set; } = true;
    public bool Camera { get; set; } = true;
    public bool Terminal { get; set; } = true;
    public bool FileExplorer { get; set; } = true;
}

public sealed class StreamSettings
{
    public int MaxWidth { get; set; } = 1280;
    public int MaxFps { get; set; } = 30;
    public int Quality { get; set; } = 60;
    public bool SkipDesktopWallpaper { get; set; } = true;
    public bool OnlyStreamAllowedAppsOrGames { get; set; } = false;
}

public sealed class PairedPhone
{
    public string PhoneId { get; set; } = "";
    public string Name { get; set; } = "";
    public string IdentityPublicSpki { get; set; } = "";
    public DateTime PairedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record AppEntry(
    string Id,
    string Name,
    string Executable,
    string Arguments,
    string ProcessName,
    bool AutoStream);

public sealed record MacroStep(
    ushort VkCode,
    bool Ctrl = false,
    bool Alt = false,
    bool Shift = false,
    bool Win = false);

public sealed record MacroEntry(string Id, string Name, List<MacroStep> Steps);

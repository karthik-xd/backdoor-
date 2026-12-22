using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using QRCoder;

namespace PcAgent;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    private static async Task<int> Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
        var configPath = AgentConfig.DefaultConfigPath();
        var config = AgentConfig.LoadOrCreate(configPath);
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "gui";

        if (cmd is "run" or "gui")
        {
            RedirectLogsToFile();
            using var mutex = new Mutex(true, @"Local\PcRemoteAgentSingleton", out var isNew);
            if (!isNew)
            {
                if (cmd == "gui")
                {
                    try
                    {
                        using var showEv = EventWaitHandle.OpenExisting(TrayGuiHost.ShowGuiEventName);
                        showEv.Set();
                    }
                    catch { }
                }
                return 0;
            }

            TrayGuiHost.Run(
                config,
                configPath,
                startWindowVisible: cmd == "gui",
                isStartupEnabled: IsStartupEnabled,
                setStartupEnabled: enabled => { if (enabled) EnableStartup(); else DisableStartup(); });
            return 0;
        }
        else
        {
            if (!AttachConsole(-1)) AllocConsole();
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        switch (cmd)
        {
            case "run":
            {
                return 0;
            }
            case "pair":
            {
                var pin = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
                var payload = JsonSerializer.Serialize(new
                {
                    relayUrl = config.RelayUrl,
                    deviceId = config.DeviceId,
                    deviceName = config.DeviceName,
                    pin,
                    pcIdentityPub = config.PcIdentityPublicSpki
                });

                Console.WriteLine("=== Pair Android Phone ===");
                Console.WriteLine($"Relay URL : {config.RelayUrl}");
                Console.WriteLine($"Device ID : {config.DeviceId}");
                Console.WriteLine($"PIN       : {pin}");
                Console.WriteLine();
                OpenQrImage(payload, config.RelayUrl, config.DeviceId, pin);
                Console.WriteLine();
                Console.WriteLine("Or enter manually in phone app -> Relay URL + Device ID + 6-digit PIN.");
                Console.WriteLine();
                Console.WriteLine("Waiting up to 3 minutes for phone request...");

                var client = new RelayClient(config, configPath);
                var ok = await client.PairOnceAsync(pin, cts.Token);
                if (ok && !cts.IsCancellationRequested)
                {
                    Console.Write("Auto-start PC Agent on Windows login? [Y/n]: ");
                    var startupAns = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(startupAns) || startupAns is "y" or "yes")
                    {
                        EnableStartup();
                    }
                    Console.WriteLine("[pair] Switching PC Agent to background...");
                    RedirectLogsToFile();
                    FreeConsole();
                    await client.RunAsync(cts.Token);
                }
                return ok ? 0 : 1;
            }
            case "test-capture":
            {
                var wc = new WindowCaptureService();
                var fg = wc.GetForegroundInfo();
                if (fg is null)
                {
                    Console.WriteLine("No foreground window.");
                    return 1;
                }
                Console.WriteLine($"FG: proc={fg.ProcessName} class={fg.ClassName} rect={fg.Rect} shell={fg.IsDesktopShell} fs={fg.IsFullscreen}");
                var cap = wc.CaptureWindow(fg, config.Stream.MaxWidth, config.Stream.Quality, true);
                Console.WriteLine($"Capture: status={cap.Status} reason={cap.Reason} {cap.Width}x{cap.Height} bytes={cap.JpegBytes.Length}");
                return 0;
            }
            case "devices":
            {
                if (config.PairedPhones.Count == 0)
                {
                    Console.WriteLine("No paired phones. Run: PcAgent pair");
                    return 0;
                }
                foreach (var p in config.PairedPhones)
                {
                    Console.WriteLine($"{p.PhoneId} | {p.Name} | paired {p.PairedAtUtc:u}");
                }
                return 0;
            }
            case "revoke":
            {
                if (args.Length < 2)
                {
                    Console.WriteLine("Usage: PcAgent revoke <phoneId>");
                    return 1;
                }
                var removed = config.PairedPhones.RemoveAll(p => p.PhoneId == args[1]);
                config.Save(configPath);
                Console.WriteLine($"Removed {removed} phone(s).");
                return 0;
            }
            case "set-relay":
            {
                if (args.Length < 2)
                {
                    Console.WriteLine("Usage: PcAgent set-relay <ws://...|wss://...>");
                    return 1;
                }
                var url = args[1].Trim().TrimEnd('/');
                if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    url = "wss://" + url["https://".Length..];
                else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    url = "ws://" + url["http://".Length..];
                else if (!url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                         !url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                    url = "wss://" + url;
                if (!url.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
                    url += "/ws";
                config.RelayUrl = url;
                config.Save(configPath);
                Console.WriteLine($"Relay URL updated to: {config.RelayUrl}");
                return 0;
            }
            case "enable-startup":
            {
                EnableStartup();
                return 0;
            }
            case "disable-startup":
            {
                DisableStartup();
                return 0;
            }
            case "startup-status":
            {
                Console.WriteLine($"Startup enabled: {IsStartupEnabled()}");
                return 0;
            }
            case "disconnect-all":
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(RelayClient.DisconnectEventName);
                    ev.Set();
                    Console.WriteLine("Disconnected all active phone connections.");
                    return 0;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Console.WriteLine("No active PC Agent instance running.");
                    return 0;
                }
            }
            case "config":
            {
                Console.WriteLine($"Config path: {configPath}");
                Console.WriteLine(File.ReadAllText(configPath));
                return 0;
            }
            default:
                Console.WriteLine("Commands: gui | run | pair | devices | revoke <phoneId> | set-relay <url> | enable-startup | disable-startup | startup-status | disconnect-all | config");
                return 1;
        }
    }

    private static void RedirectLogsToFile()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PcRemoteControl");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "agent.log");
            var writer = new StreamWriter(logPath, append: true) { AutoFlush = true };
            Console.SetOut(writer);
            Console.SetError(writer);
        }
        catch { }
    }

    private const string StartupRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "PcRemoteAgent";

    private static void EnableStartup()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            exe = Path.Combine(AppContext.BaseDirectory, "PcAgent.exe");
        }
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: true)
            ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(StartupRunKey);
        key.SetValue(StartupValueName, $"\"{exe}\" run");
        Console.WriteLine($"[startup] Enabled: \"{exe}\" run");
    }

    private static void DisableStartup()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: true);
        key?.DeleteValue(StartupValueName, throwOnMissingValue: false);
        Console.WriteLine("[startup] Disabled.");
    }

    private static bool IsStartupEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: false);
        return key?.GetValue(StartupValueName) is string v && !string.IsNullOrWhiteSpace(v);
    }

    private static void OpenQrImage(string text, string relayUrl, string deviceId, string pin)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        var bytes = png.GetGraphic(12);

        var pngPath = Path.Combine(Path.GetTempPath(), "pc-remote-pair-qr.png");
        File.WriteAllBytes(pngPath, bytes);

        var htmlPath = Path.Combine(Path.GetTempPath(), "pc-remote-pair-qr.html");
        var b64 = Convert.ToBase64String(bytes);
        var html = $$"""
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><title>Pair PC Remote</title></head>
            <body style="font-family:Segoe UI,sans-serif;background:#111;color:#fff;display:flex;flex-direction:column;align-items:center;justify-content:center;min-height:100vh;margin:0">
              <div style="background:#fff;padding:20px;border-radius:16px">
                <img src="data:image/png;base64,{{b64}}" width="320" height="320" alt="QR Code"/>
              </div>
              <h2 style="margin:18px 0 6px">Scan in PC Remote Android App</h2>
              <p style="margin:4px;color:#bbb">Relay: <code>{{relayUrl}}</code></p>
              <p style="margin:4px;color:#bbb">Device ID: <code>{{deviceId}}</code> &nbsp;|&nbsp; PIN: <strong style="color:#4fc3f7">{{pin}}</strong></p>
            </body>
            </html>
            """;
        File.WriteAllText(htmlPath, html);
        Console.WriteLine($"QR page saved: {htmlPath}");

        try
        {
            Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
        }
        catch
        {
            try
            {
                Process.Start("mspaint.exe", $"\"{pngPath}\"");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not auto-open QR ({ex.Message}). Open: {htmlPath}");
            }
        }
    }
}

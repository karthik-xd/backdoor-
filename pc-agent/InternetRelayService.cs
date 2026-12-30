using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PcAgent;

/// <summary>
/// Manages local RelayServer + silent Cloudflare Quick Tunnel + encrypted relay discovery.
/// </summary>
public sealed class InternetRelayService : IDisposable
{
    private static readonly Regex TunnelUrlRegex = new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PinggyUrlRegex = new(@"https://[a-z0-9-]+\.(run\.pinggy-free\.link|free\.pinggy\.net)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private Process? _relayProcess;
    private Process? _tunnelProcess;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string? ActiveTunnelWssUrl { get; private set; }
    public bool IsTunnelAlive => _tunnelProcess is { HasExited: false };

    public async Task<string> StartInternetTunnelAsync(AgentConfig config, Action<string>? onProgress, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            onProgress?.Invoke("Ensuring local PC server...");
            await EnsureLocalRelayRunningAsync(ct);
            StopTunnelOnly();

            string wssUrl;
            onProgress?.Invoke("Checking Cloudflare port 7844...");
            if (await IsTcpPortOpenAsync("198.41.192.67", 7844, 2000, ct))
            {
                var cfUrl = await TryStartVerifiedCloudflareAsync(onProgress, ct);
                wssUrl = cfUrl ?? await StartPinggyPort443TunnelAsync(onProgress, ct);
            }
            else
            {
                Console.WriteLine("[internet] Port 7844 blocked on this network; using SSH port 443 tunnel.");
                wssUrl = await StartPinggyPort443TunnelAsync(onProgress, ct);
            }

            ActiveTunnelWssUrl = wssUrl;
            await PublishRelayDiscoveryAsync(config, wssUrl, ct);
            return wssUrl;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string?> TryStartVerifiedCloudflareAsync(Action<string>? onProgress, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var (httpsUrl, ready) = await StartCloudflareQuickTunnelAsync(onProgress, ct);
            if (ready) return "wss://" + httpsUrl["https://".Length..] + "/ws";
            Console.WriteLine($"[internet] Cloudflare attempt {attempt} DNS failed ({httpsUrl}); stopping dead tunnel.");
            StopTunnelOnly();
        }
        return null;
    }

    private async Task<(string HttpsUrl, bool Ready)> StartCloudflareQuickTunnelAsync(Action<string>? onProgress, CancellationToken ct)
    {
        onProgress?.Invoke("Checking cloudflared...");
        var cfExe = await EnsureCloudflaredAsync(onProgress, ct);

        onProgress?.Invoke("Opening Cloudflare tunnel...");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = new ProcessStartInfo(cfExe, "tunnel --protocol http2 --url http://127.0.0.1:8080 --no-autoupdate")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var recentLogs = new StringBuilder();

        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (recentLogs)
            {
                if (recentLogs.Length < 4000) recentLogs.AppendLine(line);
            }
            var m = TunnelUrlRegex.Match(line);
            if (m.Success) tcs.TrySetResult(m.Value);
        }

        proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
        proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        proc.Exited += (_, _) => tcs.TrySetException(new InvalidOperationException($"cloudflared exited ({proc.ExitCode}): {recentLogs}"));

        if (!proc.Start()) throw new InvalidOperationException("Failed to start cloudflared.");
        _tunnelProcess = proc;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        await using var reg = timeoutCts.Token.Register(() =>
            tcs.TrySetException(new TimeoutException("Timed out waiting for Cloudflare tunnel URL.")));

        var httpsUrl = await tcs.Task;
        Console.WriteLine($"[internet] Cloudflare tunnel URL: {httpsUrl}");

        onProgress?.Invoke("Waiting for tunnel DNS...");
        var ready = await WaitForPublicHealthAsync(httpsUrl, ct);
        return (httpsUrl, ready);
    }

    private async Task<string> StartPinggyPort443TunnelAsync(Action<string>? onProgress, CancellationToken ct)
    {
        onProgress?.Invoke("Opening port-443 SSH tunnel...");
        var keyPath = await EnsureSshKeyAsync(ct);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = new ProcessStartInfo(
            "ssh.exe",
            $"-p 443 -T -i \"{keyPath}\" -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ServerAliveInterval=30 -R0:127.0.0.1:8080 a.pinggy.io")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var recentLogs = new StringBuilder();

        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (recentLogs)
            {
                if (recentLogs.Length < 4000) recentLogs.AppendLine(line);
            }
            var m = PinggyUrlRegex.Match(line);
            if (m.Success) tcs.TrySetResult(m.Value);
        }

        proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
        proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        proc.Exited += (_, _) => tcs.TrySetException(new InvalidOperationException($"SSH tunnel exited ({proc.ExitCode}): {recentLogs}"));

        if (!proc.Start()) throw new InvalidOperationException("Failed to start ssh.exe port-443 tunnel.");
        _tunnelProcess = proc;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        await using var reg = timeoutCts.Token.Register(() =>
            tcs.TrySetException(new TimeoutException("Timed out waiting for port-443 tunnel URL.")));

        var httpsUrl = await tcs.Task;
        Console.WriteLine($"[internet] Port-443 tunnel URL: {httpsUrl}");
        return "wss://" + httpsUrl["https://".Length..] + "/ws";
    }

    private static async Task<bool> IsTcpPortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> EnsureSshKeyAsync(CancellationToken ct)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcRemoteControl");
        Directory.CreateDirectory(dir);
        var keyPath = Path.Combine(dir, "tunnel_key");
        if (File.Exists(keyPath)) return keyPath;

        var psi = new ProcessStartInfo("ssh-keygen.exe", $"-t ed25519 -N \"\" -f \"{keyPath}\" -q")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to run ssh-keygen.exe.");
        await proc.WaitForExitAsync(ct);
        if (!File.Exists(keyPath)) throw new InvalidOperationException("Could not create SSH tunnel key.");
        return keyPath;
    }

    public async Task PublishRelayDiscoveryAsync(AgentConfig config, string relayUrl, CancellationToken ct)
    {
        if (!relayUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(config.PcIdentityPrivatePkcs8) ||
            string.IsNullOrWhiteSpace(config.PcIdentityPublicSpki)) return;

        try
        {
            var topic = DiscoveryTopic(config.PcIdentityPublicSpki);
            var key = DiscoveryKey(config.PcIdentityPublicSpki);
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sigData = Encoding.UTF8.GetBytes($"{config.DeviceId}|{relayUrl}|{ts}");
            var sig = CryptoService.SignBase64(config.PcIdentityPrivatePkcs8, sigData);

            var innerJson = JsonSerializer.Serialize(new
            {
                deviceId = config.DeviceId,
                relayUrl,
                ts,
                sig
            });
            var body = EncryptDiscoveryPayload(key, innerJson);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://ntfy.sh/{topic}")
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain")
            };
            using var resp = await Http.SendAsync(req, ct);
            Console.WriteLine($"[internet] Published relay discovery ({(int)resp.StatusCode}) -> {relayUrl}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[internet] Discovery publish skipped: {ex.Message}");
        }
    }

    public void StopTunnelOnly()
    {
        ActiveTunnelWssUrl = null;
        if (_tunnelProcess is not null)
        {
            try
            {
                if (!_tunnelProcess.HasExited) _tunnelProcess.Kill(entireProcessTree: true);
            }
            catch { }
            _tunnelProcess.Dispose();
            _tunnelProcess = null;
        }
    }

    private static async Task<bool> WaitForPublicHealthAsync(string httpsBaseUrl, CancellationToken ct)
    {
        var host = new Uri(httpsBaseUrl).Host;
        await Task.Delay(5000, ct);

        var dnsReady = false;
        for (var i = 0; i < 12; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var dnsResp = await Http.GetAsync($"https://dns.google/resolve?name={Uri.EscapeDataString(host)}&type=A", ct);
                if (dnsResp.IsSuccessStatusCode)
                {
                    var body = await dnsResp.Content.ReadAsStringAsync(ct);
                    if (body.Contains("\"Status\":0", StringComparison.Ordinal) && body.Contains("\"Answer\":", StringComparison.Ordinal))
                    {
                        dnsReady = true;
                        break;
                    }
                }
            }
            catch { }
            await Task.Delay(2000, ct);
        }

        if (!dnsReady) return false;

        for (var i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await Http.GetAsync($"{httpsBaseUrl}/health", ct);
                if (resp.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[internet] Tunnel health OK ({httpsBaseUrl})");
                    return true;
                }
            }
            catch { }
            await Task.Delay(1000, ct);
        }
        return true;
    }

    private async Task EnsureLocalRelayRunningAsync(CancellationToken ct)
    {
        if (await IsLocalHealthOkAsync(ct)) return;

        var dotnet = FindDotnetExe();
        var (targetPath, isProject) = FindRelayTarget();
        var args = isProject ? $"run --project \"{targetPath}\"" : $"\"{targetPath}\"";

        var psi = new ProcessStartInfo(dotnet, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["ASPNETCORE_URLS"] = "http://0.0.0.0:8080";

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start local RelayServer.");
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _relayProcess = proc;

        for (var i = 0; i < 25; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsLocalHealthOkAsync(ct)) return;
            if (proc.HasExited) throw new InvalidOperationException($"RelayServer exited ({proc.ExitCode}).");
            await Task.Delay(500, ct);
        }
        throw new TimeoutException("Timed out waiting for local RelayServer on port 8080.");
    }

    private static async Task<bool> IsLocalHealthOkAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync("http://127.0.0.1:8080/health", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> EnsureCloudflaredAsync(Action<string>? onProgress, CancellationToken ct)
    {
        var localExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcRemoteControl", "cloudflared.exe");
        string[] candidates =
        [
            localExe,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared", "cloudflared.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared", "cloudflared.exe")
        ];
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        onProgress?.Invoke("Downloading cloudflared.exe (~38 MB)...");
        Directory.CreateDirectory(Path.GetDirectoryName(localExe)!);
        using var dlHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        await using var stream = await dlHttp.GetStreamAsync(
            "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe", ct);
        var tmp = localExe + ".tmp";
        await using (var fs = File.Create(tmp))
        {
            await stream.CopyToAsync(fs, ct);
        }
        File.Move(tmp, localExe, overwrite: true);
        return localExe;
    }

    private static string FindDotnetExe()
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "dotnet", "dotnet.exe");
        if (File.Exists(local)) return local;
        var prog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "dotnet.exe");
        return File.Exists(prog) ? prog : "dotnet";
    }

    private static (string Path, bool IsProject) FindRelayTarget()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir is not null; i++)
        {
            var debugDll = System.IO.Path.Combine(dir.FullName, "relay-server", "bin", "Debug", "net8.0", "RelayServer.dll");
            if (File.Exists(debugDll)) return (debugDll, false);
            var releaseDll = System.IO.Path.Combine(dir.FullName, "relay-server", "bin", "Release", "net8.0", "RelayServer.dll");
            if (File.Exists(releaseDll)) return (releaseDll, false);
            var csproj = System.IO.Path.Combine(dir.FullName, "relay-server", "RelayServer.csproj");
            if (File.Exists(csproj)) return (csproj, true);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not find relay-server/RelayServer.dll or RelayServer.csproj.");
    }

    private static string EncryptDiscoveryPayload(byte[] key, string innerJson)
    {
        var plain = Encoding.UTF8.GetBytes(innerJson);
        var packed = new byte[12 + plain.Length + 16];
        var nonce = packed.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, packed.AsSpan(12, plain.Length), packed.AsSpan(12 + plain.Length, 16));
        return Convert.ToBase64String(packed);
    }

    private static string DiscoveryTopic(string pcIdentityPublicSpki)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("backdoor-topic-v1:" + pcIdentityPublicSpki));
        return "bd-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static byte[] DiscoveryKey(string pcIdentityPublicSpki) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("backdoor-relay-key-v1:" + pcIdentityPublicSpki));

    public void Dispose()
    {
        StopTunnelOnly();
        if (_relayProcess is not null)
        {
            try
            {
                if (!_relayProcess.HasExited) _relayProcess.Kill(entireProcessTree: true);
            }
            catch { }
            _relayProcess.Dispose();
            _relayProcess = null;
        }
        _lock.Dispose();
    }
}

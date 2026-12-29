using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcAgent;

/// <summary>
/// In-process dual-stack WebSocket + health server hosted directly inside PcAgent,
/// enforcing a strict 500 MB max memory ceiling.
/// </summary>
public sealed class EmbeddedRelayServer : IDisposable
{
    public const long MaxMemoryBytes = 500L * 1024 * 1024;
    public const int MaxMemoryMb = 500;
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly int _port;
    private readonly ConcurrentDictionary<string, DeviceRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _memoryTask;

    public bool IsListening { get; private set; }
    public int Port => _port;

    public EmbeddedRelayServer(int port = 8080)
    {
        _port = port;
    }

    public static int GetCurrentRamMb()
    {
        using var proc = Process.GetCurrentProcess();
        return (int)Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0));
    }

    public static string? GetPreferredLanIpv4()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n =>
                    n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel &&
                    !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                    !n.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase))
                .Select(n => new
                {
                    Props = n.GetIPProperties(),
                    IsWifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                })
                .ToList();

            foreach (var c in candidates.OrderByDescending(x => x.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)).ThenByDescending(x => x.IsWifi))
            {
                var ip = c.Props.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address) && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    ?.Address.ToString();
                if (!string.IsNullOrWhiteSpace(ip)) return ip;
            }
        }
        catch { }
        return null;
    }

    public bool Start()
    {
        if (IsListening) return true;
        ApplyWorkingSetLimit();

        try
        {
            var listener = new TcpListener(IPAddress.IPv6Any, _port);
            listener.Server.DualMode = true;
            listener.Start(64);
            _listener = listener;
            _cts = new CancellationTokenSource();
            IsListening = true;
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _memoryTask = Task.Run(() => MemoryGuardLoopAsync(_cts.Token));
            Console.WriteLine($"[server] Embedded PC Server listening on port {_port} (max {MaxMemoryMb} MB RAM).");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[server] Port {_port} bind skipped ({ex.Message}); will reuse existing local relay if healthy.");
            return false;
        }
    }

    private static void ApplyWorkingSetLimit()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.MaxWorkingSet = (IntPtr)MaxMemoryBytes;
        }
        catch { }
    }

    private static async Task MemoryGuardLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (GetCurrentRamMb() > 420)
                {
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct);
                tcp.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                tcp?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                tcp?.Dispose();
                Console.WriteLine($"[server] Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using var _ = tcp;
        using var stream = tcp.GetStream();

        var requestText = await ReadHttpHeaderAsync(stream, ct);
        if (string.IsNullOrEmpty(requestText)) return;

        var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return;

        var parts = lines[0].Split(' ');
        var path = parts.Length >= 2 ? parts[1].Split('?')[0] : "/";

        if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
        {
            var body = JsonSerializer.Serialize(new
            {
                status = "ok",
                mode = "embedded",
                ramMb = GetCurrentRamMb(),
                maxRamMb = MaxMemoryMb,
                rooms = _rooms.Count,
                utc = DateTime.UtcNow
            });
            var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), ct);
            return;
        }

        if (!string.Equals(path, "/ws", StringComparison.OrdinalIgnoreCase))
        {
            const string notFound = "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\nConnection: close\r\n\r\nNot Found";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(notFound), ct);
            return;
        }

        string? wsKey = null;
        foreach (var line in lines.Skip(1))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var name = line[..idx].Trim();
            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
            {
                wsKey = line[(idx + 1)..].Trim();
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(wsKey))
        {
            const string bad = "HTTP/1.1 400 Bad Request\r\nContent-Length: 29\r\nConnection: close\r\n\r\nWebSocket connection required";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(bad), ct);
            return;
        }

        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsMagicGuid)));
        var upgrade = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(upgrade), ct);
        await stream.FlushAsync(ct);

        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });

        await HandleWebSocketSessionAsync(socket, ct);
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream(1024);
        var one = new byte[1];
        var match = 0;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        while (ms.Length < 16 * 1024)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), timeoutCts.Token);
            if (read == 0) return null;
            var b = one[0];
            ms.WriteByte(b);

            match = (match, b) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0
            };
            if (match == 4) break;
        }

        return match == 4 ? Encoding.ASCII.GetString(ms.ToArray()) : null;
    }

    private async Task HandleWebSocketSessionAsync(WebSocket socket, CancellationToken ct)
    {
        var reg = await ReceiveRegistrationAsync(socket, ct);
        if (reg is null || string.IsNullOrWhiteSpace(reg.DeviceId) || (reg.Role != "pc" && reg.Role != "phone"))
        {
            await CloseSafeAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid registration");
            return;
        }

        var room = _rooms.GetOrAdd(reg.DeviceId, id => new DeviceRoom(id));
        var clientId = string.IsNullOrWhiteSpace(reg.ClientId) ? Guid.NewGuid().ToString("N")[..8] : reg.ClientId;

        if (reg.Role == "pc")
        {
            await room.SetPcAsync(socket);
            await SendJsonAsync(socket, new { type = "registered", role = "pc", deviceId = reg.DeviceId, phones = room.PhoneCount });
            await room.BroadcastToPhonesJsonAsync(new { type = "peer_status", role = "pc", online = true });
        }
        else
        {
            room.AddPhone(clientId, socket);
            await SendJsonAsync(socket, new { type = "registered", role = "phone", deviceId = reg.DeviceId, pcOnline = room.IsPcOnline });
            await room.SendToPcJsonAsync(new { type = "peer_status", role = "phone", clientId, online = true });
        }

        try
        {
            await RelayLoopAsync(socket, reg.Role, room, ct);
        }
        catch { }
        finally
        {
            if (reg.Role == "pc")
            {
                room.ClearPc(socket);
                await room.BroadcastToPhonesJsonAsync(new { type = "peer_status", role = "pc", online = false });
            }
            else
            {
                room.RemovePhone(clientId, socket);
                await room.SendToPcJsonAsync(new { type = "peer_status", role = "phone", clientId, online = false });
            }

            if (room.IsEmpty)
            {
                _rooms.TryRemove(reg.DeviceId, out _);
            }

            await CloseSafeAsync(socket, WebSocketCloseStatus.NormalClosure, "Disconnected");
        }
    }

    private static async Task<RegisterMessage?> ReceiveRegistrationAsync(WebSocket socket, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeoutCts.Token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > 16 * 1024) return null;
            if (result.EndOfMessage) break;
        }

        if (ms.Length == 0) return null;
        try
        {
            var json = Encoding.UTF8.GetString(ms.ToArray());
            var msg = JsonSerializer.Deserialize<RegisterMessage>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            return msg?.Type == "register" ? msg : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task RelayLoopAsync(WebSocket socket, string role, DeviceRoom room, CancellationToken ct)
    {
        const int maxFrameBytes = 4 * 1024 * 1024;
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (ms.Length + result.Count > maxFrameBytes)
                {
                    await CloseSafeAsync(socket, WebSocketCloseStatus.MessageTooBig, "Frame exceeds 4MB");
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var payload = ms.ToArray();
            if (role == "pc")
                await room.BroadcastToPhonesAsync(payload, result.MessageType, ct);
            else
                await room.SendToPcAsync(payload, result.MessageType, ct);
        }
    }

    private static async Task SendJsonAsync(WebSocket socket, object payload)
    {
        if (socket.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task CloseSafeAsync(WebSocket socket, WebSocketCloseStatus status, string desc)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseAsync(status, desc, CancellationToken.None);
        }
        catch { }
    }

    public void Dispose()
    {
        IsListening = false;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _rooms.Clear();
    }

    private sealed record RegisterMessage(string Type, string Role, string DeviceId, string? ClientId);

    private sealed class DeviceRoom
    {
        private readonly string _deviceId;
        private readonly object _pcLock = new();
        private readonly SemaphoreSlim _pcSendLock = new(1, 1);
        private WebSocket? _pcSocket;
        private readonly ConcurrentDictionary<string, (WebSocket Socket, SemaphoreSlim SendLock)> _phones = new();

        public DeviceRoom(string deviceId) => _deviceId = deviceId;

        public bool IsPcOnline => _pcSocket is { State: WebSocketState.Open };
        public int PhoneCount => _phones.Count;
        public bool IsEmpty => !IsPcOnline && _phones.IsEmpty;

        public async Task SetPcAsync(WebSocket next)
        {
            WebSocket? prev;
            lock (_pcLock)
            {
                prev = _pcSocket;
                _pcSocket = next;
            }
            if (prev is not null && prev != next)
            {
                try
                {
                    if (prev.State == WebSocketState.Open)
                        await prev.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced", CancellationToken.None);
                }
                catch { }
            }
        }

        public void ClearPc(WebSocket socket)
        {
            lock (_pcLock)
            {
                if (_pcSocket == socket) _pcSocket = null;
            }
        }

        public void AddPhone(string clientId, WebSocket socket)
        {
            _phones[clientId] = (socket, new SemaphoreSlim(1, 1));
        }

        public void RemovePhone(string clientId, WebSocket socket)
        {
            if (_phones.TryGetValue(clientId, out var entry) && entry.Socket == socket)
                _phones.TryRemove(clientId, out _);
        }

        public async Task SendToPcAsync(byte[] data, WebSocketMessageType type, CancellationToken ct)
        {
            var pc = _pcSocket;
            if (pc is not { State: WebSocketState.Open }) return;
            await _pcSendLock.WaitAsync(ct);
            try
            {
                if (pc.State == WebSocketState.Open)
                    await pc.SendAsync(data, type, true, ct);
            }
            catch { }
            finally { _pcSendLock.Release(); }
        }

        public Task SendToPcJsonAsync(object obj) =>
            SendToPcAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj)), WebSocketMessageType.Text, CancellationToken.None);

        public async Task BroadcastToPhonesAsync(byte[] data, WebSocketMessageType type, CancellationToken ct)
        {
            foreach (var kv in _phones)
            {
                var (sock, sendLock) = kv.Value;
                if (sock.State != WebSocketState.Open) continue;
                await sendLock.WaitAsync(ct);
                try
                {
                    if (sock.State == WebSocketState.Open)
                        await sock.SendAsync(data, type, true, ct);
                }
                catch { }
                finally { sendLock.Release(); }
            }
        }

        public Task BroadcastToPhonesJsonAsync(object obj) =>
            BroadcastToPhonesAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj)), WebSocketMessageType.Text, CancellationToken.None);
    }
}

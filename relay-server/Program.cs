using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});

var rooms = new ConcurrentDictionary<string, DeviceRoom>(StringComparer.OrdinalIgnoreCase);

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    rooms = rooms.Count,
    utc = DateTime.UtcNow
}));

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("WebSocket connection required.");
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var reg = await ReceiveRegistrationAsync(socket, context.RequestAborted);
    if (reg is null || string.IsNullOrWhiteSpace(reg.DeviceId) ||
        (reg.Role != "pc" && reg.Role != "phone"))
    {
        await CloseSafeAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid registration");
        return;
    }

    var room = rooms.GetOrAdd(reg.DeviceId, id => new DeviceRoom(id));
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
        await RelayLoopAsync(socket, reg.Role, clientId, room, context.RequestAborted);
    }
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
            rooms.TryRemove(reg.DeviceId, out _);
        }

        await CloseSafeAsync(socket, WebSocketCloseStatus.NormalClosure, "Disconnected");
    }
});

app.Run();

static async Task<RegisterMessage?> ReceiveRegistrationAsync(WebSocket socket, CancellationToken ct)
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

static async Task RelayLoopAsync(WebSocket socket, string role, string clientId, DeviceRoom room, CancellationToken ct)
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
        {
            await room.BroadcastToPhonesAsync(payload, result.MessageType, ct);
        }
        else
        {
            await room.SendToPcAsync(payload, result.MessageType, ct);
        }
    }
}

static async Task SendJsonAsync(WebSocket socket, object payload)
{
    if (socket.State != WebSocketState.Open) return;
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
}

static async Task CloseSafeAsync(WebSocket socket, WebSocketCloseStatus status, string desc)
{
    try
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await socket.CloseAsync(status, desc, CancellationToken.None);
        }
    }
    catch
    {
        // Ignore socket close races
    }
}

sealed record RegisterMessage(string Type, string Role, string DeviceId, string? ClientId);

sealed class DeviceRoom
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
                    await prev.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced by new PC session", CancellationToken.None);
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
        {
            _phones.TryRemove(clientId, out _);
        }
    }

    public async Task SendToPcAsync(byte[] data, WebSocketMessageType type, CancellationToken ct)
    {
        var pc = _pcSocket;
        if (pc is not { State: WebSocketState.Open }) return;

        await _pcSendLock.WaitAsync(ct);
        try
        {
            if (pc.State == WebSocketState.Open)
            {
                await pc.SendAsync(data, type, true, ct);
            }
        }
        catch { }
        finally
        {
            _pcSendLock.Release();
        }
    }

    public Task SendToPcJsonAsync(object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        return SendToPcAsync(bytes, WebSocketMessageType.Text, CancellationToken.None);
    }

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
                {
                    await sock.SendAsync(data, type, true, ct);
                }
            }
            catch { }
            finally
            {
                sendLock.Release();
            }
        }
    }

    public Task BroadcastToPhonesJsonAsync(object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        return BroadcastToPhonesAsync(bytes, WebSocketMessageType.Text, CancellationToken.None);
    }
}

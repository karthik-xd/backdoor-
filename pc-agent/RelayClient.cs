using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PcAgent;

public sealed class RelayClient
{
    private readonly AgentConfig _config;
    private readonly string _configPath;
    private readonly WindowCaptureService _capture = new();
    private readonly AppControlService _apps;
    private readonly CameraService _camera = new();
    private readonly TerminalService _terminal = new();
    private readonly FileExplorerService _files = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _socket;
    private byte[]? _sessionKey;
    private bool _streamEnabled = true;
    private int _streamMaxWidth;
    private int _streamMaxFps;
    private int _streamQuality;
    private long _lastSendLatencyMs;
    private string? _dynamicPairingPin;

    public string StatusSummary { get; private set; } = "Disconnected";
    public string? ActivePhoneName { get; private set; }
    public string? LocalSocketUrlOverride { get; set; }
    public Func<string, string, Task<bool>>? ApprovalHandler { get; set; }
    public event Action? StateChanged;

    public RelayClient(AgentConfig config, string configPath)
    {
        _config = config;
        _configPath = configPath;
        _apps = new AppControlService(config);
        _streamMaxWidth = config.Stream.MaxWidth;
        _streamMaxFps = config.Stream.MaxFps;
        _streamQuality = config.Stream.Quality;
    }

    public (string Pin, byte[] QrPngBytes) StartDynamicPairing()
    {
        var pin = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
        _dynamicPairingPin = pin;
        var payload = JsonSerializer.Serialize(new
        {
            relayUrl = _config.RelayUrl,
            deviceId = _config.DeviceId,
            deviceName = _config.DeviceName,
            pin,
            pcIdentityPub = _config.PcIdentityPublicSpki
        });
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(payload, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var png = new QRCoder.PngByteQRCode(data);
        return (pin, png.GetGraphic(8));
    }

    public void StopDynamicPairing() => _dynamicPairingPin = null;

    public async Task DisconnectAllAsync()
    {
        await _camera.StopAsync();
        if (_sessionKey is not null)
        {
            try
            {
                await SendControlAsync(new { t = "session.disconnect", reason = "Disconnected from PC" }, CancellationToken.None);
            }
            catch { }
        }
        _sessionKey = null;
        ActivePhoneName = null;
        SetStatus(_socket is { State: WebSocketState.Open } ? "Connected to Relay (waiting for phone)" : "Disconnected");
    }

    private void SetStatus(string status)
    {
        StatusSummary = status;
        StateChanged?.Invoke();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var backoffSeconds = 2;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndServeAsync(ct, pairingPin: null, pairingTcs: null);
                backoffSeconds = 2;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                ActivePhoneName = null;
                SetStatus($"Reconnecting in {backoffSeconds}s ({ex.Message})");
                Console.WriteLine($"[relay] Disconnected: {ex.Message}. Reconnecting in {backoffSeconds}s...");
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct);
                backoffSeconds = Math.Min(backoffSeconds * 2, 30);
            }
        }
        ActivePhoneName = null;
        SetStatus("Stopped");
    }

    public async Task<bool> PairOnceAsync(string pin, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromMinutes(3));

        while (!linked.IsCancellationRequested && !tcs.Task.IsCompleted)
        {
            try
            {
                var task = ConnectAndServeAsync(linked.Token, pin, tcs);
                var completed = await Task.WhenAny(tcs.Task, task);
                if (completed == tcs.Task)
                {
                    linked.Cancel();
                    return await tcs.Task;
                }
                await task; // surface exception if faulted
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[relay] Error: {ex.Message}");
                Console.WriteLine("[relay] Make sure 1-start-relay-usb.bat is running! Retrying in 2s...");
                try { await Task.Delay(2000, linked.Token); } catch { break; }
            }
        }
        return tcs.Task.IsCompleted && await tcs.Task;
    }

    private async Task ConnectAndServeAsync(
        CancellationToken ct,
        string? pairingPin,
        TaskCompletionSource<bool>? pairingTcs)
    {
        _sessionKey = null;
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        var targetUrl = string.IsNullOrWhiteSpace(LocalSocketUrlOverride) ? _config.RelayUrl : LocalSocketUrlOverride!;
        Console.WriteLine($"[relay] Connecting to {targetUrl} as {_config.DeviceId}...");
        SetStatus($"Connecting to {_config.RelayUrl}...");
        await ws.ConnectAsync(new Uri(targetUrl), ct);
        _socket = ws;
        SetStatus(string.IsNullOrWhiteSpace(LocalSocketUrlOverride)
            ? "Connected to Relay (waiting for phone)"
            : $"Internet Ready: {_config.RelayUrl}");

        var regJson = JsonSerializer.Serialize(new
        {
            type = "register",
            role = "pc",
            deviceId = _config.DeviceId,
            clientId = Environment.MachineName
        });
        await SendRawAsync(Encoding.UTF8.GetBytes(regJson), WebSocketMessageType.Text, ct);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var disconnectMonitorTask = pairingPin is null
            ? Task.Run(() => DisconnectSignalLoopAsync(loopCts.Token), loopCts.Token)
            : Task.CompletedTask;
        var streamTask = pairingPin is null
            ? Task.Run(async () =>
            {
                try
                {
                    await StreamAndContextLoopAsync(loopCts.Token);
                }
                catch (OperationCanceledException) when (loopCts.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Console.WriteLine($"[stream] Loop error: {ex}");
                }
            }, loopCts.Token)
            : Task.CompletedTask;

        try
        {
            var buf = new byte[64 * 1024];
            using var ms = new MemoryStream();

            while (ws.State == WebSocketState.Open && !loopCts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, loopCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                var data = ms.ToArray();
                if (res.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(data);
                    Console.WriteLine($"[relay] {text}");
                    continue;
                }

                await HandleBinaryFrameAsync(data, pairingPin, pairingTcs, loopCts.Token);
            }
        }
        finally
        {
            loopCts.Cancel();
            _socket = null;
            _sessionKey = null;
            _files.CancelAllUploads();
            await _camera.StopAsync();
            try { await disconnectMonitorTask; } catch { }
            try { await streamTask; } catch { }
        }
    }

    private async Task HandleBinaryFrameAsync(
        byte[] frame,
        string? pairingPin,
        TaskCompletionSource<bool>? pairingTcs,
        CancellationToken ct)
    {
        if (!CryptoService.TryUnpack(frame, _sessionKey, out var channel, out var senderRole, out var payload))
            return;

        if (senderRole != CryptoService.RolePhone)
            return;

        if (channel == CryptoService.ChannelHandshake)
        {
            await HandleHandshakeJsonAsync(Encoding.UTF8.GetString(payload), pairingPin, pairingTcs, ct);
            return;
        }

        if (channel == CryptoService.ChannelControl && _sessionKey is not null)
        {
            await HandleControlJsonAsync(Encoding.UTF8.GetString(payload), ct);
            return;
        }

        if (channel == CryptoService.ChannelFile && _sessionKey is not null && _config.Permissions.FileExplorer)
        {
            if (CryptoService.TryUnpackFileChunk(payload, out var transferId, out _, out var isLast, out var chunk))
            {
                var (done, savedPath, err) = await _files.HandleUploadChunkAsync(transferId, chunk, isLast);
                if (done)
                {
                    await SendControlAsync(new
                    {
                        t = "file.upload_done",
                        transferId,
                        ok = err is null,
                        savedPath,
                        error = err
                    }, ct);
                }
            }
        }
    }

    private async Task HandleHandshakeJsonAsync(
        string json,
        string? pairingPin,
        TaskCompletionSource<bool>? pairingTcs,
        CancellationToken ct)
    {
        var node = JsonNode.Parse(json)?.AsObject();
        var type = node?["type"]?.GetValue<string>();
        if (type is null) return;

        if (type == "pair.request")
        {
            var activePin = pairingPin ?? _dynamicPairingPin;
            if (activePin is null)
            {
                await SendHandshakeAsync(new { type = "pair.rejected", reason = "PC not in pairing mode. Open Pair QR first." }, ct);
                return;
            }

            var pin = node!["pin"]?.GetValue<string>() ?? "";
            var phoneId = node["phoneId"]?.GetValue<string>() ?? "";
            var phoneName = node["phoneName"]?.GetValue<string>() ?? "Android";
            var phonePub = node["phoneIdentityPub"]?.GetValue<string>() ?? "";

            if (pin != activePin || string.IsNullOrWhiteSpace(phoneId) || string.IsNullOrWhiteSpace(phonePub))
            {
                await SendHandshakeAsync(new { type = "pair.rejected", reason = "Invalid PIN or key" }, ct);
                return;
            }

            bool approved;
            if (ApprovalHandler is not null)
            {
                approved = await ApprovalHandler(phoneName, phoneId);
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine($"Pairing request from '{phoneName}' (id: {phoneId})");
                Console.Write("Approve this phone? [y/N]: ");
                var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
                approved = answer is "y" or "yes";
            }

            if (approved)
            {
                _dynamicPairingPin = null;
                _config.PairedPhones.RemoveAll(p => p.PhoneId == phoneId);
                _config.PairedPhones.Add(new PairedPhone
                {
                    PhoneId = phoneId,
                    Name = phoneName,
                    IdentityPublicSpki = phonePub,
                    PairedAtUtc = DateTime.UtcNow
                });
                _config.Save(_configPath);

                await SendHandshakeAsync(new
                {
                    type = "pair.approved",
                    deviceId = _config.DeviceId,
                    deviceName = _config.DeviceName,
                    pcIdentityPub = _config.PcIdentityPublicSpki
                }, ct);
                Console.WriteLine($"[pair] Approved '{phoneName}'.");
                StateChanged?.Invoke();
                pairingTcs?.TrySetResult(true);
            }
            else
            {
                await SendHandshakeAsync(new { type = "pair.rejected", reason = "Denied by PC user" }, ct);
                Console.WriteLine("[pair] Rejected.");
                pairingTcs?.TrySetResult(false);
            }
            return;
        }

        if (type == "auth.hello")
        {
            var phoneId = node!["phoneId"]?.GetValue<string>() ?? "";
            var phoneEphPub = node["phoneEphemeralPub"]?.GetValue<string>() ?? "";
            var clientNonceB64 = node["clientNonce"]?.GetValue<string>() ?? "";
            var sigB64 = node["signature"]?.GetValue<string>() ?? "";

            var paired = _config.PairedPhones.FirstOrDefault(p => p.PhoneId == phoneId);
            if (paired is null)
            {
                await SendHandshakeAsync(new { type = "auth.error", reason = "Unknown phone. Pair first." }, ct);
                return;
            }

            var signedPayload = Encoding.UTF8.GetBytes($"auth.hello|{_config.DeviceId}|{phoneId}|{phoneEphPub}|{clientNonceB64}");
            if (!CryptoService.VerifyBase64(paired.IdentityPublicSpki, signedPayload, sigB64))
            {
                await SendHandshakeAsync(new { type = "auth.error", reason = "Invalid signature" }, ct);
                return;
            }

            var clientNonce = Convert.FromBase64String(clientNonceB64);
            var serverNonce = RandomNumberGenerator.GetBytes(16);
            var serverNonceB64 = Convert.ToBase64String(serverNonce);

            var (ecdh, pcEphPub) = CryptoService.CreateEphemeralEcdh();
            using (ecdh)
            {
                var sessionKey = CryptoService.DeriveSessionKey(ecdh, phoneEphPub, clientNonce, serverNonce);
                var pcSigData = Encoding.UTF8.GetBytes($"auth.ok|{_config.DeviceId}|{phoneId}|{pcEphPub}|{serverNonceB64}");
                var pcSig = CryptoService.SignBase64(_config.PcIdentityPrivatePkcs8, pcSigData);

                _sessionKey = sessionKey;
                _capture.ResetHash();

                await SendHandshakeAsync(new
                {
                    type = "auth.ok",
                    deviceId = _config.DeviceId,
                    deviceName = _config.DeviceName,
                    pcEphemeralPub = pcEphPub,
                    serverNonce = serverNonceB64,
                    signature = pcSig
                }, ct);

                Console.WriteLine($"[auth] Encrypted session active with '{paired.Name}' ({phoneId}).");
                ActivePhoneName = paired.Name;
                SetStatus($"Connected: {paired.Name}");
                await SendInitialStateAsync(ct);
            }
        }
    }

    private async Task SendInitialStateAsync(CancellationToken ct)
    {
        var (vol, muted) = AudioService.GetState();
        await SendControlAsync(new { t = "audio.state", volume = vol, muted }, ct);
        await SendControlAsync(new
        {
            t = "app.catalog",
            apps = _config.Apps.Select(a => new { id = a.Id, name = a.Name, autoStream = a.AutoStream }),
            macros = _config.Macros.Select(m => new { id = m.Id, name = m.Name })
        }, ct);
        await SendRunningAppsAsync(ct);
        await SendControlAsync(new { t = "term.state", cwd = _terminal.WorkingDirectory }, ct);
    }

    private async Task HandleControlJsonAsync(string json, CancellationToken ct)
    {
        var node = JsonNode.Parse(json)?.AsObject();
        var t = node?["t"]?.GetValue<string>();
        if (t is null) return;

        switch (t)
        {
            case "input.mouse" when _config.Permissions.Input:
            {
                var dx = node!["dx"]?.GetValue<int>() ?? 0;
                var dy = node["dy"]?.GetValue<int>() ?? 0;
                double? x = node["x"] is null ? null : node["x"]!.GetValue<double>();
                double? y = node["y"] is null ? null : node["y"]!.GetValue<double>();
                if (x.HasValue && y.HasValue && _capture.LastCapturedRect is { Width: > 0, Height: > 0 } rect)
                {
                    (x, y) = Win32InputService.MapWindowNormToVirtualNorm(x.Value, y.Value, rect);
                }
                var btn = node["btn"]?.GetValue<string>();
                var act = node["act"]?.GetValue<string>() ?? "move";
                var sx = node["sx"]?.GetValue<int>() ?? 0;
                var sy = node["sy"]?.GetValue<int>() ?? 0;
                Win32InputService.HandleMouse(dx, dy, x, y, btn, act, sx, sy);
                if (btn == "left" && act is "click" or "up")
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(90, ct);
                        if (Win32InputService.IsTextInputFocused())
                        {
                            await SendControlAsync(new { t = "input.focus", editable = true }, ct);
                        }
                    }, ct);
                }
                break;
            }
            case "input.key" when _config.Permissions.Input:
            {
                var backspaces = node!["backspaces"]?.GetValue<int>() ?? 0;
                var text = node["text"]?.GetValue<string>();
                if (backspaces > 0 || !string.IsNullOrEmpty(text))
                {
                    Win32InputService.HandleTextReplace(backspaces, text);
                    break;
                }
                var vk = (ushort)(node["vk"]?.GetValue<int>() ?? 0);
                var ctrl = node["ctrl"]?.GetValue<bool>() ?? false;
                var alt = node["alt"]?.GetValue<bool>() ?? false;
                var shift = node["shift"]?.GetValue<bool>() ?? false;
                var win = node["win"]?.GetValue<bool>() ?? false;
                var act = node["act"]?.GetValue<string>() ?? "press";
                Win32InputService.HandleKey(vk, ctrl, alt, shift, win, act, null);
                break;
            }
            case "input.media" when _config.Permissions.Input:
            {
                var cmd = node!["cmd"]?.GetValue<string>() ?? "";
                Win32InputService.SendMediaKey(cmd);
                break;
            }
            case "audio.get":
            {
                var (vol, muted) = AudioService.GetState();
                await SendControlAsync(new { t = "audio.state", volume = vol, muted }, ct);
                break;
            }
            case "audio.set":
            {
                int? vol = node!["volume"] is null ? null : node["volume"]!.GetValue<int>();
                bool? muted = node["muted"] is null ? null : node["muted"]!.GetValue<bool>();
                var state = AudioService.SetState(vol, muted);
                await SendControlAsync(new { t = "audio.state", volume = state.Volume, muted = state.Muted }, ct);
                break;
            }
            case "power.exec" when _config.Permissions.PowerControl:
            {
                var cmd = node!["cmd"]?.GetValue<string>() ?? "";
                var confirm = node["confirm"]?.GetValue<bool>() ?? false;
                var ok = PowerService.Execute(cmd, confirm);
                await SendControlAsync(new { t = "power.ack", cmd, ok }, ct);
                break;
            }
            case "app.list":
            {
                await SendInitialStateAsync(ct);
                break;
            }
            case "app.launch" when _config.Permissions.AppLauncher:
            {
                var id = node!["id"]?.GetValue<string>() ?? "";
                var ok = _apps.LaunchApp(id, out var autoStream);
                if (ok && autoStream)
                {
                    _streamEnabled = true;
                    _capture.ResetHash();
                }
                await SendControlAsync(new { t = "app.ack", id, ok }, ct);
                break;
            }
            case "app.macro" when _config.Permissions.AppLauncher:
            {
                var id = node!["id"]?.GetValue<string>() ?? "";
                _apps.RunMacro(id);
                break;
            }
            case "app.focus" when _config.Permissions.AppLauncher:
            {
                var hwnd = node!["hwnd"]?.GetValue<long>() ?? 0;
                AppControlService.FocusWindow(hwnd);
                _streamEnabled = true;
                _capture.ResetHash();
                await SendRunningAppsAsync(ct);
                break;
            }
            case "app.close" when _config.Permissions.AppLauncher:
            {
                var hwnd = node!["hwnd"]?.GetValue<long>() ?? 0;
                AppControlService.CloseWindow(hwnd);
                await Task.Delay(150, ct);
                await SendRunningAppsAsync(ct);
                break;
            }
            case "app.pin" when _config.Permissions.AppLauncher:
            {
                var name = node!["name"]?.GetValue<string>() ?? "";
                var exePath = node["exePath"]?.GetValue<string>() ?? "";
                var processName = node["processName"]?.GetValue<string>() ?? "";
                if (_apps.PinApp(name, exePath, processName, _configPath))
                {
                    await SendInitialStateAsync(ct);
                }
                break;
            }
            case "app.unpin" when _config.Permissions.AppLauncher:
            {
                var id = node!["id"]?.GetValue<string>() ?? "";
                if (_apps.UnpinApp(id, _configPath))
                {
                    await SendInitialStateAsync(ct);
                }
                break;
            }
            case "screen.config":
            {
                _streamEnabled = node!["enabled"]?.GetValue<bool>() ?? _streamEnabled;
                _streamMaxWidth = Math.Clamp(node["maxWidth"]?.GetValue<int>() ?? _streamMaxWidth, 480, 1920);
                _streamMaxFps = Math.Clamp(node["maxFps"]?.GetValue<int>() ?? _streamMaxFps, 5, 60);
                _streamQuality = Math.Clamp(node["quality"]?.GetValue<int>() ?? _streamQuality, 25, 90);
                _capture.ResetHash();
                break;
            }
            case "cam.start" when _config.Permissions.Camera:
            {
                var (ok, err) = await _camera.StartAsync(async (w, h, jpeg) =>
                {
                    var key = _sessionKey;
                    if (key is null) return;
                    var payload = CryptoService.PackScreenPayload(
                        w, h, 0x01, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), jpeg);
                    var enc = CryptoService.PackEncrypted(
                        CryptoService.ChannelCamera, CryptoService.RolePc, key, payload);
                    await SendRawAsync(enc, WebSocketMessageType.Binary, CancellationToken.None);
                });
                await SendControlAsync(new
                {
                    t = "cam.state",
                    active = ok,
                    name = _camera.CameraName,
                    error = err
                }, ct);
                break;
            }
            case "cam.stop":
            {
                await _camera.StopAsync();
                await SendControlAsync(new { t = "cam.state", active = false, name = _camera.CameraName }, ct);
                break;
            }
            case "term.cd" when _config.Permissions.Terminal:
            {
                var path = node!["path"]?.GetValue<string>() ?? "";
                _terminal.SetWorkingDirectory(path);
                await SendControlAsync(new { t = "term.state", cwd = _terminal.WorkingDirectory }, ct);
                break;
            }
            case "term.exec" when _config.Permissions.Terminal:
            {
                var shell = node!["shell"]?.GetValue<string>() ?? "cmd";
                var cmd = node["cmd"]?.GetValue<string>() ?? "";
                var res = await _terminal.ExecuteAsync(shell, cmd, ct);
                await SendControlAsync(new
                {
                    t = "term.output",
                    cmd,
                    stdout = res.Stdout,
                    stderr = res.Stderr,
                    exitCode = res.ExitCode,
                    cwd = res.Cwd
                }, ct);
                break;
            }
            case "file.roots" when _config.Permissions.FileExplorer:
            {
                var (drives, places) = _files.GetRoots();
                await SendControlAsync(new
                {
                    t = "file.roots_res",
                    drives = drives.Select(d => new { name = d.Name, label = d.Label, freeMb = d.FreeMb, totalMb = d.TotalMb }),
                    places = places.Select(p => new { name = p.Name, path = p.Path })
                }, ct);
                break;
            }
            case "file.list" when _config.Permissions.FileExplorer:
            {
                var path = node!["path"]?.GetValue<string>() ?? "";
                var res = _files.ListDirectory(path);
                await SendControlAsync(new
                {
                    t = "file.list_res",
                    path = res.Path,
                    parent = res.Parent,
                    error = res.Error,
                    entries = res.Entries.Select(e => new
                    {
                        name = e.Name,
                        fullPath = e.FullPath,
                        isDir = e.IsDir,
                        size = e.Size,
                        modified = e.ModifiedUtc
                    })
                }, ct);
                break;
            }
            case "file.mkdir" when _config.Permissions.FileExplorer:
            {
                var path = node!["path"]?.GetValue<string>() ?? "";
                var name = node["name"]?.GetValue<string>() ?? "";
                var (ok, msg) = _files.CreateFolder(path, name);
                await SendControlAsync(new { t = "file.op_res", op = "mkdir", ok, message = msg, path }, ct);
                break;
            }
            case "file.rename" when _config.Permissions.FileExplorer:
            {
                var path = node!["path"]?.GetValue<string>() ?? "";
                var newName = node["newName"]?.GetValue<string>() ?? "";
                var (ok, msg) = _files.Rename(path, newName);
                await SendControlAsync(new { t = "file.op_res", op = "rename", ok, message = msg, path }, ct);
                break;
            }
            case "file.copy" when _config.Permissions.FileExplorer:
            {
                var src = node!["src"]?.GetValue<string>() ?? "";
                var destDir = node["destDir"]?.GetValue<string>() ?? "";
                var move = node["move"]?.GetValue<bool>() ?? false;
                var (ok, msg) = _files.CopyOrMove(src, destDir, move);
                await SendControlAsync(new { t = "file.op_res", op = move ? "move" : "copy", ok, message = msg, path = destDir }, ct);
                break;
            }
            case "file.delete" when _config.Permissions.FileExplorer:
            {
                var path = node!["path"]?.GetValue<string>() ?? "";
                var force = node["force"]?.GetValue<bool>() ?? false;
                var res = _files.Delete(path, force);
                await SendControlAsync(new
                {
                    t = "file.op_res",
                    op = "delete",
                    ok = res.Ok,
                    message = res.Message,
                    path = res.TargetPath,
                    canForceDelete = res.CanForceDelete
                }, ct);
                break;
            }
            case "file.upload_start" when _config.Permissions.FileExplorer:
            {
                var transferId = node!["transferId"]?.GetValue<string>() ?? "";
                var destDir = node["destDir"]?.GetValue<string>() ?? "";
                var fileName = node["fileName"]?.GetValue<string>() ?? "";
                var (ok, err) = _files.StartUpload(transferId, destDir, fileName);
                if (!ok)
                {
                    await SendControlAsync(new { t = "file.upload_done", transferId, ok = false, error = err }, ct);
                }
                break;
            }
            case "file.download_start" when _config.Permissions.FileExplorer:
            {
                var transferId = node!["transferId"]?.GetValue<string>() ?? "";
                var path = node["path"]?.GetValue<string>() ?? "";
                _ = Task.Run(() => StreamFileDownloadAsync(transferId, path, ct), ct);
                break;
            }
        }
    }

    private async Task StreamFileDownloadAsync(string transferId, string path, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
            {
                await SendControlAsync(new { t = "file.download_done", transferId, ok = false, error = "File not found." }, ct);
                return;
            }

            var fi = new FileInfo(path);
            await SendControlAsync(new
            {
                t = "file.download_meta",
                transferId,
                name = fi.Name,
                size = fi.Length,
                ok = true
            }, ct);

            const int chunkSize = 256 * 1024;
            var buffer = new byte[chunkSize];
            ulong offset = 0;

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, chunkSize);
            while (true)
            {
                var read = await fs.ReadAsync(buffer, 0, chunkSize, ct);
                var isLast = read == 0 || (long)(offset + (ulong)read) >= fi.Length;
                var key = _sessionKey;
                if (key is null) return;

                var payload = CryptoService.PackFileChunk(transferId, offset, isLast, buffer.AsSpan(0, read));
                var enc = CryptoService.PackEncrypted(CryptoService.ChannelFile, CryptoService.RolePc, key, payload);
                await SendRawAsync(enc, WebSocketMessageType.Binary, ct);

                offset += (ulong)read;
                if (isLast) break;
            }

            await SendControlAsync(new { t = "file.download_done", transferId, name = fi.Name, ok = true }, ct);
        }
        catch (Exception ex)
        {
            await SendControlAsync(new { t = "file.download_done", transferId, ok = false, error = ex.Message }, ct);
        }
    }

    public const string DisconnectEventName = @"Local\PcRemoteDisconnectAll";

    private async Task DisconnectSignalLoopAsync(CancellationToken ct)
    {
        using var ev = new EventWaitHandle(false, EventResetMode.ManualReset, DisconnectEventName);
        while (!ct.IsCancellationRequested)
        {
            if (ev.WaitOne(250))
            {
                ev.Reset();
                Console.WriteLine("[disconnect-all] Disconnecting all active phone sessions...");
                await DisconnectAllAsync();
            }
        }
    }

    private async Task SendRunningAppsAsync(CancellationToken ct)
    {
        var open = _apps.GetOpenWindows();
        if (_apps.RememberOpenedApps(open, _configPath))
        {
            await SendControlAsync(new
            {
                t = "app.catalog",
                apps = _config.Apps.Select(a => new { id = a.Id, name = a.Name, autoStream = a.AutoStream }),
                macros = _config.Macros.Select(m => new { id = m.Id, name = m.Name })
            }, ct);
        }
        await SendControlAsync(new
        {
            t = "app.running",
            windows = open.Select(w => new
            {
                hwnd = w.Hwnd,
                process = w.ProcessName,
                title = w.Title,
                exePath = w.ExePath,
                active = w.Active,
                minimized = w.Minimized
            })
        }, ct);
    }

    private async Task StreamAndContextLoopAsync(CancellationToken ct)
    {
        string? lastProcess = null;
        string? lastStateKey = null;
        string? lastRunningKey = null;
        var frameCounter = 0;

        while (!ct.IsCancellationRequested)
        {
            var delayMs = Math.Max(16, 1000 / Math.Max(5, _streamMaxFps));
            if (_sessionKey is null || _socket is not { State: WebSocketState.Open })
            {
                await Task.Delay(250, ct);
                continue;
            }

            if ((frameCounter % 15) == 0)
            {
                var open = _apps.GetOpenWindows();
                var runKey = string.Join("|", open.Select(w => $"{w.Hwnd}:{(w.Active ? 1 : 0)}:{(w.Minimized ? 1 : 0)}:{w.Title}"));
                if (!string.Equals(runKey, lastRunningKey, StringComparison.Ordinal))
                {
                    lastRunningKey = runKey;
                    if (_apps.RememberOpenedApps(open, _configPath))
                    {
                        await SendControlAsync(new
                        {
                            t = "app.catalog",
                            apps = _config.Apps.Select(a => new { id = a.Id, name = a.Name, autoStream = a.AutoStream }),
                            macros = _config.Macros.Select(m => new { id = m.Id, name = m.Name })
                        }, ct);
                    }
                    await SendControlAsync(new
                    {
                        t = "app.running",
                        windows = open.Select(w => new
                        {
                            hwnd = w.Hwnd,
                            process = w.ProcessName,
                            title = w.Title,
                            exePath = w.ExePath,
                            active = w.Active,
                            minimized = w.Minimized
                        })
                    }, ct);
                }
            }

            var fg = _capture.GetForegroundInfo();
            var currentProcess = fg?.IsDesktopShell == false ? fg.ProcessName : "desktop";
            if (!string.Equals(currentProcess, lastProcess, StringComparison.Ordinal))
            {
                lastProcess = currentProcess;
                var actions = currentProcess == "desktop"
                    ? []
                    : _apps.GetContextActions(currentProcess);
                await SendControlAsync(new
                {
                    t = "app.context",
                    process = currentProcess,
                    title = fg?.Title ?? "Desktop",
                    actions = actions.Select(a => new
                    {
                        label = a.Label,
                        vk = a.VkCode,
                        ctrl = a.Ctrl,
                        alt = a.Alt,
                        shift = a.Shift,
                        win = a.Win
                    })
                }, ct);
            }

            if (!_config.Permissions.ScreenView || !_streamEnabled)
            {
                if (lastStateKey != "paused")
                {
                    lastStateKey = "paused";
                    await SendControlAsync(new { t = "screen.state", streaming = false, reason = "paused" }, ct);
                }
                await Task.Delay(250, ct);
                continue;
            }

            if (fg is null || (_config.Stream.SkipDesktopWallpaper && fg.IsDesktopShell) || !_apps.ShouldAutoStream(fg))
            {
                if (lastStateKey != "desktop_hidden")
                {
                    lastStateKey = "desktop_hidden";
                    await SendControlAsync(new
                    {
                        t = "screen.state",
                        streaming = false,
                        reason = "desktop_hidden"
                    }, ct);
                }
                await Task.Delay(200, ct);
                continue;
            }

            // Adaptive bitrate: back off quality if previous relay write took too long
            var effectiveQuality = _lastSendLatencyMs > 120
                ? Math.Max(30, _streamQuality - 20)
                : _streamQuality;

            var forceSend = (frameCounter++ % 30) == 0;
            var cap = _capture.CaptureWindow(fg, _streamMaxWidth, effectiveQuality, forceSend);

            if (cap.Status == CaptureStatus.Idle)
            {
                if (lastStateKey != cap.Reason)
                {
                    lastStateKey = cap.Reason;
                    await SendControlAsync(new
                    {
                        t = "screen.state",
                        streaming = false,
                        reason = cap.Reason ?? "desktop_hidden"
                    }, ct);
                }
                await Task.Delay(200, ct);
                continue;
            }

            if (cap.Status == CaptureStatus.Frame)
            {
                var activeKey = $"streaming:{fg.ProcessName}:{cap.Width}x{cap.Height}";
                if (lastStateKey != activeKey)
                {
                    lastStateKey = activeKey;
                    Console.WriteLine($"[stream] Active: {fg.ProcessName} ({cap.Width}x{cap.Height}, {cap.JpegBytes.Length}B)");
                    await SendControlAsync(new
                    {
                        t = "screen.state",
                        streaming = true,
                        reason = "active",
                        app = fg.ProcessName,
                        title = fg.Title,
                        w = cap.Width,
                        h = cap.Height
                    }, ct);
                }

                var swStart = Environment.TickCount64;
                var screenPayload = CryptoService.PackScreenPayload(
                    cap.Width,
                    cap.Height,
                    0x01,
                    (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    cap.JpegBytes);
                var encrypted = CryptoService.PackEncrypted(
                    CryptoService.ChannelScreen,
                    CryptoService.RolePc,
                    _sessionKey,
                    screenPayload);
                await SendRawAsync(encrypted, WebSocketMessageType.Binary, ct);
                _lastSendLatencyMs = Environment.TickCount64 - swStart;
            }

            await Task.Delay(delayMs, ct);
        }
    }

    private Task SendHandshakeAsync(object obj, CancellationToken ct)
    {
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        var frame = CryptoService.PackPlaintext(CryptoService.ChannelHandshake, CryptoService.RolePc, json);
        return SendRawAsync(frame, WebSocketMessageType.Binary, ct);
    }

    private Task SendControlAsync(object obj, CancellationToken ct)
    {
        if (_sessionKey is null) return Task.CompletedTask;
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        var frame = CryptoService.PackEncrypted(CryptoService.ChannelControl, CryptoService.RolePc, _sessionKey, json);
        return SendRawAsync(frame, WebSocketMessageType.Binary, ct);
    }

    private async Task SendRawAsync(byte[] bytes, WebSocketMessageType type, CancellationToken ct)
    {
        var ws = _socket;
        if (ws is not { State: WebSocketState.Open }) return;

        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, type, true, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }
}

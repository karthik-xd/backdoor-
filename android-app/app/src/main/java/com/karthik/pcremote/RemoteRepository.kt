package com.karthik.pcremote

import android.content.ContentValues
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.util.Base64
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStream
import java.security.KeyPair
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

data class PairedPc(
    val deviceId: String,
    val deviceName: String,
    val relayUrl: String,
    val pcIdentityPub: String
)

data class AppItem(val id: String, val name: String, val autoStream: Boolean)
data class MacroItem(val id: String, val name: String)
data class RunningAppItem(
    val hwnd: Long,
    val process: String,
    val title: String,
    val exePath: String,
    val active: Boolean,
    val minimized: Boolean
)
data class ContextAction(
    val label: String,
    val vk: Int,
    val ctrl: Boolean,
    val alt: Boolean,
    val shift: Boolean,
    val win: Boolean
)

data class ScreenUiState(
    val streaming: Boolean = false,
    val reason: String = "desktop_hidden",
    val appName: String = "",
    val windowTitle: String = "",
    val width: Int = 0,
    val height: Int = 0,
    val bitmap: Bitmap? = null,
    val fps: Int = 30,
    val maxWidth: Int = 1280,
    val quality: Int = 60
)

data class CameraUiState(
    val active: Boolean = false,
    val name: String = "",
    val error: String? = null,
    val bitmap: Bitmap? = null
)

data class TerminalEntry(
    val command: String,
    val output: String,
    val isError: Boolean,
    val cwd: String
)

data class DriveItem(val name: String, val label: String, val freeMb: Long, val totalMb: Long)
data class PlaceItem(val name: String, val path: String)
data class FileEntry(
    val name: String,
    val fullPath: String,
    val isDir: Boolean,
    val size: Long,
    val modified: String
)
data class FileClipboard(val entry: FileEntry, val isMove: Boolean)

sealed class ConnectionStatus {
    data object Disconnected : ConnectionStatus()
    data class Connecting(val label: String) : ConnectionStatus()
    data class WaitingApproval(val label: String) : ConnectionStatus()
    data class Connected(val pcName: String, val deviceId: String) : ConnectionStatus()
    data class Error(val message: String) : ConnectionStatus()
}

class RemoteRepository private constructor(private val context: Context) {
    companion object {
        @Volatile
        private var instance: RemoteRepository? = null

        fun getInstance(context: Context): RemoteRepository {
            return instance ?: synchronized(this) {
                instance ?: RemoteRepository(context.applicationContext).also { instance = it }
            }
        }
    }
    private val prefs = context.getSharedPreferences("paired_pcs", Context.MODE_PRIVATE)
    private val identity = CryptoManager.getOrCreateIdentity(context)
    private val scope = CoroutineScope(SupervisorJob() + Executors.newSingleThreadExecutor().asCoroutineDispatcher())

    private val client = OkHttpClient.Builder()
        .pingInterval(20, TimeUnit.SECONDS)
        .connectTimeout(20, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private val _pairedPcs = MutableStateFlow(loadPairedPcs())
    val pairedPcs: StateFlow<List<PairedPc>> = _pairedPcs.asStateFlow()

    private val _status = MutableStateFlow<ConnectionStatus>(ConnectionStatus.Disconnected)
    val status: StateFlow<ConnectionStatus> = _status.asStateFlow()

    private val _screen = MutableStateFlow(ScreenUiState())
    val screen: StateFlow<ScreenUiState> = _screen.asStateFlow()

    private val _audio = MutableStateFlow(50 to false)
    val audio: StateFlow<Pair<Int, Boolean>> = _audio.asStateFlow()

    private val _apps = MutableStateFlow<List<AppItem>>(emptyList())
    val apps: StateFlow<List<AppItem>> = _apps.asStateFlow()

    private val _runningApps = MutableStateFlow<List<RunningAppItem>>(emptyList())
    val runningApps: StateFlow<List<RunningAppItem>> = _runningApps.asStateFlow()

    private val _macros = MutableStateFlow<List<MacroItem>>(emptyList())
    val macros: StateFlow<List<MacroItem>> = _macros.asStateFlow()

    private val _contextApp = MutableStateFlow("Desktop")
    val contextApp: StateFlow<String> = _contextApp.asStateFlow()

    private val _contextActions = MutableStateFlow<List<ContextAction>>(emptyList())
    val contextActions: StateFlow<List<ContextAction>> = _contextActions.asStateFlow()

    private val _autoOpenStreamEvent = MutableStateFlow(0L)
    val autoOpenStreamEvent: StateFlow<Long> = _autoOpenStreamEvent.asStateFlow()

    private val _keyboardFocusEvent = MutableStateFlow(0L)
    val keyboardFocusEvent: StateFlow<Long> = _keyboardFocusEvent.asStateFlow()

    private val _activeDeviceId = MutableStateFlow<String?>(null)
    val activeDeviceId: StateFlow<String?> = _activeDeviceId.asStateFlow()

    private val _camera = MutableStateFlow(CameraUiState())
    val camera: StateFlow<CameraUiState> = _camera.asStateFlow()

    private val _terminalLog = MutableStateFlow<List<TerminalEntry>>(emptyList())
    val terminalLog: StateFlow<List<TerminalEntry>> = _terminalLog.asStateFlow()

    private val _terminalCwd = MutableStateFlow("PC")
    val terminalCwd: StateFlow<String> = _terminalCwd.asStateFlow()

    private val _drives = MutableStateFlow<List<DriveItem>>(emptyList())
    val drives: StateFlow<List<DriveItem>> = _drives.asStateFlow()

    private val _places = MutableStateFlow<List<PlaceItem>>(emptyList())
    val places: StateFlow<List<PlaceItem>> = _places.asStateFlow()

    private val _currentDir = MutableStateFlow("")
    val currentDir: StateFlow<String> = _currentDir.asStateFlow()

    private val _parentDir = MutableStateFlow("")
    val parentDir: StateFlow<String> = _parentDir.asStateFlow()

    private val _files = MutableStateFlow<List<FileEntry>>(emptyList())
    val files: StateFlow<List<FileEntry>> = _files.asStateFlow()

    private val _fileStatus = MutableStateFlow<String?>(null)
    val fileStatus: StateFlow<String?> = _fileStatus.asStateFlow()

    private val _fileClipboard = MutableStateFlow<FileClipboard?>(null)
    val fileClipboard: StateFlow<FileClipboard?> = _fileClipboard.asStateFlow()

    private val _pendingForceDelete = MutableStateFlow<Pair<String, String>?>(null)
    val pendingForceDelete: StateFlow<Pair<String, String>?> = _pendingForceDelete.asStateFlow()

    private data class PendingDownload(
        val fileName: String,
        val customUri: Uri?,
        var stream: OutputStream? = null,
        var savedLabel: String = ""
    )

    private val downloads = ConcurrentHashMap<String, PendingDownload>()

    private var socket: WebSocket? = null
    private var activePc: PairedPc? = null
    private var sessionKey: ByteArray? = null
    private var pendingEcdh: KeyPair? = null
    private var pendingClientNonce: ByteArray? = null
    private var pendingPairTarget: PairedPc? = null
    private var pendingAutoStreamApp = false
    private var shouldStayConnected = false
    private var reconnectAttempt = 0
    private var reconnectJob: Job? = null
    private var waitingDiscoveryJob: Job? = null

    init {
        if (prefs.getBoolean("auto_connect", false)) {
            val lastId = prefs.getString("last_device_id", null)
            val target = _pairedPcs.value.firstOrNull { it.deviceId == lastId }
                ?: _pairedPcs.value.firstOrNull()
            if (target != null) {
                connect(target)
            }
        }
    }

    fun pairWithPc(relayUrl: String, deviceId: String, deviceName: String, pin: String, pcIdentityPub: String) {
        closeSocketOnly()
        shouldStayConnected = false
        val normalizedUrl = normalizeRelayUrl(relayUrl)
        val target = PairedPc(deviceId, deviceName.ifBlank { deviceId }, normalizedUrl, pcIdentityPub)
        pendingPairTarget = target
        activePc = target
        _status.value = ConnectionStatus.WaitingApproval("Waiting for PC approval...")

        openSocket(normalizedUrl, deviceId) { ws ->
            val req = JSONObject().apply {
                put("type", "pair.request")
                put("phoneId", identity.phoneId)
                put("phoneName", "${Build.MANUFACTURER} ${Build.MODEL}")
                put("pin", pin.trim())
                put("phoneIdentityPub", identity.publicSpkiBase64)
            }
            sendHandshake(ws, req)
        }
    }

    fun connect(pc: PairedPc) {
        reconnectJob?.cancel()
        waitingDiscoveryJob?.cancel()
        closeSocketOnly()
        pendingPairTarget = null
        activePc = pc
        _activeDeviceId.value = pc.deviceId
        shouldStayConnected = true
        reconnectAttempt = 0
        prefs.edit()
            .putBoolean("auto_connect", true)
            .putString("last_device_id", pc.deviceId)
            .apply()
        _status.value = ConnectionStatus.Connecting("Connecting to ${pc.deviceName}...")
        RemoteConnectionService.startOrUpdate(context, "Connecting to ${pc.deviceName}...")

        openSocket(pc.relayUrl, pc.deviceId) { ws ->
            sendAuthHello(ws, pc)
        }
    }

    fun disconnect() {
        shouldStayConnected = false
        reconnectJob?.cancel()
        waitingDiscoveryJob?.cancel()
        prefs.edit().putBoolean("auto_connect", false).apply()
        RemoteConnectionService.stop(context)
        closeSocketOnly()
        _activeDeviceId.value = null
        _camera.value = CameraUiState()
        _status.value = ConnectionStatus.Disconnected
    }

    fun disconnectDevice(deviceId: String) {
        if (activePc?.deviceId == deviceId || _activeDeviceId.value == deviceId) {
            disconnect()
        }
    }

    private fun closeSocketOnly() {
        socket?.close(1000, "Reset")
        socket = null
        sessionKey = null
        pendingEcdh = null
        pendingClientNonce = null
        _screen.value = _screen.value.copy(streaming = false, bitmap = null, reason = "disconnected")
    }

    private fun scheduleReconnect() {
        if (!shouldStayConnected || pendingPairTarget != null) return
        val pc = activePc ?: return
        if (reconnectJob?.isActive == true) return
        val delaySec = when (reconnectAttempt++) {
            0 -> 2L
            1 -> 4L
            2 -> 8L
            else -> 15L
        }
        _status.value = ConnectionStatus.Connecting("Reconnecting to ${pc.deviceName} in ${delaySec}s...")
        RemoteConnectionService.startOrUpdate(context, "Reconnecting to ${pc.deviceName}...")
        reconnectJob = scope.launch {
            delay(delaySec * 1000L)
            if (shouldStayConnected && socket == null) {
                val targetPc = activePc ?: pc
                val discovered = discoverUpdatedRelayUrl(targetPc)
                val finalPc = if (discovered != null && discovered != targetPc.relayUrl) {
                    val updated = targetPc.copy(relayUrl = discovered)
                    activePc = updated
                    val newList = _pairedPcs.value.map { if (it.deviceId == updated.deviceId) updated else it }
                    _pairedPcs.value = newList
                    savePairedPcs(newList)
                    updated
                } else {
                    targetPc
                }
                openSocket(finalPc.relayUrl, finalPc.deviceId) { ws ->
                    sendAuthHello(ws, finalPc)
                }
            }
        }
    }

    private suspend fun discoverUpdatedRelayUrl(pc: PairedPc): String? = withContext(Dispatchers.IO) {
        if (pc.pcIdentityPub.isBlank()) return@withContext null
        try {
            val topicHash = CryptoManager.sha256("backdoor-topic-v1:${pc.pcIdentityPub}".toByteArray(Charsets.UTF_8))
                .joinToString("") { "%02x".format(it) }
                .take(32)
            val key = CryptoManager.sha256("backdoor-relay-key-v1:${pc.pcIdentityPub}".toByteArray(Charsets.UTF_8))
            val req = Request.Builder().url("https://ntfy.sh/bd-$topicHash/json?poll=1&since=all").build()
            val bodyText = client.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return@withContext null
                resp.body?.string()
            } ?: return@withContext null

            var bestTs = -1L
            var bestUrl: String? = null
            for (line in bodyText.lineSequence()) {
                val trimmed = line.trim()
                if (trimmed.isEmpty()) continue
                val outer = JSONObject(trimmed)
                val encMsg = outer.optString("message")
                if (encMsg.isBlank()) continue
                val plainBytes = CryptoManager.decryptAesGcmBase64(key, encMsg) ?: continue
                val inner = JSONObject(String(plainBytes, Charsets.UTF_8))
                val devId = inner.optString("deviceId")
                val url = inner.optString("relayUrl")
                val ts = inner.optLong("ts")
                val sig = inner.optString("sig")
                if (devId != pc.deviceId || !url.startsWith("wss://")) continue
                val sigData = "$devId|$url|$ts".toByteArray(Charsets.UTF_8)
                if (CryptoManager.verifyBase64(pc.pcIdentityPub, sigData, sig) && ts >= bestTs) {
                    bestTs = ts
                    bestUrl = url
                }
            }
            bestUrl
        } catch (_: Exception) {
            null
        }
    }

    fun removePairedPc(deviceId: String) {
        val updated = _pairedPcs.value.filterNot { it.deviceId == deviceId }
        _pairedPcs.value = updated
        savePairedPcs(updated)
        if (activePc?.deviceId == deviceId) disconnect()
    }

    private fun startWaitingDiscoveryLoop(pc: PairedPc) {
        if (!shouldStayConnected || pendingPairTarget != null || waitingDiscoveryJob?.isActive == true) return
        waitingDiscoveryJob = scope.launch {
            while (shouldStayConnected && sessionKey == null && pendingPairTarget == null) {
                delay(10_000L)
                if (!shouldStayConnected || sessionKey != null) break
                val current = activePc ?: pc
                val discovered = discoverUpdatedRelayUrl(current)
                if (discovered != null && discovered != current.relayUrl) {
                    val updated = current.copy(relayUrl = discovered)
                    val newList = _pairedPcs.value.map { if (it.deviceId == updated.deviceId) updated else it }
                    _pairedPcs.value = newList
                    savePairedPcs(newList)
                    connect(updated)
                    break
                }
            }
        }
    }

    private fun openSocket(relayUrl: String, deviceId: String, onRegistered: (WebSocket) -> Unit) {
        val req = try {
            Request.Builder().url(relayUrl).build()
        } catch (e: Exception) {
            if (shouldStayConnected) scheduleReconnect() else _status.value = ConnectionStatus.Error(e.message ?: "Invalid URL")
            return
        }
        socket = client.newWebSocket(req, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                val reg = JSONObject().apply {
                    put("type", "register")
                    put("role", "phone")
                    put("deviceId", deviceId)
                    put("clientId", identity.phoneId)
                }
                webSocket.send(reg.toString())
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                try {
                    val obj = JSONObject(text)
                    val type = obj.optString("type")
                    if (type == "registered") {
                        onRegistered(webSocket)
                    } else if (type == "peer_status" && obj.optString("role") == "pc") {
                        val online = obj.optBoolean("online")
                        if (!online) {
                            sessionKey = null
                            _screen.value = _screen.value.copy(streaming = false, bitmap = null, reason = "pc_offline")
                            val pcName = activePc?.deviceName ?: "PC"
                            _status.value = ConnectionStatus.Connecting("Waiting for $pcName...")
                            RemoteConnectionService.startOrUpdate(context, "Waiting for $pcName...")
                            activePc?.let { startWaitingDiscoveryLoop(it) }
                        } else if (sessionKey == null && pendingPairTarget == null) {
                            waitingDiscoveryJob?.cancel()
                            activePc?.let { sendAuthHello(webSocket, it) }
                        }
                    }
                } catch (_: Exception) { }
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                handleBinary(webSocket, bytes.toByteArray())
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (socket == webSocket) socket = null
                sessionKey = null
                _screen.value = _screen.value.copy(streaming = false, bitmap = null)
                if (shouldStayConnected) {
                    scheduleReconnect()
                } else {
                    _status.value = ConnectionStatus.Error(t.message ?: "Connection failed")
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (socket == webSocket) socket = null
                sessionKey = null
                _screen.value = _screen.value.copy(streaming = false, bitmap = null)
                if (shouldStayConnected) {
                    scheduleReconnect()
                } else if (_status.value !is ConnectionStatus.Error) {
                    _status.value = ConnectionStatus.Disconnected
                }
            }
        })
    }

    private fun sendAuthHello(ws: WebSocket, pc: PairedPc) {
        val (kp, ephPub) = CryptoManager.createEphemeralEcdh()
        val nonce = CryptoManager.randomBytes(16)
        val nonceB64 = Base64.encodeToString(nonce, Base64.NO_WRAP)

        pendingEcdh = kp
        pendingClientNonce = nonce

        val sigPayload = "auth.hello|${pc.deviceId}|${identity.phoneId}|$ephPub|$nonceB64".toByteArray(Charsets.UTF_8)
        val sig = CryptoManager.signBase64(identity.privateKey, sigPayload)

        val hello = JSONObject().apply {
            put("type", "auth.hello")
            put("phoneId", identity.phoneId)
            put("phoneEphemeralPub", ephPub)
            put("clientNonce", nonceB64)
            put("signature", sig)
        }
        sendHandshake(ws, hello)
    }

    private fun handleBinary(ws: WebSocket, frame: ByteArray) {
        val unpacked = CryptoManager.tryUnpack(frame, sessionKey) ?: return
        if (unpacked.senderRole != CryptoManager.ROLE_PC) return

        when (unpacked.channel) {
            CryptoManager.CHANNEL_HANDSHAKE -> handleHandshake(ws, String(unpacked.payload, Charsets.UTF_8))
            CryptoManager.CHANNEL_CONTROL -> handleControl(String(unpacked.payload, Charsets.UTF_8))
            CryptoManager.CHANNEL_SCREEN -> handleScreenFrame(unpacked.payload)
            CryptoManager.CHANNEL_CAMERA -> handleCameraFrame(unpacked.payload)
            CryptoManager.CHANNEL_FILE -> handleFileChunk(unpacked.payload)
        }
    }

    private fun handleHandshake(ws: WebSocket, json: String) {
        val obj = JSONObject(json)
        when (obj.optString("type")) {
            "pair.approved" -> {
                val target = pendingPairTarget ?: return
                val pcPub = obj.optString("pcIdentityPub", target.pcIdentityPub)
                val pcName = obj.optString("deviceName", target.deviceName)
                val saved = target.copy(deviceName = pcName, pcIdentityPub = pcPub)
                val list = _pairedPcs.value.filterNot { it.deviceId == saved.deviceId } + saved
                _pairedPcs.value = list
                savePairedPcs(list)
                pendingPairTarget = null
                activePc = saved
                shouldStayConnected = true
                prefs.edit()
                    .putBoolean("auto_connect", true)
                    .putString("last_device_id", saved.deviceId)
                    .apply()
                RemoteConnectionService.startOrUpdate(context, "Connecting to ${saved.deviceName}...")
                sendAuthHello(ws, saved)
            }
            "pair.rejected" -> {
                _status.value = ConnectionStatus.Error(obj.optString("reason", "Pairing rejected"))
            }
            "auth.ok" -> {
                val pc = activePc ?: return
                val ecdh = pendingEcdh ?: return
                val cNonce = pendingClientNonce ?: return

                val pcEphPub = obj.optString("pcEphemeralPub")
                val sNonceB64 = obj.optString("serverNonce")
                val sig = obj.optString("signature")

                val verifyPayload = "auth.ok|${pc.deviceId}|${identity.phoneId}|$pcEphPub|$sNonceB64".toByteArray(Charsets.UTF_8)
                if (pc.pcIdentityPub.isNotBlank() &&
                    !CryptoManager.verifyBase64(pc.pcIdentityPub, verifyPayload, sig)
                ) {
                    _status.value = ConnectionStatus.Error("PC identity verification failed")
                    return
                }

                val sNonce = Base64.decode(sNonceB64, Base64.NO_WRAP)
                sessionKey = CryptoManager.deriveSessionKey(ecdh.private, pcEphPub, cNonce, sNonce)
                reconnectAttempt = 0
                waitingDiscoveryJob?.cancel()
                val pcName = obj.optString("deviceName", pc.deviceName)
                _status.value = ConnectionStatus.Connected(
                    pcName,
                    pc.deviceId
                )
                RemoteConnectionService.startOrUpdate(context, "Connected to $pcName")
            }
            "auth.error" -> {
                if (shouldStayConnected) {
                    closeSocketOnly()
                    scheduleReconnect()
                } else {
                    _status.value = ConnectionStatus.Error(obj.optString("reason", "Authentication failed"))
                }
            }
        }
    }

    private fun handleControl(json: String) {
        val obj = JSONObject(json)
        when (obj.optString("t")) {
            "audio.state" -> {
                _audio.value = obj.optInt("volume", 50) to obj.optBoolean("muted", false)
            }
            "app.catalog" -> {
                val appArr = obj.optJSONArray("apps") ?: JSONArray()
                val apps = buildList {
                    for (i in 0 until appArr.length()) {
                        val a = appArr.getJSONObject(i)
                        add(AppItem(a.optString("id"), a.optString("name"), a.optBoolean("autoStream")))
                    }
                }
                val macroArr = obj.optJSONArray("macros") ?: JSONArray()
                val macros = buildList {
                    for (i in 0 until macroArr.length()) {
                        val m = macroArr.getJSONObject(i)
                        add(MacroItem(m.optString("id"), m.optString("name")))
                    }
                }
                _apps.value = apps
                _macros.value = macros
            }
            "app.running" -> {
                val arr = obj.optJSONArray("windows") ?: JSONArray()
                _runningApps.value = buildList {
                    for (i in 0 until arr.length()) {
                        val w = arr.getJSONObject(i)
                        add(
                            RunningAppItem(
                                hwnd = w.optLong("hwnd"),
                                process = w.optString("process"),
                                title = w.optString("title"),
                                exePath = w.optString("exePath"),
                                active = w.optBoolean("active"),
                                minimized = w.optBoolean("minimized")
                            )
                        )
                    }
                }
            }
            "app.context" -> {
                val proc = obj.optString("process", "desktop")
                val title = obj.optString("title", proc)
                _contextApp.value = if (proc == "desktop") "Desktop (hidden)" else "$proc — $title"
                val arr = obj.optJSONArray("actions") ?: JSONArray()
                _contextActions.value = buildList {
                    for (i in 0 until arr.length()) {
                        val a = arr.getJSONObject(i)
                        add(
                            ContextAction(
                                label = a.optString("label"),
                                vk = a.optInt("vk"),
                                ctrl = a.optBoolean("ctrl"),
                                alt = a.optBoolean("alt"),
                                shift = a.optBoolean("shift"),
                                win = a.optBoolean("win")
                            )
                        )
                    }
                }
            }
            "app.ack" -> {
                if (obj.optBoolean("ok") && pendingAutoStreamApp) {
                    pendingAutoStreamApp = false
                    _autoOpenStreamEvent.value = System.currentTimeMillis()
                }
            }
            "screen.state" -> {
                val streaming = obj.optBoolean("streaming")
                val reason = obj.optString("reason", "")
                val app = obj.optString("app", "")
                val title = obj.optString("title", "")
                _screen.value = _screen.value.copy(
                    streaming = streaming,
                    reason = reason,
                    appName = app,
                    windowTitle = title,
                    bitmap = if (streaming) _screen.value.bitmap else null
                )
            }
            "input.focus" -> {
                if (obj.optBoolean("editable")) {
                    _keyboardFocusEvent.value = System.currentTimeMillis()
                }
            }
            "cam.state" -> {
                val active = obj.optBoolean("active")
                val name = obj.optString("name", "")
                val err = if (obj.isNull("error")) null else obj.optString("error")
                _camera.value = _camera.value.copy(
                    active = active,
                    name = name,
                    error = err,
                    bitmap = if (active) _camera.value.bitmap else null
                )
            }
            "term.state" -> {
                val cwd = obj.optString("cwd", _terminalCwd.value)
                if (cwd.isNotBlank()) _terminalCwd.value = cwd
            }
            "term.output" -> {
                val cmd = obj.optString("cmd", "")
                val stdout = obj.optString("stdout", "")
                val stderr = obj.optString("stderr", "")
                val code = obj.optInt("exitCode", 0)
                val cwd = obj.optString("cwd", "PC")
                _terminalCwd.value = cwd
                val combined = buildString {
                    if (stdout.isNotBlank()) append(stdout.trimEnd())
                    if (stderr.isNotBlank()) {
                        if (isNotEmpty()) append("\n")
                        append(stderr.trimEnd())
                    }
                    if (isEmpty()) append("(exit $code)")
                }
                _terminalLog.value = (_terminalLog.value + TerminalEntry(cmd, combined, code != 0, cwd)).takeLast(40)
            }
            "session.disconnect" -> {
                closeSocketOnly()
                if (shouldStayConnected) {
                    scheduleReconnect()
                }
            }
            "file.roots_res" -> {
                val dArr = obj.optJSONArray("drives") ?: JSONArray()
                _drives.value = buildList {
                    for (i in 0 until dArr.length()) {
                        val d = dArr.getJSONObject(i)
                        add(DriveItem(d.optString("name"), d.optString("label"), d.optLong("freeMb"), d.optLong("totalMb")))
                    }
                }
                val pArr = obj.optJSONArray("places") ?: JSONArray()
                _places.value = buildList {
                    for (i in 0 until pArr.length()) {
                        val p = pArr.getJSONObject(i)
                        add(PlaceItem(p.optString("name"), p.optString("path")))
                    }
                }
            }
            "file.list_res" -> {
                _currentDir.value = obj.optString("path", "")
                _parentDir.value = obj.optString("parent", "")
                val err = if (obj.isNull("error")) null else obj.optString("error")
                if (!err.isNullOrBlank()) _fileStatus.value = err
                val eArr = obj.optJSONArray("entries") ?: JSONArray()
                _files.value = buildList {
                    for (i in 0 until eArr.length()) {
                        val e = eArr.getJSONObject(i)
                        add(
                            FileEntry(
                                name = e.optString("name"),
                                fullPath = e.optString("fullPath"),
                                isDir = e.optBoolean("isDir"),
                                size = e.optLong("size"),
                                modified = e.optString("modified")
                            )
                        )
                    }
                }
            }
            "file.op_res" -> {
                val ok = obj.optBoolean("ok")
                val msg = obj.optString("message", "")
                val canForce = obj.optBoolean("canForceDelete", false)
                val targetPath = obj.optString("path", "")
                if (msg.isNotBlank()) _fileStatus.value = msg
                if (!ok && canForce && targetPath.isNotBlank()) {
                    _pendingForceDelete.value = targetPath to msg
                }
                if (ok && _currentDir.value.isNotBlank()) {
                    listFiles(_currentDir.value)
                }
            }
            "file.download_meta" -> {
                val id = obj.optString("transferId")
                val dl = downloads[id] ?: return
                val name = obj.optString("name", dl.fileName)
                openDownloadStream(id, name, dl)
            }
            "file.download_done" -> {
                val id = obj.optString("transferId")
                val ok = obj.optBoolean("ok")
                val dl = downloads.remove(id)
                try { dl?.stream?.flush(); dl?.stream?.close() } catch (_: Exception) { }
                _fileStatus.value = if (ok) "Saved: ${dl?.savedLabel ?: "Downloads/Backdoor"}" else obj.optString("error", "Download failed")
            }
            "file.upload_done" -> {
                val ok = obj.optBoolean("ok")
                _fileStatus.value = if (ok) {
                    if (_currentDir.value.isNotBlank()) listFiles(_currentDir.value)
                    "Uploaded: ${obj.optString("savedPath")}"
                } else {
                    "Upload failed: ${obj.optString("error")}"
                }
            }
        }
    }

    private fun openDownloadStream(transferId: String, fileName: String, dl: PendingDownload) {
        try {
            if (dl.customUri != null) {
                dl.stream = context.contentResolver.openOutputStream(dl.customUri)
                dl.savedLabel = fileName
            } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                val values = ContentValues().apply {
                    put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                    put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/Backdoor")
                }
                val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                dl.stream = uri?.let { context.contentResolver.openOutputStream(it) }
                dl.savedLabel = "Downloads/Backdoor/$fileName"
            } else {
                val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Backdoor")
                dir.mkdirs()
                val outFile = File(dir, fileName)
                dl.stream = FileOutputStream(outFile)
                dl.savedLabel = outFile.absolutePath
            }
        } catch (e: Exception) {
            downloads.remove(transferId)
            _fileStatus.value = "Save error: ${e.message}"
        }
    }

    private fun handleFileChunk(payload: ByteArray) {
        val chunk = CryptoManager.parseFileChunk(payload) ?: return
        val dl = downloads[chunk.transferId] ?: return
        try {
            if (chunk.data.isNotEmpty()) {
                dl.stream?.write(chunk.data)
            }
        } catch (e: Exception) {
            _fileStatus.value = "Write error: ${e.message}"
        }
    }

    private fun handleCameraFrame(payload: ByteArray) {
        val frame = CryptoManager.parseScreenPayload(payload) ?: return
        val bmp = BitmapFactory.decodeByteArray(frame.imageBytes, 0, frame.imageBytes.size) ?: return
        _camera.value = _camera.value.copy(active = true, bitmap = bmp, error = null)
    }

    private fun handleScreenFrame(payload: ByteArray) {
        val frame = CryptoManager.parseScreenPayload(payload) ?: return
        val bmp = BitmapFactory.decodeByteArray(frame.imageBytes, 0, frame.imageBytes.size) ?: return
        _screen.value = _screen.value.copy(
            streaming = true,
            width = frame.width,
            height = frame.height,
            bitmap = bmp
        )
    }

    fun sendMouseMove(dx: Int, dy: Int) {
        sendControl(JSONObject().apply {
            put("t", "input.mouse")
            put("dx", dx)
            put("dy", dy)
            put("act", "move")
        })
    }

    fun sendMouseAbsolute(normX: Double, normY: Double, btn: String, act: String) {
        sendControl(JSONObject().apply {
            put("t", "input.mouse")
            put("x", normX)
            put("y", normY)
            put("btn", btn)
            put("act", act)
        })
    }

    fun sendMouseClick(btn: String, act: String = "click") {
        sendControl(JSONObject().apply {
            put("t", "input.mouse")
            put("btn", btn)
            put("act", act)
        })
    }

    fun sendMouseScroll(sy: Int, sx: Int = 0) {
        sendControl(JSONObject().apply {
            put("t", "input.mouse")
            put("act", "scroll")
            put("sx", sx)
            put("sy", sy)
        })
    }

    fun sendKey(vk: Int, ctrl: Boolean = false, alt: Boolean = false, shift: Boolean = false, win: Boolean = false) {
        sendControl(JSONObject().apply {
            put("t", "input.key")
            put("vk", vk)
            put("ctrl", ctrl)
            put("alt", alt)
            put("shift", shift)
            put("win", win)
            put("act", "press")
        })
    }

    fun sendText(text: String) {
        if (text.isEmpty()) return
        sendControl(JSONObject().apply {
            put("t", "input.key")
            put("text", text)
        })
    }

    fun sendTextDiff(oldText: String, newText: String) {
        val minLen = minOf(oldText.length, newText.length)
        var prefix = 0
        while (prefix < minLen && oldText[prefix] == newText[prefix]) {
            prefix++
        }
        val backspaces = oldText.length - prefix
        val added = newText.substring(prefix)
        if (backspaces == 0 && added.isEmpty()) return
        sendControl(JSONObject().apply {
            put("t", "input.key")
            put("backspaces", backspaces)
            put("text", added)
        })
    }

    fun sendMedia(cmd: String) {
        sendControl(JSONObject().apply {
            put("t", "input.media")
            put("cmd", cmd)
        })
    }

    fun setAudio(volume: Int? = null, muted: Boolean? = null) {
        sendControl(JSONObject().apply {
            put("t", "audio.set")
            if (volume != null) put("volume", volume)
            if (muted != null) put("muted", muted)
        })
    }

    fun sendPower(cmd: String) {
        sendControl(JSONObject().apply {
            put("t", "power.exec")
            put("cmd", cmd)
            put("confirm", true)
        })
    }

    fun launchApp(app: AppItem) {
        pendingAutoStreamApp = app.autoStream
        sendControl(JSONObject().apply {
            put("t", "app.launch")
            put("id", app.id)
        })
    }

    fun runMacro(macroId: String) {
        sendControl(JSONObject().apply {
            put("t", "app.macro")
            put("id", macroId)
        })
    }

    fun focusRunningApp(hwnd: Long, openFullscreen: Boolean = false) {
        sendControl(JSONObject().apply {
            put("t", "app.focus")
            put("hwnd", hwnd)
        })
        if (openFullscreen) {
            _autoOpenStreamEvent.value = System.currentTimeMillis()
        }
    }

    fun closeRunningApp(hwnd: Long) {
        sendControl(JSONObject().apply {
            put("t", "app.close")
            put("hwnd", hwnd)
        })
    }

    fun pinRunningApp(app: RunningAppItem) {
        if (app.exePath.isBlank()) return
        sendControl(JSONObject().apply {
            put("t", "app.pin")
            put("name", app.process)
            put("exePath", app.exePath)
            put("processName", app.process)
        })
    }

    fun unpinApp(appId: String) {
        sendControl(JSONObject().apply {
            put("t", "app.unpin")
            put("id", appId)
        })
    }

    fun updateStreamConfig(maxWidth: Int, maxFps: Int, quality: Int, enabled: Boolean = true) {
        _screen.value = _screen.value.copy(maxWidth = maxWidth, fps = maxFps, quality = quality)
        sendControl(JSONObject().apply {
            put("t", "screen.config")
            put("enabled", enabled)
            put("maxWidth", maxWidth)
            put("maxFps", maxFps)
            put("quality", quality)
        })
    }

    fun startCamera() {
        _camera.value = _camera.value.copy(error = null)
        sendControl(JSONObject().apply { put("t", "cam.start") })
    }

    fun stopCamera() {
        sendControl(JSONObject().apply { put("t", "cam.stop") })
    }

    fun execTerminal(shell: String, command: String) {
        if (command.isBlank()) return
        sendControl(JSONObject().apply {
            put("t", "term.exec")
            put("shell", shell)
            put("cmd", command)
        })
    }

    fun setTerminalCwd(path: String) {
        if (path.isBlank()) return
        sendControl(JSONObject().apply {
            put("t", "term.cd")
            put("path", path)
        })
    }

    fun clearTerminal() {
        _terminalLog.value = emptyList()
    }

    fun loadFileRoots() {
        _currentDir.value = ""
        _parentDir.value = ""
        _files.value = emptyList()
        sendControl(JSONObject().apply { put("t", "file.roots") })
    }

    fun listFiles(path: String) {
        if (path.isBlank()) {
            loadFileRoots()
            return
        }
        sendControl(JSONObject().apply {
            put("t", "file.list")
            put("path", path)
        })
    }

    fun createFolder(parentPath: String, name: String) {
        sendControl(JSONObject().apply {
            put("t", "file.mkdir")
            put("path", parentPath)
            put("name", name)
        })
    }

    fun renameFile(path: String, newName: String) {
        sendControl(JSONObject().apply {
            put("t", "file.rename")
            put("path", path)
            put("newName", newName)
        })
    }

    fun setFileClipboard(entry: FileEntry?, isMove: Boolean = false) {
        _fileClipboard.value = entry?.let { FileClipboard(it, isMove) }
    }

    fun pasteClipboard(destDir: String) {
        val clip = _fileClipboard.value ?: return
        sendControl(JSONObject().apply {
            put("t", "file.copy")
            put("src", clip.entry.fullPath)
            put("destDir", destDir)
            put("move", clip.isMove)
        })
        if (clip.isMove) _fileClipboard.value = null
    }

    fun deleteFile(path: String, force: Boolean = false) {
        _pendingForceDelete.value = null
        sendControl(JSONObject().apply {
            put("t", "file.delete")
            put("path", path)
            put("force", force)
        })
    }

    fun clearPendingForceDelete() {
        _pendingForceDelete.value = null
    }

    fun downloadFileFromPc(entry: FileEntry, customTargetUri: Uri? = null) {
        val id = UUID.randomUUID().toString().take(8)
        downloads[id] = PendingDownload(entry.name, customTargetUri)
        _fileStatus.value = "Downloading ${entry.name}..."
        sendControl(JSONObject().apply {
            put("t", "file.download_start")
            put("transferId", id)
            put("path", entry.fullPath)
        })
    }

    fun uploadFileToPc(destDir: String, sourceUri: Uri) {
        val ws = socket ?: return
        val key = sessionKey ?: return
        if (destDir.isBlank()) {
            _fileStatus.value = "Open a PC folder first."
            return
        }

        scope.launch {
            var fileName = "upload_${System.currentTimeMillis()}"
            context.contentResolver.query(sourceUri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) {
                    val idx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (idx >= 0) fileName = c.getString(idx) ?: fileName
                }
            }

            val transferId = UUID.randomUUID().toString().take(8)
            _fileStatus.value = "Uploading $fileName..."

            val startJson = JSONObject().apply {
                put("t", "file.upload_start")
                put("transferId", transferId)
                put("destDir", destDir)
                put("fileName", fileName)
            }
            val startFrame = CryptoManager.packEncrypted(
                CryptoManager.CHANNEL_CONTROL,
                CryptoManager.ROLE_PHONE,
                key,
                startJson.toString().toByteArray(Charsets.UTF_8)
            )
            ws.send(startFrame.toByteString())

            try {
                context.contentResolver.openInputStream(sourceUri)?.use { input ->
                    val buf = ByteArray(256 * 1024)
                    var offset = 0L
                    while (true) {
                        val read = input.read(buf)
                        val isLast = read <= 0
                        val chunkLen = if (read > 0) read else 0
                        val payload = CryptoManager.packFileChunk(transferId, offset, isLast, buf, chunkLen)
                        val frame = CryptoManager.packEncrypted(
                            CryptoManager.CHANNEL_FILE,
                            CryptoManager.ROLE_PHONE,
                            key,
                            payload
                        )
                        ws.send(frame.toByteString())
                        if (isLast) break
                        offset += chunkLen
                    }
                } ?: run {
                    _fileStatus.value = "Cannot read selected file."
                }
            } catch (e: Exception) {
                _fileStatus.value = "Upload error: ${e.message}"
            }
        }
    }

    private fun sendHandshake(ws: WebSocket, json: JSONObject) {
        val frame = CryptoManager.packPlaintext(
            CryptoManager.CHANNEL_HANDSHAKE,
            CryptoManager.ROLE_PHONE,
            json.toString().toByteArray(Charsets.UTF_8)
        )
        ws.send(frame.toByteString())
    }

    private fun sendControl(json: JSONObject) {
        val ws = socket ?: return
        val key = sessionKey ?: return
        scope.launch {
            val frame = CryptoManager.packEncrypted(
                CryptoManager.CHANNEL_CONTROL,
                CryptoManager.ROLE_PHONE,
                key,
                json.toString().toByteArray(Charsets.UTF_8)
            )
            ws.send(frame.toByteString())
        }
    }

    private fun normalizeRelayUrl(raw: String): String {
        val trimmed = raw.trim()
        return if (trimmed.startsWith("ws://") || trimmed.startsWith("wss://")) trimmed else "ws://$trimmed"
    }

    private fun loadPairedPcs(): List<PairedPc> {
        val raw = prefs.getString("list", null) ?: return emptyList()
        return try {
            val arr = JSONArray(raw)
            buildList {
                for (i in 0 until arr.length()) {
                    val o = arr.getJSONObject(i)
                    add(
                        PairedPc(
                            o.getString("deviceId"),
                            o.getString("deviceName"),
                            o.getString("relayUrl"),
                            o.getString("pcIdentityPub")
                        )
                    )
                }
            }
        } catch (_: Exception) {
            emptyList()
        }
    }

    private fun savePairedPcs(list: List<PairedPc>) {
        val arr = JSONArray()
        list.forEach { pc ->
            arr.put(JSONObject().apply {
                put("deviceId", pc.deviceId)
                put("deviceName", pc.deviceName)
                put("relayUrl", pc.relayUrl)
                put("pcIdentityPub", pc.pcIdentityPub)
            })
        }
        prefs.edit().putString("list", arr.toString()).apply()
    }
}

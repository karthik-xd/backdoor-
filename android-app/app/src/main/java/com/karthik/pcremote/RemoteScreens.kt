package com.karthik.pcremote

import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculatePan
import androidx.compose.foundation.gestures.calculateZoom
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.*
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.roundToInt

@Composable
fun PairScreen(
    repo: RemoteRepository,
    pairedPcs: List<PairedPc>,
    status: ConnectionStatus,
    activeDeviceId: String?,
    onScanQr: () -> Unit,
    initialQrPayload: String?,
    onQrConsumed: () -> Unit = {},
    onReturnToSession: (() -> Unit)? = null
) {
    var relayUrl by rememberSaveable { mutableStateOf("ws://127.0.0.1:8080/ws") }
    var deviceId by rememberSaveable { mutableStateOf("") }
    var deviceName by rememberSaveable { mutableStateOf("") }
    var pin by rememberSaveable { mutableStateOf("") }
    var pcPub by rememberSaveable { mutableStateOf("") }
    var rawJson by rememberSaveable { mutableStateOf("") }

    LaunchedEffect(initialQrPayload) {
        if (!initialQrPayload.isNullOrBlank()) {
            onQrConsumed()
            try {
                val obj = JSONObject(initialQrPayload)
                relayUrl = obj.optString("relayUrl", relayUrl)
                deviceId = obj.optString("deviceId", "")
                deviceName = obj.optString("deviceName", deviceId)
                pin = obj.optString("pin", "")
                pcPub = obj.optString("pcIdentityPub", "")
                if (deviceId.isNotBlank() && pin.isNotBlank()) {
                    repo.pairWithPc(relayUrl, deviceId, deviceName, pin, pcPub)
                }
            } catch (_: Exception) { }
        }
    }

    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            Text("Backdoor", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.Bold)
            Spacer(Modifier.height(4.dp))
            StatusBanner(status)
            if (onReturnToSession != null) {
                Spacer(Modifier.height(8.dp))
                Button(onClick = onReturnToSession, modifier = Modifier.fillMaxWidth()) {
                    Text("Open Active Remote")
                }
            }
            if (status is ConnectionStatus.Connecting || status is ConnectionStatus.WaitingApproval) {
                TextButton(onClick = { repo.disconnect() }) {
                    Text("Cancel")
                }
            }
        }

        if (pairedPcs.isNotEmpty()) {
            item {
                Text("Saved PCs", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
            }
            items(pairedPcs, key = { it.deviceId }) { pc ->
                Card(modifier = Modifier.fillMaxWidth()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(14.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(pc.deviceName, fontWeight = FontWeight.SemiBold)
                            Text("${pc.deviceId} • ${pc.relayUrl}", style = MaterialTheme.typography.bodySmall)
                        }
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            if (activeDeviceId == pc.deviceId) {
                                OutlinedButton(onClick = { repo.disconnectDevice(pc.deviceId) }) {
                                    Text("Disconnect")
                                }
                            } else {
                                Button(onClick = { repo.connect(pc) }) {
                                    Text("Connect")
                                }
                            }
                            IconButton(onClick = { repo.removePairedPc(pc.deviceId) }) {
                                Icon(Icons.Default.Delete, contentDescription = "Remove")
                            }
                        }
                    }
                }
            }
        }

        item {
            Card(modifier = Modifier.fillMaxWidth()) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Text("Pair New PC", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                    Button(
                        onClick = onScanQr,
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Icon(Icons.Default.QrCodeScanner, contentDescription = null)
                        Spacer(Modifier.width(8.dp))
                        Text("Scan Terminal QR Code")
                    }

                    OutlinedTextField(
                        value = rawJson,
                        onValueChange = {
                            rawJson = it
                            try {
                                val o = JSONObject(it)
                                relayUrl = o.optString("relayUrl", relayUrl)
                                deviceId = o.optString("deviceId", deviceId)
                                deviceName = o.optString("deviceName", deviceName)
                                pin = o.optString("pin", pin)
                                pcPub = o.optString("pcIdentityPub", pcPub)
                            } catch (_: Exception) { }
                        },
                        label = { Text("Or paste Pairing JSON") },
                        modifier = Modifier.fillMaxWidth(),
                        singleLine = true
                    )

                    OutlinedTextField(
                        value = relayUrl,
                        onValueChange = { relayUrl = it },
                        label = { Text("Relay URL (ws:// or wss://)") },
                        modifier = Modifier.fillMaxWidth(),
                        singleLine = true
                    )

                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = deviceId,
                            onValueChange = { deviceId = it },
                            label = { Text("Device ID") },
                            modifier = Modifier.weight(1f),
                            singleLine = true
                        )
                        OutlinedTextField(
                            value = pin,
                            onValueChange = { pin = it },
                            label = { Text("6-digit PIN") },
                            modifier = Modifier.weight(0.7f),
                            singleLine = true
                        )
                    }

                    Button(
                        onClick = { repo.pairWithPc(relayUrl, deviceId, deviceName, pin, pcPub) },
                        enabled = deviceId.isNotBlank() && pin.isNotBlank(),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text("Pair & Connect")
                    }
                }
            }
        }
    }
}

@Composable
fun StatusBanner(status: ConnectionStatus) {
    val (label, color) = when (status) {
        ConnectionStatus.Disconnected -> "Disconnected" to MaterialTheme.colorScheme.surfaceVariant
        is ConnectionStatus.Connecting -> status.label to MaterialTheme.colorScheme.secondaryContainer
        is ConnectionStatus.WaitingApproval -> status.label to MaterialTheme.colorScheme.tertiaryContainer
        is ConnectionStatus.Connected -> "Connected: ${status.pcName}" to Color(0xFF1B5E20)
        is ConnectionStatus.Error -> "Error: ${status.message}" to MaterialTheme.colorScheme.errorContainer
    }
    Surface(
        color = color,
        shape = RoundedCornerShape(10.dp),
        modifier = Modifier.fillMaxWidth()
    ) {
        Text(
            text = label,
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
            style = MaterialTheme.typography.bodyMedium,
            fontWeight = FontWeight.Medium
        )
    }
}

@Composable
fun TrackpadScreen(repo: RemoteRepository) {
    var typedText by rememberSaveable { mutableStateOf("") }
    var ctrl by rememberSaveable { mutableStateOf(false) }
    var alt by rememberSaveable { mutableStateOf(false) }
    var shift by rememberSaveable { mutableStateOf(false) }
    var win by rememberSaveable { mutableStateOf(false) }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .padding(12.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        // Touchpad Surface
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .weight(1f)
                .clip(RoundedCornerShape(16.dp))
                .background(Color(0xFF1E222B))
                .pointerInput(Unit) {
                    awaitEachGesture {
                        val first = awaitFirstDown(requireUnconsumed = false)
                        var prev = first.position
                        var moved = false
                        var maxPointers = 1
                        var accumDx = 0f
                        var accumDy = 0f

                        while (true) {
                            val event = awaitPointerEvent()
                            val active = event.changes.filter { it.pressed }
                            if (active.size > maxPointers) maxPointers = active.size
                            if (active.isEmpty()) break

                            if (active.size == 1) {
                                val curr = active[0].position
                                val dx = (curr.x - prev.x) * 1.4f
                                val dy = (curr.y - prev.y) * 1.4f
                                prev = curr
                                if (abs(dx) > 0.5f || abs(dy) > 0.5f) {
                                    moved = true
                                    accumDx += dx
                                    accumDy += dy
                                    val ix = accumDx.roundToInt()
                                    val iy = accumDy.roundToInt()
                                    if (ix != 0 || iy != 0) {
                                        repo.sendMouseMove(ix, iy)
                                        accumDx -= ix
                                        accumDy -= iy
                                    }
                                }
                            } else if (active.size >= 2) {
                                val curr = active[0].position
                                val dy = curr.y - prev.y
                                prev = curr
                                if (abs(dy) > 2f) {
                                    moved = true
                                    repo.sendMouseScroll((dy * 3f).roundToInt())
                                }
                            }
                            event.changes.forEach { it.consume() }
                        }

                        if (!moved) {
                            if (maxPointers >= 2) repo.sendMouseClick("right")
                            else repo.sendMouseClick("left")
                        }
                    }
                },
            contentAlignment = Alignment.Center
        ) {
            Text(
                "1-finger: move / tap click\n2-finger: scroll / tap right-click",
                color = Color(0xFF8A94A6),
                style = MaterialTheme.typography.bodyMedium
            )
        }

        // Mouse buttons
        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            FilledTonalButton(onClick = { repo.sendMouseClick("left") }, modifier = Modifier.weight(1f)) { Text("Left Click") }
            FilledTonalButton(onClick = { repo.sendMouseClick("middle") }, modifier = Modifier.weight(0.6f)) { Text("Mid") }
            FilledTonalButton(onClick = { repo.sendMouseClick("right") }, modifier = Modifier.weight(1f)) { Text("Right Click") }
        }

        // Sticky modifiers
        LazyRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            item { FilterChip(selected = ctrl, onClick = { ctrl = !ctrl }, label = { Text("Ctrl") }) }
            item { FilterChip(selected = alt, onClick = { alt = !alt }, label = { Text("Alt") }) }
            item { FilterChip(selected = shift, onClick = { shift = !shift }, label = { Text("Shift") }) }
            item { FilterChip(selected = win, onClick = { win = !win }, label = { Text("Win") }) }
            item { AssistChip(onClick = { repo.sendKey(0x25, alt = true) }, label = { Text("PC Back") }) }
            item { AssistChip(onClick = { repo.sendKey(0x1B, ctrl, alt, shift, win) }, label = { Text("Esc") }) }
            item { AssistChip(onClick = { repo.sendKey(0x09, ctrl, alt, shift, win) }, label = { Text("Tab") }) }
            item { AssistChip(onClick = { repo.sendKey(0x0D, ctrl, alt, shift, win) }, label = { Text("Enter") }) }
            item { AssistChip(onClick = { repo.sendKey(0x08, ctrl, alt, shift, win) }, label = { Text("Bksp") }) }
        }

        // Text sender + Media
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            OutlinedTextField(
                value = typedText,
                onValueChange = { next ->
                    if ((ctrl || alt || win) && next.length > typedText.length) {
                        val added = next.substring(typedText.length)
                        added.uppercase().forEach { ch ->
                            repo.sendKey(ch.code, ctrl, alt, shift, win)
                        }
                        ctrl = false; alt = false; shift = false; win = false
                    } else {
                        repo.sendTextDiff(typedText, next)
                    }
                    typedText = next
                },
                label = { Text("Type to PC...") },
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Text,
                    autoCorrect = false,
                    imeAction = ImeAction.Send
                ),
                keyboardActions = KeyboardActions(
                    onSend = { repo.sendKey(0x0D); typedText = "" }
                ),
                modifier = Modifier
                    .weight(1f)
                    .onPreviewKeyEvent {
                        if (it.type == KeyEventType.KeyDown && it.key == Key.Backspace && typedText.isEmpty()) {
                            repo.sendKey(0x08)
                            true
                        } else false
                    },
                singleLine = true
            )
            IconButton(onClick = { repo.sendKey(0x0D); typedText = "" }) {
                Icon(Icons.AutoMirrored.Filled.KeyboardReturn, contentDescription = "Enter")
            }
        }

        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceEvenly) {
            IconButton(onClick = { repo.sendMedia("prev") }) { Icon(Icons.Default.SkipPrevious, "Prev") }
            IconButton(onClick = { repo.sendMedia("play_pause") }) { Icon(Icons.Default.PlayArrow, "Play/Pause") }
            IconButton(onClick = { repo.sendMedia("stop") }) { Icon(Icons.Default.Stop, "Stop") }
            IconButton(onClick = { repo.sendMedia("next") }) { Icon(Icons.Default.SkipNext, "Next") }
        }
    }
}

@Composable
fun FullscreenTouchScreen(
    repo: RemoteRepository,
    screen: ScreenUiState,
    apps: List<AppItem>,
    isFullscreen: Boolean,
    onToggleFullscreen: () -> Unit
) {
    var scale by remember { mutableFloatStateOf(1f) }
    var offset by remember { mutableStateOf(Offset.Zero) }
    var boxSize by remember { mutableStateOf(IntSize(1, 1)) }
    var scrollMode by rememberSaveable { mutableStateOf(true) }
    var showKeyboard by rememberSaveable { mutableStateOf(false) }
    var typedText by remember { mutableStateOf("") }

    val focusRequester = remember { FocusRequester() }
    val keyboardController = LocalSoftwareKeyboardController.current
    val keyboardFocusEvent by repo.keyboardFocusEvent.collectAsState()

    BackHandler(enabled = showKeyboard) {
        showKeyboard = false
    }
    BackHandler(enabled = isFullscreen && !showKeyboard) {
        onToggleFullscreen()
    }

    LaunchedEffect(keyboardFocusEvent) {
        if (keyboardFocusEvent > 0L) {
            showKeyboard = true
        }
    }

    LaunchedEffect(showKeyboard) {
        if (showKeyboard) {
            focusRequester.requestFocus()
            keyboardController?.show()
        } else {
            keyboardController?.hide()
            typedText = ""
        }
    }

    LaunchedEffect(boxSize.width > boxSize.height) {
        scale = 1f
        offset = Offset.Zero
    }

    Column(modifier = Modifier.fillMaxSize()) {
        if (!isFullscreen) {
            Surface(tonalElevation = 2.dp, modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 8.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(4.dp)
                ) {
                    LazyRow(
                        modifier = Modifier.weight(1f),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        item {
                            Text(
                                if (screen.streaming) screen.appName else "Desktop hidden",
                                style = MaterialTheme.typography.labelLarge,
                                maxLines = 1
                            )
                        }
                        item {
                            FilterChip(
                                selected = scrollMode,
                                onClick = { scrollMode = !scrollMode },
                                label = { Text(if (scrollMode) "Scroll" else "Drag") }
                            )
                        }
                        item {
                            FilterChip(
                                selected = screen.maxWidth == 960,
                                onClick = { repo.updateStreamConfig(960, 24, 50) },
                                label = { Text("540p") }
                            )
                        }
                        item {
                            FilterChip(
                                selected = screen.maxWidth == 1280,
                                onClick = { repo.updateStreamConfig(1280, 30, 60) },
                                label = { Text("720p") }
                            )
                        }
                        item {
                            FilterChip(
                                selected = screen.maxWidth == 1920,
                                onClick = { repo.updateStreamConfig(1920, 30, 72) },
                                label = { Text("1080p") }
                            )
                        }
                    }
                    IconButton(onClick = { showKeyboard = !showKeyboard }) {
                        Icon(Icons.Default.Keyboard, contentDescription = "Keyboard")
                    }
                    FilledTonalIconButton(onClick = onToggleFullscreen) {
                        Icon(Icons.Default.Fullscreen, contentDescription = "Fullscreen Mode")
                    }
                }
            }
        }

        val bmp = screen.bitmap
        if (!screen.streaming || bmp == null) {
            Box(modifier = Modifier.fillMaxSize()) {
                Column(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(24.dp),
                    verticalArrangement = Arrangement.Center,
                    horizontalAlignment = Alignment.CenterHorizontally
                ) {
                    Icon(
                        Icons.Default.Fullscreen,
                        contentDescription = null,
                        modifier = Modifier.size(64.dp),
                        tint = MaterialTheme.colorScheme.primary
                    )
                    Spacer(Modifier.height(12.dp))
                    Text(
                        "Fullscreen Touch Ready",
                        style = MaterialTheme.typography.titleLarge,
                        fontWeight = FontWeight.Bold
                    )
                    Spacer(Modifier.height(6.dp))
                    Text(
                        "PC desktop is hidden. Open any app on your PC or launch one below to control it by touch (tap = left click, double-tap = right click, swipe = scroll).",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Spacer(Modifier.height(16.dp))
                    LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        items(apps, key = { it.id }) { app ->
                            Button(onClick = { repo.launchApp(app) }) {
                                Text("Open ${app.name}")
                            }
                        }
                    }
                }
                if (isFullscreen) {
                    FilledTonalIconButton(
                        onClick = onToggleFullscreen,
                        modifier = Modifier
                            .align(Alignment.TopEnd)
                            .padding(12.dp)
                    ) {
                        Icon(Icons.Default.FullscreenExit, contentDescription = "Exit Fullscreen")
                    }
                }
            }
        } else {
            val touchScope = rememberCoroutineScope()
            val currentBmp by rememberUpdatedState(bmp)
            val currentBoxSize by rememberUpdatedState(boxSize)
            val currentScrollMode by rememberUpdatedState(scrollMode)
            val currentScale by rememberUpdatedState(scale)
            val currentOffset by rememberUpdatedState(offset)

            var pendingTapJob by remember { mutableStateOf<Job?>(null) }
            var lastTapTime by remember { mutableLongStateOf(0L) }
            var lastTapPos by remember { mutableStateOf(Offset.Zero) }

            val mapTouchToImageNorm: (Offset) -> Pair<Double, Double> = { pos ->
                val w = currentBoxSize.width.toFloat().coerceAtLeast(1f)
                val h = currentBoxSize.height.toFloat().coerceAtLeast(1f)
                val ux = (pos.x - currentOffset.x - w / 2f) / currentScale + w / 2f
                val uy = (pos.y - currentOffset.y - h / 2f) / currentScale + h / 2f

                val bmpW = currentBmp.width.toFloat().coerceAtLeast(1f)
                val bmpH = currentBmp.height.toFloat().coerceAtLeast(1f)
                val fit = minOf(w / bmpW, h / bmpH)
                val drawnW = bmpW * fit
                val drawnH = bmpH * fit
                val left = (w - drawnW) / 2f
                val top = (h - drawnH) / 2f

                val nx = ((ux - left) / drawnW).coerceIn(0f, 1f).toDouble()
                val ny = ((uy - top) / drawnH).coerceIn(0f, 1f).toDouble()
                nx to ny
            }

            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f)
                    .background(Color.Black)
                    .onSizeChanged { boxSize = it }
                    .pointerInput(Unit) {
                        val slop = viewConfiguration.touchSlop
                        awaitEachGesture {
                            val down = awaitFirstDown(requireUnconsumed = false)
                            val downTime = System.currentTimeMillis()
                            var prevPos = down.position
                            var dragging1Finger = false
                            var zooming = false
                            var movedToStart = false
                            var accumScrollY = 0f
                            var accumScrollX = 0f

                            while (true) {
                                val event = awaitPointerEvent()
                                val pressed = event.changes.filter { it.pressed }
                                if (pressed.isEmpty()) {
                                    if (dragging1Finger && !currentScrollMode) {
                                        val (nx, ny) = mapTouchToImageNorm(prevPos)
                                        repo.sendMouseAbsolute(nx, ny, "left", "up")
                                    } else if (!dragging1Finger && !zooming) {
                                        val upTime = System.currentTimeMillis()
                                        val heldMs = upTime - downTime
                                        val (nx, ny) = mapTouchToImageNorm(down.position)
                                        if (heldMs >= 450L) {
                                            pendingTapJob?.cancel()
                                            pendingTapJob = null
                                            lastTapTime = 0L
                                            repo.sendMouseAbsolute(nx, ny, "left", "double")
                                        } else if (pendingTapJob?.isActive == true &&
                                            (upTime - lastTapTime) <= 240L &&
                                            (down.position - lastTapPos).getDistance() <= 80f
                                        ) {
                                            pendingTapJob?.cancel()
                                            pendingTapJob = null
                                            lastTapTime = 0L
                                            repo.sendMouseAbsolute(nx, ny, "right", "click")
                                        } else {
                                            lastTapTime = upTime
                                            lastTapPos = down.position
                                            pendingTapJob?.cancel()
                                            pendingTapJob = touchScope.launch {
                                                delay(190L)
                                                repo.sendMouseAbsolute(nx, ny, "left", "click")
                                            }
                                        }
                                    }
                                    break
                                }

                                if (pressed.size >= 2) {
                                    zooming = true
                                    pendingTapJob?.cancel()
                                    pendingTapJob = null
                                    if (dragging1Finger && !currentScrollMode) {
                                        val (nx, ny) = mapTouchToImageNorm(prevPos)
                                        repo.sendMouseAbsolute(nx, ny, "left", "up")
                                        dragging1Finger = false
                                    }
                                    val zoom = event.calculateZoom()
                                    val pan = event.calculatePan()
                                    scale = (scale * zoom).coerceIn(1f, 4f)
                                    offset = if (scale > 1f) offset + pan else Offset.Zero
                                    event.changes.forEach { it.consume() }
                                } else if (!zooming) {
                                    val curr = pressed[0].position
                                    val totalDist = (curr - down.position).getDistance()
                                    if (!dragging1Finger && totalDist > slop) {
                                        dragging1Finger = true
                                        pendingTapJob?.cancel()
                                        pendingTapJob = null
                                        val (sx, sy) = mapTouchToImageNorm(down.position)
                                        if (currentScrollMode) {
                                            repo.sendMouseAbsolute(sx, sy, "none", "move")
                                            movedToStart = true
                                        } else {
                                            repo.sendMouseAbsolute(sx, sy, "left", "down")
                                        }
                                        prevPos = curr
                                    } else if (dragging1Finger) {
                                        val dx = curr.x - prevPos.x
                                        val dy = curr.y - prevPos.y
                                        prevPos = curr
                                        if (currentScrollMode) {
                                            if (!movedToStart) {
                                                val (sx, sy) = mapTouchToImageNorm(down.position)
                                                repo.sendMouseAbsolute(sx, sy, "none", "move")
                                                movedToStart = true
                                            }
                                            accumScrollY += dy * 5f
                                            accumScrollX -= dx * 5f
                                            val iy = accumScrollY.roundToInt()
                                            val ix = accumScrollX.roundToInt()
                                            if (abs(iy) >= 40 || abs(ix) >= 40) {
                                                repo.sendMouseScroll(iy, ix)
                                                accumScrollY = 0f
                                                accumScrollX = 0f
                                            }
                                        } else {
                                            val (nx, ny) = mapTouchToImageNorm(curr)
                                            repo.sendMouseAbsolute(nx, ny, "none", "move")
                                        }
                                        event.changes.forEach { it.consume() }
                                    }
                                }
                            }
                        }
                    },
                contentAlignment = Alignment.Center
            ) {
                Image(
                    bitmap = bmp.asImageBitmap(),
                    contentDescription = screen.windowTitle,
                    contentScale = ContentScale.Fit,
                    modifier = Modifier
                        .fillMaxSize()
                        .graphicsLayer(
                            scaleX = scale,
                            scaleY = scale,
                            translationX = offset.x,
                            translationY = offset.y
                        )
                )

                if (isFullscreen) {
                    Row(
                        modifier = Modifier
                            .align(Alignment.TopCenter)
                            .padding(top = 6.dp),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        FilledTonalIconButton(onClick = { scrollMode = !scrollMode }) {
                            Icon(
                                if (scrollMode) Icons.Default.SwapVert else Icons.Default.PanTool,
                                contentDescription = if (scrollMode) "Scroll Mode" else "Drag Mode"
                            )
                        }
                        FilledTonalIconButton(onClick = { showKeyboard = !showKeyboard }) {
                            Icon(Icons.Default.Keyboard, contentDescription = "Keyboard")
                        }
                        FilledTonalIconButton(onClick = onToggleFullscreen) {
                            Icon(Icons.Default.FullscreenExit, contentDescription = "Exit Fullscreen")
                        }
                    }
                }
            }

            if (showKeyboard) {
                Surface(tonalElevation = 6.dp, modifier = Modifier.fillMaxWidth()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 8.dp, vertical = 6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        OutlinedTextField(
                            value = typedText,
                            onValueChange = { next ->
                                repo.sendTextDiff(typedText, next)
                                typedText = next
                            },
                            placeholder = { Text("Type into PC text bar...") },
                            keyboardOptions = KeyboardOptions(
                                keyboardType = KeyboardType.Text,
                                autoCorrect = false,
                                imeAction = ImeAction.Send
                            ),
                            keyboardActions = KeyboardActions(
                                onSend = { repo.sendKey(0x0D); typedText = "" }
                            ),
                            modifier = Modifier
                                .weight(1f)
                                .focusRequester(focusRequester)
                                .onPreviewKeyEvent {
                                    if (it.type == KeyEventType.KeyDown && it.key == Key.Backspace && typedText.isEmpty()) {
                                        repo.sendKey(0x08)
                                        true
                                    } else false
                                },
                            singleLine = true
                        )
                        IconButton(onClick = { repo.sendKey(0x0D); typedText = "" }) {
                            Icon(Icons.AutoMirrored.Filled.KeyboardReturn, contentDescription = "Enter")
                        }
                        IconButton(onClick = { repo.sendKey(0x08) }) {
                            Icon(Icons.AutoMirrored.Filled.Backspace, contentDescription = "Backspace")
                        }
                        IconButton(onClick = { showKeyboard = false }) {
                            Icon(Icons.Default.Close, contentDescription = "Hide Keyboard")
                        }
                    }
                }
            }
        }
    }
}

@Composable
fun AppsMacrosScreen(
    repo: RemoteRepository,
    apps: List<AppItem>,
    runningApps: List<RunningAppItem>,
    macros: List<MacroItem>,
    contextApp: String,
    contextActions: List<ContextAction>
) {
    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .padding(14.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        item {
            Text("Active App: $contextApp", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
            Spacer(Modifier.height(6.dp))
            if (contextActions.isEmpty()) {
                Text("No app active (desktop hidden).", style = MaterialTheme.typography.bodySmall)
            } else {
                LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    items(contextActions) { act ->
                        FilledTonalButton(onClick = {
                            repo.sendKey(act.vk, act.ctrl, act.alt, act.shift, act.win)
                        }) {
                            Text(act.label)
                        }
                    }
                }
            }
        }

        item {
            Text("Running on PC (${runningApps.size})", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
        }
        if (runningApps.isEmpty()) {
            item {
                Text("No open apps detected on PC.", style = MaterialTheme.typography.bodySmall)
            }
        } else {
            items(runningApps, key = { it.hwnd }) { win ->
                Card(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable { repo.focusRunningApp(win.hwnd, openFullscreen = true) }
                ) {
                    Column(modifier = Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    "${win.process}${if (win.active) " (Active)" else if (win.minimized) " (Minimized)" else ""}",
                                    fontWeight = FontWeight.SemiBold,
                                    color = if (win.active) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurface
                                )
                                Text(win.title, style = MaterialTheme.typography.bodySmall, maxLines = 1)
                            }
                        }
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            Button(onClick = { repo.focusRunningApp(win.hwnd, openFullscreen = true) }) {
                                Text("Open")
                            }
                            if (win.exePath.isNotBlank()) {
                                OutlinedButton(onClick = { repo.pinRunningApp(win) }) {
                                    Text("Pin")
                                }
                            }
                            TextButton(onClick = { repo.closeRunningApp(win.hwnd) }) {
                                Text("Close", color = MaterialTheme.colorScheme.error)
                            }
                        }
                    }
                }
            }
        }

        item {
            Text("Saved Apps (${apps.size})", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.height(6.dp))
            LazyVerticalGrid(
                columns = GridCells.Fixed(2),
                modifier = Modifier.heightIn(max = 360.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                items(apps, key = { it.id }) { app ->
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(4.dp)
                    ) {
                        ElevatedButton(
                            onClick = { repo.launchApp(app) },
                            modifier = Modifier.weight(1f)
                        ) {
                            Text(app.name, maxLines = 1)
                        }
                        IconButton(onClick = { repo.unpinApp(app.id) }, modifier = Modifier.size(32.dp)) {
                            Icon(Icons.Default.Close, contentDescription = "Remove", modifier = Modifier.size(16.dp))
                        }
                    }
                }
            }
        }

        item {
            Text("Macros", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.height(6.dp))
            LazyVerticalGrid(
                columns = GridCells.Fixed(2),
                modifier = Modifier.heightIn(max = 260.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                items(macros, key = { it.id }) { macro ->
                    OutlinedButton(onClick = { repo.runMacro(macro.id) }) {
                        Text(macro.name, maxLines = 1)
                    }
                }
            }
        }
    }
}

@Composable
fun ToolsScreen(
    repo: RemoteRepository,
    camera: CameraUiState,
    terminalLog: List<TerminalEntry>,
    terminalCwd: String,
    drives: List<DriveItem>,
    places: List<PlaceItem>,
    currentDir: String,
    parentDir: String,
    files: List<FileEntry>,
    fileStatus: String?,
    fileClipboard: FileClipboard?,
    pendingForceDelete: Pair<String, String>?
) {
    var mode by rememberSaveable { mutableIntStateOf(2) } // 0 = Terminal, 1 = Camera, 2 = Files
    var shell by rememberSaveable { mutableStateOf("cmd") }
    var commandInput by rememberSaveable { mutableStateOf("") }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .padding(12.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            FilterChip(
                selected = mode == 2,
                onClick = { mode = 2 },
                leadingIcon = { Icon(Icons.Default.Folder, null) },
                label = { Text("Files") },
                modifier = Modifier.weight(1f)
            )
            FilterChip(
                selected = mode == 0,
                onClick = { mode = 0 },
                leadingIcon = { Icon(Icons.Default.Terminal, null) },
                label = { Text("Terminal") },
                modifier = Modifier.weight(1f)
            )
            FilterChip(
                selected = mode == 1,
                onClick = { mode = 1 },
                leadingIcon = { Icon(Icons.Default.Videocam, null) },
                label = { Text("Camera") },
                modifier = Modifier.weight(1f)
            )
        }

        if (mode == 2) {
            FileExplorerSection(
                repo = repo,
                drives = drives,
                places = places,
                currentDir = currentDir,
                parentDir = parentDir,
                files = files,
                fileStatus = fileStatus,
                fileClipboard = fileClipboard,
                pendingForceDelete = pendingForceDelete,
                onOpenTerminalAt = { dir ->
                    repo.setTerminalCwd(dir)
                    mode = 0
                },
                modifier = Modifier.weight(1f)
            )
        } else if (mode == 0) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    terminalCwd,
                    style = MaterialTheme.typography.labelSmall,
                    maxLines = 1,
                    modifier = Modifier.weight(1f)
                )
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    FilterChip(selected = shell == "cmd", onClick = { shell = "cmd" }, label = { Text("CMD") })
                    FilterChip(selected = shell == "ps", onClick = { shell = "ps" }, label = { Text("PS") })
                    TextButton(onClick = { repo.clearTerminal() }) { Text("Clear") }
                }
            }

            LazyRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                items(listOf("whoami", "ipconfig", "dir", "tasklist")) { quick ->
                    AssistChip(onClick = { repo.execTerminal(shell, quick) }, label = { Text(quick) })
                }
            }

            LazyColumn(
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f)
                    .clip(RoundedCornerShape(12.dp))
                    .background(Color(0xFF0E1117))
                    .padding(10.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                items(terminalLog) { entry ->
                    Column {
                        Text(
                            "${entry.cwd}> ${entry.command}",
                            color = Color(0xFF64B5F6),
                            fontFamily = FontFamily.Monospace,
                            style = MaterialTheme.typography.bodySmall
                        )
                        Text(
                            entry.output,
                            color = if (entry.isError) Color(0xFFEF9A9A) else Color(0xFFE0E0E0),
                            fontFamily = FontFamily.Monospace,
                            style = MaterialTheme.typography.bodySmall
                        )
                    }
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                OutlinedTextField(
                    value = commandInput,
                    onValueChange = { commandInput = it },
                    placeholder = { Text("Enter PC command...") },
                    keyboardOptions = KeyboardOptions(autoCorrect = false, imeAction = ImeAction.Send),
                    keyboardActions = KeyboardActions(onSend = {
                        repo.execTerminal(shell, commandInput)
                        commandInput = ""
                    }),
                    modifier = Modifier.weight(1f),
                    singleLine = true
                )
                Button(onClick = {
                    repo.execTerminal(shell, commandInput)
                    commandInput = ""
                }) {
                    Text("Run")
                }
            }
        } else {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    if (camera.name.isNotBlank()) camera.name else "PC Webcam",
                    style = MaterialTheme.typography.titleMedium,
                    modifier = Modifier.weight(1f)
                )
                if (camera.active) {
                    Button(
                        onClick = { repo.stopCamera() },
                        colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                    ) {
                        Text("Stop Camera")
                    }
                } else {
                    Button(onClick = { repo.startCamera() }) {
                        Text("Start Camera")
                    }
                }
            }

            camera.error?.let { err ->
                Text(err, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            }

            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f)
                    .clip(RoundedCornerShape(12.dp))
                    .background(Color.Black),
                contentAlignment = Alignment.Center
            ) {
                val bmp = camera.bitmap
                if (camera.active && bmp != null) {
                    Image(
                        bitmap = bmp.asImageBitmap(),
                        contentDescription = camera.name,
                        contentScale = ContentScale.Fit,
                        modifier = Modifier.fillMaxSize()
                    )
                } else {
                    Text(
                        if (camera.active) "Starting webcam..." else "Tap Start Camera to view PC webcam.",
                        color = Color(0xFF9E9E9E)
                    )
                }
            }
        }
    }
}

@Composable
private fun FileExplorerSection(
    repo: RemoteRepository,
    drives: List<DriveItem>,
    places: List<PlaceItem>,
    currentDir: String,
    parentDir: String,
    files: List<FileEntry>,
    fileStatus: String?,
    fileClipboard: FileClipboard?,
    pendingForceDelete: Pair<String, String>?,
    onOpenTerminalAt: (String) -> Unit,
    modifier: Modifier = Modifier
) {
    val clipboardManager = LocalClipboardManager.current
    var pathInput by rememberSaveable { mutableStateOf("") }
    var uploadTargetDir by rememberSaveable { mutableStateOf("") }
    var pendingDownloadEntry by remember { mutableStateOf<FileEntry?>(null) }
    var pendingDeleteEntry by remember { mutableStateOf<FileEntry?>(null) }
    var pendingRenameEntry by remember { mutableStateOf<FileEntry?>(null) }
    var renameInput by remember { mutableStateOf("") }
    var showNewFolderDialog by remember { mutableStateOf(false) }
    var newFolderName by remember { mutableStateOf("") }

    LaunchedEffect(Unit) {
        if (drives.isEmpty() && currentDir.isBlank()) {
            repo.loadFileRoots()
        }
    }

    LaunchedEffect(currentDir) {
        pathInput = currentDir
    }

    BackHandler(enabled = currentDir.isNotBlank()) {
        if (parentDir.isNotBlank()) repo.listFiles(parentDir) else repo.loadFileRoots()
    }

    val uploadLauncher = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null && uploadTargetDir.isNotBlank()) {
            repo.uploadFileToPc(uploadTargetDir, uri)
        }
    }

    val saveAsLauncher = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("*/*")) { uri ->
        val entry = pendingDownloadEntry
        pendingDownloadEntry = null
        if (uri != null && entry != null) {
            repo.downloadFileFromPc(entry, uri)
        }
    }

    Column(modifier = modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        // Location bar + copy path + up + home
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            IconButton(onClick = { repo.loadFileRoots() }) {
                Icon(Icons.Default.Home, contentDescription = "Drives")
            }
            IconButton(
                onClick = { if (parentDir.isNotBlank()) repo.listFiles(parentDir) else repo.loadFileRoots() },
                enabled = currentDir.isNotBlank()
            ) {
                Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Up")
            }
            OutlinedTextField(
                value = pathInput,
                onValueChange = { pathInput = it },
                placeholder = { Text("C:\\path\\to\\folder") },
                keyboardOptions = KeyboardOptions(autoCorrect = false, imeAction = ImeAction.Go),
                keyboardActions = KeyboardActions(onGo = { repo.listFiles(pathInput) }),
                modifier = Modifier.weight(1f),
                singleLine = true
            )
            IconButton(onClick = { repo.listFiles(pathInput) }) {
                Icon(Icons.Default.Refresh, contentDescription = "Open / Refresh")
            }
            if (currentDir.isNotBlank()) {
                IconButton(onClick = {
                    clipboardManager.setText(AnnotatedString(currentDir))
                }) {
                    Icon(Icons.Default.ContentCopy, contentDescription = "Copy Location")
                }
            }
        }

        // Folder action row: New Folder, Upload Here, Paste Here
        if (currentDir.isNotBlank()) {
            LazyRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                item {
                    FilledTonalButton(onClick = {
                        uploadTargetDir = currentDir
                        uploadLauncher.launch(arrayOf("*/*"))
                    }) {
                        Icon(Icons.Default.Upload, null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("Upload Here")
                    }
                }
                item {
                    OutlinedButton(onClick = {
                        newFolderName = ""
                        showNewFolderDialog = true
                    }) {
                        Icon(Icons.Default.CreateNewFolder, null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("New Folder")
                    }
                }
                item {
                    OutlinedButton(onClick = { onOpenTerminalAt(currentDir) }) {
                        Icon(Icons.Default.Terminal, null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("Open CMD Here")
                    }
                }
                if (fileClipboard != null) {
                    item {
                        Button(onClick = { repo.pasteClipboard(currentDir) }) {
                            Text("${if (fileClipboard.isMove) "Move" else "Paste"} '${fileClipboard.entry.name}'")
                        }
                    }
                    item {
                        TextButton(onClick = { repo.setFileClipboard(null) }) { Text("Clear") }
                    }
                }
            }
        }

        fileStatus?.let { st ->
            Surface(color = MaterialTheme.colorScheme.secondaryContainer, shape = RoundedCornerShape(8.dp)) {
                Text(
                    st,
                    style = MaterialTheme.typography.bodySmall,
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 10.dp, vertical = 6.dp)
                )
            }
        }

        LazyColumn(
            modifier = Modifier
                .fillMaxWidth()
                .weight(1f),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            if (currentDir.isBlank()) {
                item {
                    Text("Quick Folders", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
                }
                items(places, key = { it.path }) { place ->
                    Card(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable { repo.listFiles(place.path) }
                    ) {
                        Row(
                            modifier = Modifier.padding(12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(Icons.Default.FolderSpecial, null, tint = MaterialTheme.colorScheme.primary)
                            Spacer(Modifier.width(10.dp))
                            Column {
                                Text(place.name, fontWeight = FontWeight.SemiBold)
                                Text(place.path, style = MaterialTheme.typography.bodySmall)
                            }
                        }
                    }
                }
                item {
                    Spacer(Modifier.height(4.dp))
                    Text("Drives", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
                }
                items(drives, key = { it.name }) { drive ->
                    Card(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable { repo.listFiles(drive.name) }
                    ) {
                        Row(
                            modifier = Modifier.padding(12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(Icons.Default.Storage, null, tint = MaterialTheme.colorScheme.secondary)
                            Spacer(Modifier.width(10.dp))
                            Column {
                                Text("${drive.name} (${drive.label})", fontWeight = FontWeight.SemiBold)
                                Text(
                                    "${drive.freeMb / 1024} GB free / ${drive.totalMb / 1024} GB",
                                    style = MaterialTheme.typography.bodySmall
                                )
                            }
                        }
                    }
                }
            } else {
                items(files, key = { it.fullPath }) { entry ->
                    var menuOpen by remember { mutableStateOf(false) }
                    Card(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable {
                                if (entry.isDir) repo.listFiles(entry.fullPath)
                                else menuOpen = true
                            }
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(
                                if (entry.isDir) Icons.Default.Folder else Icons.AutoMirrored.Filled.InsertDriveFile,
                                contentDescription = null,
                                tint = if (entry.isDir) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                            )
                            Spacer(Modifier.width(10.dp))
                            Column(modifier = Modifier.weight(1f)) {
                                Text(entry.name, fontWeight = FontWeight.Medium, maxLines = 1)
                                Text(
                                    if (entry.isDir) entry.fullPath
                                    else "${formatFileSize(entry.size)} • ${entry.fullPath}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1
                                )
                            }
                            Box {
                                IconButton(onClick = { menuOpen = true }) {
                                    Icon(Icons.Default.MoreVert, contentDescription = "Actions")
                                }
                                DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                                    if (entry.isDir) {
                                        DropdownMenuItem(
                                            text = { Text("Upload to this folder") },
                                            onClick = {
                                                menuOpen = false
                                                uploadTargetDir = entry.fullPath
                                                uploadLauncher.launch(arrayOf("*/*"))
                                            }
                                        )
                                        DropdownMenuItem(
                                            text = { Text("Open in Terminal") },
                                            onClick = {
                                                menuOpen = false
                                                onOpenTerminalAt(entry.fullPath)
                                            }
                                        )
                                    } else {
                                        DropdownMenuItem(
                                            text = { Text("Download (Downloads/Backdoor)") },
                                            onClick = {
                                                menuOpen = false
                                                repo.downloadFileFromPc(entry)
                                            }
                                        )
                                        DropdownMenuItem(
                                            text = { Text("Download to...") },
                                            onClick = {
                                                menuOpen = false
                                                pendingDownloadEntry = entry
                                                saveAsLauncher.launch(entry.name)
                                            }
                                        )
                                    }
                                    DropdownMenuItem(
                                        text = { Text("Copy") },
                                        onClick = { menuOpen = false; repo.setFileClipboard(entry, isMove = false) }
                                    )
                                    DropdownMenuItem(
                                        text = { Text("Cut (Move)") },
                                        onClick = { menuOpen = false; repo.setFileClipboard(entry, isMove = true) }
                                    )
                                    DropdownMenuItem(
                                        text = { Text("Copy Location") },
                                        onClick = {
                                            menuOpen = false
                                            clipboardManager.setText(AnnotatedString(entry.fullPath))
                                        }
                                    )
                                    DropdownMenuItem(
                                        text = { Text("Rename") },
                                        onClick = {
                                            menuOpen = false
                                            renameInput = entry.name
                                            pendingRenameEntry = entry
                                        }
                                    )
                                    DropdownMenuItem(
                                        text = { Text("Delete", color = MaterialTheme.colorScheme.error) },
                                        onClick = {
                                            menuOpen = false
                                            pendingDeleteEntry = entry
                                        }
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showNewFolderDialog) {
        AlertDialog(
            onDismissRequest = { showNewFolderDialog = false },
            title = { Text("New Folder") },
            text = {
                OutlinedTextField(
                    value = newFolderName,
                    onValueChange = { newFolderName = it },
                    label = { Text("Folder name") },
                    singleLine = true
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    repo.createFolder(currentDir, newFolderName)
                    showNewFolderDialog = false
                }) { Text("Create") }
            },
            dismissButton = {
                TextButton(onClick = { showNewFolderDialog = false }) { Text("Cancel") }
            }
        )
    }

    pendingRenameEntry?.let { entry ->
        AlertDialog(
            onDismissRequest = { pendingRenameEntry = null },
            title = { Text("Rename") },
            text = {
                OutlinedTextField(
                    value = renameInput,
                    onValueChange = { renameInput = it },
                    label = { Text("New name") },
                    singleLine = true
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    repo.renameFile(entry.fullPath, renameInput)
                    pendingRenameEntry = null
                }) { Text("Rename") }
            },
            dismissButton = {
                TextButton(onClick = { pendingRenameEntry = null }) { Text("Cancel") }
            }
        )
    }

    pendingDeleteEntry?.let { entry ->
        AlertDialog(
            onDismissRequest = { pendingDeleteEntry = null },
            title = { Text("Delete ${entry.name}?") },
            text = { Text("Delete permanently on PC:\n${entry.fullPath}") },
            confirmButton = {
                TextButton(onClick = {
                    repo.deleteFile(entry.fullPath)
                    pendingDeleteEntry = null
                }) { Text("Delete", color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = {
                TextButton(onClick = { pendingDeleteEntry = null }) { Text("Cancel") }
            }
        )
    }

    pendingForceDelete?.let { (path, msg) ->
        AlertDialog(
            onDismissRequest = { repo.clearPendingForceDelete() },
            title = { Text("File Locked by App") },
            text = { Text("$msg\n\nClose the locking user app(s) and delete?\n$path") },
            confirmButton = {
                TextButton(onClick = {
                    repo.deleteFile(path, force = true)
                }) { Text("Close App & Delete", color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = {
                TextButton(onClick = { repo.clearPendingForceDelete() }) { Text("Cancel") }
            }
        )
    }
}

private fun formatFileSize(bytes: Long): String = when {
    bytes < 1024 -> "$bytes B"
    bytes < 1024 * 1024 -> "${bytes / 1024} KB"
    bytes < 1024 * 1024 * 1024 -> "${"%.1f".format(bytes / (1024.0 * 1024.0))} MB"
    else -> "${"%.2f".format(bytes / (1024.0 * 1024.0 * 1024.0))} GB"
}

@Composable
fun PowerAudioScreen(
    repo: RemoteRepository,
    audioState: Pair<Int, Boolean>,
    pairedPcs: List<PairedPc>,
    activeDeviceId: String?,
    onDisconnect: () -> Unit
) {
    val (volume, muted) = audioState
    var pendingPowerCmd by rememberSaveable { mutableStateOf<String?>(null) }

    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp)
    ) {
        item {
            Card(modifier = Modifier.fillMaxWidth()) {
                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text("PC Volume: $volume%", style = MaterialTheme.typography.titleMedium)
                        FilledTonalButton(onClick = { repo.setAudio(muted = !muted) }) {
                            Icon(if (muted) Icons.AutoMirrored.Filled.VolumeOff else Icons.AutoMirrored.Filled.VolumeUp, null)
                            Spacer(Modifier.width(6.dp))
                            Text(if (muted) "Unmute" else "Mute")
                        }
                    }
                    Slider(
                        value = volume.toFloat(),
                        onValueChange = { repo.setAudio(volume = it.roundToInt()) },
                        valueRange = 0f..100f
                    )
                }
            }
        }

        item {
            Card(modifier = Modifier.fillMaxWidth()) {
                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text("Power Controls", style = MaterialTheme.typography.titleMedium)
                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(onClick = { repo.sendPower("lock") }, modifier = Modifier.weight(1f)) { Text("Lock") }
                        Button(onClick = { pendingPowerCmd = "sleep" }, modifier = Modifier.weight(1f)) { Text("Sleep") }
                    }
                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilledTonalButton(onClick = { pendingPowerCmd = "restart" }, modifier = Modifier.weight(1f)) { Text("Restart") }
                        Button(
                            onClick = { pendingPowerCmd = "shutdown" },
                            colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error),
                            modifier = Modifier.weight(1f)
                        ) { Text("Shutdown") }
                    }
                }
            }
        }

        item {
            Text("Paired PCs (Disconnect One by One)", style = MaterialTheme.typography.titleMedium)
        }
        items(pairedPcs, key = { it.deviceId }) { pc ->
            val isThisConnected = activeDeviceId == pc.deviceId
            Card(modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(12.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(pc.deviceName, fontWeight = FontWeight.SemiBold)
                        Text(
                            if (isThisConnected) "${pc.deviceId} • Connected" else "${pc.deviceId} • Disconnected",
                            style = MaterialTheme.typography.bodySmall
                        )
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        if (isThisConnected) {
                            OutlinedButton(onClick = { repo.disconnectDevice(pc.deviceId) }) {
                                Text("Disconnect")
                            }
                        } else {
                            Button(onClick = { repo.connect(pc) }) {
                                Text("Connect")
                            }
                        }
                        IconButton(onClick = { repo.removePairedPc(pc.deviceId) }) {
                            Icon(Icons.Default.Delete, contentDescription = "Remove")
                        }
                    }
                }
            }
        }

        item {
            OutlinedButton(onClick = onDisconnect, modifier = Modifier.fillMaxWidth()) {
                Text("Disconnect Active Session")
            }
        }
    }

    pendingPowerCmd?.let { cmd ->
        AlertDialog(
            onDismissRequest = { pendingPowerCmd = null },
            title = { Text("Confirm $cmd") },
            text = { Text("Run '$cmd' on your PC?") },
            confirmButton = {
                TextButton(onClick = {
                    repo.sendPower(cmd)
                    pendingPowerCmd = null
                }) { Text("Confirm") }
            },
            dismissButton = {
                TextButton(onClick = { pendingPowerCmd = null }) { Text("Cancel") }
            }
        )
    }
}

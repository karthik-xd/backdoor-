package com.karthik.pcremote

import android.app.Activity
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Apps
import androidx.compose.material.icons.filled.Fullscreen
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.Terminal
import androidx.compose.material.icons.filled.TouchApp
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalView
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions

class MainActivity : ComponentActivity() {
    private lateinit var repo: RemoteRepository

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        repo = RemoteRepository.getInstance(applicationContext)

        setContent {
            MaterialTheme(colorScheme = darkColorScheme()) {
                PcRemoteApp(repo)
            }
        }
    }
}

@Composable
private fun PcRemoteApp(repo: RemoteRepository) {
    val pairedPcs by repo.pairedPcs.collectAsState()
    val status by repo.status.collectAsState()
    val activeDeviceId by repo.activeDeviceId.collectAsState()
    val screen by repo.screen.collectAsState()
    val camera by repo.camera.collectAsState()
    val terminalLog by repo.terminalLog.collectAsState()
    val terminalCwd by repo.terminalCwd.collectAsState()
    val drives by repo.drives.collectAsState()
    val places by repo.places.collectAsState()
    val currentDir by repo.currentDir.collectAsState()
    val parentDir by repo.parentDir.collectAsState()
    val files by repo.files.collectAsState()
    val fileStatus by repo.fileStatus.collectAsState()
    val fileClipboard by repo.fileClipboard.collectAsState()
    val pendingForceDelete by repo.pendingForceDelete.collectAsState()
    val audio by repo.audio.collectAsState()
    val apps by repo.apps.collectAsState()
    val runningApps by repo.runningApps.collectAsState()
    val macros by repo.macros.collectAsState()
    val contextApp by repo.contextApp.collectAsState()
    val contextActions by repo.contextActions.collectAsState()
    val autoOpenEvent by repo.autoOpenStreamEvent.collectAsState()

    var scannedQr by rememberSaveable { mutableStateOf<String?>(null) }
    var selectedTab by rememberSaveable { mutableIntStateOf(0) }
    var isFullscreen by rememberSaveable { mutableStateOf(false) }
    var showIntroScreen by rememberSaveable { mutableStateOf(false) }

    val view = LocalView.current
    val immersiveActive = status is ConnectionStatus.Connected && !showIntroScreen && selectedTab == 1 && isFullscreen
    LaunchedEffect(immersiveActive) {
        val window = (view.context as? Activity)?.window ?: return@LaunchedEffect
        val controller = WindowCompat.getInsetsController(window, view)
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        if (immersiveActive) {
            controller.hide(WindowInsetsCompat.Type.systemBars())
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }

    LaunchedEffect(status) {
        if (status !is ConnectionStatus.Connected) {
            showIntroScreen = false
        }
    }

    BackHandler(enabled = status is ConnectionStatus.Connected && !showIntroScreen && selectedTab != 0) {
        isFullscreen = false
        selectedTab = 0
    }

    BackHandler(enabled = status is ConnectionStatus.Connected && !showIntroScreen && selectedTab == 0) {
        showIntroScreen = true
    }

    val qrLauncher = rememberLauncherForActivityResult(ScanContract()) { result ->
        if (result.contents != null) {
            scannedQr = result.contents
        }
    }

    LaunchedEffect(autoOpenEvent) {
        if (autoOpenEvent > 0L) {
            showIntroScreen = false
            selectedTab = 1
        }
    }

    if (status !is ConnectionStatus.Connected || showIntroScreen) {
        Surface {
            PairScreen(
                repo = repo,
                pairedPcs = pairedPcs,
                status = status,
                activeDeviceId = activeDeviceId,
                initialQrPayload = scannedQr,
                onQrConsumed = { scannedQr = null },
                onReturnToSession = if (status is ConnectionStatus.Connected) {
                    { showIntroScreen = false }
                } else null,
                onScanQr = {
                    qrLauncher.launch(
                        ScanOptions().apply {
                            setPrompt("Scan QR code on PC")
                            setBeepEnabled(false)
                            setOrientationLocked(false)
                        }
                    )
                }
            )
        }
        return
    }

    Scaffold(
        bottomBar = {
            if (!immersiveActive) {
                NavigationBar {
                    NavigationBarItem(
                        selected = selectedTab == 0,
                        onClick = { isFullscreen = false; selectedTab = 0 },
                        icon = { Icon(Icons.Default.TouchApp, null) },
                        label = { Text("Trackpad") }
                    )
                    NavigationBarItem(
                        selected = selectedTab == 1,
                        onClick = { selectedTab = 1 },
                        icon = { Icon(Icons.Default.Fullscreen, null) },
                        label = { Text("Fullscreen") }
                    )
                    NavigationBarItem(
                        selected = selectedTab == 2,
                        onClick = { isFullscreen = false; selectedTab = 2 },
                        icon = { Icon(Icons.Default.Apps, null) },
                        label = { Text("Apps") }
                    )
                    NavigationBarItem(
                        selected = selectedTab == 3,
                        onClick = { isFullscreen = false; selectedTab = 3 },
                        icon = { Icon(Icons.Default.Terminal, null) },
                        label = { Text("Tools") }
                    )
                    NavigationBarItem(
                        selected = selectedTab == 4,
                        onClick = { isFullscreen = false; selectedTab = 4 },
                        icon = { Icon(Icons.Default.PowerSettingsNew, null) },
                        label = { Text("Power") }
                    )
                }
            }
        }
    ) { padding ->
        Box(modifier = if (immersiveActive) Modifier else Modifier.padding(padding)) {
            when (selectedTab) {
                0 -> TrackpadScreen(repo)
                1 -> FullscreenTouchScreen(
                    repo = repo,
                    screen = screen,
                    apps = apps,
                    isFullscreen = isFullscreen,
                    onToggleFullscreen = { isFullscreen = !isFullscreen }
                )
                2 -> AppsMacrosScreen(repo, apps, runningApps, macros, contextApp, contextActions)
                3 -> ToolsScreen(
                    repo = repo,
                    camera = camera,
                    terminalLog = terminalLog,
                    terminalCwd = terminalCwd,
                    drives = drives,
                    places = places,
                    currentDir = currentDir,
                    parentDir = parentDir,
                    files = files,
                    fileStatus = fileStatus,
                    fileClipboard = fileClipboard,
                    pendingForceDelete = pendingForceDelete
                )
                4 -> PowerAudioScreen(
                    repo = repo,
                    audioState = audio,
                    pairedPcs = pairedPcs,
                    activeDeviceId = activeDeviceId,
                    onDisconnect = { repo.disconnect() }
                )
            }
        }
    }
}

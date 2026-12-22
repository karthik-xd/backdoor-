# Backdoor — Remote Control & Tools (Android -> Windows PC)

Encrypted, low-overhead remote control system connecting the **Backdoor Android app** (Kotlin + Jetpack Compose) to a **headless silent C# (.NET 8) Windows PC agent** over the internet via an **ASP.NET Core WebSocket relay**.

## Key Features
- **Silent PC Agent (No PC GUI / No Console Window)**: Runs silently in the background (`WinExe`) with optional Windows login startup (`HKCU\...\Run`) and one-click `6-disconnect-all.bat` kill switch.
- **Fullscreen Touch Mode**: Streams active app windows + Windows Taskbar onto Android (hiding bare desktop wallpaper). Tap = Left Click, Double-tap = Right Click, Swipe = Scroll/Drag, Pinch = Zoom, and auto-opens phone keyboard when a PC text bar is focused.
- **Headless PC File Explorer**: Browse drives and folders, view/copy file locations, copy/move/rename/delete, upload to any specific PC folder, and download to `Downloads/Backdoor/`—without opening Windows Explorer on PC.
- **PC Terminal & Camera**: Run CMD/PowerShell commands and stream PC webcam on demand from the **Tools** tab.
- **Permanent Auto-Reconnect + Per-PC Disconnect**: Android foreground service keeps the encrypted session alive across lock screen/network switches until you disconnect per PC or run `6-disconnect-all.bat`.
- **End-to-End Encrypted**: QR/PIN pairing with ECDSA P-256 identity keys and ECDH P-256 + HKDF-SHA256 + AES-256-GCM encrypted sessions; the relay routes opaque frames only.

## Repository Layout
- `protocol/` — Shared binary framing, crypto spec, and control schema
- `relay-server/` — ASP.NET Core `.NET 8` WebSocket relay server + `Dockerfile`
- `pc-agent/` — C# `.NET 8` headless Windows agent (`SendInput`, Core Audio, WGC/BitBlt capture, UIA text detection, webcam, terminal, headless file explorer)
- `android-app/` — Kotlin + Jetpack Compose **Backdoor** Android app
- `*.bat` / `pc-remote.ps1` — Quick launchers (`1-start-relay-usb.bat` .. `6-disconnect-all.bat`)

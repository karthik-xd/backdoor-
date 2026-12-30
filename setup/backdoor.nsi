Unicode True
!include "MUI2.nsh"

!define APP_NAME "Backdoor"
!define APP_VERSION "1.0.0"
!define APP_PUBLISHER "karthik-xd"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "..\dist\Backdoor-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\Backdoor"
InstallDirRegKey HKCU "Software\Backdoor" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma

!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\PcAgent.exe"
!define MUI_FINISHPAGE_RUN_PARAMETERS "gui"
!define MUI_FINISHPAGE_RUN_TEXT "Launch Backdoor PC now"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Section "Backdoor PC Agent & Embedded Server (Required)" SecCore
    SectionIn RO
    nsExec::ExecToStack '"$SYSDIR\taskkill.exe" /F /IM PcAgent.exe'
    Pop $0
    Pop $1
    Sleep 400

    SetOutPath "$INSTDIR"
    File /r "stage\pc-agent\*.*"
    !if /FileExists "stage\Backdoor.apk"
        File "stage\Backdoor.apk"
    !endif

    WriteRegStr HKCU "Software\Backdoor" "InstallDir" "$INSTDIR"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "DisplayName" "Backdoor PC Remote"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "DisplayVersion" "${APP_VERSION}"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "Publisher" "${APP_PUBLISHER}"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "NoModify" 1
    WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor" "NoRepair" 1
    WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Start Menu & Desktop Shortcuts" SecShortcuts
    CreateDirectory "$SMPROGRAMS\Backdoor"
    CreateShortcut "$SMPROGRAMS\Backdoor\Backdoor PC.lnk" "$INSTDIR\PcAgent.exe" "gui"
    CreateShortcut "$SMPROGRAMS\Backdoor\Disconnect All.lnk" "$INSTDIR\PcAgent.exe" "disconnect-all"
    CreateShortcut "$SMPROGRAMS\Backdoor\Android APK Folder.lnk" "$INSTDIR"
    CreateShortcut "$SMPROGRAMS\Backdoor\Uninstall Backdoor.lnk" "$INSTDIR\Uninstall.exe"
    CreateShortcut "$DESKTOP\Backdoor PC.lnk" "$INSTDIR\PcAgent.exe" "gui"
SectionEnd

Section "Auto-start on Windows Login" SecStartup
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "PcRemoteAgent" '"$INSTDIR\PcAgent.exe" run'
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
    !insertmacro MUI_DESCRIPTION_TEXT ${SecCore} "Installs Backdoor PC Agent with built-in 500 MB capped WebSocket server and Backdoor.apk."
    !insertmacro MUI_DESCRIPTION_TEXT ${SecShortcuts} "Adds Backdoor shortcuts to Desktop and Start Menu."
    !insertmacro MUI_DESCRIPTION_TEXT ${SecStartup} "Starts Backdoor silently in system tray when Windows starts."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
    nsExec::ExecToStack '"$SYSDIR\taskkill.exe" /F /IM PcAgent.exe'
    Pop $0
    Pop $1
    Sleep 400

    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "PcRemoteAgent"
    DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Backdoor"
    DeleteRegKey HKCU "Software\Backdoor"

    Delete "$DESKTOP\Backdoor PC.lnk"
    RMDir /r "$SMPROGRAMS\Backdoor"
    RMDir /r "$INSTDIR"
SectionEnd

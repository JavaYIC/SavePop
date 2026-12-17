Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!ifndef PAYLOAD_DIR
  !error "Specify /DPAYLOAD_DIR=<absolute path>"
!endif
!ifndef PAYLOAD_MANIFEST
  !error "Specify /DPAYLOAD_MANIFEST=<absolute path>"
!endif
!ifndef OUTPUT_FILE
  !error "Specify /DOUTPUT_FILE=<absolute path>"
!endif
!ifndef SAVEPOP_VERSION
  !error "Specify /DSAVEPOP_VERSION=<major.minor[.patch]>"
!endif
!ifndef SAVEPOP_FILE_VERSION
  !error "Specify /DSAVEPOP_FILE_VERSION=<major.minor.patch.revision>"
!endif
!ifndef APP_ICON
  !error "Specify /DAPP_ICON=<absolute path>"
!endif

!define ARP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\SavePop"
!define BRIDGE_KEY "Software\Microsoft\Edge\NativeMessagingHosts\com.savepop.download"
!define OLD_BRIDGE_KEY "Software\Microsoft\Edge\NativeMessagingHosts\com.luodian.download"
!define LEGACY "LuoDian"
!define OWNER_FILE ".savepop-install"
!define OWNER_ID "SavePop installer v1"
!define DESKTOP_EXE "app\SavePop.exe"

Name "SavePop ${SAVEPOP_VERSION}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\SavePop"
!ifndef QA_NO_INTEGRATION
  InstallDirRegKey HKCU "${ARP_KEY}" "InstallLocation"
!endif
VIProductVersion "${SAVEPOP_FILE_VERSION}"
VIAddVersionKey /LANG=1033 "ProductName" "SavePop"
VIAddVersionKey /LANG=1033 "FileDescription" "SavePop Setup"
VIAddVersionKey /LANG=1033 "FileVersion" "${SAVEPOP_FILE_VERSION}"
VIAddVersionKey /LANG=1033 "ProductVersion" "${SAVEPOP_VERSION}"
VIAddVersionKey /LANG=1033 "LegalCopyright" "Copyright (c) 2026 JavaYIC"
!define MUI_ICON "${APP_ICON}"
!define MUI_UNICON "${APP_ICON}"

Var SetupMutex
!ifndef QA_NO_INTEGRATION
  Var DesktopMutex
  Var UpdateMutex
  Var PreviousDesktopMutex
  Var PreviousUpdateMutex
!endif
Var IsReinstall

!insertmacro MUI_PAGE_LICENSE "${PAYLOAD_DIR}\licenses\dotnet-LICENSE.txt"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!ifndef QA_NO_INTEGRATION
  !define MUI_FINISHPAGE_RUN
  !define MUI_FINISHPAGE_RUN_FUNCTION LaunchSavePop
  !define MUI_FINISHPAGE_RUN_TEXT "$(LaunchLabel)"
!endif
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

LangString UnsupportedOS ${LANG_ENGLISH} "SavePop requires 64-bit Windows 10 or newer."
LangString UnsupportedOS ${LANG_SIMPCHINESE} "SavePop 需要 64 位 Windows 10 或更高版本。"
LangString UnsafeDirectory ${LANG_ENGLISH} "Choose an empty local folder or an existing SavePop installation. Redirected paths are not supported."
LangString UnsafeDirectory ${LANG_SIMPCHINESE} "请选择空的本地文件夹，或已有的 SavePop 安装目录。安装包不支持重定向路径。"
LangString SavePopBusy ${LANG_ENGLISH} "SavePop or its installer is running. Close it and try again."
LangString SavePopBusy ${LANG_SIMPCHINESE} "SavePop 或它的安装程序正在运行。请关闭后重试。"
LangString InstallFailed ${LANG_ENGLISH} "SavePop could not finish installing. Check the destination and try again."
LangString InstallFailed ${LANG_SIMPCHINESE} "SavePop 未能完成安装。请检查目标文件夹后重试。"
LangString UninstallFailed ${LANG_ENGLISH} "Some SavePop files could not be removed. Close SavePop and try again."
LangString UninstallFailed ${LANG_SIMPCHINESE} "部分 SavePop 文件无法移除。请关闭 SavePop 后重试。"
LangString BridgePreserved ${LANG_ENGLISH} "The existing SavePop Edge bridge points at another installation and was preserved."
LangString BridgePreserved ${LANG_SIMPCHINESE} "保留了指向另一处安装目录的 SavePop Edge 连接。"
LangString BridgeFailed ${LANG_ENGLISH} "The Edge bridge could not be registered. You can register it manually using register-edge.ps1."
LangString BridgeFailed ${LANG_SIMPCHINESE} "未能注册 Edge 连接。可以使用 register-edge.ps1 手动注册。"
LangString LaunchLabel ${LANG_ENGLISH} "Open SavePop"
LangString LaunchLabel ${LANG_SIMPCHINESE} "打开 SavePop"

!macro Fail message
  SetErrorLevel 2
  MessageBox MB_OK|MB_ICONEXCLAMATION "$(${message})" /SD IDOK
  Abort
!macroend

!macro WaitMutex mutex
  ${If} ${mutex} == 0
    !insertmacro Fail SavePopBusy
  ${EndIf}
  System::Call 'kernel32::WaitForSingleObject(p ${mutex}, i 0) i.r0'
  ${If} $0 != 0
  ${AndIf} $0 != 128
    !insertmacro Fail SavePopBusy
  ${EndIf}
!macroend

!macro SetupLock
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\SavePop.Setup.v1") p.s'
  Pop $SetupMutex
  !insertmacro WaitMutex $SetupMutex
!macroend

!macro DesktopLock
  !ifndef QA_NO_INTEGRATION
    ; Acquire in the same order as the in-app updater.
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\${LEGACY}.Update.v1") p.s'
    Pop $PreviousUpdateMutex
    !insertmacro WaitMutex $PreviousUpdateMutex
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\${LEGACY}.Desktop.v1") p.s'
    Pop $PreviousDesktopMutex
    !insertmacro WaitMutex $PreviousDesktopMutex
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\SavePop.Update.v1") p.s'
    Pop $UpdateMutex
    !insertmacro WaitMutex $UpdateMutex
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\SavePop.Desktop.v1") p.s'
    Pop $DesktopMutex
    !insertmacro WaitMutex $DesktopMutex
  !endif
!macroend

!macro ReleaseDesktopLock
  !ifndef QA_NO_INTEGRATION
    ${If} $PreviousDesktopMutex != 0
      System::Call 'kernel32::ReleaseMutex(p $PreviousDesktopMutex) i'
      System::Call 'kernel32::CloseHandle(p $PreviousDesktopMutex) i'
      StrCpy $PreviousDesktopMutex 0
    ${EndIf}
    ${If} $PreviousUpdateMutex != 0
      System::Call 'kernel32::ReleaseMutex(p $PreviousUpdateMutex) i'
      System::Call 'kernel32::CloseHandle(p $PreviousUpdateMutex) i'
      StrCpy $PreviousUpdateMutex 0
    ${EndIf}
    ${If} $DesktopMutex != 0
      System::Call 'kernel32::ReleaseMutex(p $DesktopMutex) i'
      System::Call 'kernel32::CloseHandle(p $DesktopMutex) i'
      StrCpy $DesktopMutex 0
    ${EndIf}
    ${If} $UpdateMutex != 0
      System::Call 'kernel32::ReleaseMutex(p $UpdateMutex) i'
      System::Call 'kernel32::CloseHandle(p $UpdateMutex) i'
      StrCpy $UpdateMutex 0
    ${EndIf}
  !endif
!macroend

!macro CheckRegularItem path expected
  System::Call 'kernel32::GetFileAttributesW(w "${path}") i.r0'
  ${If} $0 != -1
    ; FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT.
    IntOp $1 $0 & 0x410
    ${If} $1 != ${expected}
      !insertmacro Fail UnsafeDirectory
    ${EndIf}
  ${EndIf}
!macroend

!macro CheckDirectory subpath
  !insertmacro CheckRegularItem "$INSTDIR\${subpath}" 16
!macroend

!macro CheckFile subpath
  !insertmacro CheckRegularItem "$INSTDIR\${subpath}" 0
!macroend

!include "${PAYLOAD_MANIFEST}"

!macro CheckRoot
  ; The NSIS instruction can return an empty string for a new folder.
  System::Call 'kernel32::GetFullPathNameW(w "$INSTDIR", i ${NSIS_MAX_STRLEN}, w .r4, p 0) i.r5'
  ${If} $5 == 0
  ${OrIf} $5 >= ${NSIS_MAX_STRLEN}
    !insertmacro Fail UnsafeDirectory
  ${EndIf}
  StrCpy $INSTDIR $4
  StrCpy $0 $INSTDIR 2 1
  ${GetRoot} "$INSTDIR" $3
  ${If} $0 != ":\"
  ${OrIf} $INSTDIR == $3
  ${OrIf} $INSTDIR == "$3\"
    !insertmacro Fail UnsafeDirectory
  ${EndIf}
  ; Reject junctions in the installation path as well as inside the payload.
  StrCpy $2 "$INSTDIR"
  ${DoWhile} $2 != $3
    !insertmacro CheckRegularItem "$2" 16
    ${GetParent} "$2" $2
    ${If} $2 == ""
      !insertmacro Fail UnsafeDirectory
    ${EndIf}
  ${Loop}
  !insertmacro CheckFile "${OWNER_FILE}"
  !insertmacro CheckFile "Uninstall.exe"
  !insertmacro CheckFile "app\com.savepop.download.json"
  !insertmacro CheckFile "app\savepop-compat.json"
  !insertmacro CheckFile "app\com.luodian.download.json"
!macroend

; Check and retire exactly the files shipped by the previous installer.
!macro LegacyBinary action name
  !if "${action}" == "check"
    !insertmacro CheckFile "app\${LEGACY}.${name}"
  !else
    Delete "$INSTDIR\app\${LEGACY}.${name}"
  !endif
!macroend

!macro LegacyBinaries action
  !insertmacro LegacyBinary "${action}" "App.exe"
  !insertmacro LegacyBinary "${action}" "App.dll"
  !insertmacro LegacyBinary "${action}" "App.deps.json"
  !insertmacro LegacyBinary "${action}" "App.runtimeconfig.json"
  !insertmacro LegacyBinary "${action}" "Host.exe"
  !insertmacro LegacyBinary "${action}" "Host.dll"
  !insertmacro LegacyBinary "${action}" "Host.deps.json"
  !insertmacro LegacyBinary "${action}" "Host.runtimeconfig.json"
  !insertmacro LegacyBinary "${action}" "Core.dll"
  !insertmacro LegacyBinary "${action}" "Protocol.dll"
!macroend

!macro CheckOwner
  StrCpy $IsReinstall 0
  ClearErrors
  FileOpen $0 "$INSTDIR\${OWNER_FILE}" r
  ${IfNot} ${Errors}
    FileRead $0 $1
    FileClose $0
    ${If} $1 != "${OWNER_ID}"
      !insertmacro Fail UnsafeDirectory
    ${EndIf}
    StrCpy $IsReinstall 1
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastWin10}
    !insertmacro Fail UnsupportedOS
  ${EndIf}
  SetShellVarContext current
  SetRegView 64
  !insertmacro SetupLock
FunctionEnd

Section "SavePop"
  !insertmacro CheckRoot
  !insertmacro CheckOwner
  ${If} $IsReinstall == 0
    ClearErrors
    FindFirst $0 $1 "$INSTDIR\*"
    ${IfNot} ${Errors}
      ${Do}
        ${If} $1 != "."
        ${AndIf} $1 != ".."
          FindClose $0
          !insertmacro Fail UnsafeDirectory
        ${EndIf}
        FindNext $0 $1
      ${LoopUntil} ${Errors}
      FindClose $0
    ${EndIf}
  ${Else}
    !insertmacro DesktopLock
  ${EndIf}

  !insertmacro VerifySavePopPayloadPaths
  ${If} $IsReinstall == 1
    !insertmacro LegacyBinaries check
  ${EndIf}
  SetOverwrite on
  ClearErrors
  SetOutPath "$INSTDIR"
  FileOpen $0 "$INSTDIR\${OWNER_FILE}" w
  ${If} ${Errors}
    !insertmacro Fail InstallFailed
  ${EndIf}
  FileWrite $0 "${OWNER_ID}"
  FileClose $0
  File /r "${PAYLOAD_DIR}\*.*"
  ${If} ${Errors}
    !insertmacro Fail InstallFailed
  ${EndIf}
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  ${If} ${Errors}
    !insertmacro Fail InstallFailed
  ${EndIf}

  !ifndef QA_NO_INTEGRATION
    WriteRegStr HKCU "${ARP_KEY}" "DisplayName" "SavePop"
    WriteRegStr HKCU "${ARP_KEY}" "DisplayVersion" "${SAVEPOP_VERSION}"
    WriteRegStr HKCU "${ARP_KEY}" "DisplayIcon" "$INSTDIR\${DESKTOP_EXE}"
    WriteRegStr HKCU "${ARP_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${ARP_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKCU "${ARP_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
    WriteRegStr HKCU "${ARP_KEY}" "URLInfoAbout" "https://github.com/JavaYIC/SavePop-Desktop"
    WriteRegDWORD HKCU "${ARP_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${ARP_KEY}" "NoRepair" 1
    CreateDirectory "$SMPROGRAMS\SavePop"
    SetOutPath "$INSTDIR\app"
    CreateShortCut "$SMPROGRAMS\SavePop\SavePop.lnk" "$INSTDIR\${DESKTOP_EXE}"

    ReadRegStr $0 HKCU "${BRIDGE_KEY}" ""
    ReadRegStr $1 HKCU "${OLD_BRIDGE_KEY}" ""
    ${If} $0 != ""
    ${AndIf} $0 != "$INSTDIR\app\com.savepop.download.json"
      DetailPrint "$(BridgePreserved)"
    ${ElseIf} $0 == ""
    ${AndIf} $1 != ""
    ${AndIf} $1 != "$INSTDIR\app\com.luodian.download.json"
    ${AndIf} $1 != "$INSTDIR\app\savepop-compat.json"
      DetailPrint "$(BridgePreserved)"
    ${Else}
      nsExec::ExecToLog '"$WINDIR\SysNative\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "$INSTDIR\app\register-edge.ps1" -ExtensionDirectory "$INSTDIR\extension"'
      Pop $0
      ${If} $0 != 0
        DetailPrint "$(BridgeFailed)"
      ${EndIf}
    ${EndIf}
  !endif
  ${If} $IsReinstall == 1
    !insertmacro LegacyBinaries remove
    !ifndef QA_NO_INTEGRATION
      ReadRegStr $0 HKCU "${OLD_BRIDGE_KEY}" ""
      ${If} $0 == "$INSTDIR\app\savepop-compat.json"
        Delete "$INSTDIR\app\com.luodian.download.json"
      ${EndIf}
    !endif
  ${EndIf}
  !insertmacro ReleaseDesktopLock
SectionEnd

!ifndef QA_NO_INTEGRATION
Function LaunchSavePop
  SetOutPath "$INSTDIR\app"
  Exec '"$INSTDIR\${DESKTOP_EXE}"'
FunctionEnd
!endif

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  !insertmacro SetupLock
FunctionEnd

Section "Uninstall"
  !insertmacro CheckRoot
  !insertmacro CheckOwner
  ${If} $IsReinstall == 0
    !insertmacro Fail UnsafeDirectory
  ${EndIf}
  !insertmacro DesktopLock
  !insertmacro VerifySavePopPayloadPaths

  ; The manifest is generated at install time, not part of the file list.
  ClearErrors
  Delete "$INSTDIR\app\com.savepop.download.json"
  Delete "$INSTDIR\app\savepop-compat.json"
  Delete "$INSTDIR\app\com.luodian.download.json"
  !insertmacro DeleteSavePopFiles
  ${If} ${Errors}
    !insertmacro Fail UninstallFailed
  ${EndIf}
  !insertmacro RemoveSavePopDirectories

  !ifndef QA_NO_INTEGRATION
    ReadRegStr $0 HKCU "${BRIDGE_KEY}" ""
    ${If} $0 == "$INSTDIR\app\com.savepop.download.json"
      DeleteRegKey HKCU "${BRIDGE_KEY}"
    ${EndIf}
    ReadRegStr $0 HKCU "${OLD_BRIDGE_KEY}" ""
    ${If} $0 == "$INSTDIR\app\savepop-compat.json"
    ${OrIf} $0 == "$INSTDIR\app\com.luodian.download.json"
      DeleteRegKey HKCU "${OLD_BRIDGE_KEY}"
    ${EndIf}
    ReadRegStr $0 HKCU "${ARP_KEY}" "InstallLocation"
    ${If} $0 == "$INSTDIR"
      Delete "$SMPROGRAMS\SavePop\SavePop.lnk"
      RMDir "$SMPROGRAMS\SavePop"
      DeleteRegKey HKCU "${ARP_KEY}"
    ${EndIf}
  !endif

  Delete "$INSTDIR\${OWNER_FILE}"
  Delete "$INSTDIR\Uninstall.exe"
  SetOutPath "$TEMP"
  RMDir "$INSTDIR"
  !insertmacro ReleaseDesktopLock
SectionEnd

; Cicada-Setup-x64.exe: per-user install (no admin rights), Start menu + desktop shortcuts, uninstaller.
; The AI runtime and models are installed by Cicada's first-launch setup (from the offline package
; next to this installer when present, otherwise downloaded with SHA-256 verification).
Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!ifndef VERSION
  !define VERSION "0.0.0"
!endif
Name "Cicada ${VERSION}"
OutFile "${OUT}"
InstallDir "$LOCALAPPDATA\Programs\Cicada"
InstallDirRegKey HKCU "Software\Cicada" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "Cicada — local real-time voice translator"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "Cicada"
VIAddVersionKey "FileDescription" "Cicada Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Apache-2.0"

!define MUI_ICON "${ROOT}\windows\src\Cicada\Assets\cicada.ico"
!define MUI_UNICON "${ROOT}\windows\src\Cicada\Assets\cicada.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\Cicada.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Start Cicada / Запустить Cicada"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${ROOT}\LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_COMPONENTS
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Russian"

Function .onInit
  !insertmacro MUI_LANGDLL_DISPLAY
FunctionEnd

Section "Cicada" SecMain
  SectionIn RO
  ; A running Cicada must close first (it stops its engine and frees the GPU on exit).
  FindWindow $0 "" "Cicada"
  ${If} $0 <> 0
    MessageBox MB_OKCANCEL|MB_ICONINFORMATION "Cicada is running and will be closed to update it." IDOK +2
    Abort
    SendMessage $0 ${WM_CLOSE} 0 0
    Sleep 4000
  ${EndIf}
  SetOutPath "$INSTDIR"
  File "${APP_EXE}"
  File "/oname=LICENSE.txt" "${ROOT}\LICENSE"
  File "/oname=NOTICE.txt" "${ROOT}\NOTICE"
  File "/oname=THIRD_PARTY_NOTICES.md" "${ROOT}\THIRD_PARTY_NOTICES.md"
  ; Tell Cicada where this installer ran from, so it can use an offline package placed beside it.
  FileOpen $1 "$INSTDIR\offline-path.txt" w
  FileWrite $1 "$EXEDIR"
  FileClose $1
  CreateDirectory "$SMPROGRAMS\Cicada"
  CreateShortcut "$SMPROGRAMS\Cicada\Cicada.lnk" "$INSTDIR\Cicada.exe"
  CreateShortcut "$SMPROGRAMS\Cicada\Uninstall Cicada.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\Cicada.lnk" "$INSTDIR\Cicada.exe"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\Cicada" "InstallDir" "$INSTDIR"
  !define UNINST "Software\Microsoft\Windows\CurrentVersion\Uninstall\Cicada"
  WriteRegStr HKCU "${UNINST}" "DisplayName" "Cicada"
  WriteRegStr HKCU "${UNINST}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST}" "Publisher" "Cicada Realtime"
  WriteRegStr HKCU "${UNINST}" "DisplayIcon" "$INSTDIR\Cicada.exe"
  WriteRegStr HKCU "${UNINST}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINST}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST}" "NoRepair" 1
SectionEnd

Section "un.Cicada" UnMain
  SectionIn RO
  FindWindow $0 "" "Cicada"
  ${If} $0 <> 0
    SendMessage $0 ${WM_CLOSE} 0 0
    Sleep 4000
  ${EndIf}
  Delete "$INSTDIR\Cicada.exe"
  Delete "$INSTDIR\LICENSE.txt"
  Delete "$INSTDIR\NOTICE.txt"
  Delete "$INSTDIR\THIRD_PARTY_NOTICES.md"
  Delete "$INSTDIR\offline-path.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\Cicada\Cicada.lnk"
  Delete "$SMPROGRAMS\Cicada\Uninstall Cicada.lnk"
  RMDir "$SMPROGRAMS\Cicada"
  Delete "$DESKTOP\Cicada.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Cicada"
  DeleteRegKey HKCU "Software\Cicada"
SectionEnd

Section /o "un.Remove AI runtime, models, voice profiles and settings" UnData
  RMDir /r "$LOCALAPPDATA\Cicada"
SectionEnd

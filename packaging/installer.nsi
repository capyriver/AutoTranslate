; CapyTranslate-Setup-x64.exe: per-user install (no admin rights), Start menu + desktop shortcuts, uninstaller.
; The AI runtime and models are installed by CapyTranslate's first-launch setup (from the offline package
; next to this installer when present, otherwise downloaded with SHA-256 verification).
Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!ifndef VERSION
  !define VERSION "0.0.0"
!endif
Name "CapyTranslate ${VERSION}"
OutFile "${OUT}"
InstallDir "$LOCALAPPDATA\Programs\CapyTranslate"
InstallDirRegKey HKCU "Software\CapyTranslate" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "CapyTranslate — local real-time voice translator"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "CapyTranslate"
VIAddVersionKey "FileDescription" "CapyTranslate Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Apache-2.0"

!define MUI_ICON "${ROOT}\windows\src\Cicada\Assets\capytranslate.ico"
!define MUI_UNICON "${ROOT}\windows\src\Cicada\Assets\capytranslate.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\CapyTranslate.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Start CapyTranslate / Запустить CapyTranslate"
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

Section "CapyTranslate" SecMain
  SectionIn RO
  ; A running CapyTranslate must close first (it stops its engine and frees the GPU on exit).
  FindWindow $0 "" "CapyTranslate"
  ${If} $0 <> 0
    MessageBox MB_OKCANCEL|MB_ICONINFORMATION "CapyTranslate is running and will be closed to update it." IDOK +2
    Abort
    SendMessage $0 ${WM_CLOSE} 0 0
    Sleep 4000
  ${EndIf}
  SetOutPath "$INSTDIR"
  File "${APP_EXE}"
  File "/oname=LICENSE.txt" "${ROOT}\LICENSE"
  File "/oname=NOTICE.txt" "${ROOT}\NOTICE"
  File "/oname=THIRD_PARTY_NOTICES.md" "${ROOT}\THIRD_PARTY_NOTICES.md"
  ; Tell CapyTranslate where this installer ran from, so it can use an offline package placed beside it.
  FileOpen $1 "$INSTDIR\offline-path.txt" w
  FileWrite $1 "$EXEDIR"
  FileClose $1
  CreateDirectory "$SMPROGRAMS\CapyTranslate"
  CreateShortcut "$SMPROGRAMS\CapyTranslate\CapyTranslate.lnk" "$INSTDIR\CapyTranslate.exe"
  CreateShortcut "$SMPROGRAMS\CapyTranslate\Uninstall CapyTranslate.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\CapyTranslate.lnk" "$INSTDIR\CapyTranslate.exe"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "Software\CapyTranslate" "InstallDir" "$INSTDIR"
  !define UNINST "Software\Microsoft\Windows\CurrentVersion\Uninstall\CapyTranslate"
  WriteRegStr HKCU "${UNINST}" "DisplayName" "CapyTranslate"
  WriteRegStr HKCU "${UNINST}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST}" "Publisher" "CapyTranslate Realtime"
  WriteRegStr HKCU "${UNINST}" "DisplayIcon" "$INSTDIR\CapyTranslate.exe"
  WriteRegStr HKCU "${UNINST}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINST}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST}" "NoRepair" 1
SectionEnd

Section "un.CapyTranslate" UnMain
  SectionIn RO
  FindWindow $0 "" "CapyTranslate"
  ${If} $0 <> 0
    SendMessage $0 ${WM_CLOSE} 0 0
    Sleep 4000
  ${EndIf}
  Delete "$INSTDIR\CapyTranslate.exe"
  Delete "$INSTDIR\LICENSE.txt"
  Delete "$INSTDIR\NOTICE.txt"
  Delete "$INSTDIR\THIRD_PARTY_NOTICES.md"
  Delete "$INSTDIR\offline-path.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\CapyTranslate\CapyTranslate.lnk"
  Delete "$SMPROGRAMS\CapyTranslate\Uninstall CapyTranslate.lnk"
  RMDir "$SMPROGRAMS\CapyTranslate"
  Delete "$DESKTOP\CapyTranslate.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\CapyTranslate"
  DeleteRegKey HKCU "Software\CapyTranslate"
SectionEnd

Section /o "un.Remove AI runtime, models, voice profiles and settings" UnData
  RMDir /r "$LOCALAPPDATA\CapyTranslate"
SectionEnd

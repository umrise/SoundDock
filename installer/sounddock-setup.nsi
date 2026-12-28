Unicode true
!define APPNAME "SoundDock"
!define VERSION "3.0.1"
!define EXE "SoundDock.exe"
!define SRCDIR "A:\SoundDockRelease\3.0.1-fix-release"

Name "SoundDock 3.0.1"
OutFile "A:\SoundDockRelease\SoundDock-3.0.1-win-x64-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\SoundDock"
InstallDirRegKey HKCU "Software\SoundDock" ""
VIProductVersion "3.0.1.0"
VIAddVersionKey "ProductName" "SoundDock"
VIAddVersionKey "ProductVersion" "3.0.1"
VIAddVersionKey "FileDescription" "SoundDock Setup"
SetCompressor lzma
RequestExecutionLevel user

Page directory
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

Section "SoundDock"
  SetOutPath "$INSTDIR"
  File /r "${SRCDIR}\*"
  CreateDirectory "$SMPROGRAMS\SoundDock"
  CreateShortcut "$SMPROGRAMS\SoundDock\SoundDock.lnk" "$INSTDIR\SoundDock.exe"
  CreateShortcut "$DESKTOP\SoundDock.lnk" "$INSTDIR\SoundDock.exe"
  WriteRegStr HKCU "Software\SoundDock" "" $INSTDIR
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock" "DisplayName" "SoundDock 3.0.1"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock" "DisplayVersion" "3.0.1"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Uninstall"
  Delete "$DESKTOP\SoundDock.lnk"
  Delete "$SMPROGRAMS\SoundDock\SoundDock.lnk"
  RMDir "$SMPROGRAMS\SoundDock"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\SoundDock"
SectionEnd
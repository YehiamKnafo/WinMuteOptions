$ErrorActionPreference = 'Stop'
Stop-Service LockScreenMuteService -ea 0
$programFilesPath = "C:\Program Files\LockScreenMute"
sc.exe delete LockScreenMuteService -ea 0
if (Test-Path -Path $programFilesPath ) {
    Remove-Item -Path $programFilesPath  -Recurse -Force -ErrorAction SilentlyContinue
}

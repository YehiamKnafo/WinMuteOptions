$ErrorActionPreference = 'Stop'
Stop-Service LockScreenMuteService -ea 0
$programFilesPath = "C:\Program Files\LockScreenMute\LockScreenMuteService"
$relativePublishedFile = ".\LockScreenMuteService";
if (Test-Path -Path $programFilesPath ) {
    Remove-Item -Path $programFilesPath  -Recurse -Force -ErrorAction SilentlyContinue
}
if (Test-Path -Path $relativePublishedFile) {
    Remove-Item -Path $relativePublishedFile -ea 0
    }
dotnet publish -c Release -r win-x64 --self-contained true -o .\LockScreenMuteService
New-Item -Path "C:\Program Files\LockScreenMute\LockScreenMuteService" -ItemType "Directory" -Force | Out-Null
Copy-Item -Path ".\LockScreenMuteService\*" -Destination "C:\Program Files\LockScreenMute\LockScreenMuteService" -Recurse -Force

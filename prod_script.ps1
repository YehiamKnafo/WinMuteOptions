$ErrorActionPreference = 'Stop'
Stop-Service LockScreenMuteService -ea 0
$programFilesPath = "C:\Program Files\LockScreenMute\LockScreenMute"
$relativePublishedFile = ".\LockScreenMute";
if (Test-Path -Path $programFilesPath) {
    
    Remove-Item -Path $programFilesPath -Recurse -Force -ErrorAction SilentlyContinue
}
if (Test-Path -Path $relativePublishedFile) {
    
    Remove-Item -Path $relativePublishedFile -Recurse -Force -ErrorAction SilentlyContinue
}
dotnet publish -c Release -r win-x64 --self-contained true -o .\LockScreenMute
New-Item -Path "C:\Program Files\LockScreenMute\LockScreenMute" -ItemType "Directory" -Force | Out-Null
Copy-Item -Path ".\LockScreenMute\*" -Destination "C:\Program Files\LockScreenMute\LockScreenMute" -Recurse -Force

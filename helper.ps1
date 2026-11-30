$ErrorActionPreference = "Stop"
Remove-Item -Path "C:\Program Files\LockScreenMute" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path ".\LockScreenMute" -ea 0
dotnet publish -c Release -o ".\LockScreenMute"
New-Item -Path "C:\Program Files\LockScreenMute" -ItemType "Directory" -Force | Out-Null
Copy-Item -Path ".\LockScreenMute\*" -Destination "C:\Program Files\LockScreenMute" -Recurse -Force



# & "C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe" sign /a /fd SHA256 ".\publish\LockScreenMute.exe"

# Stop-Process -Name "LockScreenMute" -Force -ErrorAction SilentlyContinue
# Remove-Item ./publish -Recurse -Force -ErrorAction SilentlyContinue
# Start-Process -FilePath "LockScreenMute.exe" -WorkingDirectory "C:\Program Files\LockScreenMute" 
# Start-Process -FilePath "C:\Program Files\LockScreenMute\LockScreenMute.exe" -WorkingDirectory "C:\Program Files\LockScreenMute" -ArgumentList "--unmuted"
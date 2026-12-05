Remove-Item -Path "C:\Program Files\LockScreenMuteService" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path ".\LockScreenMuteService" -ea 0
dotnet publish -c Release -o ".\LockScreenMuteService"
New-Item -Path "C:\Program Files\LockScreenMuteService" -ItemType "Directory" -Force | Out-Null
Copy-Item -Path ".\LockScreenMuteService\*" -Destination "C:\Program Files\LockScreenMuteService" -Recurse -Force


# & "C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe" sign /a /fd SHA256 ".\publish\LockScreenMute.exe"

# Stop-Process -Name "LockScreenMute" -Force -ErrorAction SilentlyContinue
# dotnet publish -c Release -o ".\LockScreenMuteService"

# New-Item -Path "C:\Program Files\LockScreenMuteService" -ItemType "Directory" -Force | Out-Null
# Copy-Item -Path "E:\computerScience\C#\LockScreenMuteProject\LockScreenMuteService\LockScreenMuteService\*" -Destination "C:\Program Files\LockScreenMuteService" -Recurse -Force
# Start-Process -FilePath "LockScreenMuteService.exe" -WorkingDirectory "C:\Program Files\LockScreenMuteService" 
# 1. Register the service (created in Stopped state, set to auto-start on future boots)
# New-Service -Name "LockScreenMuteService" `
#             -BinaryPathName '"C:\Program Files\LockScreenMute\LockScreenMuteService\LockScreenMuteService.exe"' `
#             -DisplayName "Lock Screen Mute Service" `
#             -StartupType Automatic

# # 2. Start it immediately for the current session
# Start-Service -Name "LockScreenMuteService"
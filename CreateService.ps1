New-Service -Name "LockScreenMuteService" -BinaryPathName '"C:\Program Files\LockScreenMuteService\LockScreenMuteService.exe"' -DisplayName "LockScreenMuteService" -StartupType Automatic
Start-Service -Name "LockScreenMuteService"; (Get-Service -Name "LockScreenMuteService").Status

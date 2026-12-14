$ErrorActionPreference = 'Stop'
winget list --id "WinMuteOptions" --exact --accept-source-agreements | Out-Null
$isInstalled = ($LASTEXITCODE -eq 0)
if ($isInstalled) {
    winget uninstall --id "WinMuteOptions" --silent --accept-source-agreements --disable-interactivity
}

if (Test-Path -Path ".\WinMuteOptions_x64.msi"){
    Remove-Item -Path ".\WinMuteOptions_x64.msi"
    Remove-Item -Path "WinMuteOptions_x64.wixpdb"
} 
wix.exe build .\package.wxs -arch x64 -o WinMuteOptions_x64.msi

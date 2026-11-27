param(
    [string]$InstallDir = "$env:LOCALAPPDATA\PdmBridge\bin",
    [switch]$RegisterSolidWorksAddin
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

Write-Host "=== PDM Drive Bridge Kurulum Betigi ===" -ForegroundColor Cyan

$DotnetExe = "dotnet"
$UserDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (Test-Path $UserDotnet) {
    $DotnetExe = $UserDotnet
}

$sdks = & $DotnetExe --list-sdks 2>$null
if (-not $sdks) {
    Write-Host "UYARI: Bilgisayarda .NET 8 SDK bulunamadi (sadece .NET Runtime kurulu)." -ForegroundColor Red
    Write-Host ".NET 8 SDK kurmak icin su komutu calistirabilirsiniz:" -ForegroundColor Yellow
    Write-Host "  winget install Microsoft.DotNet.SDK.8" -ForegroundColor White
    throw ".NET 8 SDK kurulduktan sonra bu betigi tekrar calistirin."
}

Write-Host "1/3: PdmBridge.Agent derleniyor..." -ForegroundColor Yellow

Stop-Process -Name "PdmBridge.Agent" -Force -ErrorAction SilentlyContinue

& $DotnetExe publish "$RepoRoot\src\PdmBridge.Agent\PdmBridge.Agent.csproj" `
    -c Release `
    -o "$InstallDir\Agent"

Write-Host "2/3: PdmBridge.SwAddin (SOLIDWORKS 2025 Eklentisi) derleniyor..." -ForegroundColor Yellow

& $DotnetExe build "$RepoRoot\src\PdmBridge.SwAddin\PdmBridge.SwAddin.csproj" `
    -c Release `
    -o "$InstallDir\SwAddin"

if ($RegisterSolidWorksAddin) {
    Write-Host "3/3: SOLIDWORKS 2025 Eklentisi kaydediliyor..." -ForegroundColor Yellow
    & "$PSScriptRoot\register-addin.ps1" -AddinDllPath "$InstallDir\SwAddin\PdmBridge.SwAddin.dll"
} else {
    Write-Host "3/3: SOLIDWORKS eklentisini kaydetmek icin (Yonetici PowerShell ile):" -ForegroundColor Green
    Write-Host "     .\scripts\register-addin.ps1 -AddinDllPath '$InstallDir\SwAddin\PdmBridge.SwAddin.dll'"
}

Write-Host ""
Write-Host "Kurulum tamamlandi! Uygulamayi baslatmak icin:" -ForegroundColor Green
Write-Host "  $InstallDir\Agent\PdmBridge.Agent.exe"

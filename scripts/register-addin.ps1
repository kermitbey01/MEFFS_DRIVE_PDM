param(
    [string]$AddinDllPath = "",
    [switch]$Unregister
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($AddinDllPath)) {
    $AddinDllPath = Join-Path $RepoRoot "src\PdmBridge.SwAddin\bin\Release\net48\PdmBridge.SwAddin.dll"
}

if (-not (Test-Path $AddinDllPath)) {
    throw "Eklenti DLL dosyasi bulunamadi: $AddinDllPath (Once 'dotnet build -c Release' calistirin)"
}

$RegAsm64 = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"
if (-not (Test-Path $RegAsm64)) {
    throw "64-bit RegAsm.exe bulunamadi: $RegAsm64"
}

if ($Unregister) {
    Write-Host "SOLIDWORKS eklenti kaydi kaldiriliyor..." -ForegroundColor Yellow
    & $RegAsm64 /unregister "$AddinDllPath"
    Write-Host "Kayit kaldirildi." -ForegroundColor Green
} else {
    Write-Host "SOLIDWORKS 2025 eklentisi COM kaydi yapiliyor (Yonetici yetkisi gerekir)..." -ForegroundColor Cyan
    & $RegAsm64 /codebase "$AddinDllPath"
    Write-Host "SOLIDWORKS eklentisi basariyla kaydedildi!" -ForegroundColor Green
}

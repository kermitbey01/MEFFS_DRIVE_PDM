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

# RegAsm, imzasiz derleme icin stderr'e uyari (RA0000) yazar. Windows PowerShell 5.1'de "Stop" modunda stderr'e
# yazilan her satir hata sayilip betigi durdurdugu icin RegAsm cmd uzerinden calistirilir ve cikis koduna bakilir.
$ErrorActionPreference = "Continue"
if ($Unregister) {
    Write-Host "SOLIDWORKS eklenti kaydi kaldiriliyor..." -ForegroundColor Yellow
    cmd /c "`"$RegAsm64`" /nologo /unregister `"$AddinDllPath`" 2>&1"
    if ($LASTEXITCODE -ne 0) { throw "RegAsm /unregister basarisiz (cikis kodu $LASTEXITCODE)." }
    Write-Host "Kayit kaldirildi." -ForegroundColor Green
} else {
    Write-Host "SOLIDWORKS 2025 eklentisi COM kaydi yapiliyor (Yonetici yetkisi gerekir)..." -ForegroundColor Cyan
    cmd /c "`"$RegAsm64`" /nologo /codebase `"$AddinDllPath`" 2>&1"
    if ($LASTEXITCODE -ne 0) { throw "RegAsm basarisiz (cikis kodu $LASTEXITCODE). Yonetici olarak calistirdiginizdan emin olun." }
    Write-Host "SOLIDWORKS eklentisi basariyla kaydedildi!" -ForegroundColor Green
}

<#
.SYNOPSIS
    PDM Drive Bridge kurulum dosyasini (Setup .exe) uretir.

.DESCRIPTION
    1. Agent'i .NET 8 gerektirmeyecek sekilde (self-contained, win-x64) derler.
    2. SOLIDWORKS eklentisini (net48) derler.
    3. Yoneticinin bu bilgisayardaki ayarlarindan team-config.json uretir:
       Drive kasa klasor ID'si, Shared Drive ID, OAuth istemci kimligi, guvenilen yonetici imza anahtari ve
       varsayilan yerel kasa yolu. Takim uyeleri kurulumdan sonra hicbir ayar yapmaz; yalnizca Google ile giris yapar.
    4. Inno Setup (ISCC.exe) ile tek bir Setup .exe dosyasi derler.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
    powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -DefaultLocalVaultPath "C:\PDMBridge\Kasa"

    Surum Directory.Build.props dosyasindan okunur (AppDisplayVersion ve Version); yeni surum icin orayi guncelleyin.
#>
param(

    # Takim uyelerinin bilgisayarinda yerel kasanin acilacagi klasor. Bos birakilirsa bu bilgisayardaki ayar kullanilir.
    [string]$DefaultLocalVaultPath = "",

    # Hazir bir team-config.json kullanmak icin (verilirse ayarlardan uretilmez).
    [string]$TeamConfigPath = "",

    # Ayarlarin okunacagi istemci ayar dosyasi (varsayilan: bu kullanicinin PDM Bridge ayarlari).
    [string]$ClientSettingsPath = "$env:LOCALAPPDATA\PdmBridge\client-settings.json",

    [string]$IsccPath = ""
)

$ErrorActionPreference = "Stop"
$InstallerDir = $PSScriptRoot
$RepoRoot = Split-Path -Parent $InstallerDir
$OutDir = Join-Path $InstallerDir "out"
$Staging = Join-Path $OutDir "staging"

function Write-Step([string]$text) { Write-Host $text -ForegroundColor Yellow }

# Surum: Directory.Build.props tek kaynak (uygulama ve Setup ayni surumu gosterir).
[xml]$props = Get-Content (Join-Path $RepoRoot "Directory.Build.props") -Raw
$NumericVersion = "$($props.Project.PropertyGroup.Version)".Trim()
# AppDisplayVersion "v$(Version)" gibi MSBuild ifadesi icerebilir; burada elle acilir.
$Version = "$($props.Project.PropertyGroup.AppDisplayVersion)".Trim().Replace('$(Version)', $NumericVersion)
if (-not $Version -or $NumericVersion -notmatch '^\d+(\.\d+){1,3}$') {
    throw "Directory.Build.props icinde AppDisplayVersion / sayisal Version okunamadi."
}

Write-Host "=== PDM Drive Bridge Setup Derleyici (surum $Version) ===" -ForegroundColor Cyan

# --- Araclar -------------------------------------------------------------------------------------------------------
$DotnetExe = "dotnet"
$UserDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (Test-Path $UserDotnet) { $DotnetExe = $UserDotnet }
if (-not (& $DotnetExe --list-sdks 2>$null)) {
    throw ".NET 8 SDK bulunamadi. Kurmak icin: winget install Microsoft.DotNet.SDK.8"
}

if ([string]::IsNullOrWhiteSpace($IsccPath)) {
    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    )
    $IsccPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $IsccPath) {
        $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
        if ($cmd) { $IsccPath = $cmd.Source }
    }
}
if (-not $IsccPath -or -not (Test-Path $IsccPath)) {
    throw "Inno Setup 6 (ISCC.exe) bulunamadi. Kurmak icin: winget install JRSoftware.InnoSetup  (ya da https://jrsoftware.org/isdl.php)"
}

# --- team-config.json ----------------------------------------------------------------------------------------------
Write-Step "1/4: Takim yapilandirmasi (team-config.json) hazirlaniyor..."

if (Test-Path $Staging) { Remove-Item $Staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Staging | Out-Null
$TeamConfigOut = Join-Path $Staging "team-config.json"

if (-not [string]::IsNullOrWhiteSpace($TeamConfigPath)) {
    if (-not (Test-Path $TeamConfigPath)) { throw "team-config.json bulunamadi: $TeamConfigPath" }
    Copy-Item $TeamConfigPath $TeamConfigOut
    $bundle = Get-Content $TeamConfigOut -Raw | ConvertFrom-Json
}
else {
    if (-not (Test-Path $ClientSettingsPath)) {
        throw "Istemci ayarlari bulunamadi: $ClientSettingsPath`nOnce PDM Bridge'i bu bilgisayarda yonetici olarak kurup kasaya baglanin."
    }
    $cs = Get-Content $ClientSettingsPath -Raw | ConvertFrom-Json

    $clientId = "$($cs.OAuthClientId)"
    $clientSecret = "$($cs.OAuthClientSecret)"
    if ([string]::IsNullOrWhiteSpace($clientId) -or [string]::IsNullOrWhiteSpace($clientSecret)) {
        $secretsFile = "$($cs.ClientSecretsFilePath)"
        if ([string]::IsNullOrWhiteSpace($secretsFile) -or -not (Test-Path $secretsFile)) {
            throw "OAuth istemci bilgisi yok: ayarlarda ClientId/Secret bos ve istemci dosyasi bulunamadi ($secretsFile)."
        }
        $secretsJson = Get-Content $secretsFile -Raw | ConvertFrom-Json
        $section = if ($secretsJson.installed) { $secretsJson.installed } else { $secretsJson.web }
        if (-not $section) { throw "OAuth istemci dosyasi taninmadi (installed/web bolumu yok): $secretsFile" }
        $clientId = "$($section.client_id)"
        $clientSecret = "$($section.client_secret)"
    }

    $vaultPath = if ([string]::IsNullOrWhiteSpace($DefaultLocalVaultPath)) { "$($cs.LocalVaultPath)" } else { $DefaultLocalVaultPath }
    if ([string]::IsNullOrWhiteSpace($vaultPath)) { $vaultPath = "C:\PDMBridge\Kasa" }

    $bundle = [ordered]@{
        VaultRootFolderId        = "$($cs.VaultRootFolderId)"
        SharedDriveId            = if ([string]::IsNullOrWhiteSpace("$($cs.SharedDriveId)")) { $null } else { "$($cs.SharedDriveId)" }
        OAuthClientId            = $clientId
        OAuthClientSecret        = $clientSecret
        DefaultLocalVaultPath    = $vaultPath
        TrustedAdminPublicKeyXml = if ([string]::IsNullOrWhiteSpace("$($cs.TrustedAdminPublicKeyXml)")) { $null } else { "$($cs.TrustedAdminPublicKeyXml)" }
    }
    $json = $bundle | ConvertTo-Json -Depth 3
    # BOM'suz UTF-8 (Windows PowerShell 5.1'de Set-Content -Encoding utf8 BOM ekler).
    [System.IO.File]::WriteAllText($TeamConfigOut, $json, (New-Object System.Text.UTF8Encoding($false)))
    $bundle = $json | ConvertFrom-Json
}

if ([string]::IsNullOrWhiteSpace("$($bundle.VaultRootFolderId)")) { throw "team-config.json: VaultRootFolderId bos." }
if ([string]::IsNullOrWhiteSpace("$($bundle.OAuthClientId)"))     { throw "team-config.json: OAuthClientId bos." }
if ([string]::IsNullOrWhiteSpace("$($bundle.TrustedAdminPublicKeyXml)")) {
    Write-Host "  UYARI: Yonetici imza anahtari (TrustedAdminPublicKeyXml) yok; roller imza ile korunmayacak." -ForegroundColor Red
}
Write-Host "  Kasa klasoru ID     : $($bundle.VaultRootFolderId)"
Write-Host "  Varsayilan yerel kasa: $($bundle.DefaultLocalVaultPath)"
Write-Host "  Yonetici imzasi    : $(if ($bundle.TrustedAdminPublicKeyXml) { 'var' } else { 'YOK' })"

# --- Derleme -------------------------------------------------------------------------------------------------------
Write-Step "2/4: PdmBridge.Agent derleniyor (self-contained, win-x64)..."
& $DotnetExe publish "$RepoRoot\src\PdmBridge.Agent\PdmBridge.Agent.csproj" `
    -c Release -r win-x64 --self-contained true `
    -o "$Staging\Agent"
if ($LASTEXITCODE -ne 0) { throw "Agent derlenemedi (cikis kodu $LASTEXITCODE)." }

Write-Step "3/4: PdmBridge.SwAddin (SOLIDWORKS eklentisi) derleniyor..."
& $DotnetExe build "$RepoRoot\src\PdmBridge.SwAddin\PdmBridge.SwAddin.csproj" `
    -c Release `
    -o "$Staging\SwAddin"
if ($LASTEXITCODE -ne 0) { throw "SOLIDWORKS eklentisi derlenemedi (cikis kodu $LASTEXITCODE)." }

# Gelistirme bilgisayarina ozel/hassas dosyalar pakete girmesin.
Get-ChildItem $Staging -Recurse -Include "client_secret*.json", "*.dpapi", "client-settings.json" -File |
    Remove-Item -Force

# --- Setup ---------------------------------------------------------------------------------------------------------
Write-Step "4/4: Setup dosyasi derleniyor (Inno Setup)..."
& $IsccPath "/DAppVersion=$Version" "/DNumericVersion=$NumericVersion" "/DStagingDir=$Staging" "/DOutputDir=$OutDir" "$InstallerDir\PdmBridge.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup derlemesi basarisiz (cikis kodu $LASTEXITCODE)." }

$setupExe = Join-Path $OutDir "PDM_Drive_Bridge_Setup_$Version.exe"
Write-Host ""
Write-Host "Setup hazir: $setupExe" -ForegroundColor Green
Write-Host "Bu dosya takimin Google kasa ayarlarini ve OAuth istemci kimligini icerir; yalnizca takim icinde paylasin." -ForegroundColor DarkYellow

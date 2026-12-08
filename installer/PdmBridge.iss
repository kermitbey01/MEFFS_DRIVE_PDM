; PDM Drive Bridge — Inno Setup 6 betigi.
; Dogrudan derlemeyin: installer\build-installer.ps1 once uygulamayi ve team-config.json'u hazirlar, sonra bunu derler.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef NumericVersion
  #define NumericVersion "1.0.0"
#endif
#ifndef StagingDir
  #define StagingDir "out\staging"
#endif
#ifndef OutputDir
  #define OutputDir "out"
#endif

#define AppName "PDM Drive Bridge"
#define AgentExe "PdmBridge.Agent.exe"
#define AddinDll "PdmBridge.SwAddin.dll"

[Setup]
; AppId sabit kalmali: guncellemeler ayni kurulumun uzerine yazilir.
AppId={{681342F4-BA61-4FA6-A60F-0AB5BC3A7F7F}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
; Windows dosya sürümü sayısal olmalı (Directory.Build.props → Version).
VersionInfoVersion={#NumericVersion}
VersionInfoProductTextVersion={#AppVersion}
DefaultDirName={autopf}\PDM Drive Bridge
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes
DisableReadyPage=yes
; SOLIDWORKS eklentisinin COM kaydi (HKLM) yonetici yetkisi ister.
PrivilegesRequired=admin
UsedUserAreasWarning=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename=PDM_Drive_Bridge_Setup_{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\Agent\{#AgentExe}
UninstallDisplayName={#AppName}
; SOLIDWORKS eklenti DLL'ini kullaniyorsa (guncelleme) kapatmayi teklif eder.
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[InstallDelete]
; Guncellemede eski surumden kalan DLL'ler karismasin. (Kullanici verisi %LOCALAPPDATA%\PdmBridge'de; dokunulmaz.)
Type: filesandordirs; Name: "{app}\Agent"
Type: filesandordirs; Name: "{app}\SwAddin"

[Files]
Source: "{#StagingDir}\Agent\*"; DestDir: "{app}\Agent"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StagingDir}\SwAddin\*"; DestDir: "{app}\SwAddin"; Flags: ignoreversion recursesubdirs createallsubdirs
; Takim ayarlari (Drive kasa ID'si, OAuth istemcisi, yonetici imza anahtari). Agent bunu exe'nin yanindan okur.
Source: "{#StagingDir}\team-config.json"; DestDir: "{app}\Agent"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\Agent\{#AgentExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Agent\{#AgentExe}"; Tasks: desktopicon

[Registry]
; Bu anahtarlari Agent ilk acilista kendisi olusturur; burada yalnizca kaldirmada temizlenmeleri icin var.
Root: HKCU; Subkey: "Software\Classes\*\shell\PdmBridge"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "PdmBridgeAgent"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\Agent\{#AgentExe}"; Description: "PDM Drive Bridge'i başlat (Google ile giriş)"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AgentExe}"; Flags: runhidden; RunOnceId: "KillAgent"
Filename: "{dotnet4064}\RegAsm.exe"; Parameters: "/nologo /unregister ""{app}\SwAddin\{#AddinDll}"""; Flags: runhidden; RunOnceId: "UnregisterAddin"

[Code]
procedure StopAgent();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AgentExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Calisan Agent (tepsi uygulamasi) dosyalari kilitler; install.ps1 ile ayni sekilde kapatilir.
  StopAgent();
  Result := '';
end;

procedure RegisterSolidWorksAddin();
var
  RegAsm, Dll: String;
  ResultCode: Integer;
begin
  Dll := ExpandConstant('{app}\SwAddin\{#AddinDll}');
  try
    RegAsm := ExpandConstant('{dotnet4064}\RegAsm.exe');
  except
    RegAsm := '';
  end;

  if (RegAsm = '') or not FileExists(RegAsm) then
  begin
    SuppressibleMsgBox('.NET Framework 4.8 (64-bit RegAsm.exe) bulunamadı; SOLIDWORKS eklentisi kaydedilemedi.' + #13#10 +
      'Kasa Gezgini yine de çalışır.', mbError, MB_OK, IDOK);
    Exit;
  end;

  WizardForm.StatusLabel.Caption := 'SOLIDWORKS eklentisi kaydediliyor...';
  if not Exec(RegAsm, '/nologo /codebase "' + Dll + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    SuppressibleMsgBox('SOLIDWORKS eklentisi kaydedilemedi (RegAsm çıkış kodu ' + IntToStr(ResultCode) + ').' + #13#10 +
      'Kurulumu yeniden çalıştırmayı deneyin.', mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RegisterSolidWorksAddin();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    MsgBox('PDM Drive Bridge kaldırıldı.' + #13#10#13#10 +
      'Yerel kasa klasörünüz ve %LOCALAPPDATA%\PdmBridge altındaki ayarlarınız silinmedi.', mbInformation, MB_OK);
end;

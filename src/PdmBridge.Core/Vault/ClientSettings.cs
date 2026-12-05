using System;
using System.IO;
using System.Text.Json;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Diagnostics;

namespace PdmBridge.Core.Vault
{
    public sealed class TeamBundleConfig
    {
        public string VaultRootFolderId { get; set; } = string.Empty;
        public string? SharedDriveId { get; set; }
        public string OAuthClientId { get; set; } = string.Empty;
        public string OAuthClientSecret { get; set; } = string.Empty;
        public string DefaultLocalVaultPath { get; set; } = @"C:\PDMBridge\Kasa";
        public string? TrustedAdminPublicKeyXml { get; set; }
    }

    public sealed class ClientSettings
    {
        public string LocalVaultPath { get; set; } = @"C:\PDMBridge\Kasa";
        public string VaultRootFolderId { get; set; } = string.Empty;
        public string? SharedDriveId { get; set; }
        public AuthMode AuthMode { get; set; } = AuthMode.OAuthUser;
        public string OAuthClientId { get; set; } = string.Empty;
        public string OAuthClientSecret { get; set; } = string.Empty;
        public string ClientSecretsFilePath { get; set; } = string.Empty;
        public string ServiceAccountJsonPath { get; set; } = string.Empty;
        public string ConfiguredUserEmail { get; set; } = string.Empty;
        public string ConfiguredUserDisplayName { get; set; } = string.Empty;
        public string? TrustedAdminPublicKeyXml { get; set; }
        public string LocalBackupFolderPath { get; set; } = @"C:\PDMBridge\Yedekler";
        public int MaxBackupsToKeep { get; set; } = 10;
        public bool StartWithWindows { get; set; } = true;
        public bool RegisterExplorerMenu { get; set; } = true;

        /// <summary>Kasa Gezgini'nde teknik resimler (.SLDDRW) listelensin mi (sol paneldeki kutucuk).</summary>
        public bool ShowDrawingsInExplorer { get; set; } = true;

        public static string DefaultAppDataFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdmBridge");

        public static string DefaultSettingsFilePath =>
            Path.Combine(DefaultAppDataFolder, "client-settings.json");

        public static string DefaultStateDbPath =>
            Path.Combine(DefaultAppDataFolder, "state.db");

        /// <summary>
        /// Uygulamanın kendi OAuth istemci dosyası kopyası. Kullanıcının seçtiği dosya (genelde İndirilenler'de) buraya
        /// kopyalanır; İndirilenler temizlenince bağlantı kopmasın.
        /// </summary>
        public static string ManagedClientSecretsPath =>
            Path.Combine(DefaultAppDataFolder, "auth", "oauth-client.json");

        /// <summary>
        /// Seçilen OAuth istemci dosyasını uygulama klasörüne kopyalar ve ayarı o kopyaya yönlendirir.
        /// Zaten kopya kullanılıyorsa ya da kaynak yoksa bir şey yapmaz. Kopyalandıysa true.
        /// </summary>
        public bool AdoptClientSecretsFile()
        {
            var source = ClientSecretsFilePath;
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                return false;

            var target = ManagedClientSecretsPath;
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
            ClientSecretsFilePath = target;
            return true;
        }

        /// <summary>Ayarda bir istemci dosyası yolu kayıtlı ama dosya diskte yok (silinmiş/taşınmış).</summary>
        public bool IsClientSecretsFileMissing =>
            AuthMode == AuthMode.OAuthUser &&
            string.IsNullOrWhiteSpace(OAuthClientId) &&
            !string.IsNullOrWhiteSpace(ClientSecretsFilePath) &&
            !File.Exists(ClientSecretsFilePath);

        public bool HasOAuthCredentials =>
            (!string.IsNullOrWhiteSpace(OAuthClientId) && !string.IsNullOrWhiteSpace(OAuthClientSecret)) ||
            (!string.IsNullOrWhiteSpace(ClientSecretsFilePath) && File.Exists(ClientSecretsFilePath));

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(LocalVaultPath) &&
            !string.IsNullOrWhiteSpace(VaultRootFolderId) &&
            ((AuthMode == AuthMode.OAuthUser && HasOAuthCredentials) ||
             (AuthMode == AuthMode.ServiceAccount && !string.IsNullOrWhiteSpace(ServiceAccountJsonPath)));

        public static ClientSettings LoadOrCreate()
        {
            var path = DefaultSettingsFilePath;
            ClientSettings settings;
            if (File.Exists(path))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    settings = JsonSerializer.Deserialize<ClientSettings>(json) ?? new ClientSettings();
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"İstemci ayarları okunamadı, varsayılanlar kullanılıyor: {path}", ex);
                    settings = new ClientSettings();
                }
            }
            else
            {
                settings = new ClientSettings();
            }

            ApplyBundledTeamConfigIfPresent(settings);
            return settings;
        }

        private static void ApplyBundledTeamConfigIfPresent(ClientSettings settings)
        {
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var teamCfgPath = Path.Combine(baseDir, "team-config.json");
                if (File.Exists(teamCfgPath))
                {
                    var bundle = JsonSerializer.Deserialize<TeamBundleConfig>(
                        File.ReadAllText(teamCfgPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (bundle != null)
                    {
                        if (string.IsNullOrWhiteSpace(settings.VaultRootFolderId) && !string.IsNullOrWhiteSpace(bundle.VaultRootFolderId))
                            settings.VaultRootFolderId = bundle.VaultRootFolderId;
                        if (string.IsNullOrWhiteSpace(settings.SharedDriveId) && !string.IsNullOrWhiteSpace(bundle.SharedDriveId))
                            settings.SharedDriveId = bundle.SharedDriveId;
                        if (string.IsNullOrWhiteSpace(settings.OAuthClientId) && !string.IsNullOrWhiteSpace(bundle.OAuthClientId))
                            settings.OAuthClientId = bundle.OAuthClientId;
                        if (string.IsNullOrWhiteSpace(settings.OAuthClientSecret) && !string.IsNullOrWhiteSpace(bundle.OAuthClientSecret))
                            settings.OAuthClientSecret = bundle.OAuthClientSecret;
                        if (string.IsNullOrWhiteSpace(settings.LocalVaultPath) && !string.IsNullOrWhiteSpace(bundle.DefaultLocalVaultPath))
                            settings.LocalVaultPath = bundle.DefaultLocalVaultPath;
                        if (string.IsNullOrWhiteSpace(settings.TrustedAdminPublicKeyXml) && !string.IsNullOrWhiteSpace(bundle.TrustedAdminPublicKeyXml))
                            settings.TrustedAdminPublicKeyXml = bundle.TrustedAdminPublicKeyXml;
                    }
                }

                var bundledSecretJson = Path.Combine(baseDir, "client_secret.json");
                if (string.IsNullOrWhiteSpace(settings.ClientSecretsFilePath) && File.Exists(bundledSecretJson))
                {
                    settings.ClientSecretsFilePath = bundledSecretJson;
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Paketlenmiş team-config.json / client_secret.json uygulanamadı.", ex);
            }
        }

        public void ExportTeamBundleConfig(string targetFilePath)
        {
            var (_, pubXml) = VaultSecurity.GetOrCreateLocalAdminKeyPair();
            TrustedAdminPublicKeyXml = pubXml;

            var bundle = new TeamBundleConfig
            {
                VaultRootFolderId = VaultRootFolderId,
                SharedDriveId = SharedDriveId,
                OAuthClientId = OAuthClientId,
                OAuthClientSecret = OAuthClientSecret,
                DefaultLocalVaultPath = LocalVaultPath,
                TrustedAdminPublicKeyXml = pubXml
            };
            var json = JsonSerializer.Serialize(bundle, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(targetFilePath, json);
        }

        public void Save()
        {
            Directory.CreateDirectory(DefaultAppDataFolder);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(DefaultSettingsFilePath, json);
        }

        public static string? CheckGoogleDriveDesktopConflict(string localVaultPath)
        {
            if (string.IsNullOrWhiteSpace(localVaultPath))
                return null;

            var norm = localVaultPath.ToLowerInvariant();
            if (norm.Contains("google drive") || norm.Contains("shared drives") || norm.Contains("ortak drive") || norm.Contains("my drive"))
            {
                return "UYARI: Seçilen yerel kasa klasörü 'Google Drive for Desktop' klasörü içinde görünüyor! Çift senkronizasyon çakışmasını önlemek için lütfen C:\\PDMBridge\\Kasa gibi bağımsız bir yerel klasör seçin.";
            }

            try
            {
                var root = Path.GetPathRoot(localVaultPath);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root!);
                    if (di.IsReady && di.VolumeLabel != null &&
                        di.VolumeLabel.IndexOf("Google Drive", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return "UYARI: Seçilen sürücü Google Drive sanal sürücüsü! Lütfen C:\\PDMBridge\\Kasa gibi yerel disk üzerinde bir klasör seçin.";
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Sürücü bilgisi okunamadı ({localVaultPath}): {ex.Message}");
            }

            return null;
        }
    }
}

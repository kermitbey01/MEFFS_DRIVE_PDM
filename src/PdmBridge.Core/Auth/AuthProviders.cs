using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Auth
{
    public enum AuthMode
    {
        OAuthUser = 0,
        ServiceAccount = 1
    }

    public interface IAuthProvider
    {
        Task<DriveService> CreateDriveServiceAsync(CancellationToken ct);
        Task<UserIdentity> GetCurrentUserAsync(DriveService service, CancellationToken ct);
    }

    public sealed class DpapiDataStore : IDataStore
    {
        private readonly string _folderPath;

        public DpapiDataStore(string folderPath)
        {
            _folderPath = folderPath;
            Directory.CreateDirectory(_folderPath);
        }

        private string GetFilePath(string key)
        {
            var safe = Convert.ToBase64String(Encoding.UTF8.GetBytes(key))
                .Replace('/', '_')
                .Replace('+', '-');
            return Path.Combine(_folderPath, safe + ".bin");
        }

        public Task StoreAsync<T>(string key, T value)
        {
            var json = JsonSerializer.Serialize(value);
            var raw = Encoding.UTF8.GetBytes(json);
            byte[] stored;
            try
            {
                stored = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is PlatformNotSupportedException)
            {
                PdmLog.Warn("DPAPI kullanılamadı; OAuth token ŞİFRESİZ saklanıyor.", ex);
                stored = raw;
            }
            // Atomik: yarım yazılmış token dosyası bir sonraki açılışta girişi tamamen engelliyordu.
            var path = GetFilePath(key);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, stored);
            if (File.Exists(path))
                File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, path);
            return Task.CompletedTask;
        }

        public Task DeleteAsync<T>(string key)
        {
            var path = GetFilePath(key);
            if (File.Exists(path))
                File.Delete(path);
            return Task.CompletedTask;
        }

        public Task<T> GetAsync<T>(string key)
        {
            var path = GetFilePath(key);
            if (!File.Exists(path))
                return Task.FromResult<T>(default!);

            var stored = File.ReadAllBytes(path);
            byte[] raw;
            try
            {
                raw = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is PlatformNotSupportedException)
            {
                // Eski/şifresiz kaydedilmiş token olabilir; düz metin olarak denenir.
                PdmLog.Warn($"OAuth token DPAPI ile çözülemedi ({Path.GetFileName(path)}); düz metin olarak okunuyor.", ex);
                raw = stored;
            }

            var json = Encoding.UTF8.GetString(raw);
            try
            {
                var obj = JsonSerializer.Deserialize<T>(json);
                return Task.FromResult(obj!);
            }
            catch (JsonException ex)
            {
                // Bozuk token: yok sayılır, kullanıcı yeniden Google ile giriş yapar (eskiden giriş hiç açılmıyordu).
                PdmLog.Warn($"OAuth token dosyası bozuk, yeniden giriş istenecek: {Path.GetFileName(path)}", ex);
                return Task.FromResult<T>(default!);
            }
        }

        public Task ClearAsync()
        {
            if (Directory.Exists(_folderPath))
            {
                foreach (var file in Directory.GetFiles(_folderPath, "*.bin"))
                    File.Delete(file);
            }
            return Task.CompletedTask;
        }
    }

    public sealed class OAuthUserProvider : IAuthProvider
    {
        private readonly string? _clientSecretsFilePath;
        private readonly string? _clientId;
        private readonly string? _clientSecret;
        private readonly string _tokenStoreFolder;

        public OAuthUserProvider(
            string? clientSecretsFilePath,
            string? clientId = null,
            string? clientSecret = null,
            string? tokenStoreFolder = null)
        {
            _clientSecretsFilePath = clientSecretsFilePath;
            _clientId = clientId;
            _clientSecret = clientSecret;
            _tokenStoreFolder = tokenStoreFolder ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PdmBridge",
                "auth");
        }

        public async Task<DriveService> CreateDriveServiceAsync(CancellationToken ct)
        {
            ClientSecrets secrets;

            if (!string.IsNullOrWhiteSpace(_clientId) && !string.IsNullOrWhiteSpace(_clientSecret))
            {
                secrets = new ClientSecrets
                {
                    ClientId = _clientId!.Trim(),
                    ClientSecret = _clientSecret!.Trim()
                };
            }
            else if (!string.IsNullOrWhiteSpace(_clientSecretsFilePath) && File.Exists(_clientSecretsFilePath))
            {
                using var stream = new FileStream(_clientSecretsFilePath, FileMode.Open, FileAccess.Read);
                secrets = GoogleClientSecrets.FromStream(stream).Secrets;
            }
            else
            {
                throw new InvalidOperationException(
                    "Google OAuth Client ID tanımlanmamış. Yönetici olarak team-config.json dosyasına ClientId/ClientSecret girin veya client_secret.json seçin.");
            }

            var store = new DpapiDataStore(_tokenStoreFolder);

            var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                secrets,
                new[] { DriveService.Scope.Drive },
                "user",
                ct,
                store).ConfigureAwait(false);

            return new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "PDM Drive Bridge"
            });
        }

        public async Task<UserIdentity> GetCurrentUserAsync(DriveService service, CancellationToken ct)
        {
            var aboutReq = service.About.Get();
            aboutReq.Fields = "user(displayName,emailAddress)";
            var about = await aboutReq.ExecuteAsync(ct).ConfigureAwait(false);

            return new UserIdentity
            {
                Email = about.User?.EmailAddress ?? "unknown@local",
                DisplayName = about.User?.DisplayName ?? about.User?.EmailAddress ?? "Kullanıcı",
                MachineName = Environment.MachineName
            };
        }
    }

    public sealed class ServiceAccountProvider : IAuthProvider
    {
        private readonly string _serviceAccountJsonPath;
        private readonly UserIdentity _configuredIdentity;

        public ServiceAccountProvider(string serviceAccountJsonPath, UserIdentity configuredIdentity)
        {
            _serviceAccountJsonPath = serviceAccountJsonPath;
            _configuredIdentity = configuredIdentity;
        }

        public Task<DriveService> CreateDriveServiceAsync(CancellationToken ct)
        {
            if (!File.Exists(_serviceAccountJsonPath))
                throw new FileNotFoundException(
                    $"Servis hesabı JSON anahtar dosyası bulunamadı: {_serviceAccountJsonPath}",
                    _serviceAccountJsonPath);

            GoogleCredential credential;
            using (var stream = new FileStream(_serviceAccountJsonPath, FileMode.Open, FileAccess.Read))
            {
                credential = GoogleCredential.FromStream(stream)
                    .CreateScoped(DriveService.Scope.Drive);
            }

            var service = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "PDM Drive Bridge"
            });

            return Task.FromResult(service);
        }

        public Task<UserIdentity> GetCurrentUserAsync(DriveService service, CancellationToken ct)
        {
            return Task.FromResult(_configuredIdentity);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PdmBridge.Core.Diagnostics;

namespace PdmBridge.Core.Vault
{
    public static class VaultSecurity
    {
        private static string AdminPrivateKeyPath =>
            Path.Combine(ClientSettings.DefaultAppDataFolder, "admin-signing-key.dpapi");

        public static bool HasLocalAdminPrivateKey() => File.Exists(AdminPrivateKeyPath);

        public static (string PrivateKeyXml, string PublicKeyXml) GetOrCreateLocalAdminKeyPair()
        {
            Directory.CreateDirectory(ClientSettings.DefaultAppDataFolder);

            if (File.Exists(AdminPrivateKeyPath))
            {
                var encrypted = File.ReadAllBytes(AdminPrivateKeyPath);
                byte[] raw;
                try
                {
                    raw = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                }
                catch (Exception ex) when (ex is CryptographicException || ex is PlatformNotSupportedException)
                {
                    // Eski sürümlerde DPAPI kullanılamadıysa anahtar düz metin yazılmış olabilir.
                    PdmLog.Warn("Yönetici imza anahtarı DPAPI ile çözülemedi; düz metin olarak okunuyor.", ex);
                    raw = encrypted;
                }

                var privXml = Encoding.UTF8.GetString(raw);
                using var rsaExisting = new RSACryptoServiceProvider(2048);
                rsaExisting.FromXmlString(privXml);
                return (rsaExisting.ToXmlString(true), rsaExisting.ToXmlString(false));
            }

            using var rsa = new RSACryptoServiceProvider(2048);
            var privateXml = rsa.ToXmlString(true);
            var publicXml = rsa.ToXmlString(false);

            var rawBytes = Encoding.UTF8.GetBytes(privateXml);
            byte[] stored;
            try
            {
                stored = ProtectedData.Protect(rawBytes, null, DataProtectionScope.CurrentUser);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is PlatformNotSupportedException)
            {
                PdmLog.Warn("DPAPI kullanılamadı; yönetici imza anahtarı ŞİFRESİZ kaydediliyor.", ex);
                stored = rawBytes;
            }

            File.WriteAllBytes(AdminPrivateKeyPath, stored);
            return (privateXml, publicXml);
        }

        /// <summary>
        /// 2: tüm ayar alanlarını kapsayan, uzunluk önekli kanonik payload.
        /// (0/1: eski biçim — IgnorePatterns, NamingRegex, StorageQuotaBytes vb. imzasızdı; artık kabul edilmez.)
        /// </summary>
        public const int CurrentSignatureVersion = 2;

        public static bool IsLegacySignature(VaultConfig config) =>
            config != null &&
            !string.IsNullOrWhiteSpace(config.AdminSignature) &&
            config.SignatureVersion < CurrentSignatureVersion;

        public static void SignVaultConfig(VaultConfig config)
        {
            var (privateXml, publicXml) = GetOrCreateLocalAdminKeyPair();
            config.AdminPublicKeyXml = publicXml;
            config.SignatureVersion = CurrentSignatureVersion;

            var payloadBytes = Encoding.UTF8.GetBytes(BuildCanonicalPayload(config));
            using var rsa = new RSACryptoServiceProvider(2048);
            rsa.FromXmlString(privateXml);

            var sigBytes = rsa.SignData(payloadBytes, CryptoConfig.MapNameToOID("SHA256")!);
            config.AdminSignature = Convert.ToBase64String(sigBytes);
        }

        public static bool VerifyVaultConfigSignature(VaultConfig config, string? trustedPublicKeyXml = null)
        {
            var pubKey = !string.IsNullOrWhiteSpace(trustedPublicKeyXml)
                ? trustedPublicKeyXml
                : config.AdminPublicKeyXml;

            if (string.IsNullOrWhiteSpace(pubKey) || string.IsNullOrWhiteSpace(config.AdminSignature))
                return false;

            // Eski biçim imza kısmi alanları kapsıyordu; imzasız alanlar (IgnorePatterns, NamingRegex,
            // StorageQuotaBytes...) değiştirilip eski imza korunabileceği için eski biçim reddedilir.
            if (config.SignatureVersion != CurrentSignatureVersion)
                return false;

            try
            {
                var payloadBytes = Encoding.UTF8.GetBytes(BuildCanonicalPayload(config));
                var sigBytes = Convert.FromBase64String(config.AdminSignature!);

                using var rsa = new RSACryptoServiceProvider(2048);
                rsa.FromXmlString(pubKey!);
                return rsa.VerifyData(payloadBytes, CryptoConfig.MapNameToOID("SHA256")!, sigBytes);
            }
            catch (Exception ex) when (ex is FormatException || ex is CryptographicException || ex is System.Xml.XmlException)
            {
                PdmLog.Warn("vault.json imzası çözümlenemedi (bozuk imza veya anahtar).", ex);
                return false;
            }
        }

        /// <summary>
        /// İmzalanan kanonik metin. AdminSignature ve AdminPublicKeyXml hariç TÜM alanları kapsar.
        /// Her değer uzunluk önekiyle yazılır ("5:abcde"): değerler içinde '|' ',' ';' gibi ayırıcılar
        /// (ör. NamingRegex "^(CH|SU)_") olsa bile alanlar arasında içerik kaydırarak aynı payload'u
        /// üretmek mümkün değildir.
        ///
        /// VaultConfig'e yeni bir alan eklenirse buraya da eklenmeli (ve CurrentSignatureVersion artırılmalı);
        /// VaultSecurity testi bunu yansıma ile kontrol eder.
        /// </summary>
        internal static string BuildCanonicalPayload(VaultConfig c)
        {
            var sb = new StringBuilder();
            Field(sb, "sigver", c.SignatureVersion);
            Field(sb, "name", c.VaultName);
            Field(sb, "season", c.SeasonFolder);
            Field(sb, "system", c.SystemFolder);
            Field(sb, "versions", c.VersionsFolderName);
            Field(sb, "placement", c.VersionPlacement.ToString());
            Field(sb, "syncVersions", c.SyncVersionsLocally);
            Field(sb, "revScheme", c.RevisionScheme);
            Field(sb, "initialRev", c.InitialRevision);
            Field(sb, "selfApproval", c.SelfApprovalAllowed);
            Field(sb, "adminSelfApproval", c.AdminSelfApprovalAllowed);
            Field(sb, "poll", c.PollSeconds);
            Field(sb, "settle", c.SettleDelayMs);
            Field(sb, "parallel", c.MaxParallelDownloads);
            Field(sb, "quota", c.StorageQuotaBytes);
            List(sb, "ignore", c.IgnorePatterns);
            List(sb, "admins", c.Admins);

            var subteams = (c.Subteams ?? new Dictionary<string, SubteamConfig>())
                .OrderBy(k => k.Key, StringComparer.Ordinal)
                .ToList();
            Field(sb, "subteams", subteams.Count);
            foreach (var kv in subteams)
            {
                var s = kv.Value ?? new SubteamConfig();
                Field(sb, "subteam", kv.Key);
                List(sb, "folders", s.Folders);
                List(sb, "defaultSubfolders", s.DefaultSubfolders);
                List(sb, "reviewers", s.Reviewers);
                Field(sb, "namingRegex", s.NamingRegex);
                Field(sb, "namingDesc", s.NamingDescription);
            }

            return sb.ToString();
        }

        private static void Field(StringBuilder sb, string key, string? value)
        {
            // null ile "" ayrışsın diye null için "-1:" yazılır.
            sb.Append(key).Append('=');
            if (value == null)
            {
                sb.Append("-1:");
            }
            else
            {
                sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
            }
            sb.Append('\n');
        }

        private static void Field(StringBuilder sb, string key, long value) =>
            Field(sb, key, value.ToString(CultureInfo.InvariantCulture));

        private static void Field(StringBuilder sb, string key, bool value) =>
            Field(sb, key, value ? "true" : "false");

        private static void List(StringBuilder sb, string key, IEnumerable<string>? values)
        {
            // Sıra anlamsız (küme) olduğu için sıralanır; Ordinal: kültürden bağımsız ve büyük/küçük harf duyarlı.
            var sorted = (values ?? Enumerable.Empty<string>())
                .Select(v => v ?? string.Empty)
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToList();
            Field(sb, key + "#", sorted.Count);
            foreach (var v in sorted)
                Field(sb, key, v);
        }
    }
}

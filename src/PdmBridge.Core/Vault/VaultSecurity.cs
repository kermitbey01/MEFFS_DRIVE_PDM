using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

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
                catch
                {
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
            catch
            {
                stored = rawBytes;
            }

            File.WriteAllBytes(AdminPrivateKeyPath, stored);
            return (privateXml, publicXml);
        }

        public static void SignVaultConfig(VaultConfig config)
        {
            var (privateXml, publicXml) = GetOrCreateLocalAdminKeyPair();
            config.AdminPublicKeyXml = publicXml;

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

            try
            {
                var payloadBytes = Encoding.UTF8.GetBytes(BuildCanonicalPayload(config));
                var sigBytes = Convert.FromBase64String(config.AdminSignature!);

                using var rsa = new RSACryptoServiceProvider(2048);
                rsa.FromXmlString(pubKey!);
                return rsa.VerifyData(payloadBytes, CryptoConfig.MapNameToOID("SHA256")!, sigBytes);
            }
            catch
            {
                return false;
            }
        }

        private static string BuildCanonicalPayload(VaultConfig c)
        {
            var sb = new StringBuilder();
            sb.Append(c.SeasonFolder).Append('|');
            sb.Append(c.SystemFolder).Append('|');
            sb.Append(c.VersionsFolderName).Append('|');
            sb.Append(c.VersionPlacement).Append('|');
            sb.Append(c.RevisionScheme).Append('|');
            sb.Append(c.InitialRevision).Append('|');
            sb.Append(c.SelfApprovalAllowed).Append('|');
            sb.Append(c.AdminSelfApprovalAllowed).Append('|');
            sb.Append(string.Join(",", c.Admins.OrderBy(a => a, StringComparer.OrdinalIgnoreCase))).Append('|');

            foreach (var kv in c.Subteams.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(kv.Key).Append(':');
                sb.Append(string.Join(",", kv.Value.Folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))).Append(':');
                sb.Append(string.Join(",", kv.Value.Reviewers.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))).Append(';');
            }

            return sb.ToString();
        }
    }
}

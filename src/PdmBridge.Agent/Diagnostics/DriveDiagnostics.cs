using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.Diagnostics
{
    /// <summary>
    /// "PdmBridge.Agent.exe diag": Drive'daki kasanın SALT-OKUNUR bir dökümünü ve Drive isteklerinin sürelerini
    /// %LOCALAPPDATA%\PdmBridge\logs\diag-*.log dosyasına yazar. Hiçbir şey oluşturmaz, değiştirmez veya silmez:
    /// kilit/geçmiş klasörleri sadece ağaçta zaten varsa sorgulanır (yoksa oluşturan yardımcılar çağrılmaz).
    /// </summary>
    internal static class DriveDiagnostics
    {
        private const int UnscopedComparisonMaxPages = 20;

        public static async Task<string> RunAsync(ClientSettings cs, CancellationToken ct)
        {
            var sb = new StringBuilder();
            Directory.CreateDirectory(PdmLog.LogFolder);
            var reportPath = Path.Combine(PdmLog.LogFolder, $"diag-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            var total = Stopwatch.StartNew();

            void Line(string s = "") => sb.AppendLine(s);
            void Header(string s) { Line(); Line("== " + s + " " + new string('=', Math.Max(3, 70 - s.Length))); }

            async Task<T> Timed<T>(string label, Func<Task<T>> f)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var r = await f().ConfigureAwait(false);
                    Line($"  [{sw.ElapsedMilliseconds,6} ms] {label}");
                    return r;
                }
                catch (Exception ex)
                {
                    Line($"  [{sw.ElapsedMilliseconds,6} ms] {label} -> HATA: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }
            }

            try
            {
                Header("Ortam");
                Line($"Zaman            : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                Line($"Bilgisayar       : {Environment.MachineName}");
                Line($"Exe              : {Process.GetCurrentProcess().MainModule?.FileName}");
                Line($"Yerel kasa       : {cs.LocalVaultPath}");
                Line($"Kasa kök ID      : {cs.VaultRootFolderId}");
                Line($"Shared Drive ID  : {(string.IsNullOrWhiteSpace(cs.SharedDriveId) ? "(ayarlarda boş)" : cs.SharedDriveId)}");
                Line($"Kimlik yöntemi   : {cs.AuthMode}");
                Line($"Güvenilen admin anahtarı ayarlı: {!string.IsNullOrWhiteSpace(cs.TrustedAdminPublicKeyXml)}");

                Header("Bağlantı ve süreler");
                IAuthProvider auth = cs.AuthMode == AuthMode.ServiceAccount
                    ? new ServiceAccountProvider(cs.ServiceAccountJsonPath, new UserIdentity { Email = cs.ConfiguredUserEmail })
                    : new OAuthUserProvider(cs.ClientSecretsFilePath, cs.OAuthClientId, cs.OAuthClientSecret);

                var service = await Timed("Google oturumu (token)", () => auth.CreateDriveServiceAsync(ct));
                var me = await Timed("Kullanıcı bilgisi (about)", () => auth.GetCurrentUserAsync(service, ct));
                Line($"  Kullanıcı: {me.EffectiveName} <{me.Email}>");

                var store = new GoogleDriveStore(service, cs.VaultRootFolderId, cs.SharedDriveId);
                await Timed("Kasa kökünün Shared Drive bilgisi", async () => { await store.EnsureDriveScopeAsync(ct); return 0; });
                Line($"  Kullanılan Shared Drive ID: {store.EffectiveSharedDriveId ?? "(yok — kasa My Drive'da ya da bilgi alınamadı)"}");
                var offset = store.ServerClockOffset;
                Line($"  Sunucu saat farkı: {offset.TotalSeconds:+0.0;-0.0;0.0} sn " +
                     (Math.Abs(offset.TotalSeconds) < 1 ? "(saat doğru)"
                         : offset < TimeSpan.Zero ? "(bu bilgisayarın saati ileride; Drive'a sunucu saati yazılıyor)"
                         : "(bu bilgisayarın saati geride; Drive'a sunucu saati yazılıyor)"));

                var tree = await Timed("Kasa ağacını listeleme (yeni, kapsamlı sorgu)", () => store.ListTreeAsync(ct));
                Line($"  Drive'ın döndürdüğü ham dosya: {store.LastTreeRawFileCount}, sayfa: {store.LastTreePageCount}, kasaya ait: {tree.Count}");

                // Karşılaştırma: düzeltmeden önceki sorgu (Shared Drive kapsamı yok).
                var unscoped = await Timed($"Eski sorgu, kapsamsız (en fazla {UnscopedComparisonMaxPages} sayfa sayılır)",
                    () => CountUnscopedAsync(service, ct));
                Line($"  Eski sorgunun çektiği dosya: {unscoped.Files}{(unscoped.Truncated ? "+ (sınırda kesildi)" : "")}, sayfa: {unscoped.Pages}");

                Header("vault.json");
                var vaultJsonItem = await Timed(".pdmbridge/vault.json bulma", () => store.GetFileByRelativePathAsync(".pdmbridge/vault.json", ct));
                if (vaultJsonItem == null)
                {
                    Line("  vault.json bulunamadı.");
                }
                else
                {
                    var raw = await Timed("vault.json indirme", async () =>
                    {
                        using var ms = new MemoryStream();
                        await store.DownloadAsync(vaultJsonItem.FileId, ms, ct);
                        return Encoding.UTF8.GetString(ms.ToArray());
                    });

                    try
                    {
                        var cfg = VaultConfig.FromJson(raw);
                        bool verified = VaultSecurity.VerifyVaultConfigSignature(cfg, cs.TrustedAdminPublicKeyXml);
                        Line($"  Son değişiklik     : {vaultJsonItem.ModifiedTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                        Line($"  İmzalı             : {!string.IsNullOrWhiteSpace(cfg.AdminSignature)}");
                        Line($"  İmza sürümü        : {cfg.SignatureVersion} (güncel: {VaultSecurity.CurrentSignatureVersion})");
                        Line($"  Eski biçim imza    : {VaultSecurity.IsLegacySignature(cfg)}");
                        Line($"  Doğrulama sonucu   : {(verified ? "GEÇERLİ" : "REDDEDİLİYOR")}");
                        Line($"  Sezon              : {cfg.SeasonFolder}");
                        Line($"  Yöneticiler        : {(cfg.Admins.Count == 0 ? "(boş)" : string.Join(", ", cfg.Admins))}");
                        Line($"  Bu kullanıcı admin : {cfg.Admins.Any(a => string.Equals(a?.Trim(), me.Email, StringComparison.OrdinalIgnoreCase))}");
                        foreach (var kv in cfg.Subteams.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                        {
                            Line($"  Alt takım {kv.Key,-24} klasör: {string.Join(", ", kv.Value.Folders)} | kontrolcüler: " +
                                 (kv.Value.Reviewers.Count == 0 ? "(yok)" : string.Join(", ", kv.Value.Reviewers)));
                        }
                    }
                    catch (Exception ex)
                    {
                        Line($"  vault.json çözümlenemedi: {ex.Message}");
                    }

                    Line();
                    Line("  --- Ham içerik ---");
                    foreach (var l in raw.Replace("\r\n", "\n").Split('\n'))
                        Line("  " + l);
                }

                Header("Kasa içeriği");
                bool IsSystem(RemoteItem i) => i.RelativePath.StartsWith(".pdmbridge/", StringComparison.OrdinalIgnoreCase);
                bool IsVersion(RemoteItem i) => i.RelativePath.Split('/').Any(s => string.Equals(s, "_Versiyonlar", StringComparison.OrdinalIgnoreCase));

                var files = tree.Where(i => !i.IsFolder && !IsSystem(i) && !IsVersion(i)).OrderBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
                Line($"  Klasör: {tree.Count(i => i.IsFolder)}, çalışma dosyası: {files.Count}, _Versiyonlar kopyası: {tree.Count(i => !i.IsFolder && IsVersion(i))}");
                Line($"  .pdmbridge/locks dosyası: {tree.Count(i => !i.IsFolder && i.RelativePath.StartsWith(".pdmbridge/locks/", StringComparison.OrdinalIgnoreCase))}, " +
                     $".pdmbridge/history dosyası: {tree.Count(i => !i.IsFolder && i.RelativePath.StartsWith(".pdmbridge/history/", StringComparison.OrdinalIgnoreCase))}");
                Line();
                Line($"  {"Yol",-70} {"Durum",-10} {"Rev",-4} {"Sür",-4} {"Boyut",10}  {"Değişiklik",-16}  Son check-in");
                foreach (var f in files)
                {
                    Line($"  {Trim(f.RelativePath, 70),-70} {f.State.ToDisplayText(),-10} {f.Revision,-4} v{f.Version,-3} {FormatSize(f.Size),10}  " +
                         $"{f.ModifiedTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {f.LastCheckInBy}");
                }

                Header("Kilitler");
                bool hasLocksFolder = tree.Any(i => i.IsFolder && string.Equals(i.RelativePath, ".pdmbridge/locks", StringComparison.OrdinalIgnoreCase));
                if (!hasLocksFolder)
                {
                    Line("  .pdmbridge/locks klasörü yok (sorgulanmadı, oluşturulmadı).");
                }
                else
                {
                    var locks = await Timed("Aktif kilitleri listeleme", () => store.ListAllLocksAsync(ct));
                    if (locks.Count == 0)
                        Line("  Aktif kilit yok.");
                    foreach (var l in locks)
                        Line($"  {l.RelativePath} — {l.OwnerDisplayName} <{l.OwnerEmail}> @ {l.MachineName}, {l.CreatedTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                }

                Header("Örnek tek dosya işlemleri");
                var sample = files.FirstOrDefault();
                if (sample == null)
                {
                    Line("  Kasada çalışma dosyası yok.");
                }
                else
                {
                    Line($"  Örnek dosya: {sample.RelativePath}");
                    await Timed("Dosya bilgisi (files.get)", () => store.GetFileItemAsync(sample.FileId, ct));
                    await Timed("Dosyanın kilitleri", () => store.ListLocksAsync(sample.FileId, ct));

                    bool hasHistoryFolder = tree.Any(i => i.IsFolder && string.Equals(i.RelativePath, ".pdmbridge/history", StringComparison.OrdinalIgnoreCase));
                    if (hasHistoryFolder)
                    {
                        var hist = await Timed("Dosya geçmişi", () => store.GetHistoryAsync(sample.FileId, ct));
                        Line($"  Geçmiş kaydı: {hist.Count}");
                        foreach (var h in hist.Take(10))
                            Line($"    {h.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {h.EventType,-15} v{h.Version} Rev {h.Revision}  {h.UserEmail}  {h.Comment}");
                    }
                }

                Header("Yerel durum (bu bilgisayar)");
                try
                {
                    using var db = new LocalStateDb(ClientSettings.DefaultStateDbPath);
                    var dbFiles = db.GetAllFiles();
                    Line($"  Yerel veritabanında dosya: {dbFiles.Count}");
                    foreach (var g in dbFiles.GroupBy(f => f.Status).OrderBy(g => g.Key))
                        Line($"    {g.Key,-18}: {g.Count()}");
                    Line($"  Son senkron: {db.GetMeta("lastSyncUtc") ?? "(yok)"}");
                }
                catch (Exception ex)
                {
                    Line($"  Yerel veritabanı okunamadı: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                Line();
                Line($"TANI YARIDA KALDI: {ex.GetType().Name}: {ex.Message}");
                PdmLog.Error("diag başarısız.", ex);
            }

            Line();
            Line($"Toplam süre: {total.ElapsedMilliseconds} ms");
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
            PdmLog.Info($"diag raporu yazıldı: {reportPath}");
            return reportPath;
        }

        private static async Task<(int Files, int Pages, bool Truncated)> CountUnscopedAsync(DriveService service, CancellationToken ct)
        {
            int files = 0, pages = 0;
            string? token = null;
            do
            {
                if (pages >= UnscopedComparisonMaxPages)
                    return (files, pages, true);

                var req = service.Files.List();
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                req.Q = "trashed = false";
                req.Fields = "nextPageToken, files(id)";
                req.PageSize = 1000;
                req.PageToken = token;
                var res = await req.ExecuteAsync(ct).ConfigureAwait(false);
                files += res.Files?.Count ?? 0;
                pages++;
                token = res.NextPageToken;
            } while (!string.IsNullOrEmpty(token));

            return (files, pages, false);
        }

        private static string Trim(string s, int max) => s.Length <= max ? s : "…" + s.Substring(s.Length - max + 1);

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024
                ? (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB"
                : (bytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture) + " KB";
    }
}

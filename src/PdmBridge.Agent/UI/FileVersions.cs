using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.UI
{
    /// <summary>Detaylar → Sürümler: bir sürümün (check-in) satırı.</summary>
    internal sealed class VersionRow
    {
        public HistoryEntry Entry { get; set; } = new HistoryEntry();
        public int Version => Entry.Version;
        public string Revision => Entry.Revision;
        public string Note => Entry.Comment;
        public string User => string.IsNullOrEmpty(Entry.UserDisplayName) ? Entry.UserEmail : Entry.UserDisplayName;
        public DateTime LocalTime => Entry.TimestampUtc.ToLocalTime();
        /// <summary>Bu sürüm onaylandıysa "Onaylandı · Rev 01 · Ayşe" gibi metin.</summary>
        public string? ApprovalText { get; set; }
        public bool IsCurrent { get; set; }
        public bool HasArchive => !string.IsNullOrEmpty(Entry.VersionArchiveFileId) || !string.IsNullOrEmpty(Entry.VersionArchivePath);
        /// <summary>Bu sürümden oluşturulan diğer dosyalar ("Fork" olayları).</summary>
        public List<HistoryEntry> ForksFromHere { get; } = new List<HistoryEntry>();
        /// <summary>Grafik düzeni (şerit, çizgiler); LoadAsync doldurur.</summary>
        public VersionGraphRow? Graph { get; set; }

        /// <summary>Not sütununun başına eklenecek dal/bağlantı bilgisi (boş olabilir).</summary>
        public string LinkText
        {
            get
            {
                var parts = new List<string>();
                var label = string.IsNullOrEmpty(Entry.BranchLabel) ? string.Empty : $" [{Entry.BranchLabel}]";
                if (Entry.RelatedKind == HistoryEntry.RelatedKindAssemblyBranch && Entry.RelatedVersion > 0)
                {
                    // Montaj dalıyla birlikte geri alınan parça.
                    var date = Entry.RelatedVersionTimeUtc.HasValue
                        ? $" ({Entry.RelatedVersionTimeUtc.Value.ToLocalTime():dd.MM.yyyy})"
                        : string.Empty;
                    parts.Add($"↩ v{Entry.BasedOnVersion} içeriğiyle yeni dal{label}: {Path.GetFileName(Entry.RelatedPath)} " +
                              $"v{Entry.RelatedVersion}{date} sürümünden açılan montaj dalı yüzünden");
                }
                else if (Entry.BasedOnVersion > 0)
                    parts.Add($"↩ v{Entry.BasedOnVersion}'ten devam{label}");
                if (Entry.RelatedKind != HistoryEntry.RelatedKindAssemblyBranch &&
                    !string.IsNullOrEmpty(Entry.RelatedFileId) && Entry.RelatedVersion > 0)
                    parts.Add($"⑂ {Path.GetFileName(Entry.RelatedPath)} v{Entry.RelatedVersion}'ten türetildi");
                foreach (var f in ForksFromHere)
                    parts.Add($"⑂ → {Path.GetFileName(f.RelatedPath)} oluşturuldu");
                return string.Join("\n", parts);
            }
        }
    }

    /// <summary>
    /// Bir dosyanın geçmiş sürümleri: liste, önizleme (sürüm kopyasından çıkarılıp diskte PNG olarak saklanır) ve
    /// geçmiş sürümü açma. Sürüm kopyaları her check-in'de &lt;alt takım&gt;/_Versiyonlar altına kaydediliyor.
    /// </summary>
    internal static class FileVersions
    {
        private static string CacheRoot => Path.Combine(ClientSettings.DefaultAppDataFolder, "cache", "surum-onizleme");

        /// <summary>Geçmiş sürümlerin açıldığı klasör (her sürüm kendi alt klasöründe).</summary>
        public static string OpenRoot => Path.Combine(ClientSettings.DefaultAppDataFolder, "gecmis-surumler");

        /// <summary>Check-in kayıtlarından sürüm listesi (en yeni üstte). Onay geçişleri ilgili sürüme işlenir.</summary>
        public static async Task<List<VersionRow>> LoadAsync(AgentRuntime runtime, VaultFile file, CancellationToken ct)
        {
            if (runtime.Remote == null || string.IsNullOrEmpty(file.FileId))
                return new List<VersionRow>();

            var history = await runtime.Remote.GetHistoryAsync(file.FileId, ct).ConfigureAwait(false);

            var approvals = history
                .Where(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Onaylandi)
                .GroupBy(h => h.Version)
                .ToDictionary(g => g.Key, g => g.OrderBy(h => h.TimestampUtc).Last());

            var forks = history
                .Where(h => h.EventType == "Fork" && !string.IsNullOrEmpty(h.RelatedPath))
                .ToLookup(h => h.Version);

            var rows = history
                .Where(h => h.EventType == "CheckIn" && h.Version > 0)
                .GroupBy(h => h.Version)
                .Select(g => g.OrderBy(h => h.TimestampUtc).Last())
                .OrderByDescending(h => h.Version)
                .Select(h => new VersionRow
                {
                    Entry = h,
                    IsCurrent = h.Version == file.Version,
                    ApprovalText = approvals.TryGetValue(h.Version, out var a)
                        ? $"✔ Onaylandı · Rev {a.Revision} · {(string.IsNullOrEmpty(a.UserDisplayName) ? a.UserEmail : a.UserDisplayName)}"
                        : null
                })
                .ToList();

            foreach (var r in rows)
                r.ForksFromHere.AddRange(forks[r.Version]);

            // Git benzeri grafik: ana hat (bugünkü sürümün ataları) ve terk edilmiş dallar.
            var graph = VersionGraph.Build(
                rows.Select(r => new VersionNodeInput { Version = r.Version, BasedOnVersion = r.Entry.BasedOnVersion }),
                file.Version).ToDictionary(g => g.Version);
            foreach (var r in rows)
                r.Graph = graph.TryGetValue(r.Version, out var g) ? g : null;
            return rows;
        }

        /// <summary>
        /// Sürümün önizlemesi. Diskte PNG varsa onu okur; yoksa sürüm kopyasını geçici olarak indirir, Windows önizlemesini
        /// çıkarır, küçültüp PNG olarak saklar ve indirileni siler. Önizleme yoksa null.
        /// </summary>
        public static async Task<Bitmap?> GetThumbnailAsync(AgentRuntime runtime, VaultFile file, VersionRow row, int sizePx, CancellationToken ct)
        {
            var png = Path.Combine(CacheRoot, $"{Safe(file.FileId)}_v{row.Version:D3}.png");
            if (File.Exists(png))
            {
                try
                {
                    using var fs = new FileStream(png, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var img = Image.FromStream(fs);
                    return new Bitmap(img); // dosyayı kilitli tutmasın
                }
                catch (Exception ex)
                {
                    PdmLog.Debug($"Önizleme önbelleği okunamadı, yeniden oluşturulacak: {png} ({ex.Message})");
                }
            }

            if (runtime.VersionArchive == null || !row.HasArchive)
                return null;

            var tempDir = Path.Combine(Path.GetTempPath(), "PdmBridgeOnizleme", Guid.NewGuid().ToString("N"));
            var tempFile = Path.Combine(tempDir, "v" + row.Version + Path.GetExtension(file.RelativePath));
            try
            {
                await runtime.VersionArchive.DownloadVersionToFileAsync(row.Entry, tempFile, ct).ConfigureAwait(false);
                using var raw = await ShellThumbnail.GetAsync(tempFile, sizePx * 2).ConfigureAwait(false);
                if (raw == null)
                    return null;
                using var trimmed = ShellThumbnail.TrimWhite(raw);
                var thumb = ShellThumbnail.Shrink(trimmed, sizePx);
                try
                {
                    Directory.CreateDirectory(CacheRoot);
                    thumb.Save(png, ImageFormat.Png);
                }
                catch (Exception ex)
                {
                    PdmLog.Debug($"Önizleme önbelleğe yazılamadı: {png} ({ex.Message})");
                }
                return thumb;
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* geçici klasör, önemli değil */ }
            }
        }

        /// <summary>
        /// Geçmiş sürümü açılmaya hazırlar ve açılacak dosyanın yolunu döner (dosyalar salt-okunur).
        ///  - Parça: tek dosya, adında sürüm numarasıyla (pim_v3.SLDPRT); güncel pim.SLDPRT açıkken de çakışmaz.
        ///  - Montaj/resim: o tarihteki alt dosyalarıyla birlikte, orijinal adlarıyla ayrı bir klasöre indirilir
        ///    (yoksa eski montaj bugünkü parçaları gösterirdi). SOLIDWORKS alt dosyaları montajın klasöründe bulur.
        /// Aynı sürüm daha önce hazırlandıysa yeniden indirilmez.
        /// </summary>
        public static async Task<string> PrepareOpenAsync(AgentRuntime runtime, VaultFile file, VersionRow row, CancellationToken ct)
        {
            if (runtime.VersionArchive == null)
                throw new InvalidOperationException("Drive bağlantısı yok.");
            if (!row.HasArchive)
                throw new FileNotFoundException("Bu sürümün Drive'da kopyası yok.");

            var name = Path.GetFileNameWithoutExtension(file.RelativePath);
            var ext = Path.GetExtension(file.RelativePath);
            var folder = Path.Combine(OpenRoot, $"{Safe(name)}_v{row.Version:D3}_R{Safe(row.Revision)}");
            var marker = Path.Combine(folder, ".tamam");
            bool withChildren = FileUsageQuery.HasChildren(file.RelativePath);
            var main = withChildren
                ? Path.Combine(folder, Path.GetFileName(file.RelativePath))
                : Path.Combine(folder, $"{name}_v{row.Version}{ext}");

            if (File.Exists(marker) && File.Exists(main))
                return main;

            if (Directory.Exists(folder))
            {
                foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(folder, recursive: true);
            }
            Directory.CreateDirectory(folder);

            if (withChildren)
            {
                await runtime.VersionArchive.ExportHistoricalAssemblyBundleAsync(
                    file.FileId, file.RelativePath, row.Version, folder, ct).ConfigureAwait(false);
            }
            else
            {
                await runtime.VersionArchive.DownloadVersionToFileAsync(row.Entry, main, ct).ConfigureAwait(false);
            }

            foreach (var f in Directory.EnumerateFiles(folder))
                File.SetAttributes(f, FileAttributes.ReadOnly);
            File.WriteAllText(marker, $"{file.RelativePath} v{row.Version} Rev {row.Revision} — {DateTime.Now:yyyy-MM-dd HH:mm}");
            File.SetAttributes(marker, FileAttributes.Hidden);
            PdmLog.Info($"Geçmiş sürüm hazırlandı: {file.RelativePath} v{row.Version} → {main}");
            return main;
        }

        private static string Safe(string s) =>
            new string((s ?? string.Empty).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
    }
}

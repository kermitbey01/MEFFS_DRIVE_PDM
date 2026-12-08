using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Naming
{
    /// <summary>
    /// Takım başına parça numarası. Sıradaki numara: kasadaki dosya adlarında ve rezervasyonlarda o takım için kullanılan en
    /// büyük numaranın bir fazlası. Numara Drive'da &lt;sistem&gt;/ids/&lt;TAKIM&gt;/&lt;NNN&gt; işaret dosyasıyla rezerve edilir;
    /// aynı anda iki kişi aynı numarayı isterse ilk oluşturan alır, diğeri sonrakini dener. Kullanılmayan numara geri
    /// verilmez (aralık kalabilir; numara yalnızca sayaçtır).
    /// </summary>
    public static class PartNumbers
    {
        public const string SubFolder = "ids";
        public const int MaxNumber = 999;

        public static string ReservationFolder(VaultConfig config, string team)
        {
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            return (string.IsNullOrEmpty(sys) ? string.Empty : sys + "/") + SubFolder + "/" + team.ToUpperInvariant();
        }

        /// <summary>Kullanılmış numaralar (Master'ın 000'ı hariç) + 1. Hiç yoksa 1.</summary>
        public static int NextFree(string team, IEnumerable<string> vaultPaths, IEnumerable<string> reservationPaths, VaultConfig config)
        {
            int max = 0;
            foreach (var p in vaultPaths)
            {
                var n = PartName.TryParse(Path.GetFileName(p));
                if (n != null && string.Equals(n.Team, team, StringComparison.OrdinalIgnoreCase))
                    max = Math.Max(max, n.Number);
            }
            var prefix = ReservationFolder(config, team) + "/";
            foreach (var p in reservationPaths)
            {
                var norm = VaultPathResolver.Normalize(p);
                if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(norm.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var r))
                    max = Math.Max(max, r);
            }
            return max + 1;
        }

        /// <summary>Kullanıcıya gösterilecek tahmini numara (rezerve etmez).</summary>
        public static async Task<int> PeekAsync(IRemoteStore remote, VaultConfig config, string team, IEnumerable<string> localPaths,
            CancellationToken ct)
        {
            var tree = await remote.GetCachedTreeAsync(ct).ConfigureAwait(false);
            var paths = tree.Where(i => !i.IsFolder).Select(i => i.RelativePath).ToList();
            return NextFree(team, paths.Concat(localPaths), paths, config);
        }

        /// <summary>Sıradaki boş numarayı rezerve eder ve döner.</summary>
        public static async Task<int> ReserveAsync(IRemoteStore remote, VaultConfig config, string team, IEnumerable<string> localPaths,
            string owner, CancellationToken ct)
        {
            var n = await PeekAsync(remote, config, team, localPaths, ct).ConfigureAwait(false);
            for (int attempt = 0; attempt < 50; attempt++, n++)
            {
                if (n > MaxNumber)
                    throw new InvalidOperationException($"{team} takımının numaraları doldu ({MaxNumber}).");
                var path = ReservationFolder(config, team) + "/" + n.ToString("D3", CultureInfo.InvariantCulture);
                if (await remote.TryReserveAsync(path, owner, ct).ConfigureAwait(false))
                {
                    PdmLog.Info($"Parça numarası rezerve edildi: {team}-{n:D3} ({owner}).");
                    return n;
                }
            }
            throw new InvalidOperationException("Boş parça numarası bulunamadı; tekrar deneyin.");
        }
    }

    /// <summary>
    /// Kasadaki bir dosyanın adını değiştirir. Dosya Drive'da yeniden adlandırılır (FileId, geçmiş ve sürümler aynı kalır),
    /// eski ad → dosya kaydı tutulur: SOLIDWORKS eski adı arayan montajları açarken eklenti yeni adı verir.
    /// </summary>
    public static class FileRename
    {
        public const string HistoryEvent = "Renamed";
        public const string MarkerFolder = "renames";
        private const string Separator = "__";

        public static string MarkerPath(VaultConfig config, string fileId, string oldFileName)
        {
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            return (string.IsNullOrEmpty(sys) ? string.Empty : sys + "/") + MarkerFolder + "/" + fileId + Separator + oldFileName;
        }

        /// <summary>Kasa ağacındaki yeniden adlandırma kayıtları: eski dosya adı → FileId.</summary>
        public static IEnumerable<(string OldName, string FileId)> ReadMarkers(VaultConfig config, IEnumerable<RemoteItem> tree)
        {
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            var prefix = (string.IsNullOrEmpty(sys) ? string.Empty : sys + "/") + MarkerFolder + "/";
            foreach (var i in tree)
            {
                if (i.IsFolder || i.IsTrashed)
                    continue;
                var norm = VaultPathResolver.Normalize(i.RelativePath);
                if (!norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var name = norm.Substring(prefix.Length);
                var idx = name.IndexOf(Separator, StringComparison.Ordinal);
                if (idx > 0)
                    yield return (name.Substring(idx + Separator.Length), name.Substring(0, idx));
            }
        }

        /// <summary>Ön kontrol; sorun yoksa null. Ad tüm kasada benzersiz olmalı (SOLIDWORKS aynı adlı iki dosyayı birlikte açamaz).</summary>
        public static string? Check(VaultFile f, string newFileName, IEnumerable<string> allPaths)
        {
            var oldName = Path.GetFileName(f.RelativePath);
            if (string.IsNullOrEmpty(f.FileId))
                return "Dosya henüz kasaya yüklenmemiş; adı SOLIDWORKS'te kaydederken verilir.";
            if (f.IsLocked)
                return $"{oldName} check-out durumunda ({f.LockOwnerDisplayName}); önce check-in ya da check-out iptali yapılmalı.";
            if (!string.Equals(Path.GetExtension(oldName), Path.GetExtension(newFileName), StringComparison.OrdinalIgnoreCase))
                return "Dosya uzantısı değiştirilemez.";
            if (string.Equals(oldName, newFileName, StringComparison.Ordinal))
                return "Yeni ad eskisiyle aynı.";
            if (allPaths.Any(p => string.Equals(Path.GetFileName(p), newFileName, StringComparison.OrdinalIgnoreCase) &&
                                  !string.Equals(VaultPathResolver.Normalize(p), VaultPathResolver.Normalize(f.RelativePath), StringComparison.OrdinalIgnoreCase)))
                return $"Kasada {newFileName} adlı bir dosya zaten var.";
            return null;
        }

        public static async Task<string> RenameAsync(IRemoteStore remote, VaultConfig config, UserIdentity who, VaultFile f,
            string newFileName, CancellationToken ct)
        {
            var oldName = Path.GetFileName(f.RelativePath);
            var locks = await remote.ListLocksAsync(f.FileId, ct).ConfigureAwait(false);
            if (locks.Count > 0)
                throw new InvalidOperationException($"{oldName} az önce check-out edildi; yeniden adlandırılmadı.");

            var folder = FileRelocation.FolderOf(f.RelativePath);
            var newPath = string.IsNullOrEmpty(folder) ? newFileName : folder + "/" + newFileName;

            // Ön kontrol yerel listeyle yapıldı; bu arada başka biri aynı klasöre aynı adla dosya eklemiş olabilir
            // (Drive aynı adlı iki dosyaya izin verir, kasa yolu belirsizleşirdi). Son kez Drive'a sorulur.
            var taken = await remote.GetFileByRelativePathAsync(newPath, ct).ConfigureAwait(false);
            if (taken != null && !string.Equals(taken.FileId, f.FileId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Klasörde {newFileName} adlı bir dosya az önce eklendi; yeniden adlandırılmadı.");

            await remote.RenameItemAsync(f.FileId, newFileName, ct).ConfigureAwait(false);
            PdmLog.Info($"Dosya yeniden adlandırıldı: {f.RelativePath} -> {newPath} ({who.Email}).");

            try
            {
                // Eski ad işareti ve geçmiş kaydı bağımsız: paralel.
                using var empty = new MemoryStream();
                var markerTask = remote.CreateOrUpdateFileByPathAsync(MarkerPath(config, f.FileId, oldName), empty, WorkflowState.Calismada,
                    "00", 1, who.Email, ct);
                var historyTask = remote.AppendHistoryAsync(f.FileId, new HistoryEntry
                {
                    TimestampUtc = remote.ServerUtcNow,
                    EventType = HistoryEvent,
                    Version = f.Version,
                    Revision = f.Revision,
                    FromState = f.State,
                    ToState = f.State,
                    UserEmail = who.Email,
                    UserDisplayName = who.EffectiveName,
                    Comment = $"{oldName} → {newFileName}",
                    RelatedPath = f.RelativePath
                }, ct);
                await Task.WhenAll(markerTask, historyTask).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Yeniden adlandırma kaydı yazılamadı: {f.RelativePath}", ex);
            }
            return newPath;
        }
    }
}

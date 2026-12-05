using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    public sealed class RelocationCheck
    {
        /// <summary>Boşsa taşınabilir; doluysa neden taşınamadığı.</summary>
        public string? Error { get; set; }
        /// <summary>Taşımayı engellemeyen ama kullanıcının bilmesi gerekenler (ör. isimlendirme kuralı).</summary>
        public List<string> Warnings { get; } = new List<string>();
        public bool CanMove => string.IsNullOrEmpty(Error);
    }

    /// <summary>
    /// Kasadaki bir dosyayı başka klasöre taşır (yanlış klasöre konmuş parçayı düzeltmek için). Drive'daki dosya taşınır,
    /// FileId değişmez: geçmiş, sürümler, kilitler ve montaj listeleri dosyayla birlikte gelir. Yerel kopyayı bir sonraki
    /// senkron yeni yere indirir, eskisini .pdmtrash'e taşır. Check-out durumundaki dosya taşınmaz (yerel değişiklik
    /// kaybolmasın).
    /// </summary>
    public static class FileRelocation
    {
        public const string HistoryEvent = "Moved";

        public static string TargetPath(VaultFile f, string targetFolder)
        {
            var folder = VaultPathResolver.Normalize(targetFolder);
            var name = Path.GetFileName(VaultPathResolver.Normalize(f.RelativePath));
            return string.IsNullOrEmpty(folder) ? name : folder + "/" + name;
        }

        public static string FolderOf(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var idx = norm.LastIndexOf('/');
            return idx < 0 ? string.Empty : norm.Substring(0, idx);
        }

        /// <summary>
        /// Model <paramref name="modelFolder"/> klasörüne konunca teknik resminin gitmesi gereken klasör: modelin alt takımının resim
        /// klasörü (03_Drawings); model alt takımın Master klasöründeyse (Master / Layout) resim de orada kalır. Alt takım
        /// bulunamazsa null.
        /// </summary>
        public static string? DrawingFolderFor(VaultConfig config, string modelFolder)
        {
            var folder = VaultPathResolver.Normalize(modelFolder);
            var match = new VaultPathResolver(config).MatchSubteam(folder + "/x");
            if (match.SubteamName == null || match.SubteamFolder == null || !config.Subteams.TryGetValue(match.SubteamName, out var sc))
                return null;
            var inner = VaultPathResolver.Normalize(match.InnerRelativePath);
            var first = inner.Contains("/") ? inner.Substring(0, inner.IndexOf('/')) : inner;
            if (StandardVaultLayout.MasterFolderNames.Any(n => string.Equals(n, first, StringComparison.OrdinalIgnoreCase)))
                return match.SubteamFolder + "/" + first;
            var drawings = StandardVaultLayout.FindSubfolder(sc, StandardVaultLayout.DrawingFolderNames);
            return drawings == null ? match.SubteamFolder : match.SubteamFolder + "/" + drawings;
        }

        /// <summary>
        /// Model taşınınca birlikte taşınacak teknik resimler: model başka bir alt takıma geçiyorsa, eski alt takımda duran
        /// resimler (başka takımın klasöründe bilerek tutulan resimlere dokunulmaz). Dönen: (resim, hedef klasör).
        /// </summary>
        public static List<(VaultFile Drawing, string TargetFolder)> DrawingsToFollow(VaultConfig config, string modelOldPath,
            string modelNewFolder, IEnumerable<VaultFile> drawings)
        {
            var result = new List<(VaultFile, string)>();
            var resolver = new VaultPathResolver(config);
            var oldTeam = resolver.MatchSubteam(modelOldPath).SubteamName;
            var newTeam = resolver.MatchSubteam(VaultPathResolver.Normalize(modelNewFolder) + "/x").SubteamName;
            if (oldTeam == null || newTeam == null || string.Equals(oldTeam, newTeam, StringComparison.OrdinalIgnoreCase))
                return result;
            var target = DrawingFolderFor(config, modelNewFolder);
            if (target == null)
                return result;
            foreach (var d in drawings)
            {
                if (!string.Equals(resolver.MatchSubteam(d.RelativePath).SubteamName, oldTeam, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(FolderOf(d.RelativePath), target, StringComparison.OrdinalIgnoreCase))
                    result.Add((d, target));
            }
            return result;
        }

        /// <summary>Yerel bilgilerle ön kontrol (ağ yok). <paramref name="existingPaths"/>: kasadaki dosya yolları.</summary>
        public static RelocationCheck Check(VaultConfig config, VaultFile f, string targetFolder, IEnumerable<string> existingPaths)
        {
            var result = new RelocationCheck();
            var resolver = new VaultPathResolver(config);
            var folder = VaultPathResolver.Normalize(targetFolder);
            var name = Path.GetFileName(f.RelativePath);

            if (string.IsNullOrEmpty(f.FileId))
                result.Error = $"{name} henüz kasaya yüklenmemiş (ilk check-in yapılmamış). Dosyayı diskte taşıyıp sonra check-in yapın.";
            else if (string.IsNullOrEmpty(folder))
                result.Error = "Kasa köküne dosya konamaz; bir alt takım klasörü seçin.";
            else if (resolver.IsSystemPath(folder) || resolver.IsVersionArchivePath(folder))
                result.Error = "Bu klasör sistem / sürüm arşivi klasörü; dosya buraya taşınamaz.";
            else if (string.Equals(folder, FolderOf(f.RelativePath), StringComparison.OrdinalIgnoreCase))
                result.Error = $"{name} zaten bu klasörde.";
            else if (f.IsLocked)
                result.Error = $"{name} şu an {(string.IsNullOrEmpty(f.LockOwnerDisplayName) ? f.LockOwnerEmail : f.LockOwnerDisplayName)} " +
                               "tarafından check-out edilmiş. Önce check-in ya da check-out iptali yapılmalı.";
            else
            {
                var target = TargetPath(f, folder);
                if (existingPaths.Any(p => string.Equals(VaultPathResolver.Normalize(p), target, StringComparison.OrdinalIgnoreCase)))
                    result.Error = $"Hedef klasörde aynı adlı bir dosya var: {target}";
            }

            if (result.CanMove)
            {
                var naming = resolver.ValidateFileNaming(TargetPath(f, folder));
                if (!naming.IsValid && !string.IsNullOrEmpty(naming.ErrorMessage))
                    result.Warnings.Add(naming.ErrorMessage! + " Sonraki check-in'de adı düzeltmeniz istenecek.");
                var from = resolver.MatchSubteam(f.RelativePath).SubteamName;
                var to = resolver.MatchSubteam(TargetPath(f, folder)).SubteamName;
                if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                    result.Warnings.Add($"Dosya başka bir alt takıma geçiyor ({from ?? "—"} → {to ?? "—"}); onaylayıcıları da değişir.");
            }
            return result;
        }

        /// <summary>
        /// Drive'da taşır ve geçmişe yazar. Kilit ve hedefteki dosya Drive'dan son kez kontrol edilir. Yeni göreli yolu döner.
        /// Yerel kopya ve veritabanı bir sonraki senkronda güncellenir (çağıran hemen senkron başlatmalı).
        /// </summary>
        public static async Task<string> MoveAsync(IRemoteStore remote, VaultConfig config, UserIdentity who, VaultFile f,
            string targetFolder, CancellationToken ct)
        {
            var folder = VaultPathResolver.Normalize(targetFolder);
            var target = TargetPath(f, folder);

            var locks = await remote.ListLocksAsync(f.FileId, ct).ConfigureAwait(false);
            if (locks.Count > 0)
            {
                var l = locks.OrderBy(x => x.CreatedTimeUtc).First();
                throw new InvalidOperationException(
                    $"{Path.GetFileName(f.RelativePath)} az önce {(string.IsNullOrEmpty(l.OwnerDisplayName) ? l.OwnerEmail : l.OwnerDisplayName)} " +
                    "tarafından check-out edildi; taşınmadı.");
            }
            var existing = await remote.GetFileByRelativePathAsync(target, ct).ConfigureAwait(false);
            if (existing != null && !string.Equals(existing.FileId, f.FileId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Hedef klasörde aynı adlı bir dosya var: {target}");

            await remote.MoveItemToFolderAsync(f.FileId, folder, ct).ConfigureAwait(false);
            PdmLog.Info($"Dosya taşındı: {f.RelativePath} -> {target} ({who.Email}).");

            try
            {
                await remote.AppendHistoryAsync(f.FileId, new HistoryEntry
                {
                    TimestampUtc = remote.ServerUtcNow,
                    EventType = HistoryEvent,
                    Version = f.Version,
                    Revision = f.Revision,
                    FromState = f.State,
                    ToState = f.State,
                    UserEmail = who.Email,
                    UserDisplayName = who.EffectiveName,
                    Comment = $"{FolderOf(f.RelativePath)}/ → {folder}/",
                    RelatedPath = f.RelativePath
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Taşıma geçmişe yazılamadı: {f.RelativePath}", ex);
            }
            return target;
        }
    }
}

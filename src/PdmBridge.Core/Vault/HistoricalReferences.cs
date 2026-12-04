using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// Bir montajın geçmiş bir sürümündeki parça listesi ve parça sürümleri.
    ///
    /// Depo, istenen sürümün listesi yoksa (montaj parça listesi gönderilmeden, ör. Kasa Gezgini'nden check-in yapılmışsa)
    /// bugünkü listeyi (_latest) döndürür. Geçmişe bakarken bu yanlıştır: "v3 tarihindeki parçalar" bugünkü sürümler olarak
    /// görünür. Burada önce sürümün kendi listesi aranır; yoksa en yakın önceki listenin parçaları alınır ve her parçanın
    /// o montaj sürümünün tarihinde geçerli olan sürümü kendi geçmişinden bulunur.
    /// </summary>
    public static class HistoricalReferences
    {
        public sealed class Result
        {
            public AssemblyReferenceManifest Manifest { get; set; } = new AssemblyReferenceManifest();
            /// <summary>Sürümün kendi listesi yoktu; parça sürümleri tarihe göre bulundu.</summary>
            public bool ByDate { get; set; }
        }

        /// <summary>Montajın <paramref name="version"/> sürümündeki liste; hiç liste kaydı yoksa null.</summary>
        public static async Task<Result?> AtVersionAsync(IRemoteStore remote, string fileId, int version, CancellationToken ct)
        {
            if (remote == null)
                throw new ArgumentNullException(nameof(remote));
            if (string.IsNullOrEmpty(fileId) || version <= 0)
                return null;

            var exact = await remote.GetReferenceManifestAsync(fileId, version, ct).ConfigureAwait(false);
            if (exact == null)
                return null; // ne bu sürümün ne de bugünün listesi var: montaj hiç listeyle check-in yapılmamış
            // Kendini listeleyen liste bozuktur (eski çoklu check-in hatası); yokmuş gibi davranılır.
            if (exact.ParentVersion == version && !ReferenceIndex.IsCorrupt(exact))
                return new Result { Manifest = exact };

            // Bu sürümün kendi listesi yok: en yakın önceki listeyi bul.
            AssemblyReferenceManifest? earlier = null;
            for (int v = version - 1; v >= 1 && earlier == null; v--)
            {
                var m = await remote.GetReferenceManifestAsync(fileId, v, ct).ConfigureAwait(false);
                if (m != null && m.ParentVersion == v && !ReferenceIndex.IsCorrupt(m))
                    earlier = m;
            }
            if (earlier == null)
                return null;

            var history = await remote.GetHistoryAsync(fileId, ct).ConfigureAwait(false);
            var entry = history.Where(h => h.EventType == "CheckIn" && h.Version == version)
                .OrderBy(h => h.TimestampUtc).LastOrDefault();
            if (entry == null)
                return null;
            var at = entry.TimestampUtc;

            var deps = new List<FileReferenceRecord>();
            foreach (var d in earlier.Dependencies)
            {
                var rec = new FileReferenceRecord
                {
                    FileId = d.FileId,
                    RelativePath = d.RelativePath,
                    Version = d.Version,
                    Revision = d.Revision,
                    Quantity = d.Quantity
                };
                if (!string.IsNullOrEmpty(d.FileId))
                {
                    // O tarihte geçerli olan sürüm: o andan önceki son check-in (dallarda numara sırası tarih sırası değildir).
                    var depHistory = await remote.GetHistoryAsync(d.FileId, ct).ConfigureAwait(false);
                    var then = depHistory.Where(h => h.EventType == "CheckIn" && h.TimestampUtc <= at)
                        .OrderBy(h => h.TimestampUtc).LastOrDefault();
                    if (then != null)
                    {
                        rec.Version = then.Version;
                        rec.Revision = then.Revision;
                    }
                }
                deps.Add(rec);
            }

            return new Result
            {
                ByDate = true,
                Manifest = new AssemblyReferenceManifest
                {
                    ParentFileId = fileId,
                    ParentRelativePath = earlier.ParentRelativePath,
                    ParentVersion = version,
                    ParentRevision = entry.Revision,
                    UpdatedUtc = at,
                    Dependencies = deps
                }
            };
        }
    }
}

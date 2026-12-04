using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;

namespace PdmBridge.Ipc
{
    /// <summary>Check-out edilmeden değiştirilen kasa dosyası için ne yapılacağı.</summary>
    public enum UncheckedEditKind
    {
        /// <summary>Kasa dosyası değil ya da zaten sizde check-out: bir şey yapılmaz.</summary>
        None,
        /// <summary>Check-out yapılabilir (Çalışmada, kilitsiz, güncel): sorulur.</summary>
        CanCheckOut,
        /// <summary>Başkasında check-out: kaydedilemez, Farklı Kaydet ile kenara alınmalı.</summary>
        LockedByOther,
        /// <summary>Onaylı / kontrolde / iptal: düzenlenemez.</summary>
        NotEditableState,
        /// <summary>Drive'da daha yeni sürüm var: değişiklik eski sürümün üzerinde.</summary>
        Outdated
    }

    /// <summary>
    /// Unutulan check-out'u yakalar. Görev paneli birkaç saniyede bir açık belgelerin "değişti" bayrağını bildirir; bir
    /// belge temiz görüldükten sonra değişmiş hale gelirse yeni değişiklik sayılır ve sorulur. İlk görüldüğünde zaten
    /// "değişti" olan belgeler sorulmaz: SOLIDWORKS montajları açılırken (yeniden oluşturma gerektiğinde) kendiliğinden
    /// "değişti" işaretler; bunlar kaydetme anındaki kontrolle yakalanır.
    /// </summary>
    public sealed class UncheckedEditTracker
    {
        private readonly HashSet<string> _seenClean = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Açık belgelerin anlık durumu; yeni değişmiş (temizken değişti ve henüz ele alınmamış) belgeleri döndürür.
        /// Kapanan belgelerin ve tekrar temizlenen belgelerin kaydı sıfırlanır.
        /// </summary>
        public List<string> Observe(IEnumerable<(string Path, bool Dirty)> openDocs)
        {
            var newlyDirty = new List<string>();
            var now = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, dirty) in openDocs)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                now.Add(path);
                if (!dirty)
                {
                    _seenClean.Add(path);
                    _handled.Remove(path); // kaydedildi ya da geri alındı: sonraki değişiklik yine sorulsun
                    continue;
                }
                if (_seenClean.Contains(path) && !_handled.Contains(path))
                    newlyDirty.Add(path);
            }

            foreach (var closed in _open.Where(p => !now.Contains(p)).ToList())
            {
                _seenClean.Remove(closed);
                _handled.Remove(closed);
            }
            _open.Clear();
            _open.UnionWith(now);
            return newlyDirty;
        }

        /// <summary>Bu değişiklik ele alındı (soruldu); belge tekrar temizlenene kadar bir daha sorulmaz.</summary>
        public void MarkHandled(string path) => _handled.Add(path);

        /// <summary>Sorulmuş ama check-out yapılmamış (uyarı şeridi için).</summary>
        public bool IsHandled(string path) => _handled.Contains(path);

        public static UncheckedEditKind Classify(IpcFileStatusDto? status)
        {
            if (status == null || string.IsNullOrEmpty(status.FileId) || status.SyncStatus == LocalSyncStatus.LocalOnly ||
                status.IsLockedByMe)
                return UncheckedEditKind.None;
            if (status.IsLockedByOther)
                return UncheckedEditKind.LockedByOther;
            if (status.State != WorkflowState.Calismada)
                return UncheckedEditKind.NotEditableState;
            if (!status.IsUpToDate)
                return UncheckedEditKind.Outdated;
            return UncheckedEditKind.CanCheckOut;
        }

        /// <summary>Kaydedilemeyen değişiklik için kullanıcıya ne yapacağını anlatan metin.</summary>
        public static string Explain(IpcFileStatusDto status, UncheckedEditKind kind)
        {
            var name = Path.GetFileName(string.IsNullOrEmpty(status.FullLocalPath) ? status.RelativePath : status.FullLocalPath);
            const string saveAside = "Değişikliklerinizi kaybetmemek için belgeyi kapatmadan Dosya → Farklı Kaydet ile kasa dışına " +
                                     "(ör. Masaüstü) kaydedin.";
            switch (kind)
            {
                case UncheckedEditKind.LockedByOther:
                    return $"{name}, {status.LockOwnerDisplayName} tarafından check-out edilmiş; değişiklikleriniz bu dosyaya " +
                           $"kaydedilemez. {saveAside} Sonra {status.LockOwnerDisplayName} ile konuşun ya da Kasaya Al ile yeni " +
                           "dosya olarak ekleyin.";
                case UncheckedEditKind.NotEditableState:
                    return $"{name} '{status.StateDisplay}' durumunda; değişiklik kaydedilemez. {saveAside} Dosyayı değiştirmek " +
                           "için onaylayıcının \"Yeni Revizyon Başlat\" yapması gerekir.";
                case UncheckedEditKind.Outdated:
                    return $"Drive'da {name} için daha yeni bir sürüm var; değişiklikleriniz eski sürümün üzerinde. {saveAside} " +
                           "Sonra son sürümü alıp değişiklikleri yeniden uygulayın ya da \"Bu sürümden yeni dosya\" ile ayırın.";
                default:
                    return string.Empty;
            }
        }
    }
}

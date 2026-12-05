using System;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// Parça / montaj açıklaması. Drive'da dosyanın kendi açıklama alanında durur (dosya içeriği ve sürümü değişmez);
    /// her değişiklik geçmişe "Açıklama değişti" olarak yazılır.
    /// </summary>
    public static class FileDescriptions
    {
        public const string HistoryEvent = "DescriptionChanged";
        public const int MaxLength = 2000;

        /// <summary>Satır sonları "\n", baş/son boşluklar kırpılmış, en fazla <see cref="MaxLength"/> karakter.</summary>
        public static string Clean(string? text)
        {
            var s = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            return s.Length > MaxLength ? s.Substring(0, MaxLength) : s;
        }

        /// <summary>Tek satırlık gösterim (tablolar için).</summary>
        public static string OneLine(string? text) => Clean(text).Replace('\n', ' ');

        /// <summary>
        /// Açıklamayı Drive'a ve yerel kayda yazar. Aynıysa hiçbir şey yapmaz. Dosya henüz kasada değilse
        /// (ilk check-in yapılmamış) InvalidOperationException.
        /// </summary>
        public static async Task<VaultFile> SetAsync(IRemoteStore remote, LocalStateDb db, UserIdentity who, string relativePath,
            string? description, CancellationToken ct)
        {
            var vf = db.GetByRelativePath(relativePath)
                     ?? throw new InvalidOperationException($"{relativePath} kasada bulunamadı.");
            if (string.IsNullOrEmpty(vf.FileId))
                throw new InvalidOperationException("Dosya henüz kasaya yüklenmemiş (ilk check-in yapılmamış); açıklama check-in sırasında girilebilir.");

            var clean = Clean(description);
            if (string.Equals(clean, Clean(vf.Description), StringComparison.Ordinal))
                return vf;

            await remote.UpdateDescriptionAsync(vf.FileId, clean, ct).ConfigureAwait(false);
            try
            {
                await remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
                {
                    TimestampUtc = remote.ServerUtcNow,
                    EventType = HistoryEvent,
                    Version = vf.Version,
                    Revision = vf.Revision,
                    FromState = vf.State,
                    ToState = vf.State,
                    UserEmail = who.Email,
                    UserDisplayName = who.EffectiveName,
                    Comment = clean.Length == 0 ? "(açıklama silindi)" : clean
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // Açıklama yazıldı; geçmiş kaydı eksik kalması işlemi bozmasın.
                PdmLog.Warn($"Açıklama değişikliği geçmişe yazılamadı: {vf.RelativePath}", ex);
            }

            vf.Description = clean;
            db.UpsertFile(vf);
            PdmLog.Info($"Açıklama güncellendi: {vf.RelativePath} ({clean.Length} karakter, {who.Email}).");
            return vf;
        }
    }
}

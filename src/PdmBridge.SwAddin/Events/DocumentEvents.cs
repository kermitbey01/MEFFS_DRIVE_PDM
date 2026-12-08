using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Ipc;
using PdmBridge.SwAddin.Interop;
using PdmBridge.SwAddin.Properties;

namespace PdmBridge.SwAddin.Events
{
    /// <summary>
    /// ÖNEMLİ: Bu sınıftaki await'lerde ConfigureAwait(false) KULLANILMAZ.
    /// Devam kodu SOLIDWORKS COM nesnelerine (SetActiveDocumentReadOnly, ReloadActiveDocument,
    /// CustomPropertySync) ve MessageBox'a dokunuyor; bunlar SOLIDWORKS'ün ana STA (UI) thread'inde
    /// çalışmak zorunda. Görev paneli WinForms SynchronizationContext'i yakaladığı için düz await
    /// devamı UI thread'ine geri getirir. Metotlar UI thread'inden çağrılmalıdır.
    /// </summary>
    public sealed class DocumentEvents
    {
        private readonly object _swAppObj;
        private readonly PipeClient _pipeClient;
        private readonly HashSet<string> _notifiedOpenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public DocumentEvents(object swAppObj, PipeClient pipeClient)
        {
            _swAppObj = swAppObj;
            _pipeClient = pipeClient;
        }

        public async Task<IpcFileStatusDto?> HandleDocumentActivatedOrOpenedAsync(string docPath)
        {
            if (string.IsNullOrWhiteSpace(docPath))
                return null;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.GetStatus,
                FilePaths = new List<string> { docPath }
            });

            var status = resp.FileStatuses.FirstOrDefault();
            if (status == null)
                return null;

            bool firstTimeNotified = _notifiedOpenPaths.Add(docPath);

            if (status.IsLockedByOther)
            {
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, true);
                if (firstTimeNotified)
                {
                    MessageBox.Show(
                        $"🔒 Bu dosya şu anda '{status.LockOwnerDisplayName}' ({status.LockOwnerEmail}) tarafından check-out edilmiş.\n\nDosya salt-okunur (Read-Only) modda açıldı.",
                        "PDM Bridge — Dosya Başkasında Kilitli",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            else if (status.State != WorkflowState.Calismada)
            {
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, true);
                if (firstTimeNotified)
                {
                    MessageBox.Show(
                        $"ℹ️ Bu dosya '{status.StateDisplay}' (Rev {status.Revision}) durumunda olduğu için salt-okunur modda açıldı.",
                        "PDM Bridge — Durum Bilgilendirmesi",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            else if (!status.IsLockedByMe && status.SyncStatus != LocalSyncStatus.LocalOnly)
            {
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, true);
            }

            if (!status.IsUpToDate && firstTimeNotified)
            {
                var ask = MessageBox.Show(
                    "Google Drive kasasında bu dosyanın daha yeni bir sürümü bulunuyor.\n\nŞimdi 'Son Sürümü Al (Get Latest)' yapılsın mı?",
                    "PDM Bridge — Güncel Olmayan Dosya",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (ask == DialogResult.Yes)
                {
                    // Açık belgenin dosya kilidi bırakılmadan Agent dosyayı değiştiremez ("başka işlemde açık" hatası).
                    var released = SwHostHelper.ReleaseFileLocks(_swAppObj, new[] { docPath });
                    IpcResponse latestResp;
                    try
                    {
                        latestResp = await _pipeClient.SendAsync(new IpcRequest
                        {
                            Command = IpcCommandType.GetLatest,
                            FilePaths = new List<string> { docPath }
                        });
                    }
                    finally
                    {
                        SwHostHelper.ReloadDocuments(_swAppObj, released, _ => !status.IsLockedByMe);
                    }

                    if (!latestResp.Success)
                    {
                        MessageBox.Show(latestResp.Message, "PDM Bridge — Son Sürümü Al", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }

            if (status.IsLockedByMe)
            {
                CustomPropertySync.SyncDocumentProperties(_swAppObj, status);
            }

            return status;
        }

        public async Task<bool> VerifyCanSaveOrPromptCheckOutAsync(string docPath)
        {
            if (string.IsNullOrWhiteSpace(docPath))
                return true;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.GetStatus,
                FilePaths = new List<string> { docPath }
            });

            var status = resp.FileStatuses.FirstOrDefault();
            if (status == null || status.SyncStatus == LocalSyncStatus.LocalOnly)
                return true;

            if (status.IsLockedByMe)
            {
                CustomPropertySync.SyncDocumentProperties(_swAppObj, status);
                return true;
            }

            if (status.IsLockedByOther)
            {
                MessageBox.Show(
                    $"Bu dosya '{status.LockOwnerDisplayName}' tarafından kilitli olduğu için kaydedilemez!",
                    "PDM Bridge — Kaydetme Engellendi",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return false;
            }

            if (status.State != WorkflowState.Calismada)
            {
                MessageBox.Show(
                    $"Bu dosya '{status.StateDisplay}' durumunda olduğu için değiştirilemez. Değişiklik için önce yeni revizyon başlatılmalıdır.",
                    "PDM Bridge — Kaydetme Engellendi",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return false;
            }

            var prompt = MessageBox.Show(
                "Bu dosya henüz check-out edilmemiş!\n\nKaydetmeden önce şimdi Check-out (Kilitleme) yapılsın mı?",
                "PDM Bridge — Check-out Gerekli",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (prompt != DialogResult.Yes)
                return false;

            var lockResp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckOut,
                FilePaths = new List<string> { docPath }
            });

            if (!lockResp.Success)
            {
                MessageBox.Show(lockResp.Message, "PDM Bridge — Check-out Başarısız", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, false);
            return true;
        }
    }
}

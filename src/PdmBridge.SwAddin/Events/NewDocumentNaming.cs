using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Naming;
using PdmBridge.Ipc;
using PdmBridge.Shared.UI;
using PdmBridge.SwAddin.Interop;
using SolidWorks.Interop.sldworks;

namespace PdmBridge.SwAddin.Events
{
    /// <summary>
    /// Yeni (hiç kaydedilmemiş) parça ve montajlar ilk kez kaydedilirken SOLIDWORKS'ün "Farklı Kaydet" penceresi yerine parça
    /// adı seçim ekranı açılır: ad kurala göre kurulur, numara Agent'tan (Drive'da rezerve edilerek) alınır, dosya kasadaki doğru
    /// klasöre kaydedilir. Ekrandaki "SOLIDWORKS penceresiyle kaydet" düğmesi her zamanki pencereyi açar (kasa dışı kayıt).
    /// Daha önce kaydedilmiş belgelerin "Farklı Kaydet"ine (kopya, STEP/DXF dışa aktarma) karışılmaz.
    /// </summary>
    internal sealed class NewDocumentNaming : IDisposable
    {
        private readonly SldWorks _app;
        private readonly PipeClient _pipe = new PipeClient();
        private readonly Control _invoker = new Control();
        private readonly DSldWorksEvents_FileNewNotify2EventHandler _onNew;
        private readonly List<Action> _unhooks = new List<Action>();
        private bool _saving;
        // Aynı oturumda son seçilen takım / alt sistem / tür sonraki yeni dosyada hazır gelsin.
        private static PartName? _last;

        private sealed class OwnerWindow : IWin32Window
        {
            public OwnerWindow(IntPtr h) => Handle = h;
            public IntPtr Handle { get; }
        }

        public NewDocumentNaming(object swApp)
        {
            _app = (SldWorks)swApp;
            _invoker.CreateControl(); // SOLIDWORKS arayüz thread'inde: kaydetmeyi olaydan sonraya ertelemek için
            _onNew = OnFileNew;
            _app.FileNewNotify2 += _onNew;
        }

        private int OnFileNew(object newDoc, int docType, string templateName)
        {
            try
            {
                switch (newDoc)
                {
                    case PartDoc part:
                    {
                        DPartDocEvents_FileSaveAsNotify2EventHandler h = name => OnSaveAs((ModelDoc2)part, "SLDPRT");
                        part.FileSaveAsNotify2 += h;
                        _unhooks.Add(() => part.FileSaveAsNotify2 -= h);
                        break;
                    }
                    case AssemblyDoc asm:
                    {
                        DAssemblyDocEvents_FileSaveAsNotify2EventHandler h = name => OnSaveAs((ModelDoc2)asm, "SLDASM");
                        asm.FileSaveAsNotify2 += h;
                        _unhooks.Add(() => asm.FileSaveAsNotify2 -= h);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Yeni belgenin kaydetme olayına bağlanılamadı.", ex);
            }
            return 0;
        }

        /// <summary>0: SOLIDWORKS kendi penceresini açsın; 1: SOLIDWORKS'ün kaydetmesi iptal (biz kaydediyoruz ya da kullanıcı vazgeçti).</summary>
        private int OnSaveAs(ModelDoc2 doc, string extension)
        {
            if (_saving)
                return 0;
            try
            {
                if (!string.IsNullOrEmpty(doc.GetPathName()))
                    return 0; // daha önce kaydedilmiş: kopya / dışa aktarma, karışma

                var info = Send(new IpcRequest { Command = IpcCommandType.GetNamingCatalog }, 6);
                if (info == null || !info.Success || info.Naming == null || !info.Naming.IsUsable || string.IsNullOrEmpty(info.LocalVaultRoot))
                {
                    PdmLog.Info("İsim seçim ekranı açılamadı (Agent yanıt vermedi); SOLIDWORKS penceresi kullanılıyor.");
                    return 0;
                }

                using var dlg = new PartNamingDialog(info.Naming, info.TeamFolders, extension, _last,
                    extension == "SLDASM" ? "PDM Bridge — Yeni montajın adı" : "PDM Bridge — Yeni parçanın adı",
                    PeekAsync, allowNativeDialog: true, info.NamingSheetUrl);
                var owner = Owner();
                if (SwHostHelper.ShowModal(dlg, owner) != DialogResult.OK)
                    return 1; // vazgeçti: kaydetme
                if (dlg.UseNativeDialog)
                    return 0;

                var name = dlg.Result;
                _last = new PartName { Team = name.Team, Subsystem = name.Subsystem, Type = name.Type };
                if (dlg.NeedsNewNumber)
                {
                    var reserved = Send(new IpcRequest { Command = IpcCommandType.ReservePartNumber, NamingTeam = name.Team }, 20);
                    if (reserved == null || !reserved.Success || reserved.PartNumber <= 0)
                    {
                        MessageBox.Show("Parça numarası alınamadı:\n" + (reserved?.Message ?? "Agent yanıt vermedi.") +
                                        "\n\nDosya kaydedilmedi; tekrar deneyin.", "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return 1;
                    }
                    name.Number = reserved.PartNumber;
                }

                var full = Path.Combine(info.LocalVaultRoot, dlg.TargetFolder.Replace('/', Path.DirectorySeparatorChar), name.FileName(extension));
                if (File.Exists(full))
                {
                    MessageBox.Show($"Bu adla bir dosya zaten var:\n{full}\n\nDosya kaydedilmedi.", "PDM Bridge",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);

                // SOLIDWORKS'ün kaydetme olayı içinden yeniden kaydetmek yerine olay bitince kaydedilir.
                _invoker.BeginInvoke(new Action(() => SaveAs(doc, full)));
                return 1;
            }
            catch (Exception ex)
            {
                PdmLog.Error("İsim seçim ekranında hata; SOLIDWORKS penceresi kullanılıyor.", ex);
                return 0;
            }
        }

        private void SaveAs(ModelDoc2 doc, string full)
        {
            _saving = true;
            try
            {
                int errors = 0, warnings = 0;
                bool ok = doc.Extension.SaveAs(full, 0, 1, null, ref errors, ref warnings); // güncel sürüm, sessiz
                if (ok)
                    PdmLog.Info($"Yeni dosya kural adıyla kaydedildi: {full}");
                else
                    MessageBox.Show($"Dosya kaydedilemedi (SOLIDWORKS hata {errors}):\n{full}", "PDM Bridge",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Yeni dosya kaydedilemedi: {full}", ex);
                MessageBox.Show("Dosya kaydedilemedi:\n" + ex.Message, "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _saving = false;
            }
        }

        private async Task<int> PeekAsync(string team)
        {
            var r = await _pipe.SendAsync(new IpcRequest { Command = IpcCommandType.GetNamingCatalog, NamingTeam = team }, 4000)
                .ConfigureAwait(true);
            return r.Success ? r.PartNumber : 0;
        }

        /// <summary>SOLIDWORKS olayı arayüz thread'inde bekler: Agent'a kısa süreli eşzamanlı sorulur.</summary>
        private IpcResponse? Send(IpcRequest req, int timeoutSeconds)
        {
            var task = Task.Run(() => _pipe.SendAsync(req, 3000));
            return task.Wait(TimeSpan.FromSeconds(timeoutSeconds)) ? task.Result : null;
        }

        private IWin32Window? Owner()
        {
            try
            {
                if (_app.Frame() is Frame frame)
                {
                    var h = new IntPtr(frame.GetHWnd());
                    if (h != IntPtr.Zero)
                        return new OwnerWindow(h);
                }
            }
            catch (Exception)
            {
                // pencere tutamacı alınamazsa sahipsiz açılır
            }
            return null;
        }

        public void Dispose()
        {
            try { _app.FileNewNotify2 -= _onNew; } catch (Exception) { }
            foreach (var u in _unhooks)
            {
                try { u(); } catch (Exception) { /* belge kapanmış */ }
            }
            _unhooks.Clear();
            _invoker.Dispose();
        }
    }
}

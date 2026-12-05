using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Teknik resimleri SOLIDWORKS'ün kendi PDF çıktısıyla (vektör, sayfa boyutu = resim kağıdı) dışa aktarır.
    /// SOLIDWORKS açıksa ona bağlanır, resmi (ve modelini) bir anlığına açıp kapatır; kullanıcının açık belgelerine dokunmaz;
    /// kapalıysa arka planda görünmez başlatır ve iş bitince kapatır. SOLIDWORKS kurulu değilse ya da hata olursa boş
    /// sonuç döner: çağıran önizleme görüntüsüne geri döner.
    /// </summary>
    internal static class SolidWorksPdfExporter
    {
        public sealed class Job
        {
            /// <summary>Açılacak resim dosyası (kasadaki güncel yerel kopya ya da Drive'dan indirilen kopya).</summary>
            public string DrawingPath { get; set; } = string.Empty;
            /// <summary>
            /// Resimden önce (görünmez, salt-okunur) açılacak modeller. Resim modeli eski yolunda arıyorsa (model taşınmış)
            /// SOLIDWORKS bellekteki aynı adlı modeli kullanır; açılmazsa görünümler boş çıkar.
            /// </summary>
            public List<string> ModelPaths { get; } = new List<string>();
            /// <summary>Sonuç: PDF baytları (başarısızsa null) ve sebebi.</summary>
            public byte[]? Pdf { get; set; }
            public string? Error { get; set; }
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
        private static extern int CLSIDFromProgID(string progId, out Guid clsid);

        [DllImport("oleaut32.dll")]
        private static extern int GetActiveObject(ref Guid rclsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

        public static bool IsInstalled => Type.GetTypeFromProgID("SldWorks.Application") != null;

        /// <summary>İşleri ayrı bir STA thread'inde sırayla yapar (COM çağrıları arayüzü kilitlemesin).</summary>
        public static Task ExportAsync(IReadOnlyList<Job> jobs, IProgress<string>? progress, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    Run(jobs, progress, ct);
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "PdmBridge SOLIDWORKS PDF"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        private static void Run(IReadOnlyList<Job> jobs, IProgress<string>? progress, CancellationToken ct)
        {
            if (jobs.Count == 0)
                return;

            ISldWorks? app = null;
            bool started = false;
            try
            {
                app = Attach();
                if (app == null)
                {
                    var type = Type.GetTypeFromProgID("SldWorks.Application");
                    if (type == null)
                    {
                        foreach (var j in jobs)
                            j.Error = "SOLIDWORKS kurulu değil";
                        return;
                    }
                    progress?.Report("SOLIDWORKS arka planda başlatılıyor (teknik resimlerin PDF'i için)…");
                    app = (ISldWorks)Activator.CreateInstance(type)!;
                    started = true;
                    app.Visible = false;
                    var sw = Stopwatch.StartNew();
                    while (!app.StartupProcessCompleted && sw.Elapsed < TimeSpan.FromMinutes(3))
                    {
                        ct.ThrowIfCancellationRequested();
                        Thread.Sleep(500);
                    }
                    PdmLog.Info($"PDF için SOLIDWORKS başlatıldı ({sw.Elapsed.TotalSeconds:0} sn).");
                }

                // Belgeler görünür açılır: SOLIDWORKS görünmez belgelerin görünümlerini çizmiyor (PDF boş ya da hatalı
                // çıkıyor). Agent'ın başlattığı SOLIDWORKS'ün penceresi zaten görünmez; kullanıcının açık SOLIDWORKS'ünde
                // resim bir anlığına açılıp kapanır.
                foreach (var job in jobs)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Teknik resim PDF'e çevriliyor: {Path.GetFileName(job.DrawingPath)}");
                    ExportOne(app, job);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                PdmLog.Warn("SOLIDWORKS ile PDF oluşturulamadı; resimler önizleme görüntüsüyle eklenecek.", ex);
                foreach (var j in jobs)
                    j.Error ??= "SOLIDWORKS'e bağlanılamadı: " + ex.Message;
            }
            finally
            {
                if (started && app != null)
                {
                    // Bu arada kullanıcı aynı SOLIDWORKS'ü açıp kullanmaya başladıysa (görünür olduysa ya da belge açtıysa) kapatma.
                    try
                    {
                        if (!app.Visible && app.GetDocumentCount() == 0)
                            app.ExitApp();
                        else
                            PdmLog.Info("PDF için başlatılan SOLIDWORKS kullanıcı tarafından kullanılıyor; açık bırakıldı.");
                    }
                    catch (Exception ex)
                    {
                        PdmLog.Debug("SOLIDWORKS kapatılamadı: " + ex.Message);
                    }
                }
                if (app != null)
                {
                    try { Marshal.FinalReleaseComObject(app); } catch (ArgumentException) { }
                }
            }
        }

        private static ISldWorks? Attach()
        {
            try
            {
                if (CLSIDFromProgID("SldWorks.Application", out var clsid) != 0)
                    return null;
                return GetActiveObject(ref clsid, IntPtr.Zero, out var obj) == 0 ? obj as ISldWorks : null;
            }
            catch (Exception ex)
            {
                PdmLog.Debug("Açık SOLIDWORKS'e bağlanılamadı: " + ex.Message);
                return null;
            }
        }

        private static int DocType(string path)
        {
            switch ((Path.GetExtension(path) ?? string.Empty).ToLowerInvariant())
            {
                case ".sldprt": return (int)swDocumentTypes_e.swDocPART;
                case ".sldasm": return (int)swDocumentTypes_e.swDocASSEMBLY;
                case ".slddrw": return (int)swDocumentTypes_e.swDocDRAWING;
                default: return (int)swDocumentTypes_e.swDocNONE;
            }
        }

        /// <summary>Resmin modellerini (açık değillerse) salt-okunur açar; açtıklarının yollarını döner.</summary>
        private static List<string> PreOpenModels(ISldWorks app, Job job)
        {
            var opened = new List<string>();
            foreach (var model in job.ModelPaths)
            {
                if (string.IsNullOrEmpty(model) || !File.Exists(model) || DocType(model) == (int)swDocumentTypes_e.swDocNONE)
                    continue;
                try
                {
                    if (app.GetOpenDocumentByName(model) != null)
                        continue;
                    int errors = 0, warnings = 0;
                    var doc = app.OpenDoc6(model, DocType(model),
                        (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                        string.Empty, ref errors, ref warnings);
                    if (doc != null)
                        opened.Add(model);
                    else
                        PdmLog.Debug($"PDF için model açılamadı ({model}): hata {errors}");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    PdmLog.Debug($"PDF için model açılamadı ({model}): {ex.Message}");
                }
            }
            return opened;
        }

        /// <summary>Tüm sayfaları tek PDF'e kaydeder. 0: başarılı; değilse SOLIDWORKS kayıt hata kodu (en az 1).</summary>
        private static int TrySavePdf(ISldWorks app, ModelDoc2 doc, string pdfPath)
        {
            var pdfData = (ExportPdfData)app.GetExportFileData((int)swExportDataFileType_e.swExportPdfData);
            pdfData.SetSheets((int)swExportDataSheetsToExport_e.swExportData_ExportAllSheets, null);
            int saveErr = 0, saveWarn = 0;
            bool ok = doc.Extension.SaveAs(pdfPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, pdfData, ref saveErr, ref saveWarn);
            return ok && File.Exists(pdfPath) ? 0 : Math.Max(1, saveErr);
        }

        private static void ExportOne(ISldWorks app, Job job)
        {
            var path = job.DrawingPath;
            var pdfPath = Path.Combine(Path.GetTempPath(), "PdmBridgePdf_" + Guid.NewGuid().ToString("N") + ".pdf");
            ModelDoc2? doc = null;
            bool wasOpen = false;
            var openedModels = new List<string>();
            try
            {
                doc = app.GetOpenDocumentByName(path) as ModelDoc2;
                wasOpen = doc != null;
                if (doc == null)
                {
                    openedModels = PreOpenModels(app, job);
                    int errors = 0, warnings = 0;
                    doc = app.OpenDoc6(path, (int)swDocumentTypes_e.swDocDRAWING,
                        (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                        string.Empty, ref errors, ref warnings);
                    if (doc == null)
                    {
                        job.Error = (errors & (int)swFileLoadError_e.swFileWithSameTitleAlreadyOpen) != 0
                            ? "aynı adlı resim SOLIDWORKS'te açık (başka klasörden)"
                            : $"SOLIDWORKS resmi açamadı (hata {errors})";
                        return;
                    }
                }

                // Resim etkin belge olsun (görünümler çizilsin), sonra tüm sayfalar tek PDF'e.
                int activateErr = 0;
                app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErr);
                int saveErr = TrySavePdf(app, doc, pdfPath);
                if (saveErr != 0 || !File.Exists(pdfPath))
                {
                    job.Error = $"PDF kaydedilemedi (hata {saveErr})";
                    return;
                }
                job.Pdf = File.ReadAllBytes(pdfPath);
                PdmLog.Info($"Teknik resim PDF'e çevrildi: {Path.GetFileName(path)} ({job.Pdf.Length / 1024} KB).");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                job.Error = ex.Message;
                PdmLog.Warn($"Teknik resim PDF'e çevrilemedi: {path}", ex);
            }
            finally
            {
                if (doc != null && !wasOpen)
                {
                    try { app.CloseDoc(doc.GetPathName()); } catch (COMException) { }
                }
                foreach (var m in openedModels)
                {
                    try { app.CloseDoc(m); } catch (COMException) { }
                }
                try { if (File.Exists(pdfPath)) File.Delete(pdfPath); } catch (IOException) { }
            }
        }
    }
}

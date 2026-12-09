using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using PdmBridge.Core.Diagnostics;
using SolidWorks.Interop.sldworks;

namespace PdmBridge.SwAddin.Interop
{
    /// <summary>
    /// SOLIDWORKS'ün ISwAddin COM arayüzü; SolidWorks.Interop.swpublished.dll'deki tanımın birebir kopyası
    /// (IID DA306A0D-EAC5-4406-8610-B1DA805D9270, IUnknown tabanlı, sıra: ConnectToSW, DisconnectFromSW).
    /// SOLIDWORKS eklentiyi yüklerken bu IID ile QueryInterface yapar; IID yanlışsa eklenti sessizce yüklenmez.
    /// </summary>
    [ComImport]
    [Guid("DA306A0D-EAC5-4406-8610-B1DA805D9270")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ISwAddin
    {
        bool ConnectToSW([MarshalAs(UnmanagedType.IDispatch)] object ThisSW, int Cookie);

        bool DisconnectFromSW();
    }

    /// <summary>
    /// SOLIDWORKS COM çağrıları (resmi interop türleriyle; 'dynamic' SOLIDWORKS nesnelerinde çalışmaz).
    /// Hepsi SOLIDWORKS ana (STA/UI) thread'inden çağrılmalıdır; thread-pool'dan çağrı tespit edilirse log'a uyarı yazılır.
    /// </summary>
    public static class SwHostHelper
    {
        private static int _uiThreadId;

        /// <summary>Eklenti yüklenirken (ConnectToSW, SOLIDWORKS ana thread'i) bir kez çağrılır.</summary>
        public static void CaptureUiThread() => _uiThreadId = Thread.CurrentThread.ManagedThreadId;

        /// <summary>
        /// SOLIDWORKS (MFC) mesaj döngüsünde WinForms senkronizasyon bağlamı kalıcı değildir: özellikle bir Form.ShowDialog()
        /// kapanınca WinForms önceki bağlamı (null) geri yükler. Sonraki await'ler iş parçacığı havuzunda devam eder ve
        /// SOLIDWORKS COM / WinForms kontrollerine yanlış iş parçacığından erişilir. UI iş parçacığında, her giriş noktasında
        /// ve her ShowDialog'dan sonra çağrılır.
        /// </summary>
        public static void EnsureUiSyncContext()
        {
            if (_uiThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _uiThreadId)
                return; // UI dışı iş parçacığına UI bağlamı kurulmaz
            if (!(SynchronizationContext.Current is System.Windows.Forms.WindowsFormsSynchronizationContext))
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Forms.WindowsFormsSynchronizationContext());
        }

        /// <summary>ShowDialog + bağlamın geri kurulması (bkz. <see cref="EnsureUiSyncContext"/>).</summary>
        public static System.Windows.Forms.DialogResult ShowModal(System.Windows.Forms.Form form, System.Windows.Forms.IWin32Window? owner = null)
        {
            try
            {
                return owner != null ? form.ShowDialog(owner) : form.ShowDialog();
            }
            finally
            {
                EnsureUiSyncContext();
            }
        }

        private static void WarnIfOffUiThread(string operation)
        {
            if (_uiThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _uiThreadId)
            {
                PdmLog.Warn($"SOLIDWORKS COM çağrısı UI thread dışından yapıldı: {operation} " +
                            $"(thread {Thread.CurrentThread.ManagedThreadId}, UI {_uiThreadId}).");
            }
        }

        private static ISldWorks? App(object? swAppObj) => swAppObj as ISldWorks;

        private static IModelDoc2? ActiveDoc(object? swAppObj) => App(swAppObj)?.ActiveDoc as IModelDoc2;

        public static string? GetActiveDocumentPath(object? swAppObj)
        {
            if (swAppObj == null)
                return null;

            WarnIfOffUiThread(nameof(GetActiveDocumentPath));
            try
            {
                var path = ActiveDoc(swAppObj)?.GetPathName();
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Aktif SOLIDWORKS belgesinin yolu alınamadı.", ex);
                return null;
            }
        }

        public static IReadOnlyList<string> GetDocumentDependencies(object? swAppObj, string? docPath)
        {
            var result = new List<string>();
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return result;

            WarnIfOffUiThread(nameof(GetDocumentDependencies));
            try
            {
                // GetDocumentDependencies2 dizi döner: [ad1, yol1, ad2, yol2, ...]
                if (swApp.GetDocumentDependencies2(docPath, true, true, false) is Array arr)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < arr.Length; i += 2)
                    {
                        var depPath = arr.GetValue(i)?.ToString();
                        // Sanal bileşenler montajın içinde; geçici klasördeki kopyaları ayrı dosya gibi gösterilmez/check-in edilmez.
                        if (!string.IsNullOrWhiteSpace(depPath) && File.Exists(depPath) &&
                            !PdmBridge.Core.Vault.VaultImportPlanner.IsVirtualComponentPath(depPath) && seen.Add(depPath!))
                            result.Add(depPath!);
                    }
                }
            }
            catch (Exception ex)
            {
                // Parça belgelerinde bağımlılık olmaması veya API'nin belge türünü desteklememesi normaldir.
                PdmLog.Debug($"Belge bağımlılıkları alınamadı ({docPath}): {ex.GetType().Name}: {ex.Message}");
            }

            return result;
        }

        /// <summary>
        /// Bir belgenin doğrudan (bir seviye) referansları. useSearchRules=true: SOLIDWORKS'ün arama kurallarıyla bulunan
        /// gerçek yerler (sadece var olan dosyalar); false: dosyanın içinde kayıtlı yollar (linkleri doğrulamak için).
        /// </summary>
        public static List<string> GetDirectDependencies(object? swAppObj, string docPath, bool useSearchRules)
        {
            var result = new List<string>();
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return result;

            WarnIfOffUiThread(nameof(GetDirectDependencies));
            try
            {
                if (swApp.GetDocumentDependencies2(docPath, false, useSearchRules, false) is Array arr)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < arr.Length; i += 2)
                    {
                        var depPath = arr.GetValue(i)?.ToString();
                        if (string.IsNullOrWhiteSpace(depPath))
                            continue;
                        if (useSearchRules && !File.Exists(depPath))
                            continue;
                        if (seen.Add(depPath!))
                            result.Add(depPath!);
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Doğrudan referanslar alınamadı ({docPath}): {ex.GetType().Name}: {ex.Message}");
            }

            return result;
        }

        /// <summary>Aktif belgede kaydedilmemiş değişiklik var mı?</summary>
        public static bool IsActiveDocumentDirty(object? swAppObj)
        {
            WarnIfOffUiThread(nameof(IsActiveDocumentDirty));
            try
            {
                return ActiveDoc(swAppObj)?.GetSaveFlag() ?? false;
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Belgenin kaydedilme durumu okunamadı.", ex);
                return false;
            }
        }

        public static bool IsDocumentOpen(object? swAppObj, string docPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return false;
            try
            {
                return swApp.GetOpenDocumentByName(docPath) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void CloseDocument(object? swAppObj, string docPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return;

            WarnIfOffUiThread(nameof(CloseDocument));
            try
            {
                swApp.CloseDoc(docPath);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Belge kapatılamadı: {docPath}", ex);
            }
        }

        /// <summary>Belgeyi sessizce açar (swOpenDocOptions_Silent). Başarılıysa true.</summary>
        public static bool OpenDocument(object? swAppObj, string docPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return false;

            WarnIfOffUiThread(nameof(OpenDocument));
            try
            {
                // swDocumentTypes_e: Part=1, Assembly=2, Drawing=3
                int type;
                switch ((Path.GetExtension(docPath) ?? string.Empty).ToLowerInvariant())
                {
                    case ".sldprt": type = 1; break;
                    case ".sldasm": type = 2; break;
                    case ".slddrw": type = 3; break;
                    default: return false;
                }

                int errors = 0, warnings = 0;
                var doc = swApp.OpenDoc6(docPath, type, 1, string.Empty, ref errors, ref warnings);
                if (doc == null || errors != 0)
                    PdmLog.Warn($"Belge açılırken sorun: {docPath} (errors={errors}, warnings={warnings}).");
                return doc != null;
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Belge açılamadı: {docPath}", ex);
                return false;
            }
        }

        /// <summary>
        /// Açık bir belge için SOLIDWORKS Pack and Go çalıştırır: belgenin ve tüm referanslarının kopyasını, her biri için
        /// <paramref name="mapTarget"/>'in verdiği tam yola kaydeder; kopyalardaki linkler yeni yollara göre güncellenir.
        /// Pack and Go'nun listelediği belge yolları <paramref name="documentNames"/> ile döner.
        /// <paramref name="mapTarget"/> null dönerse o belge için SOLIDWORKS'ün kendi önerdiği hedef korunur
        /// (sanal bileşenler: montajın içinde saklanır, ayrı bir yol verilirse SetDocumentSaveToNames tüm listeyi reddeder).
        /// </summary>
        public static int[] RunPackAndGo(object swAppObj, string docPath, Func<string, string?> mapTarget, out List<string> documentNames)
        {
            WarnIfOffUiThread(nameof(RunPackAndGo));
            documentNames = new List<string>();

            var swApp = App(swAppObj) ?? throw new InvalidOperationException("SOLIDWORKS uygulama nesnesi yok.");
            var doc = swApp.GetOpenDocumentByName(docPath) as IModelDoc2
                      ?? throw new InvalidOperationException("Belge SOLIDWORKS'te açık değil: " + docPath);

            var ext = doc.Extension;
            var pg = ext.GetPackAndGo()
                     ?? throw new InvalidOperationException("Pack and Go başlatılamadı.");
            pg.IncludeDrawings = false;
            pg.IncludeSimulationResults = false;
            pg.IncludeToolboxComponents = true;
            pg.IncludeSuppressed = true;
            pg.FlattenToSingleFolder = false;

            pg.GetDocumentNames(out object namesObj);
            if (namesObj is Array names)
            {
                foreach (var n in names)
                {
                    var s = n?.ToString();
                    if (!string.IsNullOrWhiteSpace(s))
                        documentNames.Add(s!);
                }
            }
            if (documentNames.Count == 0)
                throw new InvalidOperationException("Pack and Go belge listesi boş geldi.");

            // SOLIDWORKS'ün önerdiği hedefler (sanal bileşenler için olduğu gibi bırakılır).
            string[]? defaults = null;
            try
            {
                if (pg.GetDocumentSaveToNames(out object defObj, out object _) && defObj is Array da && da.Length == documentNames.Count)
                    defaults = da.Cast<object?>().Select(o => o?.ToString() ?? string.Empty).ToArray();
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Pack and Go varsayılan hedefleri okunamadı: {ex.GetType().Name}: {ex.Message}");
            }

            var targets = new string[documentNames.Count];
            for (int i = 0; i < documentNames.Count; i++)
            {
                var mapped = mapTarget(documentNames[i]);
                if (mapped != null)
                {
                    targets[i] = mapped;
                    PdmLog.Info($"Pack and Go: {documentNames[i]} -> {targets[i]}");
                }
                else
                {
                    var def = defaults?[i];
                    targets[i] = string.IsNullOrWhiteSpace(def) ? documentNames[i] : def!;
                    PdmLog.Info($"Pack and Go: {documentNames[i]} -> {targets[i]} (SOLIDWORKS varsayılanı; sanal bileşen, montajın içinde kalır)");
                }
            }

            if (!pg.SetDocumentSaveToNames(targets))
            {
                if (defaults != null)
                {
                    for (int i = 0; i < defaults.Length; i++)
                        PdmLog.Info($"Pack and Go varsayılan hedef [{i}]: {defaults[i]}");
                }
                throw new InvalidOperationException("Pack and Go hedef yolları kabul edilmedi (SetDocumentSaveToNames).");
            }

            var statuses = new List<int>();
            if (ext.SavePackAndGo(pg) is Array st)
            {
                foreach (var s in st)
                    statuses.Add(s == null ? -1 : Convert.ToInt32(s));
            }
            return statuses.ToArray();
        }

        /// <summary>
        /// Kapalı bir belgedeki bir referansı başka bir dosyaya yönlendirir (ISldWorks.ReplaceReferencedDocument).
        /// Referans veren belge SOLIDWORKS'te açık olmamalıdır.
        /// </summary>
        public static bool ReplaceReference(object? swAppObj, string referencingDoc, string oldReference, string newReference)
        {
            var swApp = App(swAppObj);
            if (swApp == null)
                return false;

            WarnIfOffUiThread(nameof(ReplaceReference));
            try
            {
                bool ok = swApp.ReplaceReferencedDocument(referencingDoc, oldReference, newReference);
                PdmLog.Info($"Referans değiştirildi ({(ok ? "tamam" : "BAŞARISIZ")}): {referencingDoc}: {oldReference} -> {newReference}");
                return ok;
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Referans değiştirilemedi: {referencingDoc}: {oldReference} -> {newReference}", ex);
                return false;
            }
        }

        /// <summary>Açık belgeler (montaj içinde yüklü parçalar dahil) ve "kaydedilmemiş değişiklik var" bayrakları.</summary>
        public static List<(string Path, bool Dirty)> GetOpenDocumentsDirtyState(object? swAppObj)
        {
            var result = new List<(string, bool)>();
            var swApp = App(swAppObj);
            if (swApp == null)
                return result;
            WarnIfOffUiThread(nameof(GetOpenDocumentsDirtyState));
            try
            {
                if (!(swApp.GetDocuments() is Array docs))
                    return result;
                foreach (var o in docs)
                {
                    if (!(o is IModelDoc2 doc))
                        continue;
                    try
                    {
                        var path = doc.GetPathName();
                        if (!string.IsNullOrWhiteSpace(path))
                            result.Add((path, doc.GetSaveFlag()));
                    }
                    catch (COMException)
                    {
                        // Kapanmakta olan belge: atla.
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Açık belgelerin değişiklik durumu okunamadı.", ex);
            }
            return result;
        }

        // Kaydetme öncesi olayına bağlanan belgeler: yol → bağlantıyı kaldıran işlem. Temsilciler burada tutulur ki
        // çöp toplayıcı onları silmesin.
        private static readonly Dictionary<string, Action> SaveHooks = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Belgenin kaydetme öncesi olayına (FileSaveNotify) bağlanır; <paramref name="beforeSave"/> SOLIDWORKS kaydetmeden
        /// hemen önce UI thread'inde çağrılır. 0 döndürmek kaydın devam etmesi demektir. Zaten bağlıysa bir şey yapmaz.
        /// </summary>
        public static bool HookBeforeSave(object? swAppObj, string docPath, Func<string, int> beforeSave)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath) || SaveHooks.ContainsKey(docPath))
                return false;
            try
            {
                var doc = swApp.GetOpenDocumentByName(docPath);
                switch (doc)
                {
                    case PartDoc part:
                    {
                        DPartDocEvents_FileSaveNotifyEventHandler h = name => beforeSave(name);
                        part.FileSaveNotify += h;
                        SaveHooks[docPath] = () => part.FileSaveNotify -= h;
                        return true;
                    }
                    case AssemblyDoc asm:
                    {
                        DAssemblyDocEvents_FileSaveNotifyEventHandler h = name => beforeSave(name);
                        asm.FileSaveNotify += h;
                        SaveHooks[docPath] = () => asm.FileSaveNotify -= h;
                        return true;
                    }
                    case DrawingDoc drw:
                    {
                        DDrawingDocEvents_FileSaveNotifyEventHandler h = name => beforeSave(name);
                        drw.FileSaveNotify += h;
                        SaveHooks[docPath] = () => drw.FileSaveNotify -= h;
                        return true;
                    }
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Kaydetme olayına bağlanılamadı: {docPath}", ex);
                return false;
            }
        }

        /// <summary>Artık açık olmayan belgelerin kaydetme bağlantılarını kaldırır.</summary>
        public static void UnhookClosedDocuments(IEnumerable<string> openPaths)
        {
            var open = new HashSet<string>(openPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var path in SaveHooks.Keys.Where(p => !open.Contains(p)).ToList())
            {
                try { SaveHooks[path](); }
                catch (Exception) { /* belge kapanmış: COM nesnesi geçersiz olabilir */ }
                SaveHooks.Remove(path);
            }
        }

        public static void SetActiveDocumentReadOnly(object? swAppObj, bool readOnly)
        {
            WarnIfOffUiThread(nameof(SetActiveDocumentReadOnly));
            try
            {
                ActiveDoc(swAppObj)?.SetReadOnlyState(readOnly);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Aktif belge salt-okunur durumu değiştirilemedi (readOnly={readOnly}).", ex);
            }
        }

        /// <summary>
        /// Montajdaki her dosyanın adedi: tüm seviyelerdeki bileşen örnekleri sayılır (alt montaj 3 kez eklenmiş ve içinde
        /// parça 2 kez varsa parça 6). Bastırılmış (suppressed) bileşenler sayılmaz. Montaj SOLIDWORKS'te açık
        /// (ya da üst montajla birlikte yüklü) değilse null döner; o durumda adet "bilinmiyor" kaydedilir.
        /// </summary>
        public static Dictionary<string, int>? GetComponentQuantities(object? swAppObj, string asmPath) =>
            GetComponentQuantitiesCore(swAppObj, asmPath);

        /// <summary>
        /// Parçanın SOLIDWORKS'ün hesapladığı malzeme, kütle (kg) ve sınır kutusu ölçüleri (mm), aktif konfigürasyonda.
        /// Malzeme atanmamışsa kütle yazılmaz (SOLIDWORKS varsayılan yoğunlukla yanıltıcı bir değer verir). Parça açık
        /// değilse (montajın içinde yüklü olması yeter) ya da parça değilse null.
        /// </summary>
        public static PdmBridge.Core.Models.PartPhysicalProperties? GetPartPhysicalProperties(object? swAppObj, string partPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(partPath) ||
                !string.Equals(Path.GetExtension(partPath), ".sldprt", StringComparison.OrdinalIgnoreCase))
                return null;

            WarnIfOffUiThread(nameof(GetPartPhysicalProperties));
            try
            {
                var doc = swApp.GetOpenDocumentByName(partPath) as IModelDoc2;
                if (!(doc is IPartDoc part))
                    return null;

                var config = doc.ConfigurationManager?.ActiveConfiguration?.Name ?? string.Empty;
                string material = part.GetMaterialPropertyName2(config, out _) ?? string.Empty;
                var result = new PdmBridge.Core.Models.PartPhysicalProperties
                {
                    Material = material.Trim(),
                    Configuration = config
                };

                // Sınır kutusu: [xmin, ymin, zmin, xmax, ymax, zmax], metre (parçanın koordinat eksenlerine göre).
                if (part.GetPartBox(true) is double[] box && box.Length >= 6)
                {
                    result.SizeXmm = Math.Abs(box[3] - box[0]) * 1000.0;
                    result.SizeYmm = Math.Abs(box[4] - box[1]) * 1000.0;
                    result.SizeZmm = Math.Abs(box[5] - box[2]) * 1000.0;
                }

                if (result.HasMaterial && doc.Extension?.CreateMassProperty() is IMassProperty mp)
                {
                    mp.UseSystemUnits = true; // SI: kg
                    var mass = mp.Mass;
                    if (mass > 0)
                        result.MassKg = mass;
                }
                return result;
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Parçanın malzeme/kütle bilgisi okunamadı: {partPath}", ex);
                return null;
            }
        }

        private static Dictionary<string, int>? GetComponentQuantitiesCore(object? swAppObj, string asmPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(asmPath) ||
                !string.Equals(Path.GetExtension(asmPath), ".sldasm", StringComparison.OrdinalIgnoreCase))
                return null;

            WarnIfOffUiThread(nameof(GetComponentQuantities));
            try
            {
                if (!(swApp.GetOpenDocumentByName(asmPath) is IAssemblyDoc asm))
                    return null;
                if (!(asm.GetComponents(false) is Array comps))
                    return null;

                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in comps)
                {
                    if (!(o is Component2 comp))
                        continue;
                    try
                    {
                        if (comp.IsSuppressed())
                            continue;
                        var path = comp.GetPathName();
                        if (string.IsNullOrWhiteSpace(path))
                            continue;
                        counts.TryGetValue(path, out var n);
                        counts[path] = n + 1;
                    }
                    catch (COMException)
                    {
                        // Tek bir bozuk bileşen sayımın tamamını düşürmesin.
                    }
                }
                return counts;
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Montaj bileşen adetleri okunamadı: {asmPath}", ex);
                return null;
            }
        }

        /// <summary>
        /// SOLIDWORKS'te açık bir teknik resmi (tüm sayfalarıyla) vektör PDF olarak kaydeder. Resimde kaydedilmemiş değişiklik
        /// varsa kaydetmez (PDF, check-in edilen dosyayla aynı olmalı). Başarılıysa true.
        /// </summary>
        public static bool ExportOpenDrawingPdf(object? swAppObj, string drawingPath, string pdfPath)
        {
            var swApp = App(swAppObj);
            if (swApp == null || !string.Equals(Path.GetExtension(drawingPath), ".slddrw", StringComparison.OrdinalIgnoreCase))
                return false;
            WarnIfOffUiThread(nameof(ExportOpenDrawingPdf));
            try
            {
                if (!(swApp.GetOpenDocumentByName(drawingPath) is IModelDoc2 doc) || doc.GetSaveFlag())
                    return false;
                var pdfData = (IExportPdfData)swApp.GetExportFileData(1); // swExportPdfData
                pdfData.SetSheets(1, null);                              // swExportData_ExportAllSheets
                int errors = 0, warnings = 0;
                bool ok = doc.Extension.SaveAs(pdfPath, 0, 1, pdfData, ref errors, ref warnings); // güncel sürüm, sessiz
                if (!ok || !File.Exists(pdfPath))
                {
                    PdmLog.Debug($"Resim PDF'e kaydedilemedi ({drawingPath}): hata {errors}");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Resim PDF'e kaydedilemedi: {drawingPath}", ex);
                return false;
            }
        }

        /// <summary>
        /// Açık bir belgenin (montajın içinde yüklü parçalar dahil) bellekteki salt-okunur durumunu değiştirir.
        /// Belge açık değilse bir şey yapmaz; SOLIDWORKS onu bir dahaki açılışta dosya özniteliğinden okur.
        /// </summary>
        public static void SetDocumentReadOnly(object? swAppObj, string docPath, bool readOnly)
        {
            var swApp = App(swAppObj);
            if (swApp == null || string.IsNullOrWhiteSpace(docPath))
                return;

            WarnIfOffUiThread(nameof(SetDocumentReadOnly));
            try
            {
                if (swApp.GetOpenDocumentByName(docPath) is IModelDoc2 doc)
                    doc.SetReadOnlyState(readOnly);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Belgenin salt-okunur durumu değiştirilemedi ({docPath}, readOnly={readOnly}).", ex);
            }
        }

        /// <summary>
        /// Açık belgelerin dosya kilidini bırakır (belge SOLIDWORKS'te açık kalır), böylece Agent diskteki dosyayı Drive'daki
        /// sürümle değiştirebilir (Son Sürümü Al / Undo Check-out). Kaydedilmemiş değişikliği olan belgeye dokunulmaz:
        /// sonraki yeniden yükleme o değişiklikleri silerdi. Kilidi bırakılan yollar döner; işlem bitince
        /// <see cref="ReloadDocuments"/> ile yeniden yüklenmeleri gerekir.
        /// </summary>
        public static List<string> ReleaseFileLocks(object? swAppObj, IEnumerable<string> docPaths)
        {
            var released = new List<string>();
            var swApp = App(swAppObj);
            if (swApp == null)
                return released;
            WarnIfOffUiThread(nameof(ReleaseFileLocks));
            foreach (var path in docPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (swApp.GetOpenDocumentByName(path) is IModelDoc2 doc && !doc.GetSaveFlag())
                    {
                        // false: zaten kilit yoktu (ör. salt-okunur açılmış). Yine de işlemden sonra yeniden yüklenmeli.
                        doc.ForceReleaseLocks();
                        released.Add(path);
                    }
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"Belgenin dosya kilidi bırakılamadı: {path}", ex);
                }
            }
            return released;
        }

        /// <summary>Dosya kilidi bırakılan belgeleri diskteki (yeni) halinden yeniden yükler ve kilidi geri alır.</summary>
        public static void ReloadDocuments(object? swAppObj, IEnumerable<string> docPaths, Func<string, bool> readOnlyFor)
        {
            var swApp = App(swAppObj);
            if (swApp == null)
                return;
            WarnIfOffUiThread(nameof(ReloadDocuments));
            foreach (var path in docPaths)
            {
                try
                {
                    if (swApp.GetOpenDocumentByName(path) is IModelDoc2 doc)
                        doc.ReloadOrReplace(readOnlyFor(path), path, true);
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"Belge yeniden yüklenemedi: {path}", ex);
                }
            }
        }

        public static void ReloadActiveDocument(object? swAppObj, string docPath, bool readOnly)
        {
            if (string.IsNullOrWhiteSpace(docPath))
                return;

            WarnIfOffUiThread(nameof(ReloadActiveDocument));
            try
            {
                ActiveDoc(swAppObj)?.ReloadOrReplace(readOnly, docPath, true);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Aktif belge yeniden yüklenemedi: {docPath}", ex);
            }
        }
    }
}

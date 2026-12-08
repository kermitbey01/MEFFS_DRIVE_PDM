using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PdmBridge.Core.Diagnostics;
using PdmBridge.SwAddin.Interop;
using PdmBridge.SwAddin.TaskPane;
using SolidWorks.Interop.sldworks;

namespace PdmBridge.SwAddin
{
    [ComVisible(true)]
    [Guid(AddinGuid)]
    [ProgId("PdmBridge.SwAddin")]
    public sealed class SwAddin : ISwAddin
    {
        public const string AddinGuid = "8F4E29A1-6C3D-4B8E-9A12-5D7C3E1F9042";
        public const string AddinTitle = "PDM Drive Bridge (SOLIDWORKS 2025)";
        public const string AddinDescription = "Google Shared Drive tabanlı PDM Check-out, Check-in ve Revizyon Eklentisi";

        private object? _swApp;
        private int _addinCookie;
        private TaskpaneView? _taskpaneView;
        private VaultTaskPaneControl? _taskPaneControl;
        private Events.MissingReferenceHandler? _missingRefs;
        private Events.NewDocumentNaming? _newDocNaming;

        /// <summary>
        /// Eklenti SOLIDWORKS sürecinin içinde çalışır; SLDWORKS.exe'nin yapılandırması bizim bağımlılıklarımız için sürüm
        /// yönlendirmesi (binding redirect) içermez. System.Text.Json gibi kütüphaneler farklı sürüm istediğinde yükleme
        /// başarısız olmasın diye, bulunamayan derlemeleri eklentinin kendi klasöründen yükle.
        /// Bu statik kurucu, sınıfın Core türlerine dokunan ilk metodundan önce çalışır; içinde Core türü kullanılmamalı.
        /// </summary>
        static SwAddin()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveFromAddinFolder;
        }

        private static System.Reflection.Assembly? ResolveFromAddinFolder(object? sender, ResolveEventArgs args)
        {
            try
            {
                var simpleName = new System.Reflection.AssemblyName(args.Name).Name;
                var folder = System.IO.Path.GetDirectoryName(typeof(SwAddin).Assembly.Location);
                if (string.IsNullOrEmpty(simpleName) || string.IsNullOrEmpty(folder))
                    return null;

                var candidate = System.IO.Path.Combine(folder, simpleName + ".dll");
                if (!System.IO.File.Exists(candidate))
                    return null;

                // Bu klasörden zaten yüklendiyse aynısını ver (iki kopya tür uyuşmazlığı yaratır).
                foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (loaded.IsDynamic)
                        continue;
                    string location;
                    try { location = loaded.Location; } catch { continue; }
                    if (string.Equals(location, candidate, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                return System.Reflection.Assembly.LoadFrom(candidate);
            }
            catch
            {
                return null;
            }
        }

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            _swApp = ThisSW;
            _addinCookie = Cookie;

            PdmLog.Initialize("swaddin");
            SwHostHelper.CaptureUiThread();

            try
            {
                var swApp = (ISldWorks)ThisSW;
                swApp.SetAddinCallbackInfo2(0, this, _addinCookie);
                CreateTaskPane(swApp);
            }
            catch (Exception ex)
            {
                // Görev paneli oluşturulamasa da eklenti yüklü kalsın; ama sebebi sahada görülebilsin.
                PdmLog.Error("SOLIDWORKS görev paneli oluşturulamadı.", ex);
            }

            try
            {
                // Kasada taşınan parçaları montaj/resim açılırken sormadan bul.
                _missingRefs = new Events.MissingReferenceHandler(ThisSW);
            }
            catch (Exception ex)
            {
                PdmLog.Error("Eksik referans olayına bağlanılamadı (taşınan parçalar SOLIDWORKS'te sorulacak).", ex);
            }

            try
            {
                // Yeni parça/montaj ilk kez kaydedilirken parça adı seçim ekranı.
                _newDocNaming = new Events.NewDocumentNaming(ThisSW);
            }
            catch (Exception ex)
            {
                PdmLog.Error("Yeni belge isimlendirme olayına bağlanılamadı (SOLIDWORKS'ün kendi kaydet penceresi kullanılacak).", ex);
            }

            return true;
        }

        public bool DisconnectFromSW()
        {
            try
            {
                _newDocNaming?.Dispose();
                _newDocNaming = null;
                _missingRefs?.Dispose();
                _missingRefs = null;
                _taskPaneControl?.Detach();
                _taskPaneControl?.Dispose();
                _taskPaneControl = null;

                if (_taskpaneView != null)
                {
                    _taskpaneView.DeleteView();
                    Marshal.FinalReleaseComObject(_taskpaneView);
                    _taskpaneView = null;
                }

                if (_swApp != null)
                {
                    Marshal.FinalReleaseComObject(_swApp);
                    _swApp = null;
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Eklenti SOLIDWORKS'ten ayrılırken hata.", ex);
            }

            return true;
        }

        private void CreateTaskPane(ISldWorks swApp)
        {
            _taskpaneView = swApp.CreateTaskpaneView2(string.Empty, AddinTitle);
            if (_taskpaneView == null)
            {
                PdmLog.Warn("CreateTaskpaneView2 null döndü; görev paneli gösterilmeyecek.");
                return;
            }

            _taskPaneControl = new VaultTaskPaneControl();
            _taskPaneControl.CreateControl();
            _taskPaneControl.AttachToSolidWorks(_swApp!);

            if (!_taskpaneView.DisplayWindowFromHandlex64(_taskPaneControl.Handle.ToInt64()))
                PdmLog.Warn("Görev paneli penceresi SOLIDWORKS'e yerleştirilemedi (DisplayWindowFromHandlex64).");
            else
                PdmLog.Info("Görev paneli oluşturuldu.");
        }

        [ComRegisterFunction]
        public static void RegisterFunction(Type t)
        {
            var keyPath = $@"SOFTWARE\SolidWorks\AddIns\{{{AddinGuid}}}";
            using (var rk = Registry.LocalMachine.CreateSubKey(keyPath))
            {
                rk?.SetValue(null, 1, RegistryValueKind.DWord);
                // Sürüm eklentinin kendi DLL'inden okunur: RegAsm sırasında başka DLL yüklemeye gerek kalmasın.
                var version = (System.Attribute.GetCustomAttribute(t.Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute))
                    as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion;
                rk?.SetValue("Description", string.IsNullOrEmpty(version) ? AddinDescription : $"{AddinDescription} (sürüm {version})");
                rk?.SetValue("Title", AddinTitle);
            }

            var startupKeyPath = $@"Software\SolidWorks\AddInsStartup\{{{AddinGuid}}}";
            using (var cu = Registry.CurrentUser.CreateSubKey(startupKeyPath))
            {
                cu?.SetValue(null, 1, RegistryValueKind.DWord);
            }
        }

        [ComUnregisterFunction]
        public static void UnregisterFunction(Type t)
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree($@"SOFTWARE\SolidWorks\AddIns\{{{AddinGuid}}}", false);
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\SolidWorks\AddInsStartup\{{{AddinGuid}}}", false);
            }
            catch (Exception ex)
            {
                // regasm /u sırasında çalışır; hata kayıt kaldırmayı engellememeli.
                PdmLog.Warn("Eklenti kayıt defteri anahtarları silinemedi.", ex);
            }
        }
    }
}

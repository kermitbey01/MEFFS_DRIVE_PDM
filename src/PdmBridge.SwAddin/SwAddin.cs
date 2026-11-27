using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PdmBridge.SwAddin.Interop;
using PdmBridge.SwAddin.TaskPane;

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
        private object? _taskpaneView;
        private VaultTaskPaneControl? _taskPaneControl;

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            _swApp = ThisSW;
            _addinCookie = Cookie;

            try
            {
                dynamic swApp = ThisSW;
                swApp.SetAddinCallbackInfo2(0, this, _addinCookie);
                CreateTaskPane(swApp);
            }
            catch
            {
                // Keep add-in loaded even if taskpane host creation encounters a minor issue
            }

            return true;
        }

        public bool DisconnectFromSW()
        {
            try
            {
                _taskPaneControl?.Detach();
                _taskPaneControl?.Dispose();
                _taskPaneControl = null;

                if (_taskpaneView != null)
                {
                    dynamic tp = _taskpaneView;
                    tp.DeleteView();
                    Marshal.FinalReleaseComObject(_taskpaneView);
                    _taskpaneView = null;
                }

                if (_swApp != null)
                {
                    Marshal.FinalReleaseComObject(_swApp);
                    _swApp = null;
                }
            }
            catch
            {
            }

            return true;
        }

        private void CreateTaskPane(dynamic swApp)
        {
            _taskpaneView = swApp.CreateTaskpaneView2(string.Empty, AddinTitle);
            if (_taskpaneView == null)
                return;

            _taskPaneControl = new VaultTaskPaneControl();
            _taskPaneControl.CreateControl();
            _taskPaneControl.AttachToSolidWorks(_swApp!);

            dynamic tp = _taskpaneView;
            tp.DisplayWindowFromHandlex64(_taskPaneControl.Handle.ToInt64());
        }

        [ComRegisterFunction]
        public static void RegisterFunction(Type t)
        {
            var keyPath = $@"SOFTWARE\SolidWorks\AddIns\{{{AddinGuid}}}";
            using (var rk = Registry.LocalMachine.CreateSubKey(keyPath))
            {
                rk?.SetValue(null, 1, RegistryValueKind.DWord);
                rk?.SetValue("Description", AddinDescription);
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
            catch
            {
            }
        }
    }
}

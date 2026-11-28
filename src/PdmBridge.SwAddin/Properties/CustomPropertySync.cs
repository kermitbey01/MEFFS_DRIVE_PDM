using System;
using System.Globalization;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Ipc;
using SolidWorks.Interop.sldworks;

namespace PdmBridge.SwAddin.Properties
{
    public static class CustomPropertySync
    {
        private const int SwCustomInfoText = 30;       // swCustomInfoType_e.swCustomInfoText
        private const int SwCustomPropertyReplace = 2; // swCustomPropertyAddOption_e.swCustomPropertyDeleteAndAdd

        public static void SyncDocumentProperties(object? swAppObj, IpcFileStatusDto status)
        {
            if (swAppObj == null || status == null)
                return;

            try
            {
                if (!(swAppObj is ISldWorks swApp) || !(swApp.ActiveDoc is IModelDoc2 doc))
                    return;

                string? activePath = doc.GetPathName();
                if (string.IsNullOrWhiteSpace(activePath) ||
                    !string.Equals(activePath, status.FullLocalPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var propMgr = doc.Extension?.get_CustomPropertyManager("");
                if (propMgr == null)
                    return;

                SetTextProperty(propMgr, "Revizyon", status.Revision);
                SetTextProperty(propMgr, "Surum", $"v{status.Version}");
                SetTextProperty(propMgr, "Durum", status.StateDisplay);
                SetTextProperty(propMgr, "Onaylayan", status.ApprovedBy ?? string.Empty);
                SetTextProperty(
                    propMgr,
                    "OnayTarihi",
                    status.ApprovedAtUtc.HasValue
                        ? status.ApprovedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : string.Empty);
            }
            catch (Exception ex)
            {
                // Belge salt-okunur veya özellik yöneticisi kullanılamıyor olabilir.
                PdmLog.Warn($"Özel özellikler senkronlanamadı: {status.RelativePath}", ex);
            }
        }

        private static void SetTextProperty(CustomPropertyManager propMgr, string name, string value)
        {
            try
            {
                propMgr.Add3(name, SwCustomInfoText, value ?? string.Empty, SwCustomPropertyReplace);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Özel özellik yazılamadı: {name}", ex);
            }
        }
    }
}

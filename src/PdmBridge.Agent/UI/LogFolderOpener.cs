using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;

namespace PdmBridge.Agent.UI
{
    /// <summary>Log klasörünü Windows Gezgini'nde açar (en yeni log dosyası seçili gelir).</summary>
    internal static class LogFolderOpener
    {
        public static void Open(IWin32Window? owner = null)
        {
            try
            {
                var folder = PdmLog.LogFolder;
                Directory.CreateDirectory(folder);

                var newest = new DirectoryInfo(folder)
                    .GetFiles("*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();

                var args = newest != null
                    ? $"/select,\"{newest.FullName}\""
                    : $"\"{folder}\"";

                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                PdmLog.Error("Log klasörü açılamadı.", ex);
                var text = $"Log klasörü açılamadı:\n{ex.Message}\n\nKlasör: {PdmLog.LogFolder}";
                if (owner != null)
                    MessageBox.Show(UiOwner.Of(owner), text, "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else
                    MessageBox.Show(text, "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}

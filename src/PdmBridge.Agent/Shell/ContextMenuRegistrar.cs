using System;
using Microsoft.Win32;
using PdmBridge.Core.Diagnostics;

namespace PdmBridge.Agent.Shell
{
    public static class ContextMenuRegistrar
    {
        private const string ShellRootKeyPath = @"Software\Classes\*\shell\PdmBridge";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRunValueName = "PdmBridgeAgent";

        public static void RegisterExplorerContextMenu(string agentExePath)
        {
            if (string.IsNullOrWhiteSpace(agentExePath))
                return;

            using var root = Registry.CurrentUser.CreateSubKey(ShellRootKeyPath);
            if (root == null)
                return;

            root.SetValue("MUIVerb", "PDM Bridge");
            root.SetValue("SubCommands", "");
            root.SetValue("Icon", $"\"{agentExePath}\",0");

            RegisterSubVerb(root, "01_checkout", "Check-out (Dosyayı Kilitle)", $"\"{agentExePath}\" checkout \"%1\"");
            RegisterSubVerb(root, "02_checkin", "Check-in (Yeni Sürüm Yükle)", $"\"{agentExePath}\" checkin \"%1\"");
            RegisterSubVerb(root, "03_undo", "Undo Check-out (Kilidi Bırak)", $"\"{agentExePath}\" undo \"%1\"");
            RegisterSubVerb(root, "04_latest", "Son Sürümü Al (Get Latest)", $"\"{agentExePath}\" latest \"%1\"");
            RegisterSubVerb(root, "05_review", "Kontrole Gönder", $"\"{agentExePath}\" transition SubmitForReview \"%1\"");
            RegisterSubVerb(root, "06_approve", "Onayla (Rev Artır)", $"\"{agentExePath}\" transition Approve \"%1\"");
            RegisterSubVerb(root, "07_history", "Sürüm Geçmişi", $"\"{agentExePath}\" history \"%1\"");
        }

        public static void UnregisterExplorerContextMenu()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(ShellRootKeyPath, throwOnMissingSubKey: false);
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Gezgin sağ-tık menüsü kaldırılamadı.", ex);
            }
        }

        public static void SetStartWithWindows(string agentExePath, bool enable)
        {
            try
            {
                using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath);
                if (runKey == null)
                    return;

                if (enable)
                    runKey.SetValue(AppRunValueName, $"\"{agentExePath}\" --background");
                else
                    runKey.DeleteValue(AppRunValueName, throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Windows ile başlatma ayarı uygulanamadı (enable={enable}).", ex);
            }
        }

        private static void RegisterSubVerb(RegistryKey parentKey, string keyName, string title, string commandLine)
        {
            using var verbKey = parentKey.CreateSubKey($@"shell\{keyName}");
            if (verbKey == null)
                return;

            verbKey.SetValue("MUIVerb", title);
            using var cmdKey = verbKey.CreateSubKey("command");
            cmdKey?.SetValue("", commandLine);
        }
    }
}

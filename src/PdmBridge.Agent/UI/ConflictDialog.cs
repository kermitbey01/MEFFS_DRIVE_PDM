using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Notifications;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    internal enum ConflictChoice
    {
        Later,
        UseLocal,
        KeepRemote
    }

    /// <summary>
    /// Çakışma: bilgisayardaki dosya kasadakinden farklı ve ikisi de değişmiş. Kullanıcı hangisinin kasaya gideceğini seçer;
    /// hiçbir sürüm silinmez (kasadaki geçmişte, bilgisayardaki .conflict kopyasında kalır).
    /// </summary>
    internal sealed class ConflictDialog : Form
    {
        public ConflictChoice Choice { get; private set; } = ConflictChoice.Later;

        public ConflictDialog(ConflictInfo info)
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            var name = Path.GetFileName(info.RelativePath);
            Text = "PDM Bridge — Çakışma: " + name;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            TopMost = true; // SOLIDWORKS'ün arkasında kalmasın
            ClientSize = new Size(600, 452);

            var title = new Label
            {
                Location = new Point(16, 12),
                Size = new Size(568, 26),
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = Color.FromArgb(170, 40, 20),
                Text = "⚠ Çakışma: " + name
            };
            var intro = new Label
            {
                Location = new Point(16, 42),
                Size = new Size(568, 74),
                Text = "Bu bilgisayardaki dosya kasadaki (Drive) sürümden farklı ve ikisi de değişmiş — örneğin elektrik ya da " +
                       "internet kesintisi sırasında yapılan bir değişiklik. Kasaya hangisinin gideceğini seçin; hiçbir sürüm silinmez." +
                       (string.IsNullOrEmpty(info.Reason) ? string.Empty : "\nNeden: " + info.Reason)
            };

            var local = Side("Bilgisayardaki", new Point(16, 122),
                info.LocalExists
                    ? $"Son değişiklik: {Time(info.LocalModified)}\nBoyut: {FormatSize(info.LocalSize)}\nÜzerine kurulduğu sürüm: v{info.LocalBaseVersion}"
                    : "Bilgisayarda dosya yok.");
            var remote = Side("Kasadaki (Drive)", new Point(308, 122),
                $"v{info.RemoteVersion} · Rev {info.RemoteRevision} · {info.RemoteState.ToDisplayText()}\n" +
                $"Son check-in: {(string.IsNullOrEmpty(info.RemoteCheckInBy) ? "—" : info.RemoteCheckInBy)}\n" +
                $"Tarih: {Time(info.RemoteModified)}   Boyut: {FormatSize(info.RemoteSize)}\n" +
                $"Check-out: {(string.IsNullOrEmpty(info.LockHolder) ? "yok" : info.LockHolder + (info.LockedByMe ? " (siz)" : string.Empty))}");

            var useLocal = ChoiceButton("↑ Bilgisayardaki sürümü kasaya at", new Point(16, 244),
                info.CanUseLocal
                    ? $"Yeni sürüm (v{info.RemoteVersion + 1}) olarak yüklenir; kasadaki v{info.RemoteVersion} sürüm geçmişinde kalır."
                    : "Yapılamaz: " + info.UseLocalBlockedReason,
                ConflictChoice.UseLocal);
            useLocal.Button.Enabled = info.CanUseLocal;
            var keepRemote = ChoiceButton("↓ Kasadaki sürümü tut", new Point(16, 312),
                $"Kasadaki v{info.RemoteVersion} bilgisayara alınır; bilgisayardaki haliniz .conflict kopyası olarak yanında saklanır.",
                ConflictChoice.KeepRemote);

            var later = new Button
            {
                Text = "Sonra karar ver",
                Location = new Point(464, 406),
                Size = new Size(120, 32),
                DialogResult = DialogResult.Cancel
            };
            HoverTips.SetStatic(later, "Dosyaya dokunulmaz; senkron bu dosyayı karar verene kadar bekletir. Sağ alttaki bildirimden tekrar açılır.");

            Controls.AddRange(new Control[] { title, intro, local, remote, useLocal.Panel, keepRemote.Panel, later });
            CancelButton = later;
        }

        private static Control Side(string header, Point location, string body)
        {
            var box = new GroupBox
            {
                Text = header,
                Location = location,
                Size = new Size(276, 108),
                Font = new Font("Segoe UI", 9F, FontStyle.Bold)
            };
            box.Controls.Add(new Label
            {
                Location = new Point(10, 22),
                Size = new Size(256, 80),
                Font = new Font("Segoe UI", 9F),
                Text = body
            });
            return box;
        }

        private (Panel Panel, Button Button) ChoiceButton(string text, Point location, string description, ConflictChoice choice)
        {
            var panel = new Panel { Location = location, Size = new Size(568, 62) };
            var button = new Button
            {
                Text = text,
                Location = new Point(0, 0),
                Size = new Size(260, 34),
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold)
            };
            button.Click += (_, __) =>
            {
                Choice = choice;
                DialogResult = DialogResult.OK;
                Close();
            };
            panel.Controls.Add(button);
            panel.Controls.Add(new Label
            {
                Location = new Point(270, 0),
                Size = new Size(298, 60),
                ForeColor = Color.FromArgb(80, 80, 80),
                Text = description
            });
            return (panel, button);
        }

        private static string Time(DateTime? t) =>
            t.HasValue ? t.Value.ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture) : "—";

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024 ? (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.CurrentCulture) + " MB"
                                 : Math.Max(1, bytes / 1024).ToString(CultureInfo.CurrentCulture) + " KB";
    }

    /// <summary>Çakışma penceresini açar ve seçimi uygular. Aynı dosya için aynı anda tek pencere.</summary>
    internal static class ConflictPrompt
    {
        private static readonly HashSet<string> Showing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static async Task ShowAsync(IWin32Window? owner, AgentRuntime runtime, string relativePath)
        {
            var service = runtime.Conflicts;
            if (service == null || !Showing.Add(relativePath))
                return;
            try
            {
                ConflictInfo info;
                try
                {
                    info = await service.DescribeAsync(relativePath, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"Çakışma bilgisi alınamadı: {relativePath}", ex);
                    MessageBox.Show(UiOwner.Of(owner), "Çakışma bilgisi alınamadı: " + ex.Message, "PDM Bridge — Çakışma",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                ConflictChoice choice;
                using (var dlg = new ConflictDialog(info))
                {
                    dlg.ShowDialog(owner);
                    choice = dlg.Choice;
                }
                if (choice == ConflictChoice.Later)
                    return;

                (bool Success, string Message) res;
                try
                {
                    res = choice == ConflictChoice.UseLocal
                        ? await service.UseLocalAsync(relativePath, CancellationToken.None)
                        : await service.KeepRemoteAsync(relativePath, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"Çakışma çözülemedi: {relativePath}", ex);
                    res = (false, ex.Message);
                }

                if (res.Success)
                    runtime.Notifications.DismissFor(NotificationKind.Conflict, info.RelativePath); // karar verildi
                MessageBox.Show(UiOwner.Of(owner), res.Message, "PDM Bridge — Çakışma",
                    MessageBoxButtons.OK, res.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            finally
            {
                Showing.Remove(relativePath);
            }
        }
    }
}

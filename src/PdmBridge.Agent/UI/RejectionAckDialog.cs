using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Kontrolden geri dönen dosyanın red notu. "Gördüm" denince satırdaki "Reddedildi" uyarısı kalkar; not Detaylar →
    /// Notlar'da kalır. Notu yazanın adı gösterilmez.
    /// </summary>
    internal sealed class RejectionAckDialog : Form
    {
        public RejectionAckDialog(string fileName, HistoryEntry? note, int noteCount)
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            Text = "Kontrolden geri döndü — " + fileName;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(500, 300);

            var title = new Label
            {
                Location = new Point(14, 12),
                Size = new Size(472, 24),
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = Color.FromArgb(170, 40, 20),
                Text = note?.AutoRejected == true
                    ? $"⚠ {fileName} otomatik reddedildi"
                    : $"⚠ {fileName} kontrolden reddedildi"
            };
            var meta = new Label
            {
                Location = new Point(14, 38),
                Size = new Size(472, 20),
                ForeColor = Color.FromArgb(90, 90, 90),
                Text = note == null
                    ? "Not bulunamadı."
                    : $"{note.TimestampUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture)} · " +
                      $"Rev {note.Revision} · v{note.Version}" + (noteCount > 1 ? $" · toplam {noteCount} not (Detaylar → Notlar)" : string.Empty)
            };
            var text = new TextBox
            {
                Location = new Point(14, 62),
                Size = new Size(472, 140),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(255, 248, 240),
                Font = new Font("Segoe UI", 10F),
                Text = note == null || string.IsNullOrWhiteSpace(note.Comment) ? "(not yazılmamış)" : note.Comment
            };
            var hint = new Label
            {
                Location = new Point(14, 208),
                Size = new Size(472, 40),
                ForeColor = Color.FromArgb(90, 90, 90),
                Text = "Dosya Çalışmada; düzeltip tekrar kontrole gönderin. \"Gördüm\" deyince satırdaki uyarı kalkar, not " +
                       "Detaylar → Notlar'da kalır."
            };
            var ok = new Button
            {
                Text = "✔ Gördüm, uyarıyı kaldır",
                DialogResult = DialogResult.OK,
                Location = new Point(250, 256),
                Size = new Size(160, 32)
            };
            var later = new Button
            {
                Text = "Sonra",
                DialogResult = DialogResult.Cancel,
                Location = new Point(416, 256),
                Size = new Size(70, 32)
            };
            Controls.AddRange(new Control[] { title, meta, text, hint, ok, later });
            AcceptButton = ok;
            CancelButton = later;
            Shown += (_, __) => ok.Focus();
        }
    }
}

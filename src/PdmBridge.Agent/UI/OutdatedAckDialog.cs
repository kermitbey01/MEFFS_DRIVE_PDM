using System;
using System.Drawing;
using System.Windows.Forms;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Hata düzeltme: "Güncellenmeli" işaretini kaldırma onayı. Neyin kaldırılacağını gösterir ve gerekçe ister
    /// (gerekçe montajın geçmişine yazılır).
    /// </summary>
    internal sealed class OutdatedAckDialog : Form
    {
        private readonly TextBox _reason;

        public string Reason => _reason.Text.Trim();

        public OutdatedAckDialog(string details)
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Hata Düzeltme — 'Güncellenmeli' işaretini kaldır";
            Size = new Size(620, 470);
            MinimumSize = new Size(480, 360);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9F);

            var intro = new Label
            {
                Dock = DockStyle.Top,
                Height = 72,
                Padding = new Padding(12, 10, 12, 0),
                Text =
                    "Montaj, içindeki dosyaların bugünkü sürümleriyle güncel kabul edilecek ve turuncu işaret tüm ekipte kalkacak. " +
                    "Montaj dosyasının kendisi değişmez.\n" +
                    "Bunu yalnızca alt dosyalardaki değişikliğin montajı etkilemediğinden eminseniz yapın " +
                    "(ör. sadece özellik/renk değişikliği). Emin değilseniz montajı SOLIDWORKS'te açıp kaydedin ve check-in yapın."
            };

            var list = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = VaultExplorerForm.OutdatedBack,
                BorderStyle = BorderStyle.FixedSingle,
                Text = details.Replace("\n", Environment.NewLine)
            };
            var listPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 6) };
            listPanel.Controls.Add(list);

            var reasonLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 22,
                Padding = new Padding(0, 4, 0, 0),
                Text = "Gerekçe (montajın geçmişine yazılır):"
            };
            _reason = new TextBox { Dock = DockStyle.Top };
            var reasonPanel = new Panel { Dock = DockStyle.Bottom, Height = 58, Padding = new Padding(12, 0, 12, 0) };
            reasonPanel.Controls.Add(_reason);
            reasonPanel.Controls.Add(reasonLabel);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(12, 6, 12, 6)
            };
            var cancel = new Button { Text = "Vazgeç", DialogResult = DialogResult.Cancel, AutoSize = true };
            var ok = new Button { Text = "İşareti kaldır", AutoSize = true, Enabled = false };
            ok.Click += (_, __) => { DialogResult = DialogResult.OK; Close(); };
            _reason.TextChanged += (_, __) => ok.Enabled = _reason.Text.Trim().Length >= 3;
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);

            Controls.Add(listPanel);
            Controls.Add(reasonPanel);
            Controls.Add(buttons);
            Controls.Add(intro);

            AcceptButton = ok;
            CancelButton = cancel;
            Shown += (_, __) => _reason.Focus();
        }
    }
}

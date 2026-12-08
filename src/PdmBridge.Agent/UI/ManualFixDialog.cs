using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Shared.UI;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.UI
{
    /// <summary>Hata düzeltme modunda bir dosyanın revizyon ve sürüm numarasını açılır listelerden seçtirir.</summary>
    internal sealed class ManualFixDialog : Form
    {
        private readonly ComboBox _cmbRevision;
        private readonly ComboBox _cmbVersion;
        private readonly TextBox _txtReason;

        public string SelectedRevision => _cmbRevision.SelectedItem?.ToString() ?? string.Empty;
        public int SelectedVersion => _cmbVersion.SelectedItem is VersionItem v ? v.Value : 0;
        public string Reason => _txtReason.Text.Trim();

        private sealed class VersionItem
        {
            public VersionItem(int value) { Value = value; }
            public int Value { get; }
            public override string ToString() => "v" + Value.ToString(CultureInfo.InvariantCulture);
        }

        public ManualFixDialog(VaultConfig config, VaultFile file)
        {
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            Text = "PDM Bridge — Hata Düzeltme";
            Size = new Size(520, 360);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblFile = new EllipsisLabel
            {
                Text = file.RelativePath,
                Location = new Point(16, 14),
                Size = new Size(470, 20),
                Font = new Font(Font, FontStyle.Bold),
                UseMnemonic = false
            };
            var lblCurrent = new Label
            {
                Text = $"Şu an: {file.State.ToDisplayText()} · Rev {file.Revision} · v{file.Version}",
                Location = new Point(16, 38),
                AutoSize = true,
                ForeColor = Color.FromArgb(90, 90, 90)
            };

            var lblRev = new Label { Text = "Revizyon:", Location = new Point(16, 76), AutoSize = true };
            _cmbRevision = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(110, 72),
                Width = 120
            };
            foreach (var r in MaintenanceService.RevisionOptions(config, file.Revision))
                _cmbRevision.Items.Add(r);
            _cmbRevision.SelectedItem = _cmbRevision.Items.Cast<object>()
                .FirstOrDefault(o => string.Equals(o.ToString(), file.Revision, StringComparison.OrdinalIgnoreCase));
            if (_cmbRevision.SelectedIndex < 0 && _cmbRevision.Items.Count > 0)
                _cmbRevision.SelectedIndex = 0;

            var lblVer = new Label { Text = "Sürüm:", Location = new Point(260, 76), AutoSize = true };
            _cmbVersion = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(330, 72),
                Width = 100
            };
            foreach (var v in MaintenanceService.VersionOptions(file.Version))
                _cmbVersion.Items.Add(new VersionItem(v));
            _cmbVersion.SelectedItem = _cmbVersion.Items.Cast<VersionItem>().FirstOrDefault(v => v.Value == file.Version);
            if (_cmbVersion.SelectedIndex < 0 && _cmbVersion.Items.Count > 0)
                _cmbVersion.SelectedIndex = 0;

            var lblReason = new Label
            {
                Text = "Gerekçe (zorunlu, dosyanın geçmişine yazılır):",
                Location = new Point(16, 116),
                AutoSize = true
            };
            _txtReason = new TextBox
            {
                Location = new Point(16, 138),
                Size = new Size(470, 90),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical
            };

            var lblNote = new Label
            {
                Text = "Dosyanın içeriğine ve _Versiyonlar kopyalarına dokunulmaz; sadece Drive'daki revizyon/sürüm bilgisi değişir.",
                Location = new Point(16, 236),
                Size = new Size(470, 34),
                ForeColor = Color.FromArgb(120, 80, 0)
            };

            var btnOk = new Button { Text = "Düzeltmeyi Kaydet", Location = new Point(250, 278), Size = new Size(140, 32) };
            var btnCancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, Location = new Point(396, 278), Size = new Size(90, 32) };

            btnOk.Click += (_, __) =>
            {
                if (string.IsNullOrWhiteSpace(_txtReason.Text))
                {
                    MessageBox.Show(UiOwner.Of(this), "Lütfen düzeltmenin gerekçesini yazın.", "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _txtReason.Focus();
                    return;
                }

                if (string.Equals(SelectedRevision, file.Revision, StringComparison.OrdinalIgnoreCase) && SelectedVersion == file.Version)
                {
                    MessageBox.Show(UiOwner.Of(this), "Revizyon ve sürüm değişmedi.", "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                DialogResult = DialogResult.OK;
                Close();
            };

            Controls.AddRange(new Control[] { lblFile, lblCurrent, lblRev, _cmbRevision, lblVer, _cmbVersion, lblReason, _txtReason, lblNote, btnOk, btnCancel });
            AcceptButton = null; // Çok satırlı gerekçede Enter yeni satır olsun
            CancelButton = btnCancel;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Naming;

namespace PdmBridge.Shared.UI
{
    /// <summary>
    /// Parça adı seçim ekranı (SOLIDWORKS'te ilk kayıt ve Kasa Gezgini'nde yeniden adlandırma). Tek satırda:
    /// [Alt takım] - [Alt sistem] - [Tür] - [Numara (sistem verir)] - [Yön (isteğe bağlı)] _ [Açıklama].
    /// Açılır listelerde "kod – açıklama" görünür; seçilince kutuda yalnızca kod kalır. Alt sistem listesi seçili takıma göre
    /// süzülür, tür listesi dosya türüne (parça / montaj) göre.
    /// </summary>
    public sealed class PartNamingDialog : Form
    {
        private readonly NamingCatalog _catalog;
        private readonly IReadOnlyDictionary<string, string> _teamFolders;
        private readonly string _extension;
        private readonly Func<string, Task<int>> _peekNumber;
        private readonly PartName? _initial;

        private readonly ComboBox _team, _sub, _type, _dir;
        private readonly TextBox _number, _desc;
        private readonly Label _preview, _error;
        private readonly Button _ok;
        private int _peekedNumber;
        private string _peekedTeam = string.Empty;
        private int _peekRequest;

        /// <summary>Seçilen ad. NeedsNewNumber ise Number henüz kesin değil: çağıran rezerve edip yazar.</summary>
        public PartName Result { get; } = new PartName();
        public bool NeedsNewNumber { get; private set; }
        /// <summary>Kasadaki hedef klasör (göreli).</summary>
        public string TargetFolder { get; private set; } = string.Empty;
        /// <summary>Kullanıcı "SOLIDWORKS penceresiyle kaydet"i seçti (kasa dışı kayıt, dışa aktarma...).</summary>
        public bool UseNativeDialog { get; private set; }

        public PartNamingDialog(NamingCatalog catalog, IReadOnlyDictionary<string, string> teamFolders, string extension,
            PartName? initial, string title, Func<string, Task<int>> peekNumber, bool allowNativeDialog, string? sheetUrl,
            string? catalogSource = null)
        {
            _catalog = catalog;
            _teamFolders = teamFolders;
            _extension = (extension ?? string.Empty).TrimStart('.').ToUpperInvariant();
            _peekNumber = peekNumber;
            _initial = initial;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = title;
            Font = new Font("Segoe UI", 9.5F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            Padding = new Padding(14);
            ClientSize = new Size(820, 250);

            var row = new FlowLayoutPanel { Location = new Point(14, 40), Size = new Size(792, 60), WrapContents = false, AutoSize = false };
            Label Sep(string s) => new Label { Text = s, AutoSize = true, Margin = new Padding(2, 26, 2, 0), Font = new Font(Font, FontStyle.Bold) };
            Control Field(string caption, Control c, int width)
            {
                var p = new Panel { Size = new Size(width, 56), Margin = new Padding(0) };
                p.Controls.Add(new Label { Text = caption, AutoSize = true, Location = new Point(0, 0), ForeColor = Color.FromArgb(90, 90, 90),
                    Font = new Font(Font.FontFamily, 8F) });
                c.Location = new Point(0, 20);
                c.Width = width;
                p.Controls.Add(c);
                return p;
            }

            _team = CodeCombo(360);
            _sub = CodeCombo(420);
            _type = CodeCombo(380);
            _dir = CodeCombo(260);
            _number = new TextBox { ReadOnly = true, Enabled = false, TextAlign = HorizontalAlignment.Center, Text = "…" };
            _desc = new TextBox { MaxLength = PartName.MaxDescriptionLength };

            row.Controls.Add(Field("Alt takım", _team, 78));
            row.Controls.Add(Sep("-"));
            row.Controls.Add(Field("Alt sistem", _sub, 78));
            row.Controls.Add(Sep("-"));
            row.Controls.Add(Field("Tür", _type, 66));
            row.Controls.Add(Sep("-"));
            row.Controls.Add(Field("Numara", _number, 58));
            row.Controls.Add(Sep("-"));
            row.Controls.Add(Field("Yön", _dir, 66));
            row.Controls.Add(Sep("_"));
            row.Controls.Add(Field($"Açıklama (en çok {PartName.MaxDescriptionLength} karakter)", _desc, 300));

            var header = new Label
            {
                Location = new Point(14, 10),
                AutoSize = true,
                Text = "Dosya adını seçin. Numara sistem tarafından verilir; yön belirteci gerekmiyorsa boş bırakın."
            };
            _preview = new Label { Location = new Point(14, 108), Size = new Size(792, 22), Font = new Font("Consolas", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(28, 78, 140) };
            var folderNote = new Label { Location = new Point(14, 132), Size = new Size(792, 20), ForeColor = Color.FromArgb(90, 90, 90), Name = "folder" };
            _error = new Label { Location = new Point(14, 154), Size = new Size(792, 20), ForeColor = Color.FromArgb(170, 30, 30) };
            var source = new LinkLabel
            {
                Location = new Point(14, 214),
                AutoSize = true,
                Text = "Liste: " + (string.IsNullOrEmpty(catalogSource) ? catalog.Source : catalogSource) +
                       (string.IsNullOrEmpty(sheetUrl) ? string.Empty : "   ·   Listeyi düzenle (Google Sheet)"),
                LinkArea = string.IsNullOrEmpty(sheetUrl) ? new LinkArea(0, 0) : new LinkArea(0, 0),
                ForeColor = Color.FromArgb(110, 110, 110)
            };
            if (!string.IsNullOrEmpty(sheetUrl))
            {
                var linkText = "Listeyi düzenle (Google Sheet)";
                source.LinkArea = new LinkArea(source.Text.Length - linkText.Length, linkText.Length);
                source.LinkClicked += (_, __) =>
                {
                    try { Process.Start(new ProcessStartInfo(sheetUrl) { UseShellExecute = true }); } catch (Exception) { }
                };
            }

            _ok = new Button { Text = "Kaydet", Size = new Size(100, 30), Location = new Point(706, 206) };
            var cancel = new Button { Text = "İptal", Size = new Size(90, 30), Location = new Point(610, 206), DialogResult = DialogResult.Cancel };
            var native = new Button
            {
                Text = "SOLIDWORKS penceresiyle kaydet…",
                AutoSize = true,
                Height = 30,
                Location = new Point(380, 206),
                Visible = allowNativeDialog
            };
            HoverTips.SetStatic(native, "Kasa dışına kaydetmek ya da isimlendirme kuralı dışında bir ad vermek için (ör. denemeler, standart parçalar).");
            native.Click += (_, __) =>
            {
                UseNativeDialog = true;
                DialogResult = DialogResult.OK;
                Close();
            };
            _ok.Click += (_, __) => Accept();

            Controls.AddRange(new Control[] { header, row, _preview, folderNote, _error, source, native, cancel, _ok });
            AcceptButton = _ok;
            CancelButton = cancel;

            Fill();
            _team.SelectedIndexChanged += (_, __) => { FillSubsystems(); _ = PeekAsync(); Update_(); };
            _sub.SelectedIndexChanged += (_, __) => Update_();
            _type.SelectedIndexChanged += (_, __) => Update_();
            _dir.SelectedIndexChanged += (_, __) => Update_();
            _desc.TextChanged += (_, __) => Update_();
            Shown += (_, __) =>
            {
                _ = PeekAsync();
                Update_();
                (_team.SelectedIndex < 0 ? (Control)_team : _desc).Focus();
            };
        }

        /// <summary>Açılır listede "kod – açıklama", kutuda yalnızca kod gösteren liste.</summary>
        private ComboBox CodeCombo(int dropWidth)
        {
            var c = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                DropDownWidth = dropWidth,
                MaxDropDownItems = 20,
                IntegralHeight = false
            };
            c.DrawItem += (_, e) =>
            {
                e.DrawBackground();
                if (e.Index >= 0)
                {
                    var o = c.Items[e.Index] as NamingOption;
                    bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
                    var text = o == null ? c.Items[e.Index]?.ToString() ?? string.Empty
                        : edit ? (o.Code.Length == 0 ? "—" : o.Code) : (o.Code.Length == 0 ? "(yok)" : o.DisplayText);
                    TextRenderer.DrawText(e.Graphics, text, e.Font, e.Bounds, e.ForeColor,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
                e.DrawFocusRectangle();
            };
            c.SelectedIndexChanged += (_, __) =>
                HoverTips.SetStatic(c, c.SelectedItem is NamingOption o && o.Code.Length > 0
                    ? o.DisplayText + (string.IsNullOrEmpty(o.Details) ? string.Empty : "\n" + o.Details)
                    : string.Empty);
            return c;
        }

        private void Fill()
        {
            foreach (var t in _catalog.Teams)
                _team.Items.Add(t);
            foreach (var t in _catalog.TypesFor(_extension))
                _type.Items.Add(t);
            _dir.Items.Add(new NamingOption { Code = string.Empty, Description = "yok" });
            foreach (var d in _catalog.Directions)
                _dir.Items.Add(d);

            Select(_team, _initial?.Team);
            FillSubsystems();
            Select(_sub, _initial?.Subsystem);
            Select(_type, _initial?.Type);
            if (_type.SelectedIndex < 0 && _type.Items.Count == 1)
                _type.SelectedIndex = 0;
            Select(_dir, _initial?.Direction ?? string.Empty);
            if (_dir.SelectedIndex < 0)
                _dir.SelectedIndex = 0;
            _desc.Text = _initial?.Description ?? string.Empty;
        }

        private void FillSubsystems()
        {
            var prev = (_sub.SelectedItem as NamingOption)?.Code;
            _sub.Items.Clear();
            if (_team.SelectedItem is NamingOption t)
                foreach (var s in _catalog.SubsystemsOf(t.Code))
                    _sub.Items.Add(s);
            Select(_sub, prev);
            if (_sub.SelectedIndex < 0 && _sub.Items.Count == 1)
                _sub.SelectedIndex = 0;
        }

        private static void Select(ComboBox c, string? code)
        {
            if (code == null)
                return;
            for (int i = 0; i < c.Items.Count; i++)
            {
                if (c.Items[i] is NamingOption o && string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    c.SelectedIndex = i;
                    return;
                }
            }
        }

        private string TeamCode => (_team.SelectedItem as NamingOption)?.Code ?? string.Empty;
        private string TypeCode => (_type.SelectedItem as NamingOption)?.Code ?? string.Empty;

        private async Task PeekAsync()
        {
            var team = TeamCode;
            if (team.Length == 0 || team == _peekedTeam)
                return;
            int req = ++_peekRequest;
            _number.Text = "…";
            try
            {
                var n = await _peekNumber(team);
                if (req != _peekRequest || IsDisposed)
                    return;
                _peekedNumber = n;
                _peekedTeam = team;
            }
            catch (Exception)
            {
                if (req == _peekRequest && !IsDisposed)
                    _peekedNumber = 0;
            }
            if (!IsDisposed)
                Update_();
        }

        /// <summary>Numara: Master 000; aynı takımda kalan mevcut dosya kendi numarasını korur; yoksa sıradaki (kaydederken kesinleşir).</summary>
        private (int Number, bool IsNew) CurrentNumber()
        {
            if (string.Equals(TypeCode, PartName.MasterType, StringComparison.OrdinalIgnoreCase))
                return (PartName.MasterNumber, false);
            if (_initial != null && _initial.Number > 0 && string.Equals(_initial.Team, TeamCode, StringComparison.OrdinalIgnoreCase))
                return (_initial.Number, false);
            return (_peekedTeam == TeamCode ? _peekedNumber : 0, true);
        }

        private PartName Build()
        {
            var (number, _) = CurrentNumber();
            return new PartName
            {
                Team = TeamCode,
                Subsystem = (_sub.SelectedItem as NamingOption)?.Code ?? string.Empty,
                Type = TypeCode,
                Number = number,
                Direction = (_dir.SelectedItem as NamingOption)?.Code ?? string.Empty,
                Description = PartName.CleanDescription(_desc.Text)
            };
        }

        private void Update_()
        {
            var (number, isNew) = CurrentNumber();
            _number.Text = TeamCode.Length == 0 ? "—" : number > 0 || !isNew ? number.ToString("D3") : "…";
            var n = Build();
            var error = PartName.Validate(_catalog, n, _extension);
            var folder = _teamFolders.TryGetValue(n.Team, out var tf) ? NamingFolders.TargetFolder(tf, _catalog.Type(n.Type)) : string.Empty;
            _preview.Text = n.Team.Length == 0 ? string.Empty : n.FileName(_extension.Length > 0 ? _extension : "SLDPRT");
            var folderLabel = Controls.Find("folder", false).FirstOrDefault();
            if (folderLabel != null)
                folderLabel.Text = folder.Length == 0 ? string.Empty
                    : $"Klasör: {folder}/" + (isNew ? "   ·   numara kaydederken kesinleşir" : string.Empty);
            var raw = _desc.Text.Trim();
            if (error == null && folder.Length == 0 && n.Team.Length > 0)
                error = $"{n.Team} takımının kasada klasörü yok.";
            _error.Text = error ?? (raw.Length > 0 && raw != n.Description ? $"Açıklama kurala uyduruldu: {n.Description}" : string.Empty);
            _error.ForeColor = error != null ? Color.FromArgb(170, 30, 30) : Color.FromArgb(120, 90, 20);
            _ok.Enabled = error == null;
        }

        private void Accept()
        {
            Update_();
            if (!_ok.Enabled)
                return;
            var n = Build();
            var (_, isNew) = CurrentNumber();
            Result.Team = n.Team;
            Result.Subsystem = n.Subsystem;
            Result.Type = n.Type;
            Result.Number = n.Number;
            Result.Direction = n.Direction;
            Result.Description = n.Description;
            NeedsNewNumber = isNew;
            TargetFolder = _teamFolders.TryGetValue(n.Team, out var tf) ? NamingFolders.TargetFolder(tf, _catalog.Type(n.Type)) : string.Empty;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}

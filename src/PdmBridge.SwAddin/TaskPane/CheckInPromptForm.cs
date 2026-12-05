using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

namespace PdmBridge.SwAddin.TaskPane
{
    /// <summary>
    /// SOLIDWORKS'ten check-in: sürüm notu (zorunlu olmayan kısa metin) ve parça/montaj açıklaması. Açıklama kasadaki
    /// mevcut haliyle dolu gelir; değiştirilmezse kasaya bir şey yazılmaz. Boş bırakılabilir.
    /// </summary>
    internal sealed class CheckInPromptForm : Form
    {
        private readonly TextBox _comment;
        private readonly TextBox? _singleDescription;
        private readonly DataGridView? _grid;
        private readonly List<(string FullPath, string Original)> _files;

        public string Comment => _comment.Text.Trim();

        /// <summary>Yalnızca değiştirilen açıklamalar (tam yol → yeni metin).</summary>
        public Dictionary<string, string> ChangedDescriptions { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsDescribable(string path)
        {
            var ext = Path.GetExtension(path) ?? string.Empty;
            return ext.Equals(".sldprt", StringComparison.OrdinalIgnoreCase) || ext.Equals(".sldasm", StringComparison.OrdinalIgnoreCase);
        }

        public CheckInPromptForm(IReadOnlyList<IpcFileStatusDto> targets, string defaultComment)
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "PDM Bridge — Check-in (Sürüm Yükle)";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9F);
            Padding = new Padding(12);

            _files = targets.Where(t => IsDescribable(t.FullLocalPath))
                .Select(t => (t.FullLocalPath, FileDescriptions.Clean(t.Description)))
                .ToList();

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
            layout.Controls.Add(new Label { Text = "Yapılan değişikliği kısaca açıklayın (sürüm notu):", AutoSize = true, Margin = new Padding(0, 0, 0, 4) });
            _comment = new TextBox { Text = defaultComment, Multiline = true, Height = 52, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
            layout.Controls.Add(_comment);

            if (_files.Count > 0)
            {
                layout.Controls.Add(new Label
                {
                    Text = _files.Count == 1
                        ? $"{Path.GetFileName(_files[0].FullPath)} açıklaması (isteğe bağlı — parçanın ne olduğu, ne işe yaradığı):"
                        : "Açıklamalar (isteğe bağlı — parçanın / montajın ne olduğu, ne işe yaradığı):",
                    AutoSize = true,
                    Margin = new Padding(0, 12, 0, 4)
                });
                if (_files.Count == 1)
                {
                    _singleDescription = new TextBox
                    {
                        Text = _files[0].Original.Replace("\n", Environment.NewLine),
                        Multiline = true,
                        Height = 70,
                        Dock = DockStyle.Fill,
                        ScrollBars = ScrollBars.Vertical,
                        MaxLength = FileDescriptions.MaxLength
                    };
                    layout.Controls.Add(_singleDescription);
                }
                else
                {
                    _grid = new DataGridView
                    {
                        Dock = DockStyle.Fill,
                        Height = Math.Min(260, 34 + 26 * _files.Count),
                        AllowUserToAddRows = false,
                        AllowUserToDeleteRows = false,
                        AllowUserToResizeRows = false,
                        RowHeadersVisible = false,
                        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                        EditMode = DataGridViewEditMode.EditOnEnter,
                        BackgroundColor = Color.White,
                        SelectionMode = DataGridViewSelectionMode.CellSelect
                    };
                    _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "Dosya", ReadOnly = true, FillWeight = 40 });
                    _grid.Columns.Add(new DataGridViewTextBoxColumn
                    {
                        Name = "Desc", HeaderText = "Açıklama", FillWeight = 60, MaxInputLength = FileDescriptions.MaxLength
                    });
                    foreach (var f in _files)
                        _grid.Rows.Add(Path.GetFileName(f.FullPath), f.Original.Replace('\n', ' '));
                    layout.Controls.Add(_grid);
                }
            }

            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
            var btnCancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, Size = new Size(90, 30) };
            var btnOk = new Button { Text = "Check-in", Size = new Size(110, 30) };
            btnOk.Click += (_, __) =>
            {
                _grid?.EndEdit();
                Collect();
                DialogResult = DialogResult.OK;
                Close();
            };
            buttons.Controls.Add(btnCancel);
            buttons.Controls.Add(btnOk);
            layout.Controls.Add(buttons);

            Controls.Add(layout);
            AcceptButton = _files.Count == 0 ? btnOk : null; // Çok satırlı açıklamada Enter yeni satır olsun
            CancelButton = btnCancel;
            ClientSize = new Size(560, _files.Count == 0 ? 170 : _files.Count == 1 ? 290 : 220 + Math.Min(260, 34 + 26 * _files.Count));
        }

        private void Collect()
        {
            ChangedDescriptions.Clear();
            for (int i = 0; i < _files.Count; i++)
            {
                string text = _singleDescription != null
                    ? _singleDescription.Text
                    : _grid!.Rows[i].Cells["Desc"].Value?.ToString() ?? string.Empty;
                var clean = FileDescriptions.Clean(text);
                // Tabloda tek satıra indirilmiş çok satırlı açıklama değiştirilmediyse aslını koru.
                if (clean == _files[i].Original || clean == FileDescriptions.OneLine(_files[i].Original))
                    continue;
                ChangedDescriptions[_files[i].FullPath] = clean;
            }
        }
    }
}

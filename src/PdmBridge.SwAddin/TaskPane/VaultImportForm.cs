using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.SwAddin.TaskPane
{
    /// <summary>
    /// "Kasaya Al" önizlemesi: montaj ve tüm parçaları, her biri için önerilen işlem ve hedef klasörle listelenir.
    /// Kullanıcı işlem, klasör (listeden) ve dosya adını değiştirebilir; hata kalmayınca "Kasaya Al ve Linkle" açılır.
    /// </summary>
    internal sealed class VaultImportForm : Form
    {
        private const string NoFolder = "(klasör seçin)";

        private readonly ImportPlan _plan;
        private readonly VaultImportContext _ctx;
        private readonly DataGridView _grid;
        private readonly Label _summary;
        private readonly Button _btnOk;
        private readonly ComboBox _bulkFolder;
        private bool _updating;

        private static readonly Dictionary<ImportAction, string> ActionText = new Dictionary<ImportAction, string>
        {
            { ImportAction.CopyToVault, "Kasaya kopyala" },
            { ImportAction.KeepInPlace, "Zaten kasada" },
            { ImportAction.UseExisting, "Kasadakini kullan" },
            { ImportAction.Exclude, "Kasaya alma" }
        };

        private static readonly Dictionary<ImportFileKind, string> KindText = new Dictionary<ImportFileKind, string>
        {
            { ImportFileKind.Assembly, "Montaj" },
            { ImportFileKind.Part, "Parça" },
            { ImportFileKind.Drawing, "Teknik resim" },
            { ImportFileKind.Other, "Diğer" }
        };

        public VaultImportForm(ImportPlan plan, VaultImportContext ctx)
        {
            HoverTips.Install(this); // "Durum / öneri" gibi uzun hücrelerin ipucu asılı kalmasın
            _plan = plan;
            _ctx = ctx;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "PDM Bridge — Kasaya Al";
            Size = new Size(1240, 640);
            MinimumSize = new Size(900, 420);
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;

            var header = new Label
            {
                Dock = DockStyle.Top,
                Height = 54,
                Padding = new Padding(10, 8, 10, 4),
                Text = $"{Path.GetFileName(plan.TopLevelPath)} ve bağlı olduğu {plan.Items.Count - 1} dosya. " +
                       "Her dosya için önerilen klasörü kontrol edin; gerekirse listeden değiştirin.\n" +
                       "Asıl dosyalar silinmez ve değiştirilmez: kasaya kopyalanır ve kopyalar birbirine linklenir."
            };

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                EditMode = DataGridViewEditMode.EditOnEnter,
                BackgroundColor = Color.White
            };

            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "Dosya", ReadOnly = true, FillWeight = 150 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Kind", HeaderText = "Tür", ReadOnly = true, FillWeight = 50 });
            _grid.Columns.Add(new DataGridViewComboBoxColumn
            {
                Name = "Action",
                HeaderText = "İşlem",
                FillWeight = 80,
                FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton
            });
            _grid.Columns.Add(new DataGridViewComboBoxColumn
            {
                Name = "Folder",
                HeaderText = "Hedef klasör (kasada)",
                FillWeight = 170,
                FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton
            });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Hedef ad", FillWeight = 120 });
            var descCol = new DataGridViewTextBoxColumn
            {
                Name = "Description",
                HeaderText = "Açıklama (isteğe bağlı)",
                FillWeight = 150,
                MaxInputLength = FileDescriptions.MaxLength
            };
            descCol.HeaderCell.ToolTipText = "Parçanın / montajın ne olduğu, ne işe yaradığı. Zorunlu değil; sonra Kasa Gezgini'nden de değiştirilebilir.";
            _grid.Columns.Add(descCol);
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "Durum / öneri", ReadOnly = true, FillWeight = 220 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Source", HeaderText = "Şu anki yeri", ReadOnly = true, FillWeight = 160 });
            _grid.Columns["Status"].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;

            _grid.CurrentCellDirtyStateChanged += (_, __) =>
            {
                // Açılır listede seçim yapılınca beklemeden uygula.
                if (_grid.IsCurrentCellDirty && _grid.CurrentCell is DataGridViewComboBoxCell)
                    _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += OnCellValueChanged;
            _grid.DataError += (_, e) => e.ThrowException = false;

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 92, Padding = new Padding(10, 6, 10, 8) };

            var lblBulk = new Label { Text = "Seçili satırları şu klasöre taşı:", AutoSize = true, Location = new Point(10, 12) };
            _bulkFolder = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(210, 8),
                Width = 360
            };
            _bulkFolder.Items.AddRange(plan.FolderOptions.Cast<object>().ToArray());
            var btnBulk = new Button { Text = "Uygula", Location = new Point(578, 7), Size = new Size(80, 26) };
            btnBulk.Click += (_, __) => ApplyBulkFolder();

            _summary = new Label
            {
                Location = new Point(10, 46),
                Size = new Size(760, 38),
                ForeColor = Color.FromArgb(60, 60, 60)
            };

            _btnOk = new Button
            {
                Text = "📥 Kasaya Al ve Linkle",
                Size = new Size(190, 34),
                Anchor = AnchorStyles.Right | AnchorStyles.Bottom
            };
            var btnCancel = new Button
            {
                Text = "İptal",
                DialogResult = DialogResult.Cancel,
                Size = new Size(90, 34),
                Anchor = AnchorStyles.Right | AnchorStyles.Bottom
            };
            _btnOk.Click += (_, __) =>
            {
                _grid.EndEdit(); // Yazılmakta olan açıklama / ad da alınsın
                VaultImportPlanner.Validate(_plan, _ctx);
                RefreshRows();
                if (_plan.HasErrors)
                    return;
                DialogResult = DialogResult.OK;
                Close();
            };

            bottom.Controls.AddRange(new Control[] { lblBulk, _bulkFolder, btnBulk, _summary, _btnOk, btnCancel });
            bottom.Resize += (_, __) =>
            {
                btnCancel.Location = new Point(bottom.ClientSize.Width - btnCancel.Width - 10, bottom.ClientSize.Height - btnCancel.Height - 10);
                _btnOk.Location = new Point(btnCancel.Left - _btnOk.Width - 8, btnCancel.Top);
                _summary.Width = Math.Max(200, _btnOk.Left - 20);
            };

            Controls.Add(_grid);
            Controls.Add(bottom);
            Controls.Add(header);
            CancelButton = btnCancel;

            BuildRows();
            RefreshRows();
        }

        private void BuildRows()
        {
            _updating = true;
            try
            {
                _grid.Rows.Clear();
                // Üst montaj en üstte, sonra derinliğe ve ada göre.
                foreach (var item in _plan.Items.OrderBy(i => i.Depth).ThenBy(i => i.Kind == ImportFileKind.Assembly ? 0 : 1).ThenBy(i => i.SourceFileName))
                {
                    int idx = _grid.Rows.Add();
                    var row = _grid.Rows[idx];
                    row.Tag = item;

                    row.Cells["File"].Value = new string(' ', Math.Min(item.Depth, 6) * 3) + item.SourceFileName;
                    row.Cells["Kind"].Value = KindText[item.Kind];
                    row.Cells["Source"].Value = Path.GetDirectoryName(item.SourcePath);

                    var actionCell = (DataGridViewComboBoxCell)row.Cells["Action"];
                    foreach (var a in item.AllowedActions)
                        actionCell.Items.Add(ActionText[a]);
                    row.Cells["Action"].ReadOnly = actionCell.Items.Count <= 1;

                    var folderCell = (DataGridViewComboBoxCell)row.Cells["Folder"];
                    folderCell.Items.Add(NoFolder);
                    foreach (var f in _plan.FolderOptions)
                        folderCell.Items.Add(f);
                    // Kasadaki dosyanın klasörü listede yoksa da gösterilebilsin.
                    if (!string.IsNullOrEmpty(item.TargetFolder) && !folderCell.Items.Contains(item.TargetFolder))
                        folderCell.Items.Add(item.TargetFolder);
                }
            }
            finally
            {
                _updating = false;
            }
        }

        /// <summary>Satırları modelden yeniden doldurur (yapıyı bozmadan) ve renkleri/özeti günceller.</summary>
        private void RefreshRows()
        {
            _updating = true;
            try
            {
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    if (!(row.Tag is ImportPlanItem item))
                        continue;

                    row.Cells["Action"].Value = ActionText[item.Action];

                    bool editable = item.Action == ImportAction.CopyToVault;
                    var folderCell = (DataGridViewComboBoxCell)row.Cells["Folder"];
                    var folderValue = item.Action == ImportAction.Exclude
                        ? NoFolder
                        : (string.IsNullOrEmpty(item.TargetFolder) ? NoFolder : item.TargetFolder);
                    if (!folderCell.Items.Contains(folderValue))
                        folderCell.Items.Add(folderValue);
                    folderCell.Value = folderValue;
                    folderCell.ReadOnly = !editable;
                    folderCell.DisplayStyle = editable ? DataGridViewComboBoxDisplayStyle.DropDownButton : DataGridViewComboBoxDisplayStyle.Nothing;

                    var nameCell = row.Cells["Name"];
                    nameCell.Value = item.Action == ImportAction.CopyToVault
                        ? item.TargetFileName
                        : (item.Action == ImportAction.Exclude ? "—" : Path.GetFileName(item.FinalRelativePath ?? item.SourceFileName));
                    nameCell.ReadOnly = !editable;

                    // Açıklama yalnızca kasaya yeni giren parça/montajlar için (kasadakilerin açıklaması Kasa Gezgini'nden).
                    var descCell = row.Cells["Description"];
                    bool describable = editable && item.Kind != ImportFileKind.Drawing && item.Kind != ImportFileKind.Other;
                    descCell.Value = describable ? item.Description : string.Empty;
                    descCell.ReadOnly = !describable;
                    descCell.Style.BackColor = describable ? Color.Empty : Color.FromArgb(240, 242, 246);

                    var issues = item.Issues.Select(i => (i.Severity == ImportIssueSeverity.Error ? "⛔ " : "⚠ ") + i.Message).ToList();
                    row.Cells["Status"].Value = issues.Count > 0
                        ? string.Join("\n", issues)
                        : "✓ " + item.SuggestionReason;

                    Color back;
                    if (item.HasErrors)
                        back = Color.FromArgb(255, 228, 228);
                    else if (item.Issues.Count > 0)
                        back = Color.FromArgb(255, 246, 214);
                    else if (item.Action == ImportAction.CopyToVault)
                        back = Color.White;
                    else
                        back = Color.FromArgb(240, 242, 246);
                    row.DefaultCellStyle.BackColor = back;
                    row.DefaultCellStyle.ForeColor = item.Action == ImportAction.Exclude ? Color.FromArgb(110, 110, 110) : Color.Black;
                }
            }
            finally
            {
                _updating = false;
            }

            int copy = _plan.Items.Count(i => i.Action == ImportAction.CopyToVault);
            int keep = _plan.Items.Count(i => i.Action == ImportAction.KeepInPlace);
            int reuse = _plan.Items.Count(i => i.Action == ImportAction.UseExisting);
            int skip = _plan.Items.Count(i => i.Action == ImportAction.Exclude);
            int errors = _plan.Items.Count(i => i.HasErrors);
            _summary.Text = $"{copy} dosya kasaya kopyalanacak, {reuse} dosya kasadakini kullanacak, {keep} dosya zaten kasada, {skip} dosya alınmayacak." +
                            (errors > 0 ? $"\n⛔ {errors} satırda düzeltilmesi gereken sorun var." : "\nSorun yok; devam edebilirsiniz.");
            _summary.ForeColor = errors > 0 ? Color.FromArgb(170, 30, 30) : Color.FromArgb(30, 110, 50);
            _btnOk.Enabled = errors == 0 && copy > 0;
        }

        private void OnCellValueChanged(object? sender, DataGridViewCellEventArgs e)
        {
            if (_updating || e.RowIndex < 0 || !(_grid.Rows[e.RowIndex].Tag is ImportPlanItem item))
                return;

            var colName = _grid.Columns[e.ColumnIndex].Name;
            var value = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value?.ToString() ?? string.Empty;

            switch (colName)
            {
                case "Action":
                {
                    var action = ActionText.FirstOrDefault(kv => kv.Value == value).Key;
                    if (!item.AllowedActions.Contains(action) || action == item.Action)
                        break;
                    item.Action = action;
                    if (action == ImportAction.UseExisting && item.ExistingSameNameRelativePath != null)
                        item.TargetFolder = ParentOf(item.ExistingSameNameRelativePath);
                    else if (action == ImportAction.CopyToVault && string.IsNullOrEmpty(item.TargetFolder))
                        item.TargetFolder = ParentFolderSuggestion(item);
                    if (item.Kind == ImportFileKind.Assembly)
                        VaultImportPlanner.PropagateFolder(_plan, item);
                    break;
                }

                case "Folder":
                {
                    var folder = value == NoFolder ? string.Empty : value;
                    if (string.Equals(folder, item.TargetFolder, StringComparison.OrdinalIgnoreCase))
                        break;
                    item.TargetFolder = folder;
                    item.FolderSetByUser = true;
                    item.FolderFollowsParent = false;
                    item.SuggestionReason = "Elle seçildi";
                    VaultImportPlanner.PropagateFolder(_plan, item);
                    break;
                }

                case "Name":
                    item.TargetFileName = value.Trim();
                    break;

                case "Description":
                    item.Description = FileDescriptions.Clean(value);
                    return; // Doğrulamayı etkilemez; satırları yeniden çizmeye gerek yok.
            }

            VaultImportPlanner.Validate(_plan, _ctx);
            BeginInvoke(new Action(RefreshRows));
        }

        private void ApplyBulkFolder()
        {
            if (!(_bulkFolder.SelectedItem is string folder))
                return;

            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                if (row.Tag is ImportPlanItem item && item.Action == ImportAction.CopyToVault)
                {
                    item.TargetFolder = folder;
                    item.FolderSetByUser = true;
                    item.FolderFollowsParent = false;
                    item.SuggestionReason = "Elle seçildi";
                }
            }

            VaultImportPlanner.Validate(_plan, _ctx);
            RefreshRows();
        }

        private string ParentFolderSuggestion(ImportPlanItem item)
        {
            foreach (var p in item.ParentPaths)
            {
                var parent = _plan.Find(p);
                if (parent != null && parent.Action == ImportAction.CopyToVault && !string.IsNullOrEmpty(parent.TargetFolder))
                    return parent.TargetFolder;
            }
            return string.Empty;
        }

        private static string ParentOf(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var idx = norm.LastIndexOf('/');
            return idx < 0 ? string.Empty : norm.Substring(0, idx);
        }
    }
}

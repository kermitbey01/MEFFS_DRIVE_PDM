using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Detaylar → Teknik Resimler: dosyanın resimleri ve seçili resmin sürüm zaman çizelgesi. Etiket "9.1": modelin v9'u
    /// için resmin 1. sürümü. Aynı model sürümüyle yapılan resim sürümleri aynı renk tonunda gruplanır.
    /// </summary>
    internal sealed partial class FileDetailsForm
    {
        private TabPage _tabDrawings = null!;
        private ComboBox _drawingPicker = null!;
        private Label _drawingsBanner = null!;
        private Label _drawingsStatus = null!;
        private DataGridView _drawingsGrid = null!;
        private Button _btnDrwPreview = null!, _btnDrwOpen = null!, _btnDrwOpenVersion = null!, _btnDrwDetails = null!;
        private List<DrawingLink> _drawingLinks = new List<DrawingLink>();
        private string? _drawingsLoadedKey;
        private int _drawingsRequest;

        private static readonly Color[] GroupTints = { Color.White, Color.FromArgb(243, 247, 253) };

        /// <summary>Gezgin'deki "Resim" sütunundan gelindi: sekmeyi aç.</summary>
        public void ShowDrawingsTab()
        {
            if (_tabDrawings.Parent != null)
                _tabs.SelectedTab = _tabDrawings;
        }

        private TabPage BuildDrawingsTab()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
            _drawingPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230, Margin = new Padding(0, 1, 8, 0) };
            _drawingPicker.SelectedIndexChanged += (_, __) =>
            {
                _drawingsLoadedKey = null;
                _ = EnsureDrawingsLoadedAsync();
            };
            Button B(string text, EventHandler click, string tip)
            {
                var b = new Button { Text = text, AutoSize = true, Height = 26, Margin = new Padding(0, 0, 6, 0) };
                b.Click += click;
                HoverTips.SetStatic(b, tip);
                bar.Controls.Add(b);
                return b;
            }
            bar.Controls.Add(_drawingPicker);
            _btnDrwPreview = B("Büyük önizleme", (_, __) => { var d = SelectedDrawing(); if (d != null) ShowDrawingPreview(d); },
                "Resmin güncel halinin büyük önizlemesi.");
            _btnDrwOpen = B("SOLIDWORKS'te aç", (_, __) => { var d = SelectedDrawing(); if (d != null) _openInSolidWorks(d); },
                "Resmin güncel halini SOLIDWORKS'te açar.");
            _btnDrwOpenVersion = B("Seçili sürümü aç", async (_, __) => await OpenSelectedDrawingVersionAsync(),
                "Zaman çizelgesinde seçili resim sürümünü salt-okunur açar.");
            _btnDrwDetails = B("Resmin detayları", (_, __) => { var d = SelectedDrawing(); if (d != null) ShowFile(d); },
                "Resmin kendi detaylarına geç (durum, notlar, kullanım).");

            _drawingsBanner = new Label
            {
                Dock = DockStyle.Top,
                Height = 30,
                Padding = new Padding(8, 0, 8, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Visible = false
            };
            _drawingsStatus = new Label { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(0, 4, 0, 0), ForeColor = Color.FromArgb(100, 100, 100) };

            _drawingsGrid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _drawingsGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Graph",
                HeaderText = string.Empty,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 40,
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
            var thumb = new DataGridViewImageColumn
            {
                Name = "Thumb",
                HeaderText = "Önizleme",
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 96
            };
            thumb.DefaultCellStyle.NullValue = null;
            thumb.DefaultCellStyle.Padding = new Padding(3);
            _drawingsGrid.Columns.Add(thumb);
            _drawingsGrid.Columns.Add("Label", "Sürüm");
            _drawingsGrid.Columns.Add("Model", "Model sürümü");
            _drawingsGrid.Columns.Add("Note", "Sürüm notu");
            _drawingsGrid.Columns.Add("User", "Kim");
            _drawingsGrid.Columns.Add("Time", "Tarih");
            _drawingsGrid.Columns.Add("Approval", "Onay");
            _drawingsGrid.Columns["Label"]!.FillWeight = 60;
            _drawingsGrid.Columns["Label"]!.DefaultCellStyle.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            _drawingsGrid.Columns["Label"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _drawingsGrid.Columns["Label"]!.HeaderCell.ToolTipText = "9.1 = modelin v9'u için resmin 1. sürümü. Parantezde resmin kendi sürümü.";
            _drawingsGrid.Columns["Model"]!.FillWeight = 80;
            _drawingsGrid.Columns["Model"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _drawingsGrid.Columns["Note"]!.FillWeight = 220;
            _drawingsGrid.Columns["Note"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _drawingsGrid.Columns["User"]!.FillWeight = 80;
            _drawingsGrid.Columns["Time"]!.FillWeight = 75;
            _drawingsGrid.Columns["Time"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _drawingsGrid.Columns["Approval"]!.FillWeight = 100;
            _drawingsGrid.Columns["Approval"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _drawingsGrid.SelectionChanged += (_, __) => UpdateDrawingButtons();
            _drawingsGrid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0) await OpenSelectedDrawingVersionAsync(); };
            _drawingsGrid.CellPainting += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || _drawingsGrid.Columns[e.ColumnIndex].Name != "Graph" || e.Graphics == null)
                    return;
                e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
                if (_drawingsGrid.Rows[e.RowIndex].Tag is VersionRow v && v.Graph != null)
                    VersionGraphPainter.Paint(e.Graphics, e.CellBounds, v.Graph, v.IsCurrent, v.ApprovalText != null,
                        LogicalToDeviceUnits(16), DeviceDpi / 96f);
                e.Handled = true;
            };

            _tabDrawings = new TabPage("Teknik Resimler") { Padding = new Padding(10, 4, 10, 4) };
            _tabDrawings.Controls.Add(_drawingsGrid);
            _tabDrawings.Controls.Add(_drawingsBanner);
            _tabDrawings.Controls.Add(bar);
            _tabDrawings.Controls.Add(_drawingsStatus);
            return _tabDrawings;
        }

        private VaultFile? SelectedDrawing() =>
            _drawingPicker.SelectedItem is DrawingChoice c ? _runtime.Db.GetByFileId(c.Link.DrawingFileId) ?? _runtime.Db.GetByRelativePath(c.Link.DrawingPath) : null;

        private sealed class DrawingChoice
        {
            public DrawingChoice(DrawingLink link, string text) { Link = link; Text = text; }
            public DrawingLink Link { get; }
            public string Text { get; }
            public override string ToString() => Text;
        }

        private void UpdateDrawingButtons()
        {
            bool has = SelectedDrawing() != null;
            _btnDrwPreview.Enabled = _btnDrwOpen.Enabled = _btnDrwDetails.Enabled = has;
            _btnDrwOpenVersion.Enabled = has && _drawingsGrid.SelectedRows.Count == 1 &&
                                         _drawingsGrid.SelectedRows[0].Tag is VersionRow v && v.HasArchive;
        }

        /// <summary>Dosya değişince: resim listesi, sekme başlığı ve seçici güncellenir.</summary>
        private void UpdateDrawingsTab(VaultFile f)
        {
            _drawingLinks = string.IsNullOrEmpty(f.FileId) || _runtime.ReferenceIndex == null || DrawingCatalog.IsDrawing(f.RelativePath)
                ? new List<DrawingLink>()
                : DrawingCatalog.BuildMap(_runtime.ReferenceIndex).TryGetValue(f.FileId, out var l)
                    ? l.OrderBy(x => x.DrawingPath, StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<DrawingLink>();

            bool stale = _drawingLinks.Any(x => x.IsOutdated(f.Version));
            _tabDrawings.Text = DrawingCatalog.IsDrawing(f.RelativePath) ? "Teknik Resim"
                : _drawingLinks.Count == 0 ? "Teknik Resimler"
                : stale ? $"⚠ Teknik Resimler ({_drawingLinks.Count})" : $"Teknik Resimler ({_drawingLinks.Count})";

            var previous = (_drawingPicker.SelectedItem as DrawingChoice)?.Link.DrawingFileId;
            _drawingPicker.BeginUpdate();
            _drawingPicker.Items.Clear();
            foreach (var link in _drawingLinks)
            {
                _drawingPicker.Items.Add(new DrawingChoice(link,
                    Path.GetFileName(link.DrawingPath) + (link.IsOutdated(f.Version) ? "  ⚠" : string.Empty)));
            }
            _drawingPicker.EndUpdate();
            _drawingPicker.Visible = _drawingLinks.Count > 0;
            _drawingPicker.Enabled = _drawingLinks.Count > 1;
            int keep = _drawingLinks.FindIndex(x => x.DrawingFileId == previous);
            if (_drawingLinks.Count > 0)
                _drawingPicker.SelectedIndex = keep >= 0 ? keep : 0; // SelectedIndexChanged yüklemeyi tetikler
            _drawingsLoadedKey = null;
            UpdateDrawingButtons();
        }

        private async Task EnsureDrawingsLoadedAsync()
        {
            var model = _file;
            if (model == null || _tabs.SelectedTab != _tabDrawings)
                return;
            var drawing = SelectedDrawing();
            var key = $"{model.FileId}|{model.Version}|{drawing?.FileId}|{drawing?.Version}";
            if (key == _drawingsLoadedKey)
                return;
            _drawingsLoadedKey = key;
            int request = ++_drawingsRequest;
            ClearDrawingsGrid();

            if (drawing == null)
            {
                _drawingsBanner.Visible = false;
                _drawingsStatus.Text = DrawingCatalog.IsDrawing(model.RelativePath)
                    ? DescribeShownModels(model)
                    : $"{Path.GetFileName(model.RelativePath)} için teknik resim yok. Resmi alt takımın Drawings klasörüne, dosyayla " +
                      $"aynı adla (ör. {Path.GetFileNameWithoutExtension(model.RelativePath)}.SLDDRW) kaydedip SOLIDWORKS görev " +
                      "panelinden check-in yapın.";
                return;
            }

            var link = ((DrawingChoice)_drawingPicker.SelectedItem!).Link;
            SetDrawingsBanner(model, drawing, link);
            _drawingsStatus.Text = "⏳ Resmin sürümleri yükleniyor…";

            List<VersionRow> rows;
            List<(int DrawingVersion, int ModelVersion, string Label)> timeline;
            try
            {
                rows = await FileVersions.LoadAsync(_runtime, drawing, CancellationToken.None);
                timeline = _runtime.Remote == null
                    ? new List<(int, int, string)>()
                    : await DrawingCatalog.TimelineAsync(_runtime.Remote, drawing.FileId, rows.Select(r => r.Version), model.FileId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (request != _drawingsRequest || IsDisposed)
                    return;
                PdmLog.Warn($"Resmin sürümleri yüklenemedi: {drawing.RelativePath}", ex);
                _drawingsStatus.Text = "Resmin sürümleri yüklenemedi: " + ex.Message;
                _drawingsLoadedKey = null;
                return;
            }
            if (request != _drawingsRequest || IsDisposed)
                return;

            var byVersion = timeline.ToDictionary(t => t.DrawingVersion);
            int laneCount = rows.Select(r => r.Graph?.LaneCount ?? 1).DefaultIfEmpty(1).Max();
            _drawingsGrid.Columns["Graph"]!.Width = VersionGraphPainter.ColumnWidth(laneCount, LogicalToDeviceUnits(16));
            var modelName = Path.GetFileName(model.RelativePath);

            int group = 0, lastModel = int.MinValue;
            foreach (var v in rows) // en yeni üstte
            {
                byVersion.TryGetValue(v.Version, out var t);
                if (t.ModelVersion != lastModel)
                {
                    if (lastModel != int.MinValue)
                        group++;
                    lastModel = t.ModelVersion;
                }
                var label = string.IsNullOrEmpty(t.Label) ? $"v{v.Version}" : t.Label;
                int idx = _drawingsGrid.Rows.Add(
                    string.Empty,
                    null,
                    label == $"v{v.Version}" ? label : $"{label}\n(v{v.Version})",
                    t.ModelVersion > 0 ? $"{modelName}\nv{t.ModelVersion}" : "bilinmiyor",
                    string.IsNullOrWhiteSpace(v.Note) ? "—" : v.Note,
                    v.User,
                    v.LocalTime.ToString("dd.MM.yyyy\nHH:mm", CultureInfo.CurrentCulture),
                    v.ApprovalText ?? string.Empty);
                var row = _drawingsGrid.Rows[idx];
                row.Tag = v;
                row.Height = LogicalToDeviceUnits(72);
                row.DefaultCellStyle.BackColor = v.ApprovalText != null ? Color.FromArgb(228, 240, 255) : GroupTints[group % GroupTints.Length];
                if (t.ModelVersion > 0 && t.ModelVersion < model.Version)
                    row.Cells["Model"].Style.ForeColor = Color.FromArgb(160, 100, 20);
                if (v.Graph != null && !v.Graph.IsMainLine)
                    row.DefaultCellStyle.ForeColor = Color.FromArgb(130, 130, 130);
            }
            _drawingsGrid.ClearSelection();
            _drawingsStatus.Text = rows.Count == 0
                ? "Resmin kayıtlı sürümü yok."
                : $"{rows.Count} resim sürümü. Aynı model sürümüyle yapılanlar aynı renk tonunda. Çift tık: o sürümü aç (salt-okunur).";
            UpdateDrawingButtons();

            int px = LogicalToDeviceUnits(90);
            foreach (DataGridViewRow r in _drawingsGrid.Rows)
            {
                if (request != _drawingsRequest || IsDisposed)
                    return;
                if (!(r.Tag is VersionRow v))
                    continue;
                Bitmap? img = null;
                try
                {
                    img = await FileVersions.GetThumbnailAsync(_runtime, drawing, v, px, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Debug($"Resim sürüm önizlemesi alınamadı ({drawing.RelativePath} v{v.Version}): {ex.Message}");
                }
                if (request != _drawingsRequest || IsDisposed || r.DataGridView == null)
                {
                    img?.Dispose();
                    return;
                }
                r.Cells["Thumb"].Value = img;
            }
        }

        private void SetDrawingsBanner(VaultFile model, VaultFile drawing, DrawingLink link)
        {
            _drawingsBanner.Visible = true;
            if (link.RecordedModelVersion <= 0)
            {
                _drawingsBanner.Text = $"{Path.GetFileName(drawing.RelativePath)}: modelin hangi sürümünü gösterdiği bilinmiyor " +
                                       "(resim SOLIDWORKS görev panelinden check-in yapılınca belli olur).";
                _drawingsBanner.BackColor = Color.FromArgb(240, 240, 240);
                _drawingsBanner.ForeColor = Color.FromArgb(80, 80, 80);
            }
            else if (link.IsOutdated(model.Version))
            {
                _drawingsBanner.Text = $"⚠ Güncel değil: resim {Path.GetFileName(model.RelativePath)} v{link.RecordedModelVersion}'i " +
                                       $"gösteriyor, model v{model.Version}. Resim güncellenmeli.";
                _drawingsBanner.BackColor = Color.FromArgb(255, 226, 190);
                _drawingsBanner.ForeColor = Color.FromArgb(140, 70, 0);
            }
            else
            {
                _drawingsBanner.Text = $"✔ Güncel: resim modelin son sürümünü (v{model.Version}) gösteriyor.";
                _drawingsBanner.BackColor = Color.FromArgb(225, 245, 228);
                _drawingsBanner.ForeColor = Color.FromArgb(30, 110, 45);
            }
        }

        /// <summary>Resmin kendi detaylarında: hangi modelleri gösterdiği.</summary>
        private string DescribeShownModels(VaultFile drawing)
        {
            var index = _runtime.ReferenceIndex;
            var m = index?.GetManifest(drawing.FileId);
            if (index == null || m == null)
                return "Bu bir teknik resim. Gösterdiği model, resim SOLIDWORKS görev panelinden check-in yapılınca görünür.";
            var models = DrawingCatalog.DirectModels(m, id => index.GetChildren(id));
            return models.Count == 0
                ? "Bu bir teknik resim; gösterdiği model kayıtlı değil."
                : "Bu bir teknik resim. Gösterdiği model: " + string.Join(", ", models.Select(x => $"{Path.GetFileName(x.RelativePath)} (v{x.Version})")) +
                  ". Modelin Detaylar → Teknik Resimler sekmesinde zaman çizelgesi görünür.";
        }

        private void ClearDrawingsGrid()
        {
            foreach (DataGridViewRow r in _drawingsGrid.Rows)
            {
                if (r.Cells["Thumb"].Value is Image img)
                {
                    r.Cells["Thumb"].Value = null;
                    img.Dispose();
                }
            }
            _drawingsGrid.Rows.Clear();
        }

        private void ShowDrawingPreview(VaultFile d)
        {
            var full = Path.Combine(_runtime.ClientSettings.LocalVaultPath, d.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            PreviewViewerForm.ShowFor(this, full, Path.GetFileName(d.RelativePath), () => _openInSolidWorks(d));
        }

        private async Task OpenSelectedDrawingVersionAsync()
        {
            var d = SelectedDrawing();
            if (d == null || _drawingsGrid.SelectedRows.Count != 1 || !(_drawingsGrid.SelectedRows[0].Tag is VersionRow v))
                return;
            if (!v.HasArchive)
            {
                MessageBox.Show(UiOwner.Of(this), $"Resmin v{v.Version} sürümünün Drive'da kopyası yok; açılamaz.", "PDM Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _drawingsStatus.Text = $"⏳ Resmin v{v.Version} sürümü indiriliyor…";
            try
            {
                var path = await FileVersions.PrepareOpenAsync(_runtime, d, v, CancellationToken.None);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                _drawingsStatus.Text = $"✔ Resmin v{v.Version} sürümü açılıyor (salt-okunur). Resim modelin güncel halini gösterebilir.";
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Resmin geçmiş sürümü açılamadı: {d.RelativePath} v{v.Version}", ex);
                _drawingsStatus.Text = string.Empty;
                MessageBox.Show(UiOwner.Of(this), $"v{v.Version} açılamadı:\n\n{ex.Message}", "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}

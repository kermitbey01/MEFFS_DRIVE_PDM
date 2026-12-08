using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Kasa Gezgini'nde sağ tık → "Detaylar": dosyanın bilgileri, montajda kullanılan dosyalar ve dosyanın kullanıldığı
    /// montajlar. Listedeki bir dosyaya çift tıklamak o dosyanın detaylarına geçer (← Geri ile dönülür).
    /// Tek pencere kullanılır; Gezgin açıkken yeni bir dosya için tekrar "Detaylar" denirse aynı pencere güncellenir.
    /// </summary>
    internal sealed partial class FileDetailsForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly Action<string> _showInMainGrid;
        private readonly Action<VaultFile> _openInSolidWorks;
        private readonly Stack<string> _back = new Stack<string>();

        private readonly PictureBox _thumb;
        private readonly EllipsisLabel _title;
        private readonly EllipsisLabel _info;
        private readonly EllipsisLabel _need;
        private readonly EllipsisLabel _outdated;
        private readonly Button _btnBack;
        private readonly SplitContainer _split;
        private readonly Label _childrenHeader;
        private readonly Label _parentsHeader;
        private readonly DataGridView _childrenGrid;
        private readonly DataGridView _parentsGrid;

        private VaultFile? _file;
        private int _thumbRequest;
        private ReferenceIndex? _subscribedIndex;

        // ── Sürümler sekmesi ──
        private readonly TabControl _tabs;
        private readonly TabPage _tabVersions;
        private readonly DataGridView _versionsGrid;
        private readonly Label _versionsStatus;
        private readonly Button _btnOpenVersion;
        private string? _versionsLoadedKey;      // "fileId|sürüm": aynı dosya/sürüm için tekrar yükleme
        private int _versionsRequest;            // dosya değişince eski yükleme sonuçları atılır
        private int _highlightAfterVersion;      // montajdaki turuncu satırdan gelindiyse: bu sürümden yeniler vurgulanır

        public FileDetailsForm(AgentRuntime runtime, Action<string> showInMainGrid, Action<VaultFile> openInSolidWorks)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _showInMainGrid = showInMainGrid;
            _openInSolidWorks = openInSolidWorks;

            Text = "Dosya Detayları";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(860, 640);
            MinimumSize = new Size(560, 420);
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            HoverTips.Install(this);

            // ── Üst düğmeler ─────────────────────────────────────────────
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(8, 6, 8, 0),
                BackColor = Color.FromArgb(242, 245, 250)
            };
            Button MakeButton(string text, EventHandler onClick)
            {
                var b = new Button { Text = text, AutoSize = true, Height = 28, Margin = new Padding(0, 0, 6, 0) };
                b.Click += onClick;
                buttons.Controls.Add(b);
                return b;
            }
            _btnBack = MakeButton("← Geri", (_, __) => GoBack());
            MakeButton("Tabloda göster", (_, __) => { if (_file != null) _showInMainGrid(_file.RelativePath); });
            MakeButton("SOLIDWORKS'te aç", (_, __) => { if (_file != null) _openInSolidWorks(_file); });

            // ── Başlık: önizleme + bilgiler ──────────────────────────────
            var header = new Panel { Dock = DockStyle.Top, Height = 236, Padding = new Padding(10, 10, 10, 6) };
            _thumb = new PictureBox
            {
                Dock = DockStyle.Left,
                Width = 156,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Cursor = Cursors.Hand
            };
            HoverTips.SetStatic(_thumb, "Tıkla: büyük göster");
            _thumb.Click += (_, __) =>
            {
                var f = _file;
                if (f == null)
                    return;
                var full = Path.Combine(_runtime.ClientSettings.LocalVaultPath, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                PreviewViewerForm.ShowFor(this, full, Path.GetFileName(f.RelativePath), () => _openInSolidWorks(f));
            };
            var infoPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 0, 0, 0) };
            _title = new EllipsisLabel
            {
                Dock = DockStyle.Top,
                Height = 30,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _info = new EllipsisLabel { Dock = DockStyle.Fill, ForeColor = Color.FromArgb(55, 55, 55) };
            infoPanel.Controls.Add(_info);
            infoPanel.Controls.Add(CreatePhysicalLabel()); // malzeme, ağırlık, ölçüler (parça)
            infoPanel.Controls.Add(CreateDescriptionLabel()); // başlığın hemen altında (önce eklenen sonra yerleşir)
            infoPanel.Controls.Add(_title);
            header.Controls.Add(infoPanel);
            header.Controls.Add(_thumb);

            // ── Listeler ─────────────────────────────────────────────────
            _childrenHeader = SectionHeader();
            _parentsHeader = SectionHeader();
            _childrenGrid = UsageGrid("Adet",
                "Bu montajda kaç tane kullanıldığı (alt montajların içindekiler dahil, bastırılmışlar hariç).\n" +
                "—: bilinmiyor, montajı SOLIDWORKS'te açıkken check-in yapınca dolar.");
            _parentsGrid = UsageGrid("İçindeki adet",
                "Bu dosyanın o montajda kaç tane kullanıldığı.\n" +
                "—: bilinmiyor, o montajı SOLIDWORKS'te açıkken check-in yapınca dolar.");

            _split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Padding = new Padding(10, 0, 10, 0) };
            _split.Panel1.Controls.Add(_childrenGrid);
            _split.Panel1.Controls.Add(_childrenHeader);
            _split.Panel2.Controls.Add(_parentsGrid);
            _split.Panel2.Controls.Add(_parentsHeader);

            var hint = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 24,
                Padding = new Padding(10, 0, 10, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(110, 110, 110),
                Text = "Kullanım: çift tıkla → o dosyanın detaylarına git.   Sürümler: çift tıkla → o sürümü aç.   ← Geri: önceki dosya."
            };

            // Parçadan toplam kaç adet gerektiği (en üst montajlara göre); kullanılmıyorsa gizli.
            _need = new EllipsisLabel
            {
                Dock = DockStyle.Top,
                Height = 32,
                Padding = new Padding(12, 0, 12, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                BackColor = Color.FromArgb(255, 246, 214),
                ForeColor = Color.FromArgb(90, 60, 0),
                Visible = false
            };

            // Montajın içindeki dosyalar son check-in'den sonra değiştiyse turuncu uyarı.
            _outdated = new EllipsisLabel
            {
                Dock = DockStyle.Top,
                Padding = new Padding(12, 6, 12, 6),
                Font = new Font("Segoe UI", 9.5F),
                BackColor = VaultExplorerForm.OutdatedBack,
                ForeColor = Color.FromArgb(90, 40, 0),
                Visible = false
            };

            // ── Sürümler sekmesi: her check-in'in notu, önizlemesi; seçili sürüm açılabilir ──
            var versionsBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(0, 4, 0, 0) };
            _btnOpenVersion = new Button { Text = "Seçili sürümü aç", AutoSize = true, Height = 28, Enabled = false };
            _btnOpenVersion.Click += async (_, __) => await OpenSelectedVersionAsync();
            _versionsStatus = new Label { AutoSize = true, Margin = new Padding(10, 8, 0, 0), ForeColor = Color.FromArgb(90, 90, 90) };
            _btnContinue = new Button { Text = "↩ Bu sürümden devam et…", AutoSize = true, Height = 28, Enabled = false };
            _btnContinue.Click += async (_, __) => await ContinueFromSelectedAsync();
            _btnFork = new Button { Text = "⑂ Bu sürümden yeni dosya…", AutoSize = true, Height = 28, Enabled = false };
            _btnFork.Click += async (_, __) => await ForkFromSelectedAsync();
            versionsBar.Controls.Add(_btnOpenVersion);
            versionsBar.Controls.Add(_btnContinue);
            versionsBar.Controls.Add(_btnFork);
            versionsBar.Controls.Add(_versionsStatus);
            _versionsGrid = VersionsGrid();
            _tabVersions = new TabPage("Sürümler") { Padding = new Padding(10, 4, 10, 4) };
            _tabVersions.Controls.Add(_versionsGrid);
            _tabVersions.Controls.Add(versionsBar);

            var tabUsage = new TabPage("Kullanım");
            tabUsage.Controls.Add(_split);
            _tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 4) };
            _tabs.TabPages.Add(tabUsage);
            _tabs.TabPages.Add(_tabVersions);
            _tabs.TabPages.Add(BuildDrawingsTab());
            _tabs.TabPages.Add(BuildNotesTab());
            BuildStructureTab(); // montajlarda UpdateStructureTab ekler
            _tabs.SelectedIndexChanged += (_, __) =>
            {
                if (_tabs.SelectedTab == _tabStructure)
                    EnsureStructureLoaded();
                else if (_tabs.SelectedTab == _tabVersions)
                    _ = EnsureVersionsLoadedAsync();
                else if (_tabs.SelectedTab == _tabNotes)
                    _ = EnsureNotesLoadedAsync();
                else if (_tabs.SelectedTab == _tabDrawings)
                    _ = EnsureDrawingsLoadedAsync();
            };

            Controls.Add(_tabs);
            Controls.Add(hint);
            Controls.Add(_need);
            Controls.Add(_outdated);
            Controls.Add(header);
            Controls.Add(buttons);

            KeyPreview = true;
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; }
                else if (e.KeyCode == Keys.Back || (e.Alt && e.KeyCode == Keys.Left)) { GoBack(); e.Handled = true; }
            };

            _runtime.SyncCompleted += OnSyncCompleted;
            FormClosed += (_, __) =>
            {
                _runtime.SyncCompleted -= OnSyncCompleted;
                if (_subscribedIndex != null)
                    _subscribedIndex.Changed -= OnDataChanged;
                var img = _thumb.Image;
                _thumb.Image = null;
                img?.Dispose();
                ClearVersionsGrid();
            };
            Shown += (_, __) => _split.SplitterDistance = Math.Max(80, _split.Height / 2);
        }

        /// <summary>
        /// Dosyanın detaylarını göster. push=true: önceki dosya "Geri" yığınına eklenir.
        /// highlightAfterVersion &gt; 0: montajdaki turuncu (değişmiş) satırdan gelindi; Sürümler sekmesi açılır ve
        /// montajın kullandığı sürümden sonraki sürümler (yani montajı etkileyen değişiklikler) vurgulanır.
        /// </summary>
        public void ShowFile(VaultFile file, bool push = true, int highlightAfterVersion = 0)
        {
            if (push && _file != null && !string.Equals(_file.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase))
                _back.Push(_file.RelativePath);
            _file = file;
            _highlightAfterVersion = highlightAfterVersion;
            _versionsLoadedKey = null;
            _notesLoadedKey = null;
            _drawingsLoadedKey = null;
            _structureLoadedKey = null;
            EnsureSubscribed();
            Render(reloadThumbnail: true);
            if (highlightAfterVersion > 0 && _tabs.SelectedTab != _tabVersions)
                _tabs.SelectedTab = _tabVersions; // SelectedIndexChanged yüklemeyi başlatır
            else if (!string.IsNullOrEmpty(file.RejectedFor) &&
                     string.Equals(file.RejectedFor, _runtime.CurrentUser.Email, StringComparison.OrdinalIgnoreCase) &&
                     _tabs.SelectedTab != _tabNotes)
                _tabs.SelectedTab = _tabNotes; // Size dönen dosya: notu hemen görün
        }

        private void GoBack()
        {
            while (_back.Count > 0)
            {
                var vf = _runtime.Db.GetByRelativePath(_back.Pop());
                if (vf != null)
                {
                    ShowFile(vf, push: false);
                    return;
                }
            }
        }

        private void EnsureSubscribed()
        {
            var index = _runtime.ReferenceIndex;
            if (ReferenceEquals(index, _subscribedIndex))
                return;
            if (_subscribedIndex != null)
                _subscribedIndex.Changed -= OnDataChanged;
            _subscribedIndex = index;
            if (index != null)
                index.Changed += OnDataChanged;
        }

        private void OnSyncCompleted(object? sender, Core.Sync.SyncSummary e) => OnDataChanged(sender, EventArgs.Empty);

        /// <summary>Senkron ya da referans dizini değişti: aynı dosyayı veritabanından tazeleyip yeniden çiz.</summary>
        private void OnDataChanged(object? sender, EventArgs e)
        {
            if (!IsHandleCreated || IsDisposed)
                return;
            BeginInvoke(new Action(() =>
            {
                if (_file == null)
                    return;
                var fresh = (!string.IsNullOrEmpty(_file.FileId) ? _runtime.Db.GetByFileId(_file.FileId) : null)
                            ?? _runtime.Db.GetByRelativePath(_file.RelativePath);
                if (fresh != null)
                    _file = fresh;
                Render(reloadThumbnail: false);
            }));
        }

        private void Render(bool reloadThumbnail)
        {
            var f = _file;
            // Açıklama düzenleme vb. await'ten dönülürken pencere kapanmış olabilir: kapanan formun tabloları
            // sütunsuz kalır ve satır eklemek InvalidOperationException fırlatıyordu.
            if (f == null || IsDisposed || Disposing)
                return;

            _btnBack.Enabled = _back.Count > 0;
            Text = $"Dosya Detayları — {Path.GetFileName(f.RelativePath)}";
            _title.Text = Path.GetFileName(f.RelativePath);

            var me = _runtime.CurrentUser.Email;
            var lockText = f.IsLocked
                ? (f.IsLockedBy(me) ? "Sende" : f.LockOwnerDisplayName)
                : "—";
            var approved = string.IsNullOrEmpty(f.ApprovedBy)
                ? "—"
                : f.ApprovedBy + (f.ApprovedAtUtc.HasValue
                    ? " (" + f.ApprovedAtUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture) + ")"
                    : string.Empty);
            _info.Text =
                $"{FileUsageQuery.KindText(f.RelativePath)}  ·  {Path.GetDirectoryName(f.RelativePath.Replace('/', '\\'))}\n" +
                $"Durum: {f.State.ToDisplayText()}     Rev {f.Revision} · {(f.Version > 0 ? "v" + f.Version : "Yeni")}\n" +
                $"Kilitleyen: {lockText}\n" +
                $"Son check-in: {(string.IsNullOrEmpty(f.LastCheckInBy) ? "—" : f.LastCheckInBy)}\n" +
                $"Onaylayan: {approved}\n" +
                $"Yol: {f.RelativePath}";

            var byFileId = _runtime.Db.GetAllFiles()
                .Where(x => !string.IsNullOrEmpty(x.FileId))
                .GroupBy(x => x.FileId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var outdated = FileUsageQuery.Outdated(_runtime, byFileId);
            if (!string.IsNullOrEmpty(f.FileId) && outdated.TryGetValue(f.FileId, out var changed))
            {
                _outdated.Text = FileUsageQuery.DescribeOutdated(changed, byFileId);
                _outdated.Height = Math.Min(140, 14 + 18 * _outdated.Text.Split('\n').Length);
                _outdated.Visible = true;
            }
            else
            {
                _outdated.Visible = false;
            }

            bool hasChildren = FileUsageQuery.HasChildren(f.RelativePath);
            _split.Panel1Collapsed = !hasChildren;
            if (hasChildren)
            {
                var children = FileUsageQuery.Children(_runtime, f);
                var title = FileUsageQuery.IsDrawing(f.RelativePath) ? "Resimde kullanılanlar" : "Bu montajda kullanılanlar";
                _childrenHeader.Text = children.Count == 0 && !string.IsNullOrEmpty(f.FileId)
                    ? $"{title} (0) — liste yok: montajı SOLIDWORKS'ten check-in yapınca oluşur"
                    : $"{title} ({children.Count})";
                Fill(_childrenGrid, children, outdated, byFileId);
            }

            var parents = FileUsageQuery.Parents(_runtime, f);
            _parentsHeader.Text = parents.Count == 0
                ? "Kullanıldığı montajlar (0) — hiçbir montajda kullanılmıyor"
                : $"Kullanıldığı montajlar ({parents.Count})";
            Fill(_parentsGrid, parents, outdated, byFileId);

            var need = FileUsageQuery.TotalRequired(_runtime, parents);
            _need.Visible = need != null;
            _need.Text = need == null ? string.Empty : "Toplam ihtiyaç: " + need.Describe();

            if (string.IsNullOrEmpty(f.FileId))
            {
                _childrenHeader.Text = _parentsHeader.Text = "Kullanım bilgisi ilk check-in'den sonra görünür";
            }

            if (reloadThumbnail)
                _ = LoadThumbnailAsync(f);
            if (reloadThumbnail)
                _ = LoadPhysicalAsync(f);

            UpdateDescription(f);
            UpdateStructureTab(f);
            if (_tabs.SelectedTab == _tabStructure)
                EnsureStructureLoaded();

            _tabVersions.Text = f.Version > 0 ? $"Sürümler ({f.Version})" : "Sürümler";
            UpdateDrawingsTab(f);
            if (_tabs.SelectedTab == _tabDrawings)
                _ = EnsureDrawingsLoadedAsync();
            if (_tabs.SelectedTab == _tabVersions)
                _ = EnsureVersionsLoadedAsync();
            UpdateNotesTabTitle();
            if (_tabs.SelectedTab == _tabNotes)
                _ = EnsureNotesLoadedAsync();
        }

        // ───────────────────────── Sürümler ─────────────────────────

        private DataGridView VersionsGrid()
        {
            var grid = new DataGridView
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
            var thumbCol = new DataGridViewImageColumn
            {
                Name = "Thumb",
                HeaderText = "Önizleme",
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 96,
                Resizable = DataGridViewTriState.False
            };
            thumbCol.DefaultCellStyle.NullValue = null;
            thumbCol.DefaultCellStyle.Padding = new Padding(3);
            // Git benzeri sürüm grafiği (en solda; çizimi VersionGraphPainter yapar).
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Graph",
                HeaderText = string.Empty,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 40,
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
            grid.Columns.Add(thumbCol);
            grid.Columns.Add("Ver", "Sürüm");
            grid.Columns.Add("Note", "Sürüm notu");
            grid.Columns.Add("User", "Kim");
            grid.Columns.Add("Time", "Tarih");
            grid.Columns.Add("Approval", "Onay");
            grid.Columns["Ver"]!.FillWeight = 70;
            grid.Columns["Ver"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            grid.Columns["Time"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            grid.Columns["Note"]!.FillWeight = 260;
            grid.Columns["Note"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            grid.Columns["User"]!.FillWeight = 90;
            grid.Columns["Time"]!.FillWeight = 85;
            grid.Columns["Approval"]!.FillWeight = 120;
            grid.Columns["Approval"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;

            grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0) await OpenSelectedVersionAsync(); };
            grid.SelectionChanged += (_, __) => UpdateVersionButtons();
            SetupVersionGraphAndMenu(grid);
            grid.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    await OpenSelectedVersionAsync();
                }
            };
            return grid;
        }

        private void ClearVersionsGrid()
        {
            foreach (DataGridViewRow r in _versionsGrid.Rows)
            {
                if (r.Cells["Thumb"].Value is Image img)
                {
                    r.Cells["Thumb"].Value = null;
                    img.Dispose();
                }
            }
            _versionsGrid.Rows.Clear();
        }

        /// <summary>Sürüm listesini (gerekirse) Drive'daki geçmişten yükler, sonra önizlemeleri sırayla getirir.</summary>
        private async Task EnsureVersionsLoadedAsync()
        {
            var f = _file;
            if (f == null)
                return;
            var key = $"{f.FileId}|{f.Version}";
            if (key == _versionsLoadedKey)
                return;
            _versionsLoadedKey = key;
            int request = ++_versionsRequest;

            ClearVersionsGrid();
            _btnOpenVersion.Enabled = false;
            if (string.IsNullOrEmpty(f.FileId))
            {
                _versionsStatus.Text = "Bu dosya henüz check-in edilmemiş; sürüm yok.";
                return;
            }

            _versionsStatus.Text = "⏳ Sürüm geçmişi yükleniyor…";
            List<VersionRow> rows;
            try
            {
                rows = await FileVersions.LoadAsync(_runtime, f, System.Threading.CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (request != _versionsRequest || IsDisposed)
                    return;
                PdmLog.Warn($"Sürüm geçmişi yüklenemedi: {f.RelativePath}", ex);
                _versionsStatus.Text = "Sürüm geçmişi yüklenemedi: " + ex.Message;
                _versionsLoadedKey = null; // sonra tekrar denensin
                return;
            }
            if (request != _versionsRequest || IsDisposed)
                return;

            int laneCount = rows.Select(r => r.Graph?.LaneCount ?? 1).DefaultIfEmpty(1).Max();
            _versionsGrid.Columns["Graph"]!.Width = VersionGraphPainter.ColumnWidth(laneCount, LogicalToDeviceUnits(16));

            foreach (var v in rows)
            {
                bool affectsParent = _highlightAfterVersion > 0 && v.Version > _highlightAfterVersion;
                var note = string.IsNullOrWhiteSpace(v.Note) ? "—" : v.Note;
                var link = v.LinkText;
                int idx = _versionsGrid.Rows.Add(
                    string.Empty,
                    null,
                    $"v{v.Version} · Rev {v.Revision}" + (v.IsCurrent ? "\n(güncel)" : string.Empty),
                    link.Length > 0 ? link + "\n" + note : note,
                    v.User,
                    v.LocalTime.ToString("dd.MM.yyyy\nHH:mm", CultureInfo.CurrentCulture),
                    v.ApprovalText ?? string.Empty);
                var row = _versionsGrid.Rows[idx];
                row.Tag = v;
                row.Height = LogicalToDeviceUnits(78);
                if (link.Length > 0)
                {
                    // Dal açıklaması uzun olabilir: satır sığmazsa uzasın.
                    row.Height = Math.Max(row.Height, row.GetPreferredHeight(idx, DataGridViewAutoSizeRowMode.AllCells, true));
                }
                if (affectsParent)
                {
                    row.DefaultCellStyle.BackColor = VaultExplorerForm.OutdatedBack;
                    row.DefaultCellStyle.SelectionBackColor = VaultExplorerForm.OutdatedSelectedBack;
                    row.DefaultCellStyle.SelectionForeColor = Color.Black;
                }
                else if (v.ApprovalText != null)
                {
                    row.DefaultCellStyle.BackColor = Color.FromArgb(228, 240, 255);
                }
                if (v.Graph != null && !v.Graph.IsMainLine)
                {
                    // Terk edilmiş dal: bugünkü sürümün atası değil.
                    row.DefaultCellStyle.ForeColor = Color.FromArgb(130, 130, 130);
                    row.Cells["Ver"].ToolTipText = "Bu sürüm bugünkü sürümün atası değil (terk edilmiş dal). " +
                                                   "\"Bu sürümden devam et\" ile tekrar ana hatta alınabilir.";
                }
                if (!v.HasArchive)
                    row.Cells["Ver"].ToolTipText = "Bu sürümün Drive'da kopyası yok; açılamaz.";
            }
            _versionsGrid.ClearSelection();

            _versionsStatus.Text = rows.Count == 0
                ? "Kayıtlı sürüm yok."
                : _highlightAfterVersion > 0
                    ? $"{rows.Count} sürüm. Turuncu: montajın kullandığı v{_highlightAfterVersion}'ten sonraki değişiklikler."
                    : $"{rows.Count} sürüm. Çift tıkla: o sürümü SOLIDWORKS'te aç (salt-okunur).";

            // Önizlemeler: en yeniden eskiye, sırayla (her biri sürüm kopyasının indirilmesini gerektirebilir; sonra önbellekten gelir).
            int px = LogicalToDeviceUnits(90);
            foreach (DataGridViewRow r in _versionsGrid.Rows)
            {
                if (request != _versionsRequest || IsDisposed)
                    return;
                if (!(r.Tag is VersionRow v))
                    continue;
                Bitmap? thumb = null;
                try
                {
                    thumb = await FileVersions.GetThumbnailAsync(_runtime, f, v, px, System.Threading.CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Debug($"Sürüm önizlemesi alınamadı ({f.RelativePath} v{v.Version}): {ex.Message}");
                }
                if (request != _versionsRequest || IsDisposed || r.DataGridView == null)
                {
                    thumb?.Dispose();
                    return;
                }
                r.Cells["Thumb"].Value = thumb;
            }
        }

        /// <summary>Seçili sürümü indirip SOLIDWORKS'te açar (montajlar o tarihteki alt parçalarıyla).</summary>
        private async Task OpenSelectedVersionAsync()
        {
            var f = _file;
            if (f == null || _versionsGrid.SelectedRows.Count != 1 || !(_versionsGrid.SelectedRows[0].Tag is VersionRow v))
                return;
            if (!v.HasArchive)
            {
                MessageBox.Show(UiOwner.Of(this), $"v{v.Version} sürümünün Drive'da kopyası yok; açılamaz.", "PDM Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (FileUsageQuery.HasChildren(f.RelativePath))
            {
                var ok = MessageBox.Show(UiOwner.Of(this),
                    $"{Path.GetFileName(f.RelativePath)} v{v.Version}, o tarihteki alt parçalarıyla birlikte ayrı bir klasöre indirilip açılacak (salt-okunur).\n\n" +
                    "SOLIDWORKS aynı adlı dosyalardan yalnızca birini açabilir: bu montajın ya da parçalarının güncel hali " +
                    "SOLIDWORKS'te açıksa önce kapatın, yoksa güncel hali gösterilir.\n\nDevam edilsin mi?",
                    "PDM Bridge — Geçmiş Sürümü Aç", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (ok != DialogResult.OK)
                    return;
            }

            _btnOpenVersion.Enabled = false;
            _versionsStatus.Text = $"⏳ v{v.Version} indiriliyor…";
            try
            {
                var path = await FileVersions.PrepareOpenAsync(_runtime, f, v, System.Threading.CancellationToken.None);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                PdmLog.Info($"Geçmiş sürüm açıldı: {f.RelativePath} v{v.Version} ({path})");
                _versionsStatus.Text = $"✔ v{v.Version} açılıyor (salt-okunur): {path}";
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Geçmiş sürüm açılamadı: {f.RelativePath} v{v.Version}", ex);
                _versionsStatus.Text = string.Empty;
                MessageBox.Show(UiOwner.Of(this), $"v{v.Version} açılamadı:\n\n{ex.Message}", "PDM Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _btnOpenVersion.Enabled = _versionsGrid.SelectedRows.Count == 1;
            }
        }

        /// <summary>
        /// Tabloyu doldurur. Turuncu satır: Children'da "montajın son check-in'inden sonra bu dosya değişti" (Sürüm: v3 → v5),
        /// Parents'ta "o montaj güncellenmeli".
        /// </summary>
        private void Fill(DataGridView grid, List<UsageRef> refs,
            Dictionary<string, List<ReferenceIndex.OutdatedReference>> outdated,
            IReadOnlyDictionary<string, VaultFile> byFileId)
        {
            var me = _runtime.CurrentUser.Email;
            grid.Rows.Clear();
            foreach (var r in refs)
            {
                var vf = r.File;
                bool childChanged = r.ChangedSinceParentCheckIn;
                List<ReferenceIndex.OutdatedReference>? parentChanges = null;
                bool parentOutdated = vf != null && grid == _parentsGrid &&
                                      outdated.TryGetValue(vf.FileId, out parentChanges);
                int idx = grid.Rows.Add(
                    r.FileName,
                    r.QuantityText,
                    FileUsageQuery.KindText(r.RelativePath),
                    r.Folder,
                    vf == null ? "Kasada yok" : vf.State.ToDisplayText(),
                    vf == null ? "—" : "Rev " + vf.Revision,
                    vf == null ? "—" : childChanged ? $"v{r.RecordedVersion} → v{vf.Version}" : (vf.Version > 0 ? "v" + vf.Version : "Yeni"),
                    vf == null || !vf.IsLocked ? "—" : (vf.IsLockedBy(me) ? "Sende" : vf.LockOwnerDisplayName));
                var row = grid.Rows[idx];
                row.Tag = r;
                if (childChanged || parentOutdated)
                {
                    row.DefaultCellStyle.BackColor = VaultExplorerForm.OutdatedBack;
                    row.DefaultCellStyle.SelectionBackColor = VaultExplorerForm.OutdatedSelectedBack;
                    row.DefaultCellStyle.SelectionForeColor = Color.Black;
                    var tip = childChanged
                        ? $"Montajın son check-in'inde v{r.RecordedVersion} kullanılıyordu; şimdi v{vf!.Version} var.\nMontaj güncellenmeli."
                        : FileUsageQuery.DescribeOutdated(parentChanges!, byFileId);
                    foreach (DataGridViewCell cell in row.Cells)
                        cell.ToolTipText = tip;
                }
                else if (vf == null)
                    row.DefaultCellStyle.ForeColor = Color.FromArgb(140, 140, 140);
                else if (vf.IsLockedBy(me))
                    row.DefaultCellStyle.BackColor = Color.FromArgb(225, 245, 225);
                else if (vf.IsLocked)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 235);
                else if (vf.State == WorkflowState.Onaylandi)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(228, 240, 255);
            }
            grid.ClearSelection();
        }

        private void OpenRow(DataGridView grid, int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= grid.RowCount || !(grid.Rows[rowIndex].Tag is UsageRef r))
                return;
            if (r.File == null)
            {
                MessageBox.Show(UiOwner.Of(this), $"{r.RelativePath}\n\nBu dosya kasada kayıtlı değil (silinmiş ya da hiç check-in yapılmamış).",
                    "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // Montajda turuncu (montajdan sonra değişmiş) satırdan gidiliyorsa, değişikliklerin notları görünsün.
            ShowFile(r.File, highlightAfterVersion: grid == _childrenGrid && r.ChangedSinceParentCheckIn ? r.RecordedVersion : 0);
        }

        private async Task LoadThumbnailAsync(VaultFile f)
        {
            int request = ++_thumbRequest;
            var old = _thumb.Image;
            _thumb.Image = null;
            old?.Dispose();

            var full = Path.Combine(_runtime.ClientSettings.LocalVaultPath, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                return;
            try
            {
                using var raw = await ShellThumbnail.GetAsync(full, LogicalToDeviceUnits(256));
                if (raw == null || request != _thumbRequest || IsDisposed)
                    return;
                var small = ShellThumbnail.Shrink(raw, LogicalToDeviceUnits(156));
                if (request != _thumbRequest || IsDisposed)
                {
                    small.Dispose();
                    return;
                }
                _thumb.Image = small;
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Detay önizlemesi alınamadı ({f.RelativePath}): {ex.Message}");
            }
        }

        private static Label SectionHeader() => new Label
        {
            Dock = DockStyle.Top,
            Height = 28,
            TextAlign = ContentAlignment.BottomLeft,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 60, 110)
        };

        private DataGridView UsageGrid(string quantityHeader, string quantityTip)
        {
            var grid = new DataGridView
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
            grid.Columns.Add("Name", "Dosya");
            grid.Columns.Add("Qty", quantityHeader);
            grid.Columns["Qty"]!.FillWeight = 55;
            grid.Columns["Qty"]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.Columns["Qty"]!.DefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            grid.Columns["Qty"]!.HeaderCell.ToolTipText = quantityTip;
            grid.Columns.Add("Kind", "Tür");
            grid.Columns.Add("Folder", "Klasör");
            grid.Columns.Add("State", "Durum");
            grid.Columns.Add("Rev", "Rev");
            grid.Columns.Add("Ver", "Sürüm");
            grid.Columns.Add("Lock", "Kilitleyen");
            grid.Columns["Name"]!.FillWeight = 170;
            grid.Columns["Kind"]!.FillWeight = 55;
            grid.Columns["Folder"]!.FillWeight = 190;
            grid.Columns["State"]!.FillWeight = 80;
            grid.Columns["Rev"]!.FillWeight = 50;
            grid.Columns["Ver"]!.FillWeight = 50;
            grid.Columns["Lock"]!.FillWeight = 90;

            grid.CellDoubleClick += (_, e) => OpenRow(grid, e.RowIndex);
            grid.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && grid.CurrentRow != null)
                {
                    OpenRow(grid, grid.CurrentRow.Index);
                    e.Handled = true;
                }
            };
            return grid;
        }
    }
}

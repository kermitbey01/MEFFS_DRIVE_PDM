using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;
using PdmBridge.Ipc;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    public sealed class VaultExplorerForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly ListBox _subteamList;
        private readonly TextBox _searchBox;
        private readonly DataGridView _grid;
        private readonly Label _statusLabel;
        private List<VaultFile> _displayedFiles = new List<VaultFile>();

        // Geçmişi açık olan dosyalar (yenilemelerde açık kalır) ve indirilmiş geçmiş önbelleği.
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HistoryCacheEntry> _historyCache =
            new Dictionary<string, HistoryCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _historyLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Önizleme kutusu (seçili parçanın SOLIDWORKS önizlemesi).
        private PictureBox _previewImage = null!;
        private Label _previewTitle = null!;
        private Label _previewInfo = null!;
        private Label _previewMessage = null!;
        private FileUsagePanel _usagePanel = null!;
        private int _outdatedCount;
        // Son RefreshGrid'deki "güncellenmeli" montajlar ve FileId → dosya (sağ tık menüsü için).
        private Dictionary<string, List<ReferenceIndex.OutdatedReference>> _outdatedMap =
            new Dictionary<string, List<ReferenceIndex.OutdatedReference>>(StringComparer.Ordinal);
        private Dictionary<string, VaultFile> _filesById = new Dictionary<string, VaultFile>(StringComparer.Ordinal);
        internal static readonly Color OutdatedBack = Color.FromArgb(255, 214, 160);
        internal static readonly Color OutdatedSelectedBack = Color.FromArgb(240, 170, 90);
        private bool _refreshingGrid;
        private string? _previewKey;
        private VaultFile? _previewFile;
        // Büyük (önizleme kutusu) ve küçük (satır) önizlemeler; anahtar = tam yol + son değişiklik zamanı.
        private readonly Dictionary<string, Bitmap?> _thumbCache = new Dictionary<string, Bitmap?>(StringComparer.OrdinalIgnoreCase);
        private readonly SyncIndicatorCache _syncCache = new SyncIndicatorCache();
        private bool _syncTreeLoading;
        private readonly Dictionary<string, Bitmap?> _rowThumbCache = new Dictionary<string, Bitmap?>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _thumbLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _thumbGate = new SemaphoreSlim(2); // Aynı anda en fazla 2 önizleme çıkarılsın

        private sealed class HistoryCacheEntry
        {
            public string Signature { get; set; } = string.Empty;
            public List<HistoryEntry> Entries { get; set; } = new List<HistoryEntry>();
            public string? Error { get; set; }
        }

        /// <summary>Alt (geçmiş) satırların Tag'i: hangi dosyaya ait olduğunu taşır.</summary>
        private sealed class HistoryChild
        {
            public VaultFile Parent { get; set; } = new VaultFile();
        }

        public VaultExplorerForm(AgentRuntime runtime)
        {
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            _runtime = runtime;
            // Yerleşik ipuçları (hücre, "…" etiketleri, araç çubuğu) pencere değişince asılı kalıyordu; hepsi buradan yönetilir.
            HoverTips.Install(this);
            Text = "PDM Drive Bridge — Kasa Gezgini";
            Size = new Size(1180, 660);
            MinimumSize = new Size(900, 500);
            StartPosition = FormStartPosition.CenterScreen;

            // Araç çubuğu: tek satır. Pencere daraldığında sığmayan butonlar sağdaki "»" okunun altına toplanır.
            var toolbar = new ToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                // Dar pencerede düğmeler » menüsüne saklanmasın, alt satıra geçsin.
                LayoutStyle = ToolStripLayoutStyle.Flow,
                CanOverflow = false,
                RenderMode = ToolStripRenderMode.System,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(242, 245, 250),
                ImageScalingSize = new Size(1, 1)
            };

            void MakeBtn(string text, EventHandler onClick)
            {
                var b = new ToolStripButton(text)
                {
                    DisplayStyle = ToolStripItemDisplayStyle.Text,
                    AutoSize = true,
                    Margin = new Padding(2, 0, 2, 0),
                    Padding = new Padding(6, 4, 6, 4)
                };
                b.Click += onClick;
                toolbar.Items.Add(b);
            }

            MakeBtn("🔄 Şimdi Eşitle", async (_, __) => await RunSyncNowAsync());
            MakeBtn("🔒 Check-out", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.CheckOut));
            MakeBtn("📤 Check-in...", async (_, __) => await ShowCheckInForSelectedAsync());
            MakeBtn("↩️ Undo Check-out", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.UndoCheckOut));
            MakeBtn("⬇️ Son Sürümü Al", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.GetLatest));
            MakeBtn("🚦 Durum / Onay...", async (_, __) => await ShowTransitionForSelectedAsync());

            // Bekleyen Onaylar: yalnızca yönetici ve alt takım onaylayıcılarına görünür (bkz. UpdateApprovalsButton).
            _btnApprovals = new ToolStripButton("✅ Bekleyen Onaylar")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AutoSize = true,
                Margin = new Padding(2, 0, 2, 0),
                Padding = new Padding(6, 4, 6, 4),
                Visible = false,
                ToolTipText = "Onayınızı bekleyen (Kontrolde) dosyalar"
            };
            _btnApprovals.Click += (_, __) => ShowPendingApprovals();
            toolbar.Items.Add(_btnApprovals);

            // Hata düzeltme modu (sadece Yönetici): açılırken Drive'a yedek alınır, açıkken Rev/Sürüm elle düzeltilebilir.
            _btnFixMode = new ToolStripButton("🛠 Hata Düzeltme")
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AutoSize = true,
                Margin = new Padding(2, 0, 2, 0),
                Padding = new Padding(6, 4, 6, 4),
                ToolTipText = "Yönetici: revizyon ve sürüm numaralarını elle düzeltme modunu aç/kapat (açılırken Drive'a yedek alınır)"
            };
            _btnFixMode.Click += async (_, __) => await ToggleFixModeAsync();
            toolbar.Items.Add(_btnFixMode);

            MakeBtn("📜 Sürüm Geçmişi", (_, __) => ToggleHistoryForSelected());
            MakeBtn("📊 Depolama (500 GB)", (_, __) => new StorageForm(_runtime).ShowDialog(this));
            MakeBtn("📄 Loglar", (_, __) => LogFolderOpener.Open(this));            MakeBtn("⚙️ Ayarlar & Klasör Yapısı", (_, __) =>
            {
                using var dlg = new SetupAndAdminForm(_runtime);
                dlg.ShowDialog(this);
                RefreshSubteamsList();
                RefreshGrid();
            });

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                SplitterDistance = 230
            };

            var leftTop = new Panel { Dock = DockStyle.Top, Height = 58, Padding = new Padding(6) };
            leftTop.Controls.Add(new Label { Text = "Dosya Ara:", Location = new Point(6, 6), AutoSize = true });
            _searchBox = new TextBox { Location = new Point(6, 26), Width = 210 };
            _searchBox.TextChanged += (_, __) => RefreshGrid();
            leftTop.Controls.Add(_searchBox);

            _subteamList = new ListBox
            {
                Dock = DockStyle.Fill,
                IntegralHeight = false
            };
            _subteamList.SelectedIndexChanged += (_, __) => RefreshGrid();

            split.Panel1.Controls.Add(_subteamList);
            split.Panel1.Controls.Add(leftTop);

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                // Satır başlığındaki seçim oku, geçmiş okuyla karışıyordu; geçmiş oku yeterli.
                RowHeadersVisible = false
            };

            // Sol baştaki ok sütunu: tıklayınca dosyanın geçmişi (check-in, durum geçişi, kilit olayları) altında açılır.
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Expand",
                HeaderText = string.Empty,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 34,
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter }
            });
            _grid.Columns.Add("RelPath", "Dosya Yolu");
            _grid.Columns.Add("State", "Durum");
            _grid.Columns.Add("Rev", "Rev");
            _grid.Columns.Add("Ver", "Sürüm");
            _grid.Columns.Add("LockedBy", "Kilitleyen");
            _grid.Columns.Add("LocalStatus", "Yerel Durum");
            _grid.Columns.Add("CheckInBy", "Son Check-in");
            _grid.Columns.Add("ApprovedBy", "Onaylayan");

            // Küçük önizleme sütunu: en sona eklenir (satır değer dizileri kaymasın), ekranda okun hemen yanında gösterilir.
            var thumbCol = new DataGridViewImageColumn
            {
                Name = "Thumb",
                HeaderText = string.Empty,
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 64,
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            thumbCol.DefaultCellStyle.NullValue = null; // Resim yokken kırmızı çarpı çıkmasın
            thumbCol.DefaultCellStyle.Padding = new Padding(2);
            _grid.Columns.Add(thumbCol);
            thumbCol.DisplayIndex = 1;

            // Senk. sütunu: Drive ile güncel mi, değiştirilmiş mi, kilitli mi (simgeler; açıklaması üzerine gelince).
            var syncCol = new DataGridViewTextBoxColumn
            {
                Name = "Sync",
                HeaderText = "⇅",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = SyncIndicatorPainter.ColumnWidth(LogicalToDeviceUnits(18), 1),
                Resizable = DataGridViewTriState.False,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            syncCol.HeaderCell.ToolTipText = SyncIndicator.Legend;
            syncCol.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            syncCol.HeaderCell.Style.Padding = new Padding(0);
            _grid.Columns.Add(syncCol);
            syncCol.DisplayIndex = 2;
            _grid.CellPainting += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || _grid.Columns[e.ColumnIndex].Name != "Sync" || e.Graphics == null)
                    return;
                e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
                if (_grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Tag is SyncIndicator ind)
                    SyncIndicatorPainter.Paint(e.Graphics, e.CellBounds, ind, LogicalToDeviceUnits(18));
                e.Handled = true;
            };

            // Dosya yolu en geniş sütun olsun, kısa sütunlar (Rev, Sürüm) dar kalsın.
            _grid.Columns["RelPath"]!.FillWeight = 300;
            _grid.Columns["Rev"]!.FillWeight = 40;
            _grid.Columns["Ver"]!.FillWeight = 40;

            _grid.CellClick += async (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0)
                    return;
                if (e.ColumnIndex == 0)
                {
                    ToggleHistory(e.RowIndex);
                    return;
                }

                // Hata düzeltme modunda Rev veya Sürüm hücresine tıklamak düzeltme penceresini açar.
                var colName = _grid.Columns[e.ColumnIndex].Name;
                if (_fixModeOn && (colName == "Rev" || colName == "Ver") && _grid.Rows[e.RowIndex].Tag is VaultFile f)
                    await ShowManualFixAsync(f);
            };
            _grid.CellDoubleClick += async (_, e) =>
            {
                // Ok sütunu tek tıkla geçmişi açar; geçmiş satırları dosya değildir.
                if (e.RowIndex < 0 || e.ColumnIndex == 0 || !(_grid.Rows[e.RowIndex].Tag is VaultFile f))
                    return;

                // Hata düzeltme modunda Rev/Sürüm hücresi tek tıkla düzeltme penceresini zaten açıyor.
                var colName = e.ColumnIndex >= 0 ? _grid.Columns[e.ColumnIndex].Name : string.Empty;

                // "⚠ Reddedildi" yazısına çift tık: red notu ve "gördüm" penceresi.
                if (colName == "State" && IsRejectedForMe(f))
                {
                    await ShowRejectionAckAsync(f);
                    return;
                }
                if (_fixModeOn && (colName == "Rev" || colName == "Ver"))
                    return;

                OpenLocalFile(f);
            };
            _grid.KeyDown += (_, e) =>
            {
                // Sağ ok: geçmişi aç, sol ok: kapat (seçili satır için).
                if ((e.KeyCode != Keys.Right && e.KeyCode != Keys.Left) || _grid.CurrentRow == null)
                    return;

                var idx = _grid.CurrentRow.Index;
                if (!(_grid.Rows[idx].Tag is VaultFile f))
                    return;

                bool isOpen = _expanded.Contains(f.RelativePath);
                if ((e.KeyCode == Keys.Right && !isOpen) || (e.KeyCode == Keys.Left && isOpen))
                {
                    ToggleHistory(idx);
                    e.Handled = true;
                }
            };

            // Sağ tık, altındaki satırı seçsin (menüdeki işlemler o dosyaya uygulansın). Çoklu seçimin içine
            // sağ tıklanırsa seçim korunur.
            _grid.CellMouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0 || !(_grid.Rows[e.RowIndex].Tag is VaultFile))
                    return;
                var row = _grid.Rows[e.RowIndex];
                if (!row.Selected)
                {
                    _grid.ClearSelection();
                    row.Selected = true;
                    if (e.ColumnIndex >= 0)
                        _grid.CurrentCell = row.Cells[e.ColumnIndex];
                }
            };

            var gridMenu = new ContextMenuStrip();
            var detailsItem = new ToolStripMenuItem("ℹ️ Detaylar (kullanılan parçalar / kullanıldığı montajlar)...", null,
                (_, __) => ShowDetailsForSelected());
            detailsItem.Font = new Font(detailsItem.Font, FontStyle.Bold);
            gridMenu.Items.Add(detailsItem);
            var rejectAckItem = new ToolStripMenuItem("⚠ Red notunu gör / uyarıyı kaldır…", null, async (_, __) =>
            {
                var f = GetSelectedFiles().FirstOrDefault();
                if (f != null)
                    await ShowRejectionAckAsync(f);
            })
            {
                ForeColor = Color.FromArgb(170, 40, 20)
            };
            gridMenu.Items.Add(rejectAckItem);
            gridMenu.Items.Add(new ToolStripSeparator());
            gridMenu.Items.Add("📜 Geçmiş penceresini aç (sürüm indir / montaj dışa aktar)...", null, (_, __) => ShowHistoryWindowForSelected());
            var fixMenuItem = new ToolStripMenuItem("🛠 Revizyon / sürümü düzelt...", null, async (_, __) =>
            {
                var f = GetSelectedFiles().FirstOrDefault();
                if (f != null)
                    await ShowManualFixAsync(f);
            });
            gridMenu.Items.Add(fixMenuItem);
            var ackOutdatedItem = new ToolStripMenuItem("🛠 'Güncellenmeli' işaretini kaldır...", null,
                async (_, __) => await AcknowledgeOutdatedForSelectedAsync());
            gridMenu.Items.Add(ackOutdatedItem);
            gridMenu.Opening += (_, e) =>
            {
                // Geçmiş satırlarında ya da boş alanda menü açılmasın.
                var selectedFiles = GetSelectedFiles();
                if (selectedFiles.Count == 0)
                {
                    e.Cancel = true;
                    return;
                }
                fixMenuItem.Visible = _fixModeOn;
                rejectAckItem.Visible = selectedFiles.Count == 1 && IsRejectedForMe(selectedFiles[0]);
                // Yalnızca hata düzeltme modunda ve seçimde turuncu (güncellenmeli) bir montaj varsa.
                ackOutdatedItem.Visible = _fixModeOn && selectedFiles.Any(IsOutdated);
            };
            _grid.ContextMenuStrip = gridMenu;

            _grid.SelectionChanged += (_, __) =>
            {
                if (!_refreshingGrid)
                    UpdatePreview();
            };

            split.Panel2.Controls.Add(_grid);
            split.Panel2.Controls.Add(BuildPreviewPanel());

            _statusLabel = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 28,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 8, 0),
                BackColor = Color.FromArgb(235, 238, 245)
            };

            Controls.Add(split);
            Controls.Add(toolbar);
            Controls.Add(_statusLabel);

            // Sağ altta sarı bildirimler: kullanıcı ✕'e basana kadar kalır.
            _notificationStack = new NotificationStack(_runtime.Notifications, OpenNotification, LogicalToDeviceUnits);
            Controls.Add(_notificationStack);
            _notificationStack.Relayout += (_, __) => PlaceNotifications();
            Resize += (_, __) => PlaceNotifications();
            EventHandler onNotificationsChanged = (_, __) =>
            {
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(new Action(_notificationStack.Rebuild));
            };
            _runtime.Notifications.Changed += onNotificationsChanged;
            FormClosed += (_, __) => _runtime.Notifications.Changed -= onNotificationsChanged;
            Shown += (_, __) => _notificationStack.Rebuild();

            _runtime.SyncCompleted += (_, __) =>
            {
                if (IsHandleCreated)
                    BeginInvoke(new Action(RefreshGrid));
            };

            Shown += (_, __) =>
            {
                // SplitterDistance, form gerçek boyutuna ulaşmadan (ve DPI ölçeklemesinden önce) verildiğinde
                // sol liste fazla yer kaplıyordu; dosya tablosu için pencere genişliğine oranlı ayarla.
                split.Panel1MinSize = LogicalToDeviceUnits(150);
                split.SplitterDistance = Math.Max(
                    split.Panel1MinSize,
                    Math.Min((int)(split.Width * 0.18), LogicalToDeviceUnits(260)));

                RefreshSubteamsList();
                RefreshGrid();
            };
        }

        private void RefreshSubteamsList()
        {
            var prev = _subteamList.SelectedItem?.ToString();
            _subteamList.Items.Clear();
            _subteamList.Items.Add("Tüm Alt Takımlar");
            foreach (var sub in _runtime.VaultConfig.Subteams.Keys)
                _subteamList.Items.Add(sub);

            int idx = prev != null ? _subteamList.Items.IndexOf(prev) : 0;
            _subteamList.SelectedIndex = idx >= 0 ? idx : 0;
        }

        private ReferenceIndex? _subscribedIndex;

        /// <summary>Referans dizini senkrondan sonra arka planda güncellenir; değişince turuncu işaretler de yenilensin.</summary>
        private void EnsureIndexSubscribed()
        {
            var index = _runtime.ReferenceIndex;
            if (ReferenceEquals(index, _subscribedIndex))
                return;
            if (_subscribedIndex != null)
                _subscribedIndex.Changed -= OnReferenceIndexChanged;
            _subscribedIndex = index;
            if (index != null)
                index.Changed += OnReferenceIndexChanged;
        }

        private void OnReferenceIndexChanged(object? sender, EventArgs e)
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(new Action(RefreshGrid));
        }

        public void RefreshGrid()
        {
            EnsureIndexSubscribed();
            _ = LoadSyncTreeAsync();
            var all = _runtime.Db.GetAllFiles();
            var resolver = new VaultPathResolver(_runtime.VaultConfig);
            var selectedSubteam = _subteamList.SelectedItem?.ToString();
            var query = _searchBox.Text.Trim();

            var filtered = all.Where(f =>
            {
                if (!string.IsNullOrEmpty(selectedSubteam) && selectedSubteam != "Tüm Alt Takımlar")
                {
                    var match = resolver.MatchSubteam(f.RelativePath);
                    if (!string.Equals(match.SubteamName, selectedSubteam, StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                if (!string.IsNullOrEmpty(query) &&
                    f.RelativePath.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return false;
                }

                return true;
            }).ToList();

            // Yenileme (her senkronda tetiklenir) seçimi ve kaydırma konumunu bozmasın.
            var selectedBefore = new HashSet<string>(
                GetSelectedFiles().Select(x => x.RelativePath), StringComparer.OrdinalIgnoreCase);
            int firstVisible = 0;
            try { if (_grid.RowCount > 0) firstVisible = Math.Max(0, _grid.FirstDisplayedScrollingRowIndex); }
            catch (InvalidOperationException) { }

            // Alt dosyası değişmiş montajlar (turuncu satır). Tüm dosyalar zaten okundu; sürümler buradan bakılır.
            var byFileId = all.Where(x => !string.IsNullOrEmpty(x.FileId))
                .GroupBy(x => x.FileId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var outdated = FileUsageQuery.Outdated(_runtime, byFileId);
            _outdatedCount = outdated.Keys.Count(id => byFileId.ContainsKey(id));
            _outdatedMap = outdated;
            _filesById = byFileId;

            _displayedFiles = filtered;
            _refreshingGrid = true; // Satırlar yeniden kurulurken seçim değişimleri önizlemeyi titretmesin
            _grid.Rows.Clear();

            foreach (var f in _displayedFiles)
            {
                string lockText = f.IsLocked
                    ? $"{f.LockOwnerDisplayName} ({f.LockOwnerEmail})"
                    : "—";

                string localStatusText = FormatSyncStatus(f.Status);
                bool canExpand = !string.IsNullOrEmpty(f.FileId);
                bool isOpen = canExpand && _expanded.Contains(f.RelativePath);

                int rowIdx = _grid.Rows.Add(
                    canExpand ? (isOpen ? "▼" : "▶") : string.Empty,
                    f.RelativePath,
                    _pendingStateText.TryGetValue(f.RelativePath, out var pendingText) ? pendingText : f.State.ToDisplayText(),
                    $"Rev {f.Revision}",
                    f.Version > 0 ? $"v{f.Version}" : "Yeni",
                    lockText,
                    localStatusText,
                    string.IsNullOrEmpty(f.LastCheckInBy) ? "—" : f.LastCheckInBy,
                    string.IsNullOrEmpty(f.ApprovedBy) ? "—" : f.ApprovedBy);

                var row = _grid.Rows[rowIdx];
                row.Tag = f;
                row.Height = LogicalToDeviceUnits(48);
                row.Cells["Thumb"].Value = GetRowThumbnail(f);
                if (!string.IsNullOrEmpty(f.FileId) && outdated.TryGetValue(f.FileId, out var changed))
                {
                    // Turuncu: içindeki bir parça/alt montaj bu montajın son check-in'inden sonra güncellendi.
                    // Kilit/onay renginden önce gelir; kilit bilgisi "Kilitleyen" sütununda görünmeye devam eder.
                    row.DefaultCellStyle.BackColor = OutdatedBack;
                    row.DefaultCellStyle.SelectionBackColor = OutdatedSelectedBack;
                    row.DefaultCellStyle.SelectionForeColor = Color.Black;
                    var tip = FileUsageQuery.DescribeOutdated(changed, byFileId);
                    foreach (DataGridViewCell cell in row.Cells)
                        cell.ToolTipText = tip;
                }
                else if (f.IsLockedBy(_runtime.CurrentUser.Email))
                    row.DefaultCellStyle.BackColor = Color.FromArgb(225, 245, 225);
                else if (f.IsLocked)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 235);
                else if (f.State == WorkflowState.Onaylandi)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(228, 240, 255);
                UpdateSyncCell(row, f);
                MarkRejectedForMe(row, f);

                if (isOpen)
                {
                    InsertHistoryRows(rowIdx, f);
                    _ = EnsureHistoryAsync(f);
                }
            }

            _grid.ClearSelection();
            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (r.Tag is VaultFile vf && selectedBefore.Contains(vf.RelativePath))
                    r.Selected = true;
            }
            try
            {
                if (_grid.RowCount > 0)
                    _grid.FirstDisplayedScrollingRowIndex = Math.Min(firstVisible, _grid.RowCount - 1);
            }
            catch (InvalidOperationException) { }

            FitSyncColumn();
            UpdateApprovalsButton(all);
            _refreshingGrid = false;
            UpdatePreview();
            UpdateStatusLabel();
        }

        private List<VaultFile> GetSelectedFiles()
        {
            // Geçmiş satırları araya girdiği için satır numarası yerine satırın Tag'i kullanılır.
            // Geçmiş satırı seçiliyse ait olduğu dosya seçilmiş sayılır.
            var list = new List<VaultFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DataGridViewRow row in _grid.SelectedRows.Cast<DataGridViewRow>().OrderBy(r => r.Index))
            {
                VaultFile? f = row.Tag as VaultFile ?? (row.Tag as HistoryChild)?.Parent;
                if (f != null && seen.Add(f.RelativePath))
                    list.Add(f);
            }
            return list;
        }

        // ---------- Dosya geçmişi (satır içi açılır liste) ----------

        private static string HistorySignature(VaultFile f) =>
            $"{f.Version}|{f.Revision}|{f.State}|{f.LockOwnerEmail}|{f.LastUpdatedUtc.Ticks}";

        private void ToggleHistoryForSelected()
        {
            var row = _grid.CurrentRow;
            if (row == null)
                return;
            ToggleHistory(row.Index);
        }

        private void ToggleHistory(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _grid.RowCount)
                return;

            // Geçmiş satırına tıklandıysa ait olduğu dosya satırını bul.
            while (rowIndex > 0 && _grid.Rows[rowIndex].Tag is HistoryChild)
                rowIndex--;

            var row = _grid.Rows[rowIndex];
            if (!(row.Tag is VaultFile f) || string.IsNullOrEmpty(f.FileId))
                return;

            if (_expanded.Remove(f.RelativePath))
            {
                row.Cells[0].Value = "▶";
                RemoveHistoryRows(rowIndex);
            }
            else
            {
                _expanded.Add(f.RelativePath);
                row.Cells[0].Value = "▼";
                InsertHistoryRows(rowIndex, f);
                _ = EnsureHistoryAsync(f);
            }
        }

        /// <summary>Tepsi / sağ-tık menüsünden: ayrı pencere yerine tabloda ilgili dosyanın geçmişini açar.</summary>
        public void ExpandHistoryFor(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return;

            var norm = VaultPathResolver.Normalize(relativePath);
            _expanded.Add(norm);
            RefreshGrid();

            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (r.Tag is VaultFile f && string.Equals(f.RelativePath, norm, StringComparison.OrdinalIgnoreCase))
                {
                    _grid.ClearSelection();
                    r.Selected = true;
                    _grid.CurrentCell = r.Cells[1];
                    try { _grid.FirstDisplayedScrollingRowIndex = r.Index; }
                    catch (InvalidOperationException) { }
                    break;
                }
            }
        }

        private void RemoveHistoryRows(int fileRowIndex)
        {
            while (fileRowIndex + 1 < _grid.RowCount && _grid.Rows[fileRowIndex + 1].Tag is HistoryChild)
                _grid.Rows.RemoveAt(fileRowIndex + 1);
        }

        /// <summary>Dosya satırının hemen altına geçmiş satırlarını koyar (önbellek varsa içerik, yoksa "yükleniyor").</summary>
        private void InsertHistoryRows(int fileRowIndex, VaultFile f)
        {
            RemoveHistoryRows(fileRowIndex);

            var lines = new List<(string Text, HistoryEntry? Entry)>();
            if (_historyCache.TryGetValue(f.RelativePath, out var cached) && cached.Signature == HistorySignature(f))
            {
                if (cached.Error != null)
                    lines.Add(($"Geçmiş yüklenemedi: {cached.Error}", null));
                else if (cached.Entries.Count == 0)
                    lines.Add(("Bu dosya için geçmiş kaydı yok.", null));
                else
                    foreach (var e in cached.Entries)
                        lines.Add((string.Empty, e));
            }
            else
            {
                lines.Add(("Geçmiş yükleniyor...", null));
            }

            int at = fileRowIndex + 1;
            foreach (var (text, entry) in lines)
            {
                object[] cells;
                if (entry == null)
                {
                    cells = new object[] { string.Empty, "      ↳ " + text, "", "", "", "", "", "", "" };
                }
                else
                {
                    var stateText = entry.EventType == "StateTransition"
                        ? $"{entry.FromState.ToDisplayText()} → {entry.ToState.ToDisplayText()}"
                        : entry.ToState.ToDisplayText();

                    cells = new object[]
                    {
                        string.Empty,
                        $"      ↳ {EventLabel(entry.EventType)}" + (string.IsNullOrWhiteSpace(entry.Comment) ? "" : $" — {entry.Comment}"),
                        stateText,
                        $"Rev {entry.Revision}",
                        $"v{entry.Version}",
                        string.IsNullOrWhiteSpace(entry.UserDisplayName) ? entry.UserEmail : entry.UserDisplayName,
                        entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                        entry.UserEmail,
                        ""
                    };
                }

                // Rows.Insert doğrudan istenen konuma koyar.
                _grid.Rows.Insert(at, cells);
                var childRow = _grid.Rows[at];
                childRow.Tag = new HistoryChild { Parent = f };
                childRow.DefaultCellStyle.BackColor = Color.FromArgb(248, 249, 252);
                childRow.DefaultCellStyle.ForeColor = Color.FromArgb(70, 80, 100);
                at++;
            }
        }

        private static string EventLabel(string eventType)
        {
            switch (eventType)
            {
                case "CheckIn": return "Check-in";
                case "UndoCheckOut": return "Check-out iptal edildi";
                case "ForceUnlock": return "Kilit zorla açıldı";
                case "StateTransition": return "Durum geçişi";
                case "ManualFix": return "🛠 Hata düzeltme";
                default: return eventType;
            }
        }

        private async Task EnsureHistoryAsync(VaultFile f)
        {
            var sig = HistorySignature(f);
            if (_historyCache.TryGetValue(f.RelativePath, out var cached) && cached.Signature == sig)
                return;
            if (!_historyLoading.Add(f.RelativePath))
                return;

            var entry = new HistoryCacheEntry { Signature = sig };
            try
            {
                if (_runtime.Remote == null)
                    entry.Error = "Drive bağlantısı yok (çevrimdışı).";
                else
                    entry.Entries = (await _runtime.Remote.GetHistoryAsync(f.FileId, CancellationToken.None)).ToList();
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Dosya geçmişi yüklenemedi: {f.RelativePath}", ex);
                entry.Error = ex.Message;
            }
            finally
            {
                _historyLoading.Remove(f.RelativePath);
            }

            _historyCache[f.RelativePath] = entry;
            if (IsDisposed || !IsHandleCreated || !_expanded.Contains(f.RelativePath))
                return;

            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (r.Tag is VaultFile vf && string.Equals(vf.RelativePath, f.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    InsertHistoryRows(r.Index, vf);
                    break;
                }
            }
        }

        private async System.Threading.Tasks.Task RunSyncNowAsync()
        {
            _statusLabel.Text = "Google Drive ile eşitleniyor...";
            var resp = await _runtime.HandleIpcRequestAsync(new IpcRequest { Command = IpcCommandType.SyncNow }, CancellationToken.None);
            RefreshGrid();
            MessageBox.Show(this, resp.Message, "Senkronizasyon", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private async System.Threading.Tasks.Task ExecuteSelectedCommandAsync(IpcCommandType cmd)
        {
            var selected = GetSelectedFiles();
            if (selected.Count == 0)
                return;

            if (cmd == IpcCommandType.UndoCheckOut &&
                !UndoCheckOutConfirmation.Confirm(this, selected.Select(f => f.RelativePath).ToList()))
            {
                return;
            }

            var paths = selected.Select(f => f.RelativePath).ToList();
            if (cmd == IpcCommandType.CheckOut && paths.Any(AssemblyCheckOutPrompt.IsAssemblyPath))
            {
                _statusLabel.Text = "Montajın parçaları okunuyor…";
                paths.AddRange(await AssemblyChildCheckOut.AskAsync(this, paths,
                    r => _runtime.HandleIpcRequestAsync(r, CancellationToken.None)));
            }

            var resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
            {
                Command = cmd,
                FilePaths = paths
            }, CancellationToken.None);

            RefreshGrid();
            MessageBox.Show(this, resp.Message, "PDM Bridge", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private async System.Threading.Tasks.Task ShowCheckInForSelectedAsync()
        {
            var selected = GetSelectedFiles();
            if (selected.Count == 0)
                return;

            using var dlg = new CheckInDialog(selected.Select(s => s.RelativePath));
            if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedPaths.Count == 0)
                return;

            var resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckIn,
                FilePaths = dlg.SelectedPaths.ToList(),
                Comment = dlg.Comment
            }, CancellationToken.None);

            RefreshGrid();
            MessageBox.Show(this, resp.Message, "Check-in Sonucu", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private async System.Threading.Tasks.Task ShowTransitionForSelectedAsync()
        {
            var selected = GetSelectedFiles();
            if (selected.Count == 0)
                return;

            // Yalnızca seçili dosyaların hepsinde, sizin yetkinizle yapılabilecek işlemler gösterilir.
            var me = _runtime.CurrentUser.Email;
            var allowed = AvailableTransitions.For(selected, _runtime.VaultConfig, me);
            if (allowed.Count == 0)
            {
                MessageBox.Show(this, AvailableTransitions.ExplainNone(selected, _runtime.VaultConfig, me),
                    "Durum / Onay", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var names = selected.Select(s => System.IO.Path.GetFileName(s.RelativePath)).ToList();
            var header = (names.Count <= 3
                             ? string.Join(", ", names)
                             : string.Join(", ", names.Take(3)) + $" ve {names.Count - 3} dosya daha") +
                         $" · {string.Join(", ", selected.Select(s => s.State.ToDisplayText()).Distinct())}";
            var locked = selected.Where(s => s.IsLocked).ToList();
            if (locked.Count > 0)
            {
                header += "\n⚠ Check-out durumda: " +
                          string.Join(", ", locked.Take(3).Select(s => $"{System.IO.Path.GetFileName(s.RelativePath)} ({s.LockOwnerDisplayName})")) +
                          ". Durum değişikliği için önce check-in ya da Undo Check-out gerekir.";
            }

            // Montaj kontrole gönderilecekse alt parçaları da gönderme seçeneği (onaylı olanlar tekrar onaya gelmez).
            ChildSubmitPlan? childPlan = null;
            var assemblies = selected.Where(s => !string.IsNullOrEmpty(s.FileId) &&
                    !string.Equals(System.IO.Path.GetExtension(s.RelativePath), ".sldprt", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (allowed.Contains(WorkflowAction.SubmitForReview) && assemblies.Count > 0)
                childPlan = ApprovalLevels.PlanChildSubmit(assemblies, _runtime.Db.GetAllFiles(), DependenciesOf);

            using var dlg = new TransitionDialog(allowed, null, header,
                a => AvailableTransitions.IsRuleOverride(selected, a, _runtime.VaultConfig, me), childPlan);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            // Drive'a yazmak (kilit, güncelleme, geçmiş) birkaç saniye sürüyor. Kullanıcı beklemesin diye
            // satır hemen hedef duruma "⏳" ile geçer; işlem bitince tablo Drive'daki gerçek durumla yenilenir.
            // Başarıda sadece durum çubuğunda kısa bir onay gösterilir; açılır pencere yalnızca hatada çıkar.
            var target = PredictTargetState(dlg.SelectedAction);
            var pendingText = target.HasValue ? $"⏳ {target.Value.ToDisplayText()}…" : "⏳ güncelleniyor…";
            var paths = new HashSet<string>(selected.Select(s => s.RelativePath), StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
                _pendingStateText[p] = pendingText;
            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (r.Tag is VaultFile f && paths.Contains(f.RelativePath))
                    r.Cells["State"].Value = pendingText;
            }
            SetActionStatus($"⏳ Durum güncelleniyor ({paths.Count} dosya)…", TimeSpan.FromMinutes(2));

            IpcResponse resp;
            try
            {
                resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
                {
                    Command = IpcCommandType.Transition,
                    FilePaths = selected.Select(s => s.RelativePath)
                        .Concat(dlg.IncludeChildren && childPlan != null ? childPlan.ToSubmit.Select(c => c.RelativePath) : Enumerable.Empty<string>())
                        .ToList(),
                    TransitionAction = dlg.SelectedAction,
                    Comment = dlg.Comment
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error("Durum geçişi başarısız.", ex);
                resp = new IpcResponse { Success = false, Message = ex.Message };
            }
            finally
            {
                foreach (var p in paths)
                    _pendingStateText.Remove(p);
            }

            if (resp.Success)
            {
                SetActionStatus("✔ " + resp.Message.Replace("\n", "  ·  "), TimeSpan.FromSeconds(15));
                RefreshGrid();
            }
            else
            {
                SetActionStatus(null, TimeSpan.Zero);
                RefreshGrid(); // Satırlar Drive'daki gerçek (değişmemiş) duruma döner
                MessageBox.Show(this, resp.Message, "Durum Geçişi Sonucu", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>Dosyanın tüm seviyelerdeki bağımlılıkları (yerel referans dizininden).</summary>
        private IEnumerable<FileReferenceRecord> DependenciesOf(VaultFile f) =>
            string.IsNullOrEmpty(f.FileId) ? Enumerable.Empty<FileReferenceRecord>()
                : (IEnumerable<FileReferenceRecord>?)_runtime.ReferenceIndex?.GetChildren(f.FileId) ?? Enumerable.Empty<FileReferenceRecord>();

        private static WorkflowState? PredictTargetState(WorkflowAction action)
        {
            switch (action)
            {
                case WorkflowAction.SubmitForReview: return WorkflowState.Kontrolde;
                case WorkflowAction.Approve: return WorkflowState.Onaylandi;
                case WorkflowAction.Reject: return WorkflowState.Calismada;
                case WorkflowAction.StartNewRevision: return WorkflowState.Calismada;
                case WorkflowAction.MarkObsolete: return WorkflowState.Iptal;
                case WorkflowAction.RestoreToWork: return WorkflowState.Calismada;
                default: return null;
            }
        }

        // Drive'a yazılması süren durum geçişleri: tablo bu arada yenilense de "⏳ ..." gösterilmeye devam eder.
        private readonly Dictionary<string, string> _pendingStateText =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Durum çubuğunda son işlemin sonucu bir süre görünür (her senkronda RefreshGrid çağrılsa da silinmez).
        private string? _actionStatus;
        private DateTime _actionStatusUntilUtc;

        private void SetActionStatus(string? text, TimeSpan duration)
        {
            _actionStatus = text;
            _actionStatusUntilUtc = DateTime.UtcNow + duration;
            UpdateStatusLabel();
        }

        private void UpdateStatusLabel()
        {
            var connState = _runtime.IsConnected ? "Çevrimiçi (Google Drive bağlı)" : "Çevrimdışı / Yapılandırılmadı";
            var baseText =
                $"Durum: {connState} | Kullanıcı: {_runtime.CurrentUser.EffectiveName} ({_runtime.CurrentUser.Email}) | " +
                $"Sezon: {_runtime.VaultConfig.SeasonFolder} | Gösterilen Dosya: {_displayedFiles.Count}" +
                (_outdatedCount > 0 ? $" | ⚠ Güncellenmesi gereken montaj: {_outdatedCount} (turuncu satırlar)" : string.Empty) +
                (_displayedFiles.Count(IsRejectedForMe) is int rej && rej > 0 ? $" | ⚠ Kontrolden size dönen: {rej}" : string.Empty);

            var text = !string.IsNullOrEmpty(_actionStatus) && DateTime.UtcNow < _actionStatusUntilUtc
                ? $"{_actionStatus}   |   {baseText}"
                : baseText;

            if (_fixModeOn)
            {
                text = $"🛠 HATA DÜZELTME MODU AÇIK — Rev/Sürüm hücresine tıklayın · turuncu montaj: sağ tık → işareti kaldır · yedek: {_fixModeBackupFolder}   |   {text}";
                _statusLabel.BackColor = Color.FromArgb(255, 236, 179);
            }
            else
            {
                _statusLabel.BackColor = Color.FromArgb(235, 238, 245);
            }

            _statusLabel.Text = text;
        }

        // ---------- Hata düzeltme modu ----------

        private ToolStripButton _btnFixMode = null!;
        private bool _fixModeOn;
        private string _fixModeBackupFolder = string.Empty;

        private async Task ToggleFixModeAsync()
        {
            if (_fixModeOn)
            {
                SetFixMode(false, string.Empty);
                SetActionStatus("Hata düzeltme modu kapatıldı.", TimeSpan.FromSeconds(10));
                return;
            }

            var maintenance = _runtime.MaintenanceService;
            if (maintenance == null || _runtime.Remote == null)
            {
                MessageBox.Show(this, "Google Drive'a bağlı değilsiniz; hata düzeltme modu açılamaz.", "PDM Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!MaintenanceService.CanUse(_runtime.VaultConfig, _runtime.CurrentUser))
            {
                MessageBox.Show(this, "Hata düzeltme modunu yalnızca Yöneticiler (vault.json'daki admins listesi) açabilir.",
                    "PDM Bridge — Yetki", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var confirm = MessageBox.Show(this,
                "Hata düzeltme modu açılacak.\n\n" +
                "Önce Drive'da .pdmbridge/debug-yedekleri/ altına bir yedek alınır: kasadaki tüm dosyaların " +
                "revizyon/sürüm/durum bilgileri ve vault.json.\n\n" +
                "Mod açıkken bir dosyanın Rev veya Sürüm hücresine tıklayarak bu bilgileri elle düzeltebilirsiniz. " +
                "Her düzeltme gerekçesiyle birlikte dosyanın geçmişine yazılır.\n\nDevam edilsin mi?",
                "PDM Bridge — Hata Düzeltme", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (confirm != DialogResult.Yes)
                return;

            _btnFixMode.Enabled = false;
            SetActionStatus("⏳ Drive'a yedek alınıyor…", TimeSpan.FromMinutes(5));
            try
            {
                var folder = await maintenance.CreateSnapshotAsync(_runtime.VaultConfig, _runtime.CurrentUser, CancellationToken.None);
                SetFixMode(true, folder);
                SetActionStatus("✔ Yedek alındı, hata düzeltme modu açık.", TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                PdmLog.Error("Hata düzeltme yedeği alınamadı.", ex);
                SetActionStatus(null, TimeSpan.Zero);
                MessageBox.Show(this, $"Yedek alınamadığı için hata düzeltme modu açılmadı:\n\n{ex.Message}",
                    "PDM Bridge — Hata Düzeltme", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _btnFixMode.Enabled = true;
            }
        }

        private void SetFixMode(bool on, string backupFolder)
        {
            _fixModeOn = on;
            _fixModeBackupFolder = backupFolder;
            _btnFixMode.Checked = on;
            _btnFixMode.BackColor = on ? Color.FromArgb(255, 213, 79) : SystemColors.Control;
            _grid.Columns["Rev"]!.HeaderText = on ? "Rev ✎" : "Rev";
            _grid.Columns["Ver"]!.HeaderText = on ? "Sürüm ✎" : "Sürüm";
            UpdateStatusLabel();
        }

        private async Task ShowManualFixAsync(VaultFile file)
        {
            if (!_fixModeOn || _runtime.MaintenanceService == null)
                return;

            if (string.IsNullOrEmpty(file.FileId))
            {
                MessageBox.Show(this, "Bu dosya henüz kasaya check-in edilmemiş; düzeltilecek revizyon/sürüm yok.", "PDM Bridge",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var dlg = new ManualFixDialog(_runtime.VaultConfig, file);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            SetActionStatus($"⏳ {file.RelativePath} düzeltiliyor…", TimeSpan.FromMinutes(2));
            ManualFixResult result;
            try
            {
                result = await _runtime.MaintenanceService.ApplyManualFixAsync(
                    _runtime.VaultConfig,
                    _runtime.CurrentUser,
                    file.RelativePath,
                    dlg.SelectedRevision,
                    dlg.SelectedVersion,
                    dlg.Reason,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Elle düzeltme başarısız: {file.RelativePath}", ex);
                result = new ManualFixResult { Success = false, Message = ex.Message };
            }

            RefreshGrid();
            if (result.Success)
            {
                SetActionStatus("✔ " + result.Message, TimeSpan.FromSeconds(20));
            }
            else
            {
                SetActionStatus(null, TimeSpan.Zero);
                MessageBox.Show(this, result.Message, "PDM Bridge — Hata Düzeltme", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private bool IsOutdated(VaultFile f) => !string.IsNullOrEmpty(f.FileId) && _outdatedMap.ContainsKey(f.FileId);

        /// <summary>
        /// Hata düzeltme: seçili turuncu montajların "güncellenmeli" işaretini kaldırır (montajın son referans listesi
        /// bugünkü alt sürümlerle yeniden yazılır; montaj dosyası değişmez). Gerekçe her montajın geçmişine yazılır.
        /// </summary>
        private async Task AcknowledgeOutdatedForSelectedAsync()
        {
            var maintenance = _runtime.MaintenanceService;
            if (!_fixModeOn || maintenance == null)
                return;

            var targets = GetSelectedFiles().Where(IsOutdated).ToList();
            if (targets.Count == 0)
                return;

            string NameOf(ReferenceIndex.OutdatedReference c) => System.IO.Path.GetFileName(
                _filesById.TryGetValue(c.FileId, out var vf) ? vf.RelativePath : c.RelativePath);
            var details = string.Join("\n\n", targets.Select(t =>
                System.IO.Path.GetFileName(t.RelativePath) + " — değişen alt dosyalar:\n" +
                string.Join("\n", _outdatedMap[t.FileId]
                    .OrderBy(NameOf, StringComparer.OrdinalIgnoreCase)
                    .Select(c => $"    {NameOf(c)}   v{c.RecordedVersion} → v{c.CurrentVersion}"))));

            using var dlg = new OutdatedAckDialog(details);
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            SetActionStatus($"⏳ {targets.Count} montajın işareti kaldırılıyor…", TimeSpan.FromMinutes(2));
            var messages = new List<string>();
            bool allOk = true;
            foreach (var t in targets)
            {
                OutdatedAckResult result;
                try
                {
                    result = await maintenance.AcknowledgeOutdatedAsync(
                        _runtime.VaultConfig, _runtime.CurrentUser, t.RelativePath, dlg.Reason, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"'Güncellenmeli' işareti kaldırılamadı: {t.RelativePath}", ex);
                    result = new OutdatedAckResult { Success = false, Message = $"{System.IO.Path.GetFileName(t.RelativePath)}: {ex.Message}" };
                }

                if (result.Success && result.Manifest != null)
                    _runtime.ReferenceIndex?.Upsert(result.Manifest); // senkronu beklemeden turuncu kalksın
                allOk &= result.Success;
                messages.Add(result.Message);
            }

            RefreshGrid();
            if (allOk)
            {
                SetActionStatus("✔ " + string.Join("  ", messages), TimeSpan.FromSeconds(20));
            }
            else
            {
                SetActionStatus(null, TimeSpan.Zero);
                MessageBox.Show(this, string.Join("\n", messages), "PDM Bridge — Hata Düzeltme",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private string GetLocalPath(VaultFile file) =>
            System.IO.Path.Combine(_runtime.ClientSettings.LocalVaultPath,
                file.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

        /// <summary>Dosya tablosunun sağındaki önizleme kutusu: seçili parçanın SOLIDWORKS önizlemesi ve özet bilgisi.</summary>
        private Control BuildPreviewPanel()
        {
            var panel = new Panel
            {
                Dock = DockStyle.Right,
                Width = 200,
                Padding = new Padding(10, 8, 10, 8),
                BackColor = Color.FromArgb(248, 249, 252)
            };

            _previewTitle = new EllipsisLabel
            {
                Dock = DockStyle.Top,
                Height = 44,
                Font = new Font(Font.FontFamily, 10F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "Önizleme"
            };

            _previewImage = new PictureBox
            {
                Dock = DockStyle.Top,
                Height = 170,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Cursor = Cursors.Hand
            };
            _previewMessage = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(120, 120, 120),
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };
            _previewImage.Controls.Add(_previewMessage);

            HoverTips.SetStatic(_previewImage, "Tıkla: büyük göster · Çift tıkla: SOLIDWORKS'te aç");
            HoverTips.SetStatic(_previewMessage, "Tıkla: büyük göster · Çift tıkla: SOLIDWORKS'te aç");
            // Tek tık büyük önizleme, çift tık SOLIDWORKS: tek tık, çift tık süresi dolana kadar bekletilir.
            var clickTimer = new System.Windows.Forms.Timer { Interval = SystemInformation.DoubleClickTime };
            clickTimer.Tick += (_, __) =>
            {
                clickTimer.Stop();
                ShowBigPreview();
            };
            FormClosed += (_, __) => clickTimer.Dispose();
            MouseEventHandler click = (_, e) =>
            {
                if (e.Button != MouseButtons.Left)
                    return;
                clickTimer.Stop();
                clickTimer.Start();
            };
            EventHandler open = (_, __) =>
            {
                clickTimer.Stop();
                if (_previewFile != null)
                    OpenLocalFile(_previewFile);
            };
            _previewImage.MouseClick += click;
            _previewMessage.MouseClick += click;
            _previewImage.DoubleClick += open;
            _previewMessage.DoubleClick += open;

            _previewInfo = new EllipsisLabel
            {
                Dock = DockStyle.Top,
                Height = 112,
                Padding = new Padding(0, 8, 0, 0),
                ForeColor = Color.FromArgb(60, 60, 60)
            };

            // Montaj ↔ parça kullanım listesi; kalan yüksekliği doldurur.
            _usagePanel = new FileUsagePanel(_runtime) { Dock = DockStyle.Fill };
            _usagePanel.NavigateRequested += (_, rel) => SelectFileInGrid(rel);

            // Dock sırası: önce Fill, sonra Top'lar (en son eklenen en üste yerleşir).
            panel.Controls.Add(_usagePanel);
            panel.Controls.Add(_previewInfo);
            panel.Controls.Add(_previewImage);
            panel.Controls.Add(_previewTitle);

            FormClosed += (_, __) =>
            {
                if (_subscribedIndex != null)
                    _subscribedIndex.Changed -= OnReferenceIndexChanged;
                _previewImage.Image = null;
                _grid.Rows.Clear();
                foreach (var bmp in _thumbCache.Values.Concat(_rowThumbCache.Values))
                    bmp?.Dispose();
                _thumbCache.Clear();
                _rowThumbCache.Clear();
            };

            ShowPreviewImage(null, "Önizleme için bir dosya seçin.");
            return panel;
        }

        private ToolStripButton _btnApprovals = null!;
        private PendingApprovalsForm? _approvalsForm;

        /// <summary>Düğme yalnızca onay yetkisi olana görünür; metninde bekleyen dosya sayısı.</summary>
        private void UpdateApprovalsButton(IReadOnlyList<VaultFile> all)
        {
            var me = _runtime.CurrentUser.Email;
            bool can = PendingApprovals.CanApproveAnything(_runtime.VaultConfig, me);
            _btnApprovals.Visible = can;
            if (!can)
            {
                _approvalsForm?.Close();
                return;
            }
            int n = PendingApprovals.For(all, _runtime.VaultConfig, me).Count;
            _btnApprovals.Text = n > 0 ? $"✅ Bekleyen Onaylar ({n})" : "✅ Bekleyen Onaylar";
            if (_btnApprovals.Font.Bold != n > 0)
                _btnApprovals.Font = new Font(_btnApprovals.Font, n > 0 ? FontStyle.Bold : FontStyle.Regular);
            _approvalsForm?.RefreshList();
        }

        private void ShowPendingApprovals()
        {
            if (_approvalsForm == null || _approvalsForm.IsDisposed)
            {
                _approvalsForm = new PendingApprovalsForm(_runtime, ShowDetailsFor, OpenLocalFile);
                _approvalsForm.FormClosed += (_, __) => _approvalsForm = null;
                _approvalsForm.VaultChanged += (_, __) => RefreshGrid();
                _approvalsForm.Show(this);
            }
            else
            {
                if (_approvalsForm.WindowState == FormWindowState.Minimized)
                    _approvalsForm.WindowState = FormWindowState.Normal;
                _approvalsForm.Activate();
            }
        }

        private FileDetailsForm? _detailsForm;

        /// <summary>Sağ tık → Detaylar: seçili dosyanın detay penceresi (tek pencere, tekrar açılınca güncellenir).</summary>
        private void ShowDetailsForSelected()
        {
            var f = GetSelectedFiles().FirstOrDefault();
            if (f != null)
                ShowDetailsFor(f);
        }

        private void ShowDetailsFor(VaultFile f)
        {

            if (_detailsForm == null || _detailsForm.IsDisposed)
            {
                _detailsForm = new FileDetailsForm(_runtime, rel =>
                {
                    SelectFileInGrid(rel);
                    Activate();
                }, OpenLocalFile);
                _detailsForm.FormClosed += (_, __) => _detailsForm = null;
                _detailsForm.VaultChanged += (_, __) => RefreshGrid();
                _detailsForm.ShowFile(f, push: false);
                _detailsForm.Show(this);
            }
            else
            {
                _detailsForm.ShowFile(f);
                if (_detailsForm.WindowState == FormWindowState.Minimized)
                    _detailsForm.WindowState = FormWindowState.Normal;
                _detailsForm.Activate();
            }
        }

        /// <summary>Kullanım listesinden gelinen dosyayı tabloda seçer; filtre yüzünden görünmüyorsa filtreyi temizler.</summary>
        private void SelectFileInGrid(string relativePath)
        {
            DataGridViewRow? FindRow() => _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r =>
                r.Tag is VaultFile vf && string.Equals(vf.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));

            var row = FindRow();
            if (row == null)
            {
                _searchBox.Text = string.Empty;   // TextChanged → RefreshGrid
                if (_subteamList.Items.Count > 0 && _subteamList.SelectedIndex != 0)
                    _subteamList.SelectedIndex = 0; // "Tüm Alt Takımlar"
                RefreshGrid();
                row = FindRow();
            }
            if (row == null)
            {
                SetActionStatus($"{System.IO.Path.GetFileName(relativePath)} tabloda bulunamadı.", TimeSpan.FromSeconds(5));
                return;
            }

            _grid.ClearSelection();
            row.Selected = true;
            _grid.CurrentCell = row.Cells["RelPath"];
            try
            {
                if (!row.Displayed)
                    _grid.FirstDisplayedScrollingRowIndex = Math.Max(0, row.Index - 2);
            }
            catch (InvalidOperationException) { }
        }

        private void ShowPreviewImage(Bitmap? image, string? message)
        {
            _previewImage.Image = image;
            _previewMessage.Text = message ?? string.Empty;
            _previewMessage.Visible = !string.IsNullOrEmpty(message);
        }

        private NotificationStack _notificationStack = null!;

        private void PlaceNotifications()
        {
            if (_notificationStack == null)
                return;
            int margin = LogicalToDeviceUnits(14);
            _notificationStack.Location = new Point(
                Math.Max(0, ClientSize.Width - _notificationStack.Width - margin),
                Math.Max(0, _statusLabel.Top - _notificationStack.Height - LogicalToDeviceUnits(10)));
            _notificationStack.BringToFront();
        }

        /// <summary>Bildirime tıklanınca ilgili yere git (bildirim kapanmaz; kapatmak için ✕).</summary>
        private void OpenNotification(PdmBridge.Core.Notifications.AppNotification n)
        {
            var f = _runtime.Db.GetAllFiles().FirstOrDefault(x =>
                        !string.IsNullOrEmpty(n.FileId) && string.Equals(x.FileId, n.FileId, StringComparison.Ordinal))
                    ?? (string.IsNullOrEmpty(n.RelativePath) ? null : _runtime.Db.GetByRelativePath(n.RelativePath));
            switch (n.Kind)
            {
                case PdmBridge.Core.Notifications.NotificationKind.AwaitingYourApproval:
                    ShowPendingApprovals();
                    return;
                case PdmBridge.Core.Notifications.NotificationKind.Rejected when f != null && IsRejectedForMe(f):
                    _ = ShowRejectionAckAsync(f);
                    return;
                case PdmBridge.Core.Notifications.NotificationKind.Conflict when f != null:
                    _ = ConflictPrompt.ShowAsync(this, _runtime, f.RelativePath);
                    return;
                default:
                    if (f != null)
                        SelectFileInGrid(f.RelativePath);
                    return;
            }
        }

        // Size kontrolden dönen dosyaların son notu (dosya + sürüm başına bir kez okunur).
        private readonly Dictionary<string, string?> _rejectNotes = new Dictionary<string, string?>(StringComparer.Ordinal);

        private bool IsRejectedForMe(VaultFile f) =>
            !string.IsNullOrEmpty(f.RejectedFor) && f.State == WorkflowState.Calismada &&
            string.Equals(f.RejectedFor.Trim(), _runtime.CurrentUser.Email?.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>Kontrole sizin gönderdiğiniz ve geri dönen dosya: Durum hücresinde uyarı, ipucunda notu.</summary>
        private void MarkRejectedForMe(DataGridViewRow row, VaultFile f)
        {
            if (!IsRejectedForMe(f) || _pendingStateText.ContainsKey(f.RelativePath))
                return;
            var cell = row.Cells["State"];
            cell.Value = "⚠ Reddedildi (Çalışmada)";
            cell.Style.ForeColor = Color.FromArgb(180, 40, 20);
            cell.Style.SelectionForeColor = Color.FromArgb(255, 235, 230);
            cell.Style.Font = new Font(_grid.Font, FontStyle.Bold);
            var key = f.FileId + "|" + f.Version + "|" + f.Revision;
            if (_rejectNotes.TryGetValue(key, out var note))
                cell.ToolTipText = RejectTip(note);
            else
            {
                cell.ToolTipText = RejectTip(null);
                _ = LoadRejectNoteAsync(key, f);
            }
        }

        /// <summary>Red notunu gösterir; "Gördüm" denirse uyarı Drive'da ve yerelde kalkar, satır normal Çalışmada olur.</summary>
        private async Task ShowRejectionAckAsync(VaultFile f)
        {
            var remote = _runtime.Remote;
            var engine = _runtime.WorkflowEngine;
            if (remote == null || engine == null)
                return;

            List<HistoryEntry> notes;
            UseWaitCursor = true;
            try
            {
                notes = FileDetailsForm.ReviewNotes(await remote.GetHistoryAsync(f.FileId, CancellationToken.None));
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Red notu okunamadı: {f.RelativePath}", ex);
                notes = new List<HistoryEntry>();
            }
            finally
            {
                UseWaitCursor = false;
            }

            using (var dlg = new RejectionAckDialog(System.IO.Path.GetFileName(f.RelativePath), notes.FirstOrDefault(), notes.Count))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
            }

            (bool Success, string Message) res;
            try
            {
                res = await engine.AcknowledgeRejectionAsync(f.RelativePath, CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Red uyarısı kaldırılamadı: {f.RelativePath}", ex);
                res = (false, ex.Message);
            }
            if (res.Success)
                SetActionStatus("✔ " + res.Message, TimeSpan.FromSeconds(10));
            else
                MessageBox.Show(this, res.Message, "Red uyarısı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshGrid();
        }

        private static string RejectTip(string? note) =>
            "Gönderdiğiniz dosya kontrolden geri döndü.\n" +
            (note == null ? "Not yükleniyor…" : "Not: " + (string.IsNullOrWhiteSpace(note) ? "(not yazılmamış)" : note)) +
            "\nDüzeltip tekrar kontrole gönderin. Çift tık: notu gör ve uyarıyı kaldır.";

        private async Task LoadRejectNoteAsync(string key, VaultFile f)
        {
            string? note = string.Empty;
            try
            {
                var remote = _runtime.Remote;
                if (remote != null)
                    note = FileDetailsForm.ReviewNotes(await remote.GetHistoryAsync(f.FileId, CancellationToken.None)).FirstOrDefault()?.Comment ?? string.Empty;
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Red notu okunamadı: {f.RelativePath}", ex);
            }
            if (IsDisposed)
                return;
            _rejectNotes[key] = note;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is VaultFile rf && rf.FileId == f.FileId)
                    row.Cells["State"].ToolTipText = RejectTip(note);
            }
        }

        /// <summary>Satırın Senk. hücresini hesaplar; yerel MD5 bilinmiyorsa arka planda hesaplatıp sonra tekrar çizer.</summary>
        private void UpdateSyncCell(DataGridViewRow row, VaultFile f)
        {
            var full = GetLocalPath(f);
            var ind = _syncCache.Evaluate(f, full, _runtime.CurrentUser.Email, IsOutdated(f), out var needsHash);
            var cell = row.Cells["Sync"];
            cell.Tag = ind;
            cell.ToolTipText = ind.Tooltip;
            _grid.InvalidateCell(cell);
            if (needsHash)
                _ = HashThenUpdateAsync(f.RelativePath, full);
        }

        /// <summary>Senk. sütunu en çok simgesi olan satıra göre daralır/genişler (çoğunlukla tek simge).</summary>
        private void FitSyncColumn()
        {
            int max = 1;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Cells["Sync"].Tag is SyncIndicator ind)
                    max = Math.Max(max, SyncIndicatorPainter.BadgeCount(ind));
            }
            var col = _grid.Columns["Sync"]!;
            int width = SyncIndicatorPainter.ColumnWidth(LogicalToDeviceUnits(18), max);
            if (col.Width != width)
                col.Width = width;
        }

        private async Task HashThenUpdateAsync(string relativePath, string fullPath)
        {
            if (!await _syncCache.ComputeAsync(fullPath) || IsDisposed)
                return;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is VaultFile f && string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateSyncCell(row, f);
                    break;
                }
            }
        }

        /// <summary>Drive'daki MD5'ler: senkron motorunun bellekteki dosya listesinden (ağ çağrısı yok; ilk açılışta liste yoksa çekilir).</summary>
        private async Task LoadSyncTreeAsync()
        {
            var remote = _runtime.Remote;
            if (remote == null || _syncTreeLoading)
                return;
            _syncTreeLoading = true;
            try
            {
                var tree = await remote.GetCachedTreeAsync(System.Threading.CancellationToken.None);
                if (IsDisposed)
                    return;
                _syncCache.SetRemoteTree(tree);
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    if (row.Tag is VaultFile f)
                        UpdateSyncCell(row, f);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Senk. durumu için Drive listesi alınamadı.", ex);
            }
            finally
            {
                _syncTreeLoading = false;
            }
        }

        /// <summary>Seçili dosyanın önizlemesini büyük pencerede gösterir.</summary>
        private void ShowBigPreview()
        {
            var f = _previewFile;
            if (f == null || IsDisposed)
                return;
            GetThumbKey(f, out var full);
            PreviewViewerForm.ShowFor(this, full, System.IO.Path.GetFileName(f.RelativePath), () => OpenLocalFile(f));
        }

        private void UpdatePreview()
        {
            if (_previewImage == null)
                return;

            var f = GetSelectedFiles().FirstOrDefault();
            _previewFile = f;
            _usagePanel.ShowFor(f);
            if (f == null)
            {
                _previewKey = null;
                _previewTitle.Text = "Önizleme";
                _previewInfo.Text = string.Empty;
                ShowPreviewImage(null, "Önizleme için bir dosya seçin.");
                return;
            }

            var lockText = f.IsLocked ? f.LockOwnerDisplayName : "—";
            var stateText = _pendingStateText.TryGetValue(f.RelativePath, out var pending) ? pending : f.State.ToDisplayText();
            _previewTitle.Text = System.IO.Path.GetFileName(f.RelativePath);
            _previewInfo.Text =
                $"Durum: {stateText}\n" +
                $"Rev {f.Revision} · {(f.Version > 0 ? "v" + f.Version : "Yeni")}\n" +
                $"Kilitleyen: {lockText}\n" +
                $"Son check-in: {(string.IsNullOrEmpty(f.LastCheckInBy) ? "—" : f.LastCheckInBy)}\n" +
                $"Klasör: {System.IO.Path.GetDirectoryName(f.RelativePath.Replace('/', '\\'))}";

            var key = GetThumbKey(f, out var full);
            PreviewViewerForm.FollowIfOpen(full, System.IO.Path.GetFileName(f.RelativePath), () => OpenLocalFile(f));
            if (key == null)
            {
                _previewKey = "missing|" + full;
                ShowPreviewImage(null, "Dosya bu bilgisayarda yok.\n\"Son Sürümü Al\" ile indirin.");
                return;
            }

            if (key == _previewKey)
                return;
            _previewKey = key;

            if (_thumbCache.TryGetValue(key, out var cached))
            {
                ShowPreviewImage(cached, cached == null ? "Bu dosyanın önizlemesi yok." : null);
                return;
            }

            ShowPreviewImage(null, "Önizleme yükleniyor...");
            RequestThumbnail(key, full, f.RelativePath);
        }

        /// <summary>
        /// Önizleme önbellek anahtarı: tam yol + son değişiklik zamanı (dosya değişince önizleme de yenilenir).
        /// Dosya bu bilgisayarda yoksa null.
        /// </summary>
        private string? GetThumbKey(VaultFile f, out string fullPath)
        {
            fullPath = GetLocalPath(f);
            try
            {
                var info = new System.IO.FileInfo(fullPath);
                return info.Exists ? fullPath + "|" + info.LastWriteTimeUtc.Ticks : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Satırdaki küçük önizleme: hazırsa döner, değilse yüklemeyi başlatır ve şimdilik boş bırakır.</summary>
        private Bitmap? GetRowThumbnail(VaultFile f)
        {
            var key = GetThumbKey(f, out var full);
            if (key == null)
                return null;
            if (_rowThumbCache.TryGetValue(key, out var small))
                return small;

            RequestThumbnail(key, full, f.RelativePath);
            return null;
        }

        private void RequestThumbnail(string key, string fullPath, string relativePath)
        {
            if (_thumbLoading.Add(key))
                _ = LoadThumbnailAsync(key, fullPath, relativePath);
        }

        /// <summary>Önizlemeyi bir kez çıkarır; hem sağdaki kutu (büyük) hem satır (küçük) için saklar.</summary>
        private async Task LoadThumbnailAsync(string key, string fullPath, string relativePath)
        {
            Bitmap? big = null, small = null;
            await _thumbGate.WaitAsync();
            try
            {
                int bigPx = LogicalToDeviceUnits(220), smallPx = LogicalToDeviceUnits(96);
                var raw = await ShellThumbnail.GetAsync(fullPath, bigPx);
                if (raw != null)
                {
                    // Küçültme/kırpma da arayüzü bekletmesin.
                    (big, small) = await Task.Run(() =>
                    {
                        using (raw)
                        using (var trimmed = ShellThumbnail.TrimWhite(raw))
                            return (ShellThumbnail.Shrink(raw, bigPx), ShellThumbnail.Shrink(trimmed, smallPx));
                    });
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Önizleme alınamadı: {fullPath}", ex);
            }
            finally
            {
                _thumbGate.Release();
                _thumbLoading.Remove(key);
            }

            if (IsDisposed)
            {
                big?.Dispose();
                small?.Dispose();
                return;
            }

            if (_thumbCache.Count >= 60)
            {
                // Büyük önizlemeler bellekte yer kaplar; gösterilen hariç hepsini bırak.
                var current = _previewImage.Image as Bitmap;
                string? currentKey = null;
                foreach (var kv in _thumbCache)
                {
                    if (kv.Value != null && ReferenceEquals(kv.Value, current))
                        currentKey = kv.Key;
                    else
                        kv.Value?.Dispose();
                }
                _thumbCache.Clear();
                if (currentKey != null)
                    _thumbCache[currentKey] = current;
            }
            if (_thumbCache.TryGetValue(key, out var oldBig) && oldBig != null && !ReferenceEquals(oldBig, _previewImage.Image))
                oldBig.Dispose();
            _thumbCache[key] = big;

            // Küçükler satır hücrelerinde gösterildiği için atılmaz (az yer kaplar).
            if (!_rowThumbCache.ContainsKey(key))
                _rowThumbCache[key] = small;
            else
                small?.Dispose();

            if (key == _previewKey)
                ShowPreviewImage(big, big == null ? "Bu dosyanın önizlemesi yok." : null);

            var rowImage = _rowThumbCache[key];
            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (r.Tag is VaultFile vf && string.Equals(vf.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                    r.Cells["Thumb"].Value = rowImage;
            }
        }

        /// <summary>Dosyayı yerel kasadaki kopyasından, Windows'taki varsayılan programla (SOLIDWORKS) açar.</summary>
        private void OpenLocalFile(VaultFile file)
        {
            var fullPath = GetLocalPath(file);

            if (!System.IO.File.Exists(fullPath))
            {
                MessageBox.Show(this,
                    $"Dosya bu bilgisayarda yok:\n{fullPath}\n\nÖnce \"Son Sürümü Al\" ile indirin.",
                    "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(fullPath) { UseShellExecute = true });
                PdmLog.Info($"Dosya açıldı: {file.RelativePath}");
                SetActionStatus($"Açılıyor: {file.RelativePath}" +
                    (file.IsLockedBy(_runtime.CurrentUser.Email) ? string.Empty : " (check-out yapılmadığı için salt okunur)"),
                    TimeSpan.FromSeconds(6));
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(this, $"Dosya açılamadı:\n{fullPath}\n\n{ex.Message}",
                    "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowHistoryWindowForSelected()
        {
            var selected = GetSelectedFiles().FirstOrDefault();
            if (selected == null)
                return;

            using var dlg = new HistoryForm(_runtime, selected);
            dlg.ShowDialog(this);
        }

        private static string FormatSyncStatus(LocalSyncStatus status)
        {
            switch (status)
            {
                case LocalSyncStatus.Synced: return "Güncel (Salt Okunur)";
                case LocalSyncStatus.CheckedOutByMe: return "Bende Kilitli (Düzenlenebilir)";
                case LocalSyncStatus.CheckedOutByOther: return "Başkasında Kilitli";
                case LocalSyncStatus.OutOfDate: return "Güncel Değil";
                case LocalSyncStatus.LocalOnly: return "Sadece Yerelde (Yeni)";
                case LocalSyncStatus.Conflict: return "Çakışma";
                case LocalSyncStatus.MissingLocal: return "İndirilecek";
                default: return status.ToString();
            }
        }
    }
}

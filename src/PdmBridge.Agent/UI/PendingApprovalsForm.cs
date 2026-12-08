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
using PdmBridge.Core.Workflow;
using PdmBridge.Ipc;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Bekleyen Onaylar: Kontrolde durumundaki, bu kullanıcının onaylayabileceği dosyalar. Buradan onaylanır/reddedilir;
    /// birden fazla seçilirse birlikte onaylanır (montaj ve parçaları aynı anda onaylanabilir).
    /// </summary>
    internal sealed class PendingApprovalsForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly Action<VaultFile> _showDetails;
        private readonly Action<VaultFile> _openInSolidWorks;
        private readonly DataGridView _grid;
        private readonly Label _summary;
        private readonly Button _btnApprove, _btnReject, _btnDetails, _btnOpen;
        private bool _busy;

        /// <summary>Gönderen bilgisi (geçmişten) dosya + sürüm başına bir kez okunur.</summary>
        private readonly Dictionary<string, HistoryEntry?> _submitCache = new Dictionary<string, HistoryEntry?>(StringComparer.Ordinal);
        private readonly Dictionary<string, Bitmap?> _thumbCache = new Dictionary<string, Bitmap?>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Onay/red sonrası Gezgin tablosu yenilensin.</summary>
        public event EventHandler? VaultChanged;

        public PendingApprovalsForm(AgentRuntime runtime, Action<VaultFile> showDetails, Action<VaultFile> openInSolidWorks)
        {
            _runtime = runtime;
            _showDetails = showDetails;
            _openInSolidWorks = openInSolidWorks;

            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            Text = "PDM Bridge — Bekleyen Onaylar";
            Size = new Size(1100, 560);
            MinimumSize = new Size(700, 320);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = true;

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 44,
                Padding = new Padding(8, 8, 8, 4),
                WrapContents = false
            };
            Button MakeButton(string text, EventHandler onClick, string tip)
            {
                var b = new Button { Text = text, AutoSize = true, Margin = new Padding(0, 0, 6, 0), Padding = new Padding(6, 2, 6, 2) };
                b.Click += onClick;
                HoverTips.SetStatic(b, tip);
                top.Controls.Add(b);
                return b;
            }
            _btnApprove = MakeButton("✔ Onayla…", async (_, __) => await TransitionSelectedAsync(WorkflowAction.Approve),
                "Seçili dosyaları onaylar (revizyon artar). Birden fazla seçerseniz birlikte onaylanır: montaj ve parçaları aynı anda seçilebilir.");
            _btnReject = MakeButton("✖ Reddet…", async (_, __) => await TransitionSelectedAsync(WorkflowAction.Reject),
                "Seçili dosyaları gerekçesiyle tasarımcıya (Çalışmada durumuna) geri gönderir.");
            _btnDetails = MakeButton("ℹ Detaylar", (_, __) => { var f = Selected().FirstOrDefault(); if (f != null) _showDetails(f); },
                "Dosyanın detayları: sürümler, kullanıldığı montajlar, parçaları.");
            _btnOpen = MakeButton("SOLIDWORKS'te aç", (_, __) => { var f = Selected().FirstOrDefault(); if (f != null) _openInSolidWorks(f); },
                "Dosyayı SOLIDWORKS'te açar (salt-okunur).");
            MakeButton("Yenile", (_, __) => { _submitCache.Clear(); RefreshList(); }, "Listeyi yeniler.");

            _summary = new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                Padding = new Padding(10, 4, 10, 0),
                ForeColor = Color.FromArgb(70, 70, 70)
            };

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None
            };
            var thumb = new DataGridViewImageColumn
            {
                Name = "Thumb",
                HeaderText = string.Empty,
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 64
            };
            thumb.DefaultCellStyle.NullValue = null;
            thumb.DefaultCellStyle.Padding = new Padding(2);
            _grid.Columns.Add(thumb);
            _grid.Columns.Add("File", "Dosya");
            _grid.Columns.Add("Gate", "Onay durumu");
            _grid.Columns.Add("Subteam", "Alt takım");
            _grid.Columns.Add("RevVer", "Rev / Sürüm");
            _grid.Columns.Add("SentBy", "Gönderen");
            _grid.Columns.Add("SentAt", "Gönderilme");
            _grid.Columns.Add("Waiting", "Bekliyor");
            _grid.Columns.Add("Note", "Gönderim notu");
            _grid.Columns["File"]!.FillWeight = 240;
            _grid.Columns["Note"]!.FillWeight = 200;
            _grid.Columns["Gate"]!.FillWeight = 200;
            _grid.Columns["Gate"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _grid.Columns["File"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _grid.Columns["RevVer"]!.FillWeight = 90;
            _grid.Columns["Waiting"]!.FillWeight = 60;
            _grid.Columns["Note"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _grid.RowPostPaint += PaintLevelHeader;
            _grid.SelectionChanged += (_, __) =>
            {
                // Seviye başlıkları seçilmez.
                foreach (DataGridViewRow r in _grid.SelectedRows)
                {
                    if (!(r.Tag is VaultFile))
                        r.Selected = false;
                }
                UpdateButtons();
            };
            _grid.CellDoubleClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is VaultFile f)
                    _showDetails(f);
            };
            _grid.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && Selected().Count > 0)
                {
                    e.Handled = true;
                    await TransitionSelectedAsync(WorkflowAction.Approve);
                }
            };

            Controls.Add(_grid);
            Controls.Add(_summary);
            Controls.Add(top);

            FormClosed += (_, __) =>
            {
                foreach (var b in _thumbCache.Values)
                    b?.Dispose();
                _thumbCache.Clear();
            };
            Shown += (_, __) => RefreshList();
        }

        private List<VaultFile> Selected() =>
            _grid.SelectedRows.Cast<DataGridViewRow>().OrderBy(r => r.Index).Select(r => r.Tag).OfType<VaultFile>().ToList();

        /// <summary>Dosyanın seviyesi ve bekleme nedeni (son RefreshList'ten).</summary>
        private readonly Dictionary<string, ApprovalItem> _items = new Dictionary<string, ApprovalItem>(StringComparer.Ordinal);
        private string _baseSummary = string.Empty;

        private void UpdateButtons()
        {
            var sel = Selected();
            int n = sel.Count;
            // Üst seviyeler, alt seviyedeki dosyaları onaylanmadan onaylanamaz.
            var notReady = sel.Where(f => _items.TryGetValue(f.FileId, out var it) && !it.CanApproveNow).ToList();
            _btnApprove.Enabled = n > 0 && notReady.Count == 0 && !_busy;
            _btnReject.Enabled = n > 0 && !_busy;
            _btnDetails.Enabled = _btnOpen.Enabled = n == 1 && !_busy;
            _btnApprove.Text = n > 1 ? $"✔ {n} dosyayı onayla…" : "✔ Onayla…";
            _btnReject.Text = n > 1 ? $"✖ {n} dosyayı reddet…" : "✖ Reddet…";
            _summary.Text = notReady.Count == 0
                ? _baseSummary
                : $"⏳ Seçimde henüz onaylanamayan dosya var ({string.Join(", ", notReady.Take(3).Select(f => Path.GetFileName(f.RelativePath)))}): " +
                  "önce alt seviyedeki dosyaları onaylayın. Reddetmek her seviyede mümkün.";
        }

        /// <summary>Listeyi yerel kayıtlardan yeniden kurar (senkron her bittiğinde de çağrılır).</summary>
        public void RefreshList()
        {
            if (IsDisposed)
                return;
            var me = _runtime.CurrentUser.Email;
            var cfg = _runtime.VaultConfig;
            var all = _runtime.Db.GetAllFiles();
            var mine = new HashSet<string>(PendingApprovals.For(all, cfg, me).Select(f => f.FileId), StringComparer.Ordinal);
            var resolver = new VaultPathResolver(cfg);
            bool isAdmin = new RoleResolver(cfg).IsAdmin(me);

            // Seviye tüm kontroldeki dosyalara göre hesaplanır (alt parça başka bir alt takımda bekliyor olabilir);
            // listede yalnızca sizin onaylayabilecekleriniz gösterilir.
            var allPending = all.Where(f => !string.IsNullOrEmpty(f.FileId) && f.State == WorkflowState.Kontrolde).ToList();
            var index = _runtime.ReferenceIndex;
            var items = ApprovalLevels.Compute(allPending, all,
                f => (IEnumerable<FileReferenceRecord>?)index?.GetChildren(f.FileId) ?? Enumerable.Empty<FileReferenceRecord>());
            _items.Clear();
            foreach (var it in items)
                _items[it.File.FileId] = it;
            var shown = items.Where(i => mine.Contains(i.File.FileId)).ToList();

            var selectedBefore = new HashSet<string>(Selected().Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
            _grid.Rows.Clear();
            int? currentLevel = null;
            foreach (var it in shown)
            {
                var f = it.File;
                if (currentLevel != it.Level)
                {
                    currentLevel = it.Level;
                    AddLevelHeader(it.Level, shown.Count(s => s.Level == it.Level));
                }

                string gate = it.Blockers.Count > 0
                    ? "⛔ " + string.Join("; ", it.Blockers)
                    : it.WaitingFor.Count > 0
                        ? "⏳ Önce onaylanmalı: " + string.Join(", ", it.WaitingFor.Select(w => Path.GetFileName(w.RelativePath)))
                        : "✔ Onaylanabilir";
                int idx = _grid.Rows.Add(
                    GetThumbnail(f),
                    f.RelativePath,
                    gate,
                    resolver.MatchSubteam(f.RelativePath).SubteamName ?? "—",
                    $"Rev {f.Revision} · v{f.Version}",
                    "…", "…", "…", "…");
                var row = _grid.Rows[idx];
                row.Tag = f;
                row.Height = LogicalToDeviceUnits(52);
                row.Cells["Gate"].ToolTipText = it.CanApproveNow
                    ? "Onaylanmamış alt dosyası yok; şimdi onaylanabilir."
                    : gate + "\nBu dosya, alt dosyaları onaylanınca bir alt seviyeye iner.";
                row.Cells["Gate"].Style.ForeColor = it.Blockers.Count > 0 ? Color.FromArgb(190, 40, 40)
                    : it.WaitingFor.Count > 0 ? Color.FromArgb(170, 110, 0) : Color.FromArgb(30, 130, 50);
                if (!it.CanApproveNow)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(248, 248, 248);
                if (selectedBefore.Contains(f.RelativePath))
                    row.Selected = true;
                if (string.Equals(f.LastCheckInBy?.Trim(), me, StringComparison.OrdinalIgnoreCase))
                {
                    // Kendi check-in'iniz: ayarlara göre onay reddedilebilir (son karar onay anında verilir).
                    row.Cells["File"].ToolTipText = "Son check-in sizin. Kendi dosyanızı onaylamanıza ayarlar izin vermiyorsa onay reddedilir.";
                    row.DefaultCellStyle.ForeColor = Color.FromArgb(120, 120, 120);
                }
                FillSubmitInfo(row, f);
            }

            int ready = shown.Count(i => i.CanApproveNow);
            _baseSummary = shown.Count == 0
                ? "Onay bekleyen dosya yok."
                : $"{shown.Count} dosya onay bekliyor, {ready} tanesi şimdi onaylanabilir" +
                  (isAdmin ? " (yönetici: tüm alt takımlar)." : " (onaylayıcısı olduğunuz alt takımlar).") +
                  " Önce birincil onaylar onaylanır; bir montajın bütün alt dosyaları onaylanınca montaj birincil listeye iner.";
            UpdateButtons();
        }

        /// <summary>Seviye başlığı satırı (seçilemez): ne olduğu ve neden beklediği.</summary>
        private void AddLevelHeader(int level, int count)
        {
            string text = level == 1
                ? "Alt parçası olmayan ya da bütün alt parçaları onaylı dosyalar. Önce bunlar onaylanır."
                : level == 2
                    ? "Alt parçaları birincil listede bekleyen montaj ve çizimler. Birincil onaylar bitmeden onaylanamaz."
                    : $"İçindeki alt montajlar {ApprovalLevels.LevelTitle(level - 1).ToLowerInvariant()} listesinde bekliyor. " +
                      "Alt seviyeler bitmeden onaylanamaz.";
            int idx = _grid.Rows.Add(null, "", "", "", "", "", "", "", "");
            var row = _grid.Rows[idx];
            // Metin hücrelere bölünmeden satırın tamamına çizilir (RowPostPaint).
            row.Tag = new LevelHeader($"{level} · {ApprovalLevels.LevelTitle(level)} ({count})", text);
            row.Height = LogicalToDeviceUnits(30);
            row.DefaultCellStyle.BackColor = Color.FromArgb(232, 238, 248);
            row.DefaultCellStyle.SelectionBackColor = Color.FromArgb(232, 238, 248);
            row.DefaultCellStyle.SelectionForeColor = Color.Black;
        }

        private sealed class LevelHeader
        {
            public LevelHeader(string title, string text) { Title = title; Text = text; }
            public string Title { get; }
            public string Text { get; }
        }

        private void PaintLevelHeader(object? sender, DataGridViewRowPostPaintEventArgs e)
        {
            if (!(_grid.Rows[e.RowIndex].Tag is LevelHeader h) || e.Graphics == null)
                return;
            var bounds = new Rectangle(e.RowBounds.Left, e.RowBounds.Top, _grid.DisplayRectangle.Width, e.RowBounds.Height - 1);
            using (var back = new SolidBrush(Color.FromArgb(232, 238, 248)))
                e.Graphics.FillRectangle(back, bounds);
            using (var bold = new Font(_grid.Font, FontStyle.Bold))
            {
                var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                var titleRect = new Rectangle(bounds.Left + 8, bounds.Top, bounds.Width - 16, bounds.Height);
                TextRenderer.DrawText(e.Graphics, h.Title, bold, titleRect, Color.FromArgb(30, 50, 90), flags);
                int w = TextRenderer.MeasureText(e.Graphics, h.Title, bold, titleRect.Size, flags).Width;
                var textRect = new Rectangle(titleRect.Left + w + 10, bounds.Top, Math.Max(0, titleRect.Width - w - 10), bounds.Height);
                TextRenderer.DrawText(e.Graphics, "— " + h.Text, _grid.Font, textRect, Color.FromArgb(70, 70, 70), flags);
            }
        }

        /// <summary>Kontrole gönderen, zaman ve not: dosyanın geçmişindeki son "Kontrolde"ye geçiş.</summary>
        private void FillSubmitInfo(DataGridViewRow row, VaultFile f)
        {
            var key = f.FileId + "|" + f.Version + "|" + f.Revision;
            if (_submitCache.TryGetValue(key, out var cached))
            {
                ApplySubmitInfo(row, cached);
                return;
            }
            _ = LoadSubmitInfoAsync(key, f);
        }

        private async Task LoadSubmitInfoAsync(string key, VaultFile f)
        {
            HistoryEntry? entry = null;
            try
            {
                var remote = _runtime.Remote;
                if (remote != null)
                {
                    var history = await remote.GetHistoryAsync(f.FileId, CancellationToken.None);
                    entry = history
                        .Where(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Kontrolde)
                        .OrderBy(h => h.TimestampUtc)
                        .LastOrDefault();
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Onay listesi: geçmiş okunamadı ({f.RelativePath}).", ex);
            }
            if (IsDisposed)
                return;
            _submitCache[key] = entry;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is VaultFile rf && rf.FileId == f.FileId)
                    ApplySubmitInfo(row, entry);
            }
        }

        private static void ApplySubmitInfo(DataGridViewRow row, HistoryEntry? e)
        {
            if (e == null)
            {
                row.Cells["SentBy"].Value = "—";
                row.Cells["SentAt"].Value = "—";
                row.Cells["Waiting"].Value = "—";
                row.Cells["Note"].Value = string.Empty;
                return;
            }
            var local = e.TimestampUtc.ToLocalTime();
            row.Cells["SentBy"].Value = string.IsNullOrEmpty(e.UserDisplayName) ? e.UserEmail : e.UserDisplayName;
            row.Cells["SentAt"].Value = local.ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture);
            row.Cells["Waiting"].Value = FormatWaiting(DateTime.UtcNow - e.TimestampUtc);
            row.Cells["Note"].Value = string.IsNullOrWhiteSpace(e.Comment) ? "—" : e.Comment;
            row.Cells["Note"].ToolTipText = e.Comment;
        }

        private static string FormatWaiting(TimeSpan t)
        {
            if (t.TotalMinutes < 60)
                return $"{Math.Max(0, (int)t.TotalMinutes)} dk";
            if (t.TotalHours < 24)
                return $"{(int)t.TotalHours} saat";
            return $"{(int)t.TotalDays} gün";
        }

        private Bitmap? GetThumbnail(VaultFile f)
        {
            var full = Path.Combine(_runtime.ClientSettings.LocalVaultPath, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (_thumbCache.TryGetValue(full, out var bmp))
                return bmp;
            _thumbCache[full] = null;
            _ = LoadThumbnailAsync(full, f.RelativePath);
            return null;
        }

        private async Task LoadThumbnailAsync(string full, string rel)
        {
            Bitmap? small = null;
            try
            {
                if (File.Exists(full))
                {
                    int px = LogicalToDeviceUnits(96);
                    var raw = await ShellThumbnail.GetAsync(full, px);
                    if (raw != null)
                    {
                        small = await Task.Run(() =>
                        {
                            using (raw)
                            using (var trimmed = ShellThumbnail.TrimWhite(raw))
                                return ShellThumbnail.Shrink(trimmed, px);
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Onay listesi önizlemesi alınamadı: {full}", ex);
            }
            if (IsDisposed)
            {
                small?.Dispose();
                return;
            }
            _thumbCache[full] = small;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is VaultFile f && string.Equals(f.RelativePath, rel, StringComparison.OrdinalIgnoreCase))
                    row.Cells["Thumb"].Value = small;
            }
        }

        private async Task TransitionSelectedAsync(WorkflowAction action)
        {
            var files = Selected();
            if (files.Count == 0 || _busy)
                return;

            bool approve = action == WorkflowAction.Approve;
            if (approve && files.Any(f => _items.TryGetValue(f.FileId, out var it) && !it.CanApproveNow))
                return; // Üst seviye: alt seviyedekiler onaylanmadan onaylanamaz (düğme de kapalı).
            string? comment;
            using (var dlg = new ApprovalCommentDialog(approve, files.Select(f => Path.GetFileName(f.RelativePath)).ToList()))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                comment = dlg.Comment;
            }

            _busy = true;
            UseWaitCursor = true;
            UpdateButtons();
            _summary.Text = $"⏳ {files.Count} dosya {(approve ? "onaylanıyor" : "reddediliyor")}…";
            IpcResponse resp;
            try
            {
                resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
                {
                    Command = IpcCommandType.Transition,
                    FilePaths = files.Select(f => f.RelativePath).ToList(),
                    TransitionAction = action,
                    Comment = comment
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error("Bekleyen onaylar: durum geçişi başarısız.", ex);
                resp = new IpcResponse { Success = false, Message = ex.Message };
            }
            finally
            {
                _busy = false;
                UseWaitCursor = false;
            }

            VaultChanged?.Invoke(this, EventArgs.Empty);
            if (IsDisposed)
                return;
            RefreshList();
            if (resp.Success)
            {
                // Başarıda açılır pencere yok: sonuç özet satırında görünür (liste zaten güncellendi).
                _summary.Text = "✔ " + resp.Message.Replace("\n", "  ·  ");
            }
            else
            {
                MessageBox.Show(UiOwner.Of(this), resp.Message, approve ? "Onay sonucu" : "Red sonucu", MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>Onay notu (isteğe bağlı) ya da red gerekçesi (zorunlu).</summary>
    internal sealed class ApprovalCommentDialog : Form
    {
        private readonly TextBox _comment;
        private readonly bool _approve;

        public string Comment => _comment.Text.Trim();

        public ApprovalCommentDialog(bool approve, IReadOnlyList<string> fileNames)
        {
            _approve = approve;
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            Text = approve ? "Onayla" : "Reddet";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(480, 250);

            var list = fileNames.Count <= 4
                ? string.Join(", ", fileNames)
                : string.Join(", ", fileNames.Take(4)) + $" ve {fileNames.Count - 4} dosya daha";
            var intro = new Label
            {
                Location = new Point(12, 10),
                Size = new Size(456, 54),
                Text = approve
                    ? $"Onaylanacak: {list}\nRevizyon artar ve dosya \"Onaylandı\" olur."
                    : $"Reddedilecek: {list}\nDosya \"Çalışmada\" durumuna, tasarımcıya geri döner."
            };
            var lbl = new Label
            {
                Location = new Point(12, 68),
                AutoSize = true,
                Text = approve ? "Onay notu (isteğe bağlı):" : "Red gerekçesi (zorunlu; tasarımcı ne düzelteceğini görsün):"
            };
            _comment = new TextBox
            {
                Location = new Point(12, 90),
                Size = new Size(456, 110),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical
            };
            var ok = new Button { Text = approve ? "Onayla" : "Reddet", Location = new Point(292, 210), Size = new Size(84, 30) };
            var cancel = new Button { Text = "Vazgeç", DialogResult = DialogResult.Cancel, Location = new Point(384, 210), Size = new Size(84, 30) };
            ok.Click += (_, __) =>
            {
                if (!_approve && Comment.Length == 0)
                {
                    MessageBox.Show(UiOwner.Of(this), "Red gerekçesi yazın.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.AddRange(new Control[] { intro, lbl, _comment, ok, cancel });
            CancelButton = cancel;
        }
    }
}

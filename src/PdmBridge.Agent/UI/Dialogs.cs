using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using PdmBridge.Shared.UI;
using PdmBridge.Agent.Shell;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;

namespace PdmBridge.Agent.UI
{
    public sealed class CheckInDialog : Form
    {
        private readonly CheckedListBox _fileList;
        private readonly TextBox _commentBox;

        public string Comment => _commentBox.Text.Trim();
        public IReadOnlyList<string> SelectedPaths =>
            _fileList.CheckedItems.Cast<string>().ToList();

        public CheckInDialog(IEnumerable<string> paths)
        {
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            Text = "PDM Bridge — Check-in (Yeni Sürüm Yükle)";
            Size = new Size(560, 420);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;

            var lblFiles = new Label
            {
                Text = "Check-in yapılacak dosyalar (alt referanslar dahil):",
                Location = new Point(14, 14),
                AutoSize = true
            };

            _fileList = new CheckedListBox
            {
                Location = new Point(14, 38),
                Size = new Size(515, 160),
                CheckOnClick = true
            };
            foreach (var p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _fileList.Items.Add(p, true);
            }

            var lblComment = new Label
            {
                Text = "Sürüm açıklaması / yapılan değişiklik (zorunlu önerilir):",
                Location = new Point(14, 210),
                AutoSize = true
            };

            _commentBox = new TextBox
            {
                Location = new Point(14, 234),
                Size = new Size(515, 90),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical
            };

            var btnOk = new Button
            {
                Text = "Check-in Yap ve Kilidi Bırak",
                DialogResult = DialogResult.OK,
                Location = new Point(255, 336),
                Size = new Size(180, 32)
            };

            var btnCancel = new Button
            {
                Text = "İptal",
                DialogResult = DialogResult.Cancel,
                Location = new Point(445, 336),
                Size = new Size(84, 32)
            };

            Controls.AddRange(new Control[] { lblFiles, _fileList, lblComment, _commentBox, btnOk, btnCancel });
            AcceptButton = btnOk;
            CancelButton = btnCancel;
        }
    }

    public sealed class TransitionDialog : Form
    {
        private readonly ComboBox _actionCombo;
        private readonly TextBox _commentBox;
        private readonly Label _description;
        private readonly Label _commentLabel;
        private readonly List<WorkflowAction> _actions;

        private static readonly Dictionary<WorkflowAction, (string Label, string Description)> Texts =
            new Dictionary<WorkflowAction, (string, string)>
            {
                [WorkflowAction.SubmitForReview] = ("Kontrole Gönder (Çalışmada → Kontrolde)",
                    "Tasarım bitti, kontrol edilsin. Dosya donar (kimse check-out edemez) ve onaylayıcıların \"Bekleyen Onaylar\" " +
                    "listesine düşer."),
                [WorkflowAction.Approve] = ("Onayla (Kontrolde → Onaylandı, revizyon artar)",
                    "Dosyanın resmi hali bu olur ve revizyon bir artar (Rev 00 → 01). Montaj/çizimde kullandığı parçalar onaylı " +
                    "olmalı ya da onlarla birlikte seçilmeli."),
                [WorkflowAction.Reject] = ("Reddet (Kontrolde → Çalışmada)",
                    "Dosya tasarımcıya geri döner, revizyon değişmez. Açıklamaya neyin düzeltileceğini yazın; geçmişte kalır."),
                [WorkflowAction.StartNewRevision] = ("Yeni Revizyon Başlat (Onaylandı → Çalışmada)",
                    "Onaylı dosya yeniden düzenlenebilir olur. Revizyon numarası şimdi değil, değişiklik tekrar onaylanınca artar; " +
                    "onaylı hali arşivde kalır."),
                [WorkflowAction.MarkObsolete] = ("İptal Et / Obsolete (→ İptal)",
                    "Dosya artık kullanılmıyor olarak işaretlenir ve donar. Silinmez, gizlenmez, geçmişi korunur. İptal edilmiş " +
                    "parçayı kullanan montaj onaylanamaz."),
                [WorkflowAction.RestoreToWork] = ("İptalden Çalışmaya Geri Al (İptal → Çalışmada)",
                    "İptal edilmiş dosya yeniden düzenlenebilir olur (yanlışlıkla iptal edildiyse ya da tekrar gerekirse).")
            };

        /// <summary>Yöneticinin akış dışı geçişleri (seçili dosyaların durumuna göre).</summary>
        private static readonly Dictionary<WorkflowAction, (string Label, string Description)> OverrideTexts =
            new Dictionary<WorkflowAction, (string, string)>
            {
                [WorkflowAction.SubmitForReview] = ("⚠ Tekrar Kontrole Al (→ Kontrolde)",
                    "Dosya yeniden kontrol aşamasına alınır, revizyon değişmez; onaylanırsa revizyon bir artar."),
                [WorkflowAction.Approve] = ("⚠ Doğrudan Onayla (→ Onaylandı, kontrol atlanır)",
                    "Kontrol aşaması atlanır, revizyon bir artar. Kullandığı parçaların onaylı olması kuralı yine geçerli."),
                [WorkflowAction.MarkObsolete] = ("⚠ İptal Et (Kontrolde → İptal)",
                    "Kontroldeki dosya reddedilmeden iptal edilir. Silinmez, gizlenmez, geçmişi korunur.")
            };

        private readonly Func<WorkflowAction, bool> _isOverride;
        private readonly CheckBox? _includeChildren;

        /// <summary>Kontrole gönderirken montajların alt parçaları da gönderilsin.</summary>
        public bool IncludeChildren => _includeChildren != null && _includeChildren.Enabled && _includeChildren.Checked &&
                                       SelectedAction == WorkflowAction.SubmitForReview;
        private bool SelectedIsOverride => _isOverride(SelectedAction);

        public WorkflowAction SelectedAction => _actions[_actionCombo.SelectedIndex];
        public string Comment => _commentBox.Text.Trim();

        /// <summary>Tüm işlemleri gösterir (dosya/yetki bilgisinin olmadığı komut satırı yolu).</summary>
        private static string DescribeChildPlan(ChildSubmitPlan plan)
        {
            string Names(IEnumerable<VaultFile> files) => string.Join(", ", files.Select(f => Path.GetFileName(f.RelativePath)));
            var lines = new List<string>
            {
                "Montaj, kullandığı her parça onaylanmadan onaylanamaz. İşaretliyse alt parçalar montajla birlikte kontrole " +
                "gider: onaylayıcı önce parçaları (birincil onay), sonra alt montajları ve montajı (ikincil, üçüncül…) onaylar."
            };
            if (plan.ToSubmit.Count > 0)
                lines.Add($"• Gönderilecek ({plan.ToSubmit.Count}): {Names(plan.ToSubmit)}");
            else
                lines.Add("• Gönderilecek alt parça yok.");
            if (plan.AlreadyApproved.Count > 0)
                lines.Add($"• Zaten onaylı, tekrar onaya gelmez, revizyonu değişmez ({plan.AlreadyApproved.Count}): {Names(plan.AlreadyApproved)}");
            if (plan.AlreadyInReview.Count > 0)
                lines.Add($"• Zaten kontrolde ({plan.AlreadyInReview.Count}): {Names(plan.AlreadyInReview)}");
            foreach (var (name, reason) in plan.CannotSubmit)
                lines.Add($"⛔ {name}: {reason}");
            return string.Join(Environment.NewLine, lines);
        }

        public TransitionDialog(WorkflowAction defaultAction = WorkflowAction.SubmitForReview)
            : this(AvailableTransitions.Order, defaultAction, null, null)
        {
        }

        /// <param name="allowed">Gösterilecek işlemler (seçili dosyaların durumuna ve kullanıcının yetkisine göre).</param>
        /// <param name="header">Üstte gösterilecek bilgi (seçili dosyalar, uyarılar).</param>
        /// <param name="isOverride">İşlem yöneticinin akış dışı yetkisiyle mi yapılıyor (uyarı + zorunlu gerekçe).</param>
        public TransitionDialog(IReadOnlyList<WorkflowAction> allowed, WorkflowAction? defaultAction, string? header,
            Func<WorkflowAction, bool>? isOverride, ChildSubmitPlan? childPlan = null)
        {
            _isOverride = isOverride ?? (_ => false);
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            _actions = allowed.Count > 0 ? allowed.ToList() : AvailableTransitions.Order.ToList();

            Text = "PDM Bridge — Durum ve Revizyon Geçişi";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            int y = 12;
            var controls = new List<Control>();
            if (!string.IsNullOrEmpty(header))
            {
                var size = TextRenderer.MeasureText(header, Font, new Size(475, int.MaxValue), TextFormatFlags.WordBreak);
                controls.Add(new Label { Text = header, Location = new Point(14, y), Size = new Size(475, size.Height + 4) });
                y += size.Height + 12;
            }

            controls.Add(new Label { Text = "Uygulanacak iş akışı adımı:", Location = new Point(14, y), AutoSize = true });
            y += 22;
            _actionCombo = new ComboBox
            {
                Location = new Point(14, y),
                Size = new Size(475, 28),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            foreach (var a in _actions)
                _actionCombo.Items.Add(_isOverride(a) && OverrideTexts.ContainsKey(a) ? OverrideTexts[a].Label : Texts[a].Label);
            controls.Add(_actionCombo);
            y += 32;

            _description = new Label
            {
                Location = new Point(14, y),
                Size = new Size(475, 64),
                ForeColor = Color.FromArgb(80, 80, 80)
            };
            controls.Add(_description);
            y += 70;

            _commentLabel = new Label { Location = new Point(14, y), AutoSize = true };
            controls.Add(_commentLabel);
            y += 22;
            _commentBox = new TextBox
            {
                Location = new Point(14, y),
                Size = new Size(475, 90),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical
            };
            controls.Add(_commentBox);
            y += 102;

            // Montaj kontrole gönderilirken alt parçalar: onaylayıcı önce parçaları (birincil), sonra montajı onaylar.
            if (childPlan != null && !childPlan.IsEmpty)
            {
                _includeChildren = new CheckBox
                {
                    Text = $"Alt parçaları ve alt montajları da kontrole gönder ({childPlan.ToSubmit.Count})",
                    Location = new Point(14, y),
                    AutoSize = true,
                    Checked = childPlan.ToSubmit.Count > 0,
                    Enabled = childPlan.ToSubmit.Count > 0,
                    Font = new Font(Font, FontStyle.Bold)
                };
                controls.Add(_includeChildren);
                y += 26;
                var details = new TextBox
                {
                    Location = new Point(14, y),
                    Size = new Size(475, 110),
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    BackColor = SystemColors.Window,
                    Text = DescribeChildPlan(childPlan)
                };
                controls.Add(details);
                y += 118;
                _actionCombo.SelectedIndexChanged += (_, __) =>
                {
                    bool submit = SelectedAction == WorkflowAction.SubmitForReview;
                    _includeChildren.Enabled = submit && childPlan.ToSubmit.Count > 0;
                    details.Enabled = submit;
                };
            }

            var btnOk = new Button { Text = "Uygula", Location = new Point(305, y), Size = new Size(90, 32) };
            var btnCancel = new Button
            {
                Text = "Vazgeç",
                DialogResult = DialogResult.Cancel,
                Location = new Point(400, y),
                Size = new Size(89, 32)
            };
            btnOk.Click += (_, __) =>
            {
                if (SelectedAction == WorkflowAction.Reject && Comment.Length == 0)
                {
                    MessageBox.Show(UiOwner.Of(this), "Red gerekçesi yazın (tasarımcı neyi düzelteceğini görsün).", Text,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (SelectedIsOverride)
                {
                    if (Comment.Length == 0)
                    {
                        MessageBox.Show(UiOwner.Of(this), "Kural dışı geçiş için gerekçe yazın; geçmişe işlenecek.", Text,
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (MessageBox.Show(UiOwner.Of(this), "Bu geçiş normal onay akışının dışında. Yönetici yetkinizle yapılacak ve " +
                            "dosyanın geçmişine \"kural dışı geçiş\" olarak işlenecek.\n\nDevam edilsin mi?", Text,
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            controls.Add(btnOk);
            controls.Add(btnCancel);
            ClientSize = new Size(503, y + 44);

            _actionCombo.SelectedIndexChanged += (_, __) =>
            {
                var a = SelectedAction;
                bool ov = SelectedIsOverride;
                _description.Text = ov && OverrideTexts.ContainsKey(a)
                    ? "Kural dışı geçiş (yönetici yetkisi): " + OverrideTexts[a].Description + " Gerekçe zorunlu; geçmişe ayrıca işlenir."
                    : Texts[a].Description;
                _description.ForeColor = ov ? Color.FromArgb(190, 90, 0) : Color.FromArgb(80, 80, 80);
                _commentLabel.Text = ov
                    ? "Gerekçe (zorunlu, kural dışı geçiş):"
                    : a == WorkflowAction.Reject
                    ? "Red gerekçesi (zorunlu):"
                    : a == WorkflowAction.MarkObsolete
                        ? "İptal nedeni (ör. yerine pim_C kullanılıyor):"
                        : "Açıklama (isteğe bağlı):";
            };
            int defaultIdx = defaultAction.HasValue ? _actions.IndexOf(defaultAction.Value) : -1;
            _actionCombo.SelectedIndex = defaultIdx >= 0 ? defaultIdx : 0;

            Controls.AddRange(controls.ToArray());
            AcceptButton = btnOk;
            CancelButton = btnCancel;
        }
    }

    public sealed class HistoryForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly VaultFile _vaultFile;
        private readonly DataGridView _grid;
        private List<HistoryEntry> _entries = new List<HistoryEntry>();

        public HistoryForm(AgentRuntime runtime, VaultFile vaultFile)
        {
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            _runtime = runtime;
            _vaultFile = vaultFile;

            Text = $"Sürüm ve Onay Geçmişi — {vaultFile.RelativePath}";
            Size = new Size(920, 520);
            StartPosition = FormStartPosition.CenterParent;

            var topPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 44,
                Padding = new Padding(8, 6, 8, 6)
            };

            var btnDownloadFile = new Button
            {
                Text = "⬇️ Seçili Sürümü Farklı Kaydet",
                AutoSize = true
            };
            btnDownloadFile.Click += async (_, __) => await DownloadSelectedVersionAsync();

            var btnExportBundle = new Button
            {
                Text = "📦 Montajı O Tarihteki Alt Parçalarıyla Klasöre İndir",
                AutoSize = true
            };
            btnExportBundle.Click += async (_, __) => await ExportHistoricalBundleAsync();

            topPanel.Controls.Add(btnDownloadFile);
            topPanel.Controls.Add(btnExportBundle);

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };

            _grid.Columns.Add("Ver", "Sürüm");
            _grid.Columns.Add("Rev", "Rev");
            _grid.Columns.Add("Event", "İşlem");
            _grid.Columns.Add("State", "Durum");
            _grid.Columns.Add("User", "Kullanıcı");
            _grid.Columns.Add("Time", "Tarih (Yerel)");
            _grid.Columns.Add("Comment", "Açıklama");
            _grid.Columns.Add("ArchivePath", "Drive Sürüm Arşivi Yolu");

            Controls.Add(_grid);
            Controls.Add(topPanel);

            Shown += async (_, __) => await LoadHistoryAsync();
        }

        private async System.Threading.Tasks.Task LoadHistoryAsync()
        {
            if (_runtime.Remote == null || string.IsNullOrEmpty(_vaultFile.FileId))
                return;

            try
            {
                var list = await _runtime.Remote.GetHistoryAsync(_vaultFile.FileId, CancellationToken.None);
                _entries = list.ToList();
                _grid.Rows.Clear();

                foreach (var e in _entries)
                {
                    _grid.Rows.Add(
                        $"v{e.Version}",
                        $"Rev {e.Revision}",
                        e.EventType,
                        e.ToState.ToDisplayText(),
                        $"{e.UserDisplayName} ({e.UserEmail})",
                        e.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                        e.Comment,
                        e.VersionArchivePath);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"Geçmiş yüklenemedi: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task DownloadSelectedVersionAsync()
        {
            if (_grid.SelectedRows.Count == 0 || _runtime.VersionArchive == null)
                return;

            var idx = _grid.SelectedRows[0].Index;
            if (idx < 0 || idx >= _entries.Count)
                return;

            var entry = _entries[idx];
            using var sfd = new SaveFileDialog
            {
                Title = $"v{entry.Version} (Rev {entry.Revision}) Sürümünü Kaydet",
                FileName = Path.GetFileName(_vaultFile.RelativePath)
            };

            if (sfd.ShowDialog(this) != DialogResult.OK)
                return;

            try
            {
                await _runtime.VersionArchive.DownloadVersionToFileAsync(entry, sfd.FileName, CancellationToken.None);
                MessageBox.Show(UiOwner.Of(this), $"Sürüm indirildi:\n{sfd.FileName}", "Tamamlandı", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"İndirme hatası: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task ExportHistoricalBundleAsync()
        {
            if (_grid.SelectedRows.Count == 0 || _runtime.VersionArchive == null)
                return;

            var idx = _grid.SelectedRows[0].Index;
            if (idx < 0 || idx >= _entries.Count)
                return;

            var entry = _entries[idx];
            using var fbd = new FolderBrowserDialog
            {
                Description = $"v{entry.Version} montaj ve referanslarının indirileceği boş bir klasör seçin"
            };

            if (fbd.ShowDialog(this) != DialogResult.OK)
                return;

            try
            {
                var exported = await _runtime.VersionArchive.ExportHistoricalAssemblyBundleAsync(
                    _vaultFile.FileId,
                    _vaultFile.RelativePath,
                    entry.Version,
                    fbd.SelectedPath,
                    CancellationToken.None);

                MessageBox.Show(
                    UiOwner.Of(this),
                    $"Toplam {exported.Count} dosya orijinal adlarıyla indirildi:\n{fbd.SelectedPath}",
                    "Montaj Paketi İndirildi",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"Montaj paketi indirilemedi: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public sealed class StorageForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly Label _lblSummary;
        private readonly ProgressBar _progressBar;
        private readonly DataGridView _subteamGrid;
        private readonly DataGridView _largestGrid;

        public StorageForm(AgentRuntime runtime)
        {
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            _runtime = runtime;
            Text = "PDM Bridge — Google Drive Depolama Paneli (500 GB)";
            Size = new Size(840, 560);
            StartPosition = FormStartPosition.CenterParent;

            _lblSummary = new Label
            {
                Location = new Point(14, 14),
                Size = new Size(800, 24),
                Font = new Font(Font, FontStyle.Bold),
                Text = "Depolama kullanımı hesaplanıyor..."
            };

            _progressBar = new ProgressBar
            {
                Location = new Point(14, 42),
                Size = new Size(795, 22),
                Minimum = 0,
                Maximum = 100
            };

            var lblSubteams = new Label
            {
                Location = new Point(14, 74),
                AutoSize = true,
                Text = "Alt Takım Bazında Kullanım:"
            };

            _subteamGrid = new DataGridView
            {
                Location = new Point(14, 96),
                Size = new Size(795, 165),
                ReadOnly = true,
                AllowUserToAddRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            _subteamGrid.Columns.Add("Subteam", "Alt Takım");
            _subteamGrid.Columns.Add("Size", "Kullanılan Alan");

            var lblLargest = new Label
            {
                Location = new Point(14, 272),
                AutoSize = true,
                Text = "En Büyük 25 Dosya:"
            };

            _largestGrid = new DataGridView
            {
                Location = new Point(14, 294),
                Size = new Size(795, 210),
                ReadOnly = true,
                AllowUserToAddRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            _largestGrid.Columns.Add("Path", "Dosya Yolu");
            _largestGrid.Columns.Add("RevVer", "Rev / Sürüm");
            _largestGrid.Columns.Add("Size", "Boyut");

            Controls.AddRange(new Control[]
            {
                _lblSummary, _progressBar, lblSubteams, _subteamGrid, lblLargest, _largestGrid
            });

            Shown += async (_, __) => await LoadReportAsync();
        }

        private async System.Threading.Tasks.Task LoadReportAsync()
        {
            if (_runtime.StorageMonitor == null)
            {
                _lblSummary.Text = "Drive bağlantısı yok.";
                return;
            }

            try
            {
                var rep = await _runtime.StorageMonitor.BuildReportAsync(_runtime.VaultConfig, CancellationToken.None);
                _progressBar.Value = (int)Math.Min(100, Math.Round(rep.UsagePercent));
                _lblSummary.Text =
                    $"Toplam: {FormatBytes(rep.TotalUsedBytes)} / {FormatBytes(rep.QuotaBytes)} (%{rep.UsagePercent:F1}) — " +
                    $"Aktif Dosyalar: {FormatBytes(rep.WorkingFilesBytes)} | _Versiyonlar Arşivi: {FormatBytes(rep.VersionArchiveBytes)}";

                if (rep.IsWarningThresholdExceeded)
                {
                    _lblSummary.ForeColor = Color.DarkRed;
                }

                _subteamGrid.Rows.Clear();
                foreach (var kv in rep.SubteamBytes.OrderByDescending(k => k.Value))
                {
                    _subteamGrid.Rows.Add(kv.Key, FormatBytes(kv.Value));
                }

                _largestGrid.Rows.Clear();
                foreach (var f in rep.LargestFiles)
                {
                    _largestGrid.Rows.Add(f.RelativePath, $"Rev {f.Revision} · v{f.Version}", FormatBytes(f.Size));
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                _lblSummary.Text = $"Hata: {ex.Message}";
            }
        }

        private static string FormatBytes(long bytes)
        {
            const double gb = 1024.0 * 1024 * 1024;
            const double mb = 1024.0 * 1024;
            if (bytes >= gb) return $"{bytes / gb:F2} GB";
            if (bytes >= mb) return $"{bytes / mb:F2} MB";
            return $"{bytes / 1024.0:F1} KB";
        }
    }

    public sealed class SetupAndAdminForm : Form
    {
        private readonly AgentRuntime _runtime;
        private readonly TextBox _txtLocalVault;
        private readonly TextBox _txtRootFolderId;
        private readonly TextBox _txtSharedDriveId;
        private readonly ComboBox _cmbAuthMode;
        private readonly TextBox _txtCredentialsPath;
        private readonly TextBox _txtDisplayName;
        private readonly CheckBox _chkStartWithWindows;
        private readonly CheckBox _chkExplorerMenu;
        private readonly TextBox _txtVaultJson;
        private readonly Button _btnSaveVaultJson;
        private readonly Button _btnPreviewCreateFolders;
        private readonly Button _btnExportTeamBundle;
        private readonly Label _lblAdminLockNotice;
        private readonly DataGridView _locksGrid;

        // Role Management UI Controls
        private readonly DataGridView _rolesGrid;
        private readonly TextBox _txtRoleEmail;
        private readonly ComboBox _cmbRoleType;
        private readonly CheckedListBox _clbRoleSubteams;
        private readonly Button _btnAssignRole;
        private readonly Button _btnRemoveRole;
        private readonly Button _btnMakeMeAdmin;

        private List<RegisteredUserRecord> _registeredUsers = new List<RegisteredUserRecord>();

        private bool IsCurrentUserOrBootstrapAdmin()
        {
            var admins = _runtime.VaultConfig.Admins;
            if (admins == null || admins.Count == 0)
                return true; // İlk kurulum (henüz admin atanmamışken kuran kişi admin olur)

            var roleResolver = new PdmBridge.Core.Workflow.RoleResolver(_runtime.VaultConfig);
            if (!roleResolver.IsAdmin(_runtime.CurrentUser.Email))
                return false;

            // Eğer vault.json kriptografik olarak imzalanmışsa, rol değiştirecek bilgisayarda Admin Özel Anahtarı da bulunmalıdır
            if (!string.IsNullOrWhiteSpace(_runtime.VaultConfig.AdminSignature))
                return VaultSecurity.HasLocalAdminPrivateKey();

            return true;
        }

        public SetupAndAdminForm(AgentRuntime runtime)
        {
            HoverTips.Install(this); // Yerleşik ipuçları pencere değişince asılı kalıyordu
            // Kodla çizilen formlarda ölçek bilgisi yoksa %125/%150 ekranlarda yazılar büyür ama sabit piksel boyutları büyümez.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            _runtime = runtime;
            var cs = runtime.ClientSettings;

            Text = $"PDM Bridge {PdmBridge.Core.AppVersion.Display} — Bağlantı, Klasör Yapısı (vault.json) ve Yönetici Ayarları";
            Size = new Size(1000, 700);
            MinimumSize = new Size(840, 600);
            StartPosition = FormStartPosition.CenterParent;

            var tabs = new TabControl { Dock = DockStyle.Fill };

            // TAB 1: Client & Auth Settings
            var tabClient = new TabPage("1. Bağlantı ve Yerel Kasa");
            int y = 18;

            tabClient.Controls.Add(new Label { Text = "Yerel Kasa Klasörü (Drive for Desktop klasörü OLMAMALI):", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _txtLocalVault = new TextBox { Text = cs.LocalVaultPath, Location = new Point(16, y), Size = new Size(640, 26) };
            var btnBrowseLocal = new Button { Text = "Seç...", Location = new Point(664, y - 1), Size = new Size(90, 28) };
            btnBrowseLocal.Click += (_, __) =>
            {
                using var fbd = new FolderBrowserDialog { SelectedPath = _txtLocalVault.Text };
                if (fbd.ShowDialog(this) == DialogResult.OK)
                    _txtLocalVault.Text = fbd.SelectedPath;
            };
            tabClient.Controls.AddRange(new Control[] { _txtLocalVault, btnBrowseLocal });

            y += 38;
            tabClient.Controls.Add(new Label { Text = "Google Drive Kasa Kök Klasör ID'si (URL'deki folders/<ID> kısmı):", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _txtRootFolderId = new TextBox { Text = cs.VaultRootFolderId, Location = new Point(16, y), Size = new Size(738, 26) };
            tabClient.Controls.Add(_txtRootFolderId);

            y += 38;
            tabClient.Controls.Add(new Label { Text = "Shared Drive (Ortak Drive) ID'si (opsiyonel):", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _txtSharedDriveId = new TextBox { Text = cs.SharedDriveId ?? string.Empty, Location = new Point(16, y), Size = new Size(738, 26) };
            tabClient.Controls.Add(_txtSharedDriveId);

            y += 38;
            tabClient.Controls.Add(new Label { Text = "Google Kimlik Doğrulama Yöntemi:", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _cmbAuthMode = new ComboBox
            {
                Location = new Point(16, y),
                Size = new Size(420, 28),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbAuthMode.Items.Add("Kişisel / Üniversite Google Hesabı (OAuth Desktop JSON)");
            _cmbAuthMode.Items.Add("Yedek: Ortak Servis Hesabı (Service Account JSON)");
            _cmbAuthMode.SelectedIndex = cs.AuthMode == AuthMode.ServiceAccount ? 1 : 0;
            tabClient.Controls.Add(_cmbAuthMode);

            y += 38;
            tabClient.Controls.Add(new Label { Text = "OAuth client_secret.json veya Servis Hesabı JSON Dosyası:", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _txtCredentialsPath = new TextBox
            {
                Text = cs.AuthMode == AuthMode.ServiceAccount ? cs.ServiceAccountJsonPath : cs.ClientSecretsFilePath,
                Location = new Point(16, y),
                Size = new Size(640, 26)
            };
            var btnBrowseCred = new Button { Text = "Seç...", Location = new Point(664, y - 1), Size = new Size(90, 28) };
            btnBrowseCred.Click += (_, __) =>
            {
                using var ofd = new OpenFileDialog { Filter = "JSON Dosyaları (*.json)|*.json" };
                if (ofd.ShowDialog(this) == DialogResult.OK)
                    _txtCredentialsPath.Text = ofd.FileName;
            };
            tabClient.Controls.AddRange(new Control[] { _txtCredentialsPath, btnBrowseCred });

            y += 38;
            tabClient.Controls.Add(new Label { Text = "Görünen Adınız (Kilitlerde ve geçmişte görünür):", Location = new Point(16, y), AutoSize = true });
            y += 22;
            _txtDisplayName = new TextBox { Text = cs.ConfiguredUserDisplayName, Location = new Point(16, y), Size = new Size(360, 26) };
            tabClient.Controls.Add(_txtDisplayName);

            y += 36;
            _chkStartWithWindows = new CheckBox { Text = "Windows açılışında otomatik başlat", Checked = cs.StartWithWindows, Location = new Point(16, y), AutoSize = true };
            _chkExplorerMenu = new CheckBox { Text = "Windows Gezgini sağ tık menüsüne 'PDM Bridge' ekle", Checked = cs.RegisterExplorerMenu, Location = new Point(300, y), AutoSize = true };
            tabClient.Controls.AddRange(new Control[] { _chkStartWithWindows, _chkExplorerMenu });

            y += 40;
            var btnSaveConnect = new Button
            {
                Text = "🔵 Google ile Giriş Yap ve Kasaya Bağlan",
                Location = new Point(16, y),
                Size = new Size(310, 40),
                BackColor = Color.FromArgb(26, 115, 232),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font(Font, FontStyle.Bold)
            };
            btnSaveConnect.Click += async (_, __) => await SaveAndConnectAsync();
            tabClient.Controls.Add(btnSaveConnect);

            _btnExportTeamBundle = new Button
            {
                Text = "📦 Takım İçin Hazır Pakete Kaydet (team-config.json)",
                Location = new Point(340, y),
                Size = new Size(340, 40)
            };
            _btnExportTeamBundle.Click += (_, __) => ExportTeamBundleForDistribution();
            tabClient.Controls.Add(_btnExportTeamBundle);

            // TAB 2: Vault Folder Structure & vault.json (ONLY ADMIN CAN EDIT!)
            var tabVault = new TabPage("2. Klasör Yapısı ve Alt Takımlar (Sadece Yönetici)");
            _lblAdminLockNotice = new Label
            {
                Dock = DockStyle.Top,
                Height = 48,
                Padding = new Padding(8),
                Text = "Kasa formatı, sezon klasörü (FS2026), alt takımlar ve versiyon klasörü (_Versiyonlar) yalnızca Yönetici (Admin) tarafından düzenlenebilir:"
            };

            _txtVaultJson = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                Font = new Font("Consolas", 9.5f),
                Text = _runtime.VaultConfig.ToJson()
            };

            // Düğme metinleri uzun; pencere dar kalırsa alt satıra sarılıp kesilmesin diye çubuk içeriğe göre büyür.
            var bottomVaultBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Padding = new Padding(8, 6, 8, 6)
            };

            _btnSaveVaultJson = new Button
            {
                Text = "💾 vault.json Ayarlarını Kaydet (Sadece Yönetici)",
                AutoSize = true
            };
            _btnSaveVaultJson.Click += async (_, __) => await SaveVaultConfigOnlyAsync();

            _btnPreviewCreateFolders = new Button
            {
                Text = "📁 Klasör Yapısını Önizle ve Onaylayarak Oluştur... (Sadece Yönetici)",
                AutoSize = true
            };
            _btnPreviewCreateFolders.Click += async (_, __) => await PreviewAndCreateFoldersAsync();

            bottomVaultBar.Controls.Add(_btnSaveVaultJson);
            bottomVaultBar.Controls.Add(_btnPreviewCreateFolders);

            var seasonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Padding = new Padding(8, 6, 8, 6)
            };
            seasonPanel.Controls.Add(new Label
            {
                Text = "Aktif Sezon / Araç Klasör Adı (Örn: MEF27, MEF28):",
                AutoSize = true,
                Padding = new Padding(0, 6, 4, 0)
            });
            var txtQuickSeason = new TextBox
            {
                Text = _runtime.VaultConfig.SeasonFolder,
                Width = 140
            };
            var btnApplySeason = new Button
            {
                Text = "🔄 Sezon Adını Tüm Alt Takımlara Uygula",
                AutoSize = true
            };
            btnApplySeason.Click += (_, __) =>
            {
                if (!IsCurrentUserOrBootstrapAdmin())
                    return;
                try
                {
                    var cfg = VaultConfig.FromJson(_txtVaultJson.Text);
                    cfg.ChangeSeasonFolder(txtQuickSeason.Text.Trim());
                    _txtVaultJson.Text = cfg.ToJson();
                }
                catch (Exception ex)
                {
                    PdmLog.Error(ex);
                    MessageBox.Show(UiOwner.Of(this), ex.Message, "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            var btnStandardLayout = new Button
            {
                Text = "📐 Standart Klasör Yapısını Yükle",
                AutoSize = true
            };
            HoverTips.SetStatic(btnStandardLayout,
                "Alt takımları standart yapıya çevirir: 00_VH_Vehicle, 10_CH_Chassis, 20_SU_Suspension, " +
                "30_PT_Powertrain_Drivetrain, 40_EL_Electronics, 50_SW_Software (her biri 00_Master, 01_Parts, " +
                "02_Subassemblies, 03_Drawings) ve 99_SP_Standard_Parts. Kontrolcüler ve isimlendirme kuralları aktarılır. " +
                "Sadece aşağıdaki metni değiştirir; uygulamak için 'Klasör Yapısını Önizle ve Onaylayarak Oluştur'a basın.");
            btnStandardLayout.Click += (_, __) =>
            {
                if (!IsCurrentUserOrBootstrapAdmin())
                    return;
                try
                {
                    var cfg = VaultConfig.FromJson(_txtVaultJson.Text);
                    if (!string.IsNullOrWhiteSpace(txtQuickSeason.Text))
                        cfg.SeasonFolder = txtQuickSeason.Text.Trim().Replace('\\', '/').Trim('/');
                    StandardVaultLayout.ApplyTo(cfg);
                    _txtVaultJson.Text = cfg.ToJson();
                    MessageBox.Show(UiOwner.Of(this),
                        "Standart klasör yapısı aşağıdaki vault.json metnine yüklendi (henüz Drive'a yazılmadı).\n\n" +
                        "Mevcut dosyaları yeni yerlerine taşımak için '📁 Klasör Yapısını Önizle ve Onaylayarak Oluştur...' " +
                        "butonuna basın; hangi dosyanın nereye gideceğini onaydan önce gösterir.",
                        "Standart Yapı", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    PdmLog.Error(ex);
                    MessageBox.Show(UiOwner.Of(this), ex.Message, "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            // Parça isimlendirme listesi (Google Sheet): yönetici şablonu yükler, herkes açıp düzenleyebilir.
            var btnNamingUpload = new Button { Text = "📋 İsimlendirme Listesini Yükle (Google Sheet)…", AutoSize = true };
            HoverTips.SetStatic(btnNamingUpload,
                "İsimlendirme şablonunu (xlsx: Takımlar, Alt Sistemler, Türler sayfaları) kasaya Google Sheet olarak yükler. " +
                "Yön belirteçleri için \"Yönler\" sayfası yoksa eklenir. Sheet'e eklenen satırlar birkaç dakika içinde herkesin " +
                "parça adı seçim ekranına gelir. Düzenleme yetkisini Drive'dan verin.");
            btnNamingUpload.Click += async (_, __) =>
            {
                if (!IsCurrentUserOrBootstrapAdmin())
                    return;
                var remote = _runtime.Remote;
                if (remote == null)
                {
                    MessageBox.Show(UiOwner.Of(this), "Önce Drive bağlantısını kurun.", "İsimlendirme Listesi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using var open = new OpenFileDialog
                {
                    Title = "İsimlendirme şablonunu seçin",
                    Filter = "Excel çalışma kitabı (*.xlsx)|*.xlsx",
                    InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
                };
                if (open.ShowDialog(this) != DialogResult.OK)
                    return;
                if (_runtime.Naming.SheetUrl != null &&
                    MessageBox.Show(UiOwner.Of(this), "Kasada zaten bir isimlendirme listesi var. Yeni yüklenen liste onun yerine geçer (eskisi Drive'da kalır, " +
                                          "elle silebilirsiniz). Devam edilsin mi?", "İsimlendirme Listesi",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                    return;
                UseWaitCursor = true;
                try
                {
                    byte[] bytes;
                    using (var fs = new FileStream(open.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) // Excel'de açıkken de
                    using (var ms = new MemoryStream())
                    {
                        fs.CopyTo(ms);
                        bytes = ms.ToArray();
                    }
                    var url = await _runtime.Naming.UploadTemplateAsync(remote, _runtime.VaultConfig, bytes, System.Threading.CancellationToken.None);
                    var c = _runtime.Naming.Current;
                    if (MessageBox.Show(UiOwner.Of(this),
                            $"Liste Google Sheet olarak yüklendi: {c.Teams.Count} takım, {c.Subsystems.Count} alt sistem, {c.Types.Count} tür, " +
                            $"{c.Directions.Count} yön.\n\nEkibin düzenleyebilmesi için Sheet'i Drive'da paylaşın (kasanın paylaşımı yeterliyse ek bir şey gerekmez).\n\n" +
                            "Sheet şimdi açılsın mı?", "İsimlendirme Listesi", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    PdmLog.Error("İsimlendirme listesi yüklenemedi.", ex);
                    MessageBox.Show(UiOwner.Of(this), "Yüklenemedi:\n" + ex.Message, "İsimlendirme Listesi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    UseWaitCursor = false;
                }
            };
            var btnNamingOpen = new Button { Text = "Listeyi Aç", AutoSize = true };
            HoverTips.SetStatic(btnNamingOpen, "Parça isimlendirme listesini (Google Sheet) tarayıcıda açar.");
            btnNamingOpen.Click += (_, __) =>
            {
                var url = _runtime.Naming.SheetUrl;
                if (url == null)
                {
                    MessageBox.Show(UiOwner.Of(this), "Kasada henüz isimlendirme listesi yok; yönetici \"İsimlendirme Listesini Yükle\" ile yükleyebilir. " +
                                          "O zamana kadar yerleşik liste kullanılır.", "İsimlendirme Listesi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            };

            seasonPanel.Controls.Add(txtQuickSeason);
            seasonPanel.Controls.Add(btnApplySeason);
            seasonPanel.Controls.Add(btnStandardLayout);
            seasonPanel.Controls.Add(btnNamingUpload);
            seasonPanel.Controls.Add(btnNamingOpen);

            tabVault.Controls.Add(_txtVaultJson);
            tabVault.Controls.Add(bottomVaultBar);
            tabVault.Controls.Add(seasonPanel);
            tabVault.Controls.Add(_lblAdminLockNotice);

            // TAB 3: Active Locks & Admin Force Unlock
            var tabLocks = new TabPage("3. Aktif Kilitler (Yönetici Force Unlock)");
            var topLocksBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8, 6, 8, 6) };
            var btnRefreshLocks = new Button { Text = "🔄 Kilitleri Yenile", AutoSize = true };
            btnRefreshLocks.Click += async (_, __) => await RefreshLocksGridAsync();
            var btnForceUnlock = new Button { Text = "🔓 Seçili Kilidi Zorla Aç (Yönetici)", AutoSize = true };
            btnForceUnlock.Click += async (_, __) => await ForceUnlockSelectedAsync();
            topLocksBar.Controls.AddRange(new Control[] { btnRefreshLocks, btnForceUnlock });

            _locksGrid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            _locksGrid.Columns.Add("FileId", "Dosya ID");
            _locksGrid.Columns.Add("Path", "Dosya Yolu");
            _locksGrid.Columns.Add("Owner", "Kilitleyen");
            _locksGrid.Columns.Add("Machine", "Bilgisayar");
            _locksGrid.Columns.Add("Time", "Kilit Zamanı");

            tabLocks.Controls.Add(_locksGrid);
            tabLocks.Controls.Add(topLocksBar);

            // TAB 4 (placed as 2nd tab): Visual User & Role Management synced via Drive (.pdmbridge/vault.json)
            var tabRoles = new TabPage("2. Kullanıcı ve Rol Yönetimi (Drive)");
            var pnlRoleTop = new Panel { Dock = DockStyle.Top, Height = 195, Padding = new Padding(12) };

            _btnMakeMeAdmin = new Button
            {
                Text = "👑 Aktif Hesabımı Yönetici (Admin) Yap",
                Location = new Point(12, 10),
                Size = new Size(300, 32),
                Font = new Font(Font, FontStyle.Bold)
            };
            _btnMakeMeAdmin.Click += async (_, __) => await AddCurrentUserAsAdminAsync();
            pnlRoleTop.Controls.Add(_btnMakeMeAdmin);

            var btnRefreshUsers = new Button
            {
                Text = "🔄 Kayıtlı Kişileri Yenile",
                Location = new Point(320, 10),
                Size = new Size(223, 32)
            };
            btnRefreshUsers.Click += async (_, __) => await RefreshRolesUiAsync();
            pnlRoleTop.Controls.Add(btnRefreshUsers);

            pnlRoleTop.Controls.Add(new Label { Text = "Kullanıcı Google E-posta Adresi:", Location = new Point(12, 52), AutoSize = true });
            _txtRoleEmail = new TextBox { Location = new Point(12, 72), Size = new Size(280, 26) };
            pnlRoleTop.Controls.Add(_txtRoleEmail);

            pnlRoleTop.Controls.Add(new Label { Text = "Atanacak Rol:", Location = new Point(308, 52), AutoSize = true });
            _cmbRoleType = new ComboBox
            {
                Location = new Point(308, 72),
                Size = new Size(235, 28),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbRoleType.Items.Add("Kontrolcü (Alt Takım Lideri)");
            _cmbRoleType.Items.Add("Yönetici (Admin - Tam Yetki)");
            _cmbRoleType.Items.Add("Tasarımcı (Standart Üye)");
            _cmbRoleType.SelectedIndex = 0;
            pnlRoleTop.Controls.Add(_cmbRoleType);

            pnlRoleTop.Controls.Add(new Label { Text = "Kontrolcü Yetkisi Verilecek Alt Takımlar:", Location = new Point(558, 12), AutoSize = true });
            _clbRoleSubteams = new CheckedListBox
            {
                Location = new Point(558, 32),
                Size = new Size(225, 148),
                CheckOnClick = true
            };
            pnlRoleTop.Controls.Add(_clbRoleSubteams);

            _btnAssignRole = new Button
            {
                Text = "➕ Rolü Ata / Güncelle ve Drive'a Kaydet",
                Location = new Point(12, 114),
                Size = new Size(280, 36),
                Font = new Font(Font, FontStyle.Bold)
            };
            _btnAssignRole.Click += async (_, __) => await AssignUserRoleAsync();
            pnlRoleTop.Controls.Add(_btnAssignRole);

            _btnRemoveRole = new Button
            {
                Text = "🗑️ Seçili Kişinin Rolünü Kaldır",
                Location = new Point(308, 114),
                Size = new Size(235, 36)
            };
            _btnRemoveRole.Click += async (_, __) => await RemoveSelectedUserRoleAsync();
            pnlRoleTop.Controls.Add(_btnRemoveRole);

            _rolesGrid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            _rolesGrid.Columns.Add("Name", "Kayıtlı Ad Soyad");
            _rolesGrid.Columns.Add("Email", "Google E-posta Adresi");
            _rolesGrid.Columns.Add("Role", "Mevcut Rolü");
            _rolesGrid.Columns.Add("Subteams", "Onay Yetkisi Olan Alt Takımlar");
            _rolesGrid.Columns.Add("LastSeen", "Son Giriş / Bilgisayar");
            _rolesGrid.SelectionChanged += (_, __) =>
            {
                if (_rolesGrid.SelectedRows.Count > 0)
                {
                    var emailVal = _rolesGrid.SelectedRows[0].Cells[1].Value?.ToString();
                    if (!string.IsNullOrWhiteSpace(emailVal))
                    {
                        _txtRoleEmail.Text = emailVal;
                        PopulateRoleInputsForEmail(emailVal!);
                    }
                }
            };

            tabRoles.Controls.Add(_rolesGrid);
            tabRoles.Controls.Add(pnlRoleTop);

            tabVault.Text = "3. Klasör Yapısı ve Format (vault.json)";
            tabLocks.Text = "4. Aktif Kilitler (Force Unlock)";

            // TAB 5: Full Vault Backup (.ZIP)
            var tabBackup = new TabPage("5. Kasa Yedekleme (Backup)");
            var pnlBackupTop = new Panel { Dock = DockStyle.Top, Height = 165, Padding = new Padding(14) };

            pnlBackupTop.Controls.Add(new Label
            {
                Text = "Yedeklerin Kaydedileceği Klasör (Bilgisayarınızda veya Harici Diskte):",
                Location = new Point(14, 12),
                AutoSize = true
            });

            var txtBackupFolder = new TextBox
            {
                Text = cs.LocalBackupFolderPath,
                Location = new Point(14, 34),
                Size = new Size(630, 26)
            };
            var btnBrowseBackup = new Button
            {
                Text = "Seç...",
                Location = new Point(652, 33),
                Size = new Size(90, 28)
            };
            btnBrowseBackup.Click += (_, __) =>
            {
                using var fbd = new FolderBrowserDialog { SelectedPath = txtBackupFolder.Text };
                if (fbd.ShowDialog(this) == DialogResult.OK)
                {
                    txtBackupFolder.Text = fbd.SelectedPath;
                    _runtime.ClientSettings.LocalBackupFolderPath = fbd.SelectedPath;
                    _runtime.ClientSettings.Save();
                }
            };
            pnlBackupTop.Controls.AddRange(new Control[] { txtBackupFolder, btnBrowseBackup });

            var chkIncludeVersions = new CheckBox
            {
                Text = "Drive'daki _Versiyonlar arşivinde bulunan tüm eski sürümleri de ZIP yedeğine dahil et",
                Checked = true,
                Location = new Point(14, 70),
                AutoSize = true
            };
            pnlBackupTop.Controls.Add(chkIncludeVersions);

            var gridBackups = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            gridBackups.Columns.Add("File", "Yedek ZIP Dosyası");
            gridBackups.Columns.Add("Date", "Oluşturulma Tarihi");
            gridBackups.Columns.Add("Size", "Boyut");

            void RefreshBackupList()
            {
                gridBackups.Rows.Clear();
                var dir = txtBackupFolder.Text.Trim();
                if (!Directory.Exists(dir))
                    return;

                foreach (var fi in new DirectoryInfo(dir).GetFiles("PDM_Kasa_Yedek_*.zip").OrderByDescending(f => f.CreationTimeUtc))
                {
                    gridBackups.Rows.Add(
                        fi.Name,
                        fi.CreationTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        $"{fi.Length / (1024.0 * 1024.0):F2} MB");
                }
            }

            var btnCreateBackupNow = new Button
            {
                Text = "💾 Şimdi Tam Kasa Yedeği Al (.ZIP)",
                Location = new Point(14, 104),
                Size = new Size(290, 38),
                BackColor = Color.FromArgb(25, 135, 84),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font(Font, FontStyle.Bold)
            };
            btnCreateBackupNow.Click += async (_, __) =>
            {
                if (_runtime.BackupService == null)
                {
                    MessageBox.Show(UiOwner.Of(this), "Önce 1. sekmeden Google Drive bağlantısını kurmalısınız.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                _runtime.ClientSettings.LocalBackupFolderPath = txtBackupFolder.Text.Trim();
                _runtime.ClientSettings.Save();
                btnCreateBackupNow.Enabled = false;
                btnCreateBackupNow.Text = "⏳ Yedekleniyor...";
                try
                {
                    var res = await _runtime.BackupService.CreateFullBackupZipAsync(
                        txtBackupFolder.Text.Trim(),
                        _runtime.VaultConfig,
                        _runtime.ClientSettings.LocalVaultPath,
                        chkIncludeVersions.Checked,
                        _runtime.ClientSettings.MaxBackupsToKeep,
                        CancellationToken.None);

                    RefreshBackupList();
                    MessageBox.Show(
                        UiOwner.Of(this),
                        $"Kasa yedeği başarıyla oluşturuldu!\n\nDosya: {res.BackupZipPath}\nToplam Dosya: {res.FileCount}\nToplam Boyut: {res.TotalBytes / (1024.0 * 1024.0):F2} MB",
                        "Yedekleme Tamamlandı",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    PdmLog.Error(ex);
                    MessageBox.Show(UiOwner.Of(this), $"Yedekleme hatası: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    btnCreateBackupNow.Enabled = true;
                    btnCreateBackupNow.Text = "💾 Şimdi Tam Kasa Yedeği Al (.ZIP)";
                }
            };

            var btnOpenBackupFolder = new Button
            {
                Text = "📂 Yedek Klasörünü Aç",
                Location = new Point(316, 104),
                Size = new Size(190, 38)
            };
            btnOpenBackupFolder.Click += (_, __) =>
            {
                var dir = txtBackupFolder.Text.Trim();
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", dir);
            };

            pnlBackupTop.Controls.AddRange(new Control[] { btnCreateBackupNow, btnOpenBackupFolder });
            tabBackup.Controls.Add(gridBackups);
            tabBackup.Controls.Add(pnlBackupTop);

            tabs.TabPages.AddRange(new[] { tabClient, tabRoles, tabVault, tabLocks, tabBackup });
            Controls.Add(tabs);

            Shown += async (_, __) =>
            {
                RefreshBackupList();
                await RefreshRolesUiAsync();
            };
            RefreshRolesUi();
            RefreshAdminPermissionsUi();
        }

        private void PopulateRoleInputsForEmail(string email)
        {
            var cfg = _runtime.VaultConfig;
            bool isAdmin = cfg.Admins.Any(a => string.Equals(a?.Trim(), email, StringComparison.OrdinalIgnoreCase));
            var reviewerSubteams = new HashSet<string>(
                cfg.Subteams
                    .Where(kv => kv.Value.Reviewers.Any(r => string.Equals(r?.Trim(), email, StringComparison.OrdinalIgnoreCase)))
                    .Select(kv => kv.Key),
                StringComparer.OrdinalIgnoreCase);

            if (isAdmin)
                _cmbRoleType.SelectedIndex = 1;
            else if (reviewerSubteams.Count > 0)
                _cmbRoleType.SelectedIndex = 0;
            else
                _cmbRoleType.SelectedIndex = 2;

            for (int i = 0; i < _clbRoleSubteams.Items.Count; i++)
            {
                var subName = _clbRoleSubteams.Items[i]?.ToString() ?? string.Empty;
                _clbRoleSubteams.SetItemChecked(i, reviewerSubteams.Contains(subName));
            }
        }

        private async System.Threading.Tasks.Task RefreshRolesUiAsync()
        {
            if (_runtime.Remote != null)
            {
                try
                {
                    var list = await _runtime.Remote.ListRegisteredUsersAsync(CancellationToken.None);
                    _registeredUsers = list.ToList();
                }
                catch (Exception ex)
                {
                    PdmLog.Warn("Kayıtlı kullanıcı listesi Drive'dan alınamadı; rol ekranı yerel bilgiyle gösteriliyor.", ex);
                }
            }
            RefreshRolesUi();
        }

        private void RefreshRolesUi()
        {
            var cfg = _runtime.VaultConfig;

            _clbRoleSubteams.Items.Clear();
            foreach (var sub in cfg.Subteams.Keys)
                _clbRoleSubteams.Items.Add(sub, false);

            _rolesGrid.Rows.Clear();

            var regByEmail = _registeredUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.Email))
                .ToDictionary(u => u.Email.Trim(), u => u, StringComparer.OrdinalIgnoreCase);

            var allEmails = new HashSet<string>(regByEmail.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var a in cfg.Admins)
            {
                if (!string.IsNullOrWhiteSpace(a))
                    allEmails.Add(a.Trim());
            }
            foreach (var sub in cfg.Subteams.Values)
            {
                foreach (var r in sub.Reviewers)
                {
                    if (!string.IsNullOrWhiteSpace(r))
                        allEmails.Add(r.Trim());
                }
            }

            foreach (var email in allEmails.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
            {
                regByEmail.TryGetValue(email, out var reg);
                string displayName = reg != null && !string.IsNullOrWhiteSpace(reg.DisplayName)
                    ? reg.DisplayName
                    : "— (Henüz giriş yapmadı)";
                string lastSeen = reg != null
                    ? $"{reg.LastLoginUtc.ToLocalTime():yyyy-MM-dd HH:mm} ({reg.MachineName})"
                    : "—";

                bool isAdmin = cfg.Admins.Any(a => string.Equals(a?.Trim(), email, StringComparison.OrdinalIgnoreCase));
                var reviewerSubteams = cfg.Subteams
                    .Where(kv => kv.Value.Reviewers.Any(r => string.Equals(r?.Trim(), email, StringComparison.OrdinalIgnoreCase)))
                    .Select(kv => kv.Key)
                    .ToList();

                string roleName = isAdmin
                    ? "👑 Yönetici (Admin)"
                    : (reviewerSubteams.Count > 0 ? "🔍 Kontrolcü (Alt Takım Lideri)" : "✏️ Tasarımcı");

                string scopeText = isAdmin
                    ? "Tüm Kasa ve Tüm Alt Takımlar"
                    : (reviewerSubteams.Count > 0 ? string.Join(", ", reviewerSubteams) : "—");

                _rolesGrid.Rows.Add(displayName, email, roleName, scopeText, lastSeen);
            }
        }

        private async System.Threading.Tasks.Task AddCurrentUserAsAdminAsync()
        {
            if (!IsCurrentUserOrBootstrapAdmin())
            {
                MessageBox.Show(UiOwner.Of(this), "Yalnızca mevcut bir Yönetici yeni yönetici atayabilir.", "Yetki Engellendi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var myEmail = _runtime.CurrentUser.Email?.Trim();
            if (string.IsNullOrWhiteSpace(myEmail) || string.Equals(myEmail, "yerel@kullanici", StringComparison.OrdinalIgnoreCase))
            {
                myEmail = _txtRoleEmail.Text.Trim();
            }

            if (string.IsNullOrWhiteSpace(myEmail))
            {
                MessageBox.Show(UiOwner.Of(this), "Önce 1. sekmeden Google ile giriş yapın veya e-posta kutusuna kendi Google adresinizi yazın.", "Bilgi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var cfg = VaultConfig.FromJson(_txtVaultJson.Text);
            if (!cfg.Admins.Any(a => string.Equals(a?.Trim(), myEmail, StringComparison.OrdinalIgnoreCase)))
                cfg.Admins.Add(myEmail!);

            await PersistRoleChangesToDriveAsync(cfg, $"'{myEmail}' hesabı Yönetici (Admin) olarak kaydedildi.");
        }

        private async System.Threading.Tasks.Task AssignUserRoleAsync()
        {
            if (!IsCurrentUserOrBootstrapAdmin())
            {
                MessageBox.Show(UiOwner.Of(this), "Rol atama işlemini yalnızca Kasa Yöneticisi (Admin) yapabilir!", "Yetki Engellendi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var email = _txtRoleEmail.Text.Trim();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains("@"))
            {
                MessageBox.Show(UiOwner.Of(this), "Lütfen geçerli bir Google e-posta adresi girin.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var cfg = VaultConfig.FromJson(_txtVaultJson.Text);
            EnsureCurrentUserInAdminsIfEmpty(cfg);

            // Clear previous roles for this email
            cfg.Admins.RemoveAll(a => string.Equals(a?.Trim(), email, StringComparison.OrdinalIgnoreCase));
            foreach (var sub in cfg.Subteams.Values)
                sub.Reviewers.RemoveAll(r => string.Equals(r?.Trim(), email, StringComparison.OrdinalIgnoreCase));

            if (_cmbRoleType.SelectedIndex == 1) // Yönetici (Admin)
            {
                cfg.Admins.Add(email);
                await PersistRoleChangesToDriveAsync(cfg, $"'{email}' kullanıcısına Yönetici (Admin) rolü atandı.");
            }
            else if (_cmbRoleType.SelectedIndex == 0) // Kontrolcü
            {
                var checkedSubs = _clbRoleSubteams.CheckedItems.Cast<string>().ToList();
                if (checkedSubs.Count == 0)
                {
                    MessageBox.Show(UiOwner.Of(this), "Kontrolcü rolü için sağdaki listeden en az bir Alt Takım işaretlemelisiniz.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                foreach (var subName in checkedSubs)
                {
                    if (cfg.Subteams.TryGetValue(subName, out var subCfg))
                        subCfg.Reviewers.Add(email);
                }

                await PersistRoleChangesToDriveAsync(cfg, $"'{email}' kullanıcısına ({string.Join(", ", checkedSubs)}) Kontrolcü rolü atandı.");
            }
            else // Tasarımcı (Standart Üye)
            {
                await PersistRoleChangesToDriveAsync(cfg, $"'{email}' kullanıcısı standart Tasarımcı rolüne ayarlandı.");
            }
        }

        private async System.Threading.Tasks.Task RemoveSelectedUserRoleAsync()
        {
            if (!IsCurrentUserOrBootstrapAdmin())
            {
                MessageBox.Show(UiOwner.Of(this), "Rol kaldırma işlemini yalnızca Kasa Yöneticisi (Admin) yapabilir!", "Yetki Engellendi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var email = _txtRoleEmail.Text.Trim();
            if (string.IsNullOrWhiteSpace(email))
                return;

            var cfg = VaultConfig.FromJson(_txtVaultJson.Text);
            cfg.Admins.RemoveAll(a => string.Equals(a?.Trim(), email, StringComparison.OrdinalIgnoreCase));
            foreach (var sub in cfg.Subteams.Values)
                sub.Reviewers.RemoveAll(r => string.Equals(r?.Trim(), email, StringComparison.OrdinalIgnoreCase));

            EnsureCurrentUserInAdminsIfEmpty(cfg);
            await PersistRoleChangesToDriveAsync(cfg, $"'{email}' kullanıcısının özel rolleri kaldırıldı (Tasarımcı oldu).");
        }

        private async System.Threading.Tasks.Task PersistRoleChangesToDriveAsync(VaultConfig cfg, string successMessage)
        {
            _txtVaultJson.Text = cfg.ToJson();
            _runtime.ApplyUpdatedSettings(_runtime.ClientSettings, cfg);
            RefreshRolesUi();
            RefreshAdminPermissionsUi();

            if (_runtime.Remote != null)
            {
                await _runtime.Remote.SaveVaultConfigAsync(cfg, CancellationToken.None);
                ShowInfo(successMessage + "\n(Drive üzerindeki .pdmbridge/vault.json dosyasına kaydedildi.)", "Rol Güncellendi");
            }
            else
            {
                ShowInfo(successMessage + "\n(Drive bağlantısı kurulduğunda Drive'a otomatik yazılacak.)", "Bilgi");
            }
        }

        /// <summary>
        /// Drive'a kayıt sürerken pencere kapatılabiliyor; kapanmış pencereyi sahip göstermek
        /// ObjectDisposedException fırlatıyordu. Pencere kapandıysa mesaj sahipsiz gösterilir.
        /// </summary>
        private void ShowInfo(string text, string caption)
        {
            if (IsDisposed || Disposing || !IsHandleCreated)
                MessageBox.Show(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                MessageBox.Show(UiOwner.Of(this), text, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void RefreshAdminPermissionsUi()
        {
            bool isAdmin = IsCurrentUserOrBootstrapAdmin();
            _txtVaultJson.ReadOnly = !isAdmin;
            _btnSaveVaultJson.Enabled = isAdmin;
            _btnPreviewCreateFolders.Enabled = isAdmin;
            _btnExportTeamBundle.Enabled = isAdmin;
            _btnAssignRole.Enabled = isAdmin;
            _btnRemoveRole.Enabled = isAdmin;
            _btnMakeMeAdmin.Enabled = isAdmin;
            _txtRoleEmail.ReadOnly = !isAdmin;
            _cmbRoleType.Enabled = isAdmin;
            _clbRoleSubteams.Enabled = isAdmin;

            if (!isAdmin)
            {
                _lblAdminLockNotice.Text =
                    "🔒 BU BÖLÜM KİLİTLİDİR: Kasa formatı (vault.json) ve klasör yapısı yalnızca Kasa Yöneticisi (Admin) tarafından değiştirilebilir. Salt okunur görüntüleniyor.";
                _lblAdminLockNotice.ForeColor = Color.DarkRed;
            }
            else
            {
                _lblAdminLockNotice.Text =
                    "✅ YÖNETİCİ YETKİSİ: Kasa formatını (vault.json), sezon ve alt takım klasörlerini buradan düzenleyebilirsiniz. Diğer kullanıcılar bu alanı değiştiremez.";
                _lblAdminLockNotice.ForeColor = Color.DarkGreen;
            }
        }

        private void ExportTeamBundleForDistribution()
        {
            try
            {
                var cs = _runtime.ClientSettings;
                cs.LocalVaultPath = _txtLocalVault.Text.Trim();
                cs.VaultRootFolderId = _txtRootFolderId.Text.Trim();
                cs.SharedDriveId = string.IsNullOrWhiteSpace(_txtSharedDriveId.Text) ? null : _txtSharedDriveId.Text.Trim();
                var credPath = _txtCredentialsPath.Text.Trim();

                if (!string.IsNullOrWhiteSpace(credPath) && File.Exists(credPath))
                {
                    using var stream = new FileStream(credPath, FileMode.Open, FileAccess.Read);
                    var secrets = Google.Apis.Auth.OAuth2.GoogleClientSecrets.FromStream(stream).Secrets;
                    cs.OAuthClientId = secrets.ClientId;
                    cs.OAuthClientSecret = secrets.ClientSecret;
                }

                var targetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "team-config.json");
                try
                {
                    cs.ExportTeamBundleConfig(targetPath);
                }
                catch (UnauthorizedAccessException)
                {
                    // Setup ile Program Files'a kurulduysa uygulama klasörü yazılamaz: dosyanın yeri sorulur
                    // (kurulum paketi için installer\build-installer.ps1 bu dosyayı zaten kendisi üretir).
                    using var sfd = new SaveFileDialog
                    {
                        FileName = "team-config.json",
                        Filter = "JSON (*.json)|*.json",
                        InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                    };
                    if (sfd.ShowDialog(UiOwner.Of(this)) != DialogResult.OK)
                        return;
                    targetPath = sfd.FileName;
                    cs.ExportTeamBundleConfig(targetPath);
                }

                MessageBox.Show(
                    UiOwner.Of(this),
                    $"Hazır takım yapılandırması oluşturuldu:\n{targetPath}\n\n" +
                    "Artık uygulama klasörünü ZIP yapıp takıma dağıttığınızda, takım üyelerinin hiçbir ID veya JSON dosyası seçmesine gerek kalmaz; " +
                    "yalnızca '🔵 Google ile Giriş Yap' butonuna tıklayıp kendi Google hesaplarıyla giriş yapmaları yeterlidir!",
                    "Takım Paketi Hazır",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"Paket oluşturulamadı: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task SaveAndConnectAsync()
        {
            var warning = ClientSettings.CheckGoogleDriveDesktopConflict(_txtLocalVault.Text);
            if (warning != null)
            {
                var confirm = MessageBox.Show(
                    UiOwner.Of(this),
                    warning + "\n\nYine de devam etmek istiyor musunuz?",
                    "Drive for Desktop Uyarısı",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (confirm != DialogResult.Yes)
                    return;
            }

            var cs = _runtime.ClientSettings;
            cs.LocalVaultPath = _txtLocalVault.Text.Trim();
            cs.VaultRootFolderId = _txtRootFolderId.Text.Trim();
            cs.SharedDriveId = string.IsNullOrWhiteSpace(_txtSharedDriveId.Text) ? null : _txtSharedDriveId.Text.Trim();
            cs.AuthMode = _cmbAuthMode.SelectedIndex == 1 ? AuthMode.ServiceAccount : AuthMode.OAuthUser;
            if (cs.AuthMode == AuthMode.ServiceAccount)
                cs.ServiceAccountJsonPath = _txtCredentialsPath.Text.Trim();
            else
            {
                cs.ClientSecretsFilePath = _txtCredentialsPath.Text.Trim();
                try
                {
                    // İndirilenler'deki dosya silinince bağlantı kopmasın: uygulamanın kendi klasörüne kopyala.
                    if (cs.AdoptClientSecretsFile())
                    {
                        PdmLog.Info($"OAuth istemci dosyası uygulama klasörüne kopyalandı: {ClientSettings.ManagedClientSecretsPath}");
                        _txtCredentialsPath.Text = cs.ClientSecretsFilePath;
                    }
                }
                catch (Exception ex)
                {
                    PdmLog.Warn("OAuth istemci dosyası uygulama klasörüne kopyalanamadı; seçilen yol kullanılacak.", ex);
                }
            }

            cs.ConfiguredUserDisplayName = _txtDisplayName.Text.Trim();
            cs.StartWithWindows = _chkStartWithWindows.Checked;
            cs.RegisterExplorerMenu = _chkExplorerMenu.Checked;

            var exePath = Application.ExecutablePath;
            ContextMenuRegistrar.SetStartWithWindows(exePath, cs.StartWithWindows);
            if (cs.RegisterExplorerMenu)
                ContextMenuRegistrar.RegisterExplorerContextMenu(exePath);
            else
                ContextMenuRegistrar.UnregisterExplorerContextMenu();

            _runtime.ApplyUpdatedSettings(cs);

            try
            {
                var ok = await _runtime.InitializeAndStartSyncAsync(CancellationToken.None);
                _txtVaultJson.Text = _runtime.VaultConfig.ToJson();
                RefreshRolesUi();
                RefreshAdminPermissionsUi();
                if (ok)
                {
                    MessageBox.Show(
                        UiOwner.Of(this),
                        $"Google Drive bağlantısı kuruldu!\nOturum: {_runtime.CurrentUser.EffectiveName} ({_runtime.CurrentUser.Email})",
                        "Bağlantı Başarılı",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"Bağlantı kurulamadı:\n{ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task SaveVaultConfigOnlyAsync()
        {
            if (!IsCurrentUserOrBootstrapAdmin())
            {
                MessageBox.Show(UiOwner.Of(this), "Kasa yapısını (vault.json) yalnızca Kasa Yöneticisi (Admin) değiştirebilir!", "Yetki Engellendi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            try
            {
                var parsed = VaultConfig.FromJson(_txtVaultJson.Text);
                EnsureCurrentUserInAdminsIfEmpty(parsed);
                _txtVaultJson.Text = parsed.ToJson();
                _runtime.ApplyUpdatedSettings(_runtime.ClientSettings, parsed);
                RefreshAdminPermissionsUi();
                if (_runtime.Remote != null)
                {
                    await _runtime.Remote.SaveVaultConfigAsync(parsed, CancellationToken.None);
                    MessageBox.Show(UiOwner.Of(this), "vault.json ayarları Drive'a kaydedildi. Diğer kullanıcılar bu formatı değiştiremez.", "Kaydedildi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(UiOwner.Of(this), "Ayarlar belleğe alındı (Drive bağlantısı kurulduğunda Drive'a yazılacak).", "Bilgi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"JSON format hatası: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void EnsureCurrentUserInAdminsIfEmpty(VaultConfig cfg)
        {
            var myEmail = _runtime.CurrentUser.Email;
            if (!string.IsNullOrWhiteSpace(myEmail) &&
                !string.Equals(myEmail, "yerel@kullanici", StringComparison.OrdinalIgnoreCase) &&
                !cfg.Admins.Any(a => string.Equals(a?.Trim(), myEmail.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                cfg.Admins.Count == 0)
            {
                cfg.Admins.Add(myEmail.Trim());
            }
        }

        private async System.Threading.Tasks.Task PreviewAndCreateFoldersAsync()
        {
            if (!IsCurrentUserOrBootstrapAdmin())
            {
                MessageBox.Show(UiOwner.Of(this), "Kasa klasör yapısını yalnızca Kasa Yöneticisi (Admin) oluşturabilir veya değiştirebilir!", "Yetki Engellendi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (_runtime.VaultSetup == null)
            {
                MessageBox.Show(UiOwner.Of(this), "Önce 1. sekmeden Google Drive bağlantısını kurmalısınız.", "Uyarı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            VaultConfig cfg;
            try
            {
                cfg = VaultConfig.FromJson(_txtVaultJson.Text);
                EnsureCurrentUserInAdminsIfEmpty(cfg);

                // vault.json hâlâ eski yapıdaysa önizleme eski klasörleri "zaten var" diye gösterir ve hiçbir şey
                // taşınmaz. Standart yapıya geçişi burada öner.
                var missing = StandardVaultLayout.MissingStandardFolders(cfg);
                if (missing.Count > 0)
                {
                    var answer = MessageBox.Show(UiOwner.Of(this),
                        "vault.json standart klasör yapısında değil. Eksik alt takım klasörleri:\n\n  " +
                        string.Join("\n  ", missing) + "\n\n" +
                        "Standart yapıya (00_VH_Vehicle, 10_CH_Chassis ... 99_SP_Standard_Parts) geçilsin ve mevcut dosyalar " +
                        "yeni yerlerine taşınsın mı? Bir sonraki pencerede taşınacak dosyaları görüp onaylayacaksınız.\n\n" +
                        "Evet: standart yapıya geç  •  Hayır: vault.json'ı olduğu gibi kullan",
                        "Standart Klasör Yapısı", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Cancel)
                        return;
                    if (answer == DialogResult.Yes)
                        StandardVaultLayout.ApplyTo(cfg);
                }

                _txtVaultJson.Text = cfg.ToJson();
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"vault.json okunamadı: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var migrationPlan = await _runtime.VaultSetup.AnalyzeFolderMigrationAsync(cfg, includeDefaultSubfolders: true, CancellationToken.None);
            var moves = migrationPlan.FilesToRelocateFromOldFolders;
            var workMoves = moves.Where(m => !m.IsVersionArchive).OrderBy(m => m.CurrentRelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            int archiveMoves = moves.Count(m => m.IsVersionArchive && m.WillMove);
            int skipped = moves.Count(m => !m.WillMove);

            using var previewDlg = new Form
            {
                Text = "Klasör Yapısını Güncelle ve Eski Klasörleri Güvenle Temizle",
                Size = new Size(900, 680),
                StartPosition = FormStartPosition.CenterParent
            };

            var lbl = new Label
            {
                Dock = DockStyle.Top,
                Height = 52,
                Padding = new Padding(8),
                Text = $"Yeni yapıdaki klasörler ({migrationPlan.FoldersToCreate.Count} adet) üstte, taşınacak dosyalar altta listelenmiştir.\n" +
                       $"Eski yapıdan kalan boş klasör: {migrationPlan.EmptyOldFoldersToDelete.Count} adet | " +
                       $"Taşınacak dosya: {workMoves.Count(m => m.WillMove)} (+{archiveMoves} sürüm arşivi kopyası)" +
                       (skipped > 0 ? $" | TAŞINMAYACAK: {skipped}" : "")
            };

            var clb = new CheckedListBox
            {
                Dock = DockStyle.Fill,
                CheckOnClick = true
            };
            foreach (var f in migrationPlan.FoldersToCreate)
                clb.Items.Add(f, true);

            var movesView = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            movesView.Columns.Add("Dosya", 200);
            movesView.Columns.Add("Şu anki klasör", 260);
            movesView.Columns.Add("Yeni klasör", 360);
            foreach (var m in workMoves.Concat(moves.Where(x => x.IsVersionArchive && !x.WillMove)))
            {
                var row = new ListViewItem(new[]
                {
                    Path.GetFileName(m.CurrentRelativePath),
                    Path.GetDirectoryName(m.CurrentRelativePath)?.Replace('\\', '/') ?? string.Empty,
                    m.WillMove ? m.TargetFolderRelativePath : "TAŞINMAYACAK: " + m.SkipReason
                });
                if (!m.WillMove)
                    row.ForeColor = Color.Firebrick;
                movesView.Items.Add(row);
            }
            if (moves.Count == 0)
                movesView.Items.Add(new ListViewItem(new[] { "(taşınacak dosya yok)", "", "" }));

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal
            };
            // Boyut belli olmadan SplitterDistance atanırsa aralık dışı hatası verebilir.
            previewDlg.Shown += (_, __) => split.SplitterDistance = Math.Max(80, split.Height * 2 / 5);
            split.Panel1.Controls.Add(clb);
            split.Panel2.Controls.Add(movesView);

            var pnlOptions = new Panel { Dock = DockStyle.Bottom, Height = 92, Padding = new Padding(8, 4, 8, 4) };
            var chkAutoBackup = new CheckBox
            {
                Text = "💾 İşlemden önce otomatik tam ZIP yedeği al (" + _runtime.ClientSettings.LocalBackupFolderPath + ")",
                Checked = true,
                Location = new Point(8, 6),
                AutoSize = true
            };
            var chkRelocateFiles = new CheckBox
            {
                Text = $"📦 Eski klasörlerdeki dosyaları ({moves.Count(m => m.WillMove)} dosya) silmeden yeni klasör yapısına taşı (sürüm geçmişi korunur)",
                Checked = true,
                Location = new Point(8, 32),
                AutoSize = true
            };
            var chkCleanEmptyOld = new CheckBox
            {
                Text = "🧹 Yeni formatta olmayan eski BOŞ klasörleri Drive'dan ve yerelden sil (Dosyalara asla dokunulmaz)",
                Checked = true,
                Location = new Point(8, 58),
                AutoSize = true
            };
            pnlOptions.Controls.AddRange(new Control[] { chkAutoBackup, chkRelocateFiles, chkCleanEmptyOld });

            var pnlBottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            var btnCancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, AutoSize = true };
            var btnApprove = new Button { Text = "Onayla ve Uygula", DialogResult = DialogResult.OK, AutoSize = true };
            pnlBottom.Controls.AddRange(new Control[] { btnCancel, btnApprove });

            previewDlg.Controls.Add(split);
            previewDlg.Controls.Add(pnlOptions);
            previewDlg.Controls.Add(pnlBottom);
            previewDlg.Controls.Add(lbl);

            if (previewDlg.ShowDialog(this) != DialogResult.OK)
                return;

            var approved = clb.CheckedItems.Cast<string>().ToList();

            // İşlem Drive'da klasör başına birkaç saniye sürebilir (toplam birkaç dakika): ilerlemeyi göster, pencereyi kilitle.
            var progressLabel = new Label { Dock = DockStyle.Fill, Padding = new Padding(10), Text = "Başlatılıyor..." };
            var progressForm = new Form
            {
                Text = "Klasör yapısı uygulanıyor — lütfen bekleyin",
                Size = new Size(620, 150),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                ControlBox = false,
                ShowInTaskbar = false
            };
            progressForm.Controls.Add(progressLabel);
            progressForm.Controls.Add(new ProgressBar { Dock = DockStyle.Bottom, Height = 22, Style = ProgressBarStyle.Marquee });
            var progress = new Progress<string>(m =>
            {
                PdmLog.Debug("Klasör yapısı: " + m);
                if (!progressLabel.IsDisposed)
                    progressLabel.Text = m;
            });
            IProgress<string> report = progress;
            Enabled = false;
            UseWaitCursor = true;
            progressForm.Show(this);
            progressForm.Left = Left + (Width - progressForm.Width) / 2;
            progressForm.Top = Top + (Height - progressForm.Height) / 2;

            try
            {
                string backupInfo = string.Empty;
                if (chkAutoBackup.Checked && _runtime.BackupService != null)
                {
                    report.Report("Yedek alınıyor (sürüm arşivi dahil, Drive'dan indirilebilir)...");
                    var bRes = await _runtime.BackupService.CreateFullBackupZipAsync(
                        _runtime.ClientSettings.LocalBackupFolderPath,
                        _runtime.VaultConfig,
                        _runtime.ClientSettings.LocalVaultPath,
                        includeVersionArchives: true,
                        _runtime.ClientSettings.MaxBackupsToKeep,
                        CancellationToken.None);
                    backupInfo = $"\n• Otomatik yedek alındı: {bRes.BackupZipPath}";
                }

                var migRes = await _runtime.VaultSetup.ApplyApprovedSetupAndMigrationAsync(
                    cfg,
                    approved,
                    cleanEmptyOldFolders: chkCleanEmptyOld.Checked,
                    relocateFilesFromOldFolders: chkRelocateFiles.Checked,
                    _runtime.ClientSettings.LocalVaultPath,
                    CancellationToken.None,
                    progress);

                report.Report("Yerel kasa güncelleniyor (taşınan dosyalar yeni klasörlerine iniyor)...");
                _runtime.ApplyUpdatedSettings(_runtime.ClientSettings, cfg);
                if (_runtime.SyncEngine != null)
                    await _runtime.SyncEngine.RunFullSyncAsync(CancellationToken.None);

                CloseProgress();
                MessageBox.Show(
                    IsDisposed ? null : this,
                    $"Klasör yapısı başarıyla güncellendi!\n\n" +
                    $"• Oluşturulan/Doğrulanan Klasör: {migRes.CreatedFoldersCount}\n" +
                    $"• Yeni Yapıya Güvenle Taşınan Dosya: {migRes.RelocatedFilesCount}\n" +
                    (migRes.SkippedFilesCount > 0 ? $"• Taşınmayan Dosya (check-out / ad çakışması): {migRes.SkippedFilesCount}\n" : "") +
                    $"• Temizlenen Eski Boş Klasör: {migRes.DeletedEmptyFoldersCount}\n" +
                    $"• İçinde Dosya Olduğu İçin Korunan Klasör: {migRes.ProtectedNonEmptyFoldersCount}" +
                    backupInfo,
                    "Klasör Yapısı Güncellendi",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                CloseProgress();
                MessageBox.Show(IsDisposed ? null : this, $"Klasör oluşturma/güncelleme hatası: {ex.Message}\n\n" +
                                      "İşlemi tekrar başlatabilirsiniz; tamamlanan adımlar yeniden yapılmaz.",
                    "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                CloseProgress();
            }

            void CloseProgress()
            {
                if (!progressForm.IsDisposed)
                {
                    progressForm.Close();
                    progressForm.Dispose();
                }
                if (!IsDisposed)
                {
                    UseWaitCursor = false;
                    Enabled = true;
                }
            }
        }

        private async System.Threading.Tasks.Task RefreshLocksGridAsync()
        {
            if (_runtime.Remote == null)
                return;

            try
            {
                var locks = await _runtime.Remote.ListAllLocksAsync(CancellationToken.None);
                _locksGrid.Rows.Clear();
                foreach (var l in locks)
                {
                    _locksGrid.Rows.Add(
                        l.FileId,
                        l.RelativePath,
                        $"{l.OwnerDisplayName} ({l.OwnerEmail})",
                        l.MachineName,
                        l.CreatedTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), $"Kilitler alınamadı: {ex.Message}", "Hata", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async System.Threading.Tasks.Task ForceUnlockSelectedAsync()
        {
            if (_locksGrid.SelectedRows.Count == 0 || _runtime.LockService == null)
                return;

            var fileId = _locksGrid.SelectedRows[0].Cells[0].Value?.ToString() ?? string.Empty;
            var path = _locksGrid.SelectedRows[0].Cells[1].Value?.ToString() ?? string.Empty;
            var roleResolver = new PdmBridge.Core.Workflow.RoleResolver(_runtime.VaultConfig);
            bool isAdmin = roleResolver.IsAdmin(_runtime.CurrentUser.Email);

            var confirm = MessageBox.Show(
                UiOwner.Of(this),
                $"'{path}' dosyasının kilidini zorla kaldırmak istediğinize emin misiniz?",
                "Zorla Kilit Aç (Force Unlock)",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes)
                return;

            try
            {
                await _runtime.LockService.ForceUnlockAsync(fileId, "Yönetici panelinden kilit kaldırıldı.", isAdmin, CancellationToken.None);
                await RefreshLocksGridAsync();
                MessageBox.Show(UiOwner.Of(this), "Kilit kaldırıldı.", "Başarılı", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                PdmLog.Error(ex);
                MessageBox.Show(UiOwner.Of(this), ex.Message, "Yetki / İşlem Hatası", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}

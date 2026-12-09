using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;
using PdmBridge.SwAddin.Events;
using PdmBridge.SwAddin.Interop;
using PdmBridge.SwAddin.Properties;
using PdmBridge.Shared.UI;

namespace PdmBridge.SwAddin.TaskPane
{
    [ComVisible(true)]
    [Guid("7B2E8A90-4D1C-4E83-A156-9C8B2F1D0E33")]
    [ProgId("PdmBridge.VaultTaskPaneControl")]
    public sealed class VaultTaskPaneControl : UserControl
    {
        private object? _swAppObj;
        private readonly PipeClient _pipeClient = new PipeClient();
        private DocumentEvents? _docEvents;
        private UncheckedEditWatcher? _editWatcher;
        private readonly Label _unsavedBanner;
        private readonly Label _lblActiveDoc;
        private readonly Label _lblStateBadge;
        private readonly Label _lblOpStatus;
        private readonly DataGridView _depsGrid;
        private readonly Timer _pollTimer;
        private string? _lastActivePath;
        private List<IpcFileStatusDto> _currentRows = new List<IpcFileStatusDto>();

        public VaultTaskPaneControl()
        {
            // Tablo hücresi ipuçları SOLIDWORKS penceresinin üstünde asılı kalmasın.
            HoverTips.Install(this);
            Size = new Size(340, 620);
            BackColor = Color.FromArgb(247, 249, 252);

            var headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 82,
                Padding = new Padding(8)
            };

            _lblActiveDoc = new Label
            {
                Location = new Point(8, 8),
                Size = new Size(320, 36),
                Font = new Font(Font, FontStyle.Bold),
                Text = "Açık SOLIDWORKS belgesi bekleniyor..."
            };

            _lblStateBadge = new Label
            {
                Location = new Point(8, 48),
                Size = new Size(320, 26),
                ForeColor = Color.FromArgb(30, 60, 110),
                Text = "Durum: —"
            };

            headerPanel.Controls.Add(_lblActiveDoc);
            headerPanel.Controls.Add(_lblStateBadge);

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 150,
                Padding = new Padding(6, 4, 6, 4)
            };

            void AddButton(string text, EventHandler onClick)
            {
                var btn = new Button
                {
                    Text = text,
                    Width = 152,
                    Height = 30,
                    Margin = new Padding(3)
                };
                btn.Click += onClick;
                buttonPanel.Controls.Add(btn);
            }

            AddButton("🔒 Check-out", (_, __) => RunSafe("Check-out", RunCheckOutAsync));
            AddButton("📤 Check-in...", (_, __) => RunSafe("Check-in", RunCheckInAsync));
            AddButton("↩️ Undo Check-out", (_, __) => RunSafe("Undo Check-out", RunUndoCheckOutAsync));
            AddButton("⬇️ Son Sürümü Al", (_, __) => RunSafe("Son Sürümü Al", RunGetLatestAsync));
            AddButton("🚦 Kontrole / Onayla", (_, __) => RunSafe("Durum Geçişi", RunTransitionAsync));
            AddButton("📜 Geçmiş / Kasa", (_, __) => RunSafe("Geçmiş / Kasa", OpenHistoryOrExplorerAsync));
            AddButton("📥 Kasaya Al", (_, __) => RunSafe("Kasaya Al", RunImportToVaultAsync));

            _depsGrid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                RowHeadersVisible = false
            };

            _depsGrid.Columns.Add("File", "Belge / Referans");
            _depsGrid.Columns.Add("RevVer", "Rev · Sürüm");
            _depsGrid.Columns.Add("State", "Durum");
            _depsGrid.Columns.Add("Lock", "Kilitleyen");

            // Check-out edilmeden değiştirilmiş (kaydedilemeyecek) dosyalar: tıklanınca check-out tekrar önerilir.
            _unsavedBanner = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = false,
                Height = 0,
                Visible = false,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(255, 228, 220),
                ForeColor = Color.FromArgb(150, 30, 10),
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _unsavedBanner.Click += (_, __) => RunSafe("Check-out önerisi", async () =>
            {
                if (_editWatcher != null)
                {
                    await _editWatcher.RePromptAsync();
                    UpdateUnsavedBanner();
                }
            });

            // Son işlemin durumu/sonucu (başarıda açılır pencere yerine burada görünür).
            _lblOpStatus = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = false,
                Height = 40,
                Visible = false,
                Padding = new Padding(8, 2, 8, 2),
                AutoEllipsis = true,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular)
            };

            Controls.Add(_depsGrid);
            Controls.Add(_lblOpStatus);
            Controls.Add(buttonPanel);
            Controls.Add(_unsavedBanner);
            Controls.Add(headerPanel);

            _pollTimer = new Timer { Interval = 4000 };
            _pollTimer.Tick += async (_, __) =>
            {
                // WinForms Timer, MessageBox'ın modal döngüsünde de tetiklenir; yeniden girişi engelle.
                if (_refreshInProgress)
                    return;
                EnsureUiSyncContext();
                try
                {
                    await RefreshActiveDocumentStatusAsync(isPeriodicPoll: true);
                    // Unutulan check-out: açık belgelerde check-out edilmeden yapılan değişiklikleri yakala.
                    if (_editWatcher != null)
                    {
                        await _editWatcher.PollAsync();
                        UpdateUnsavedBanner();
                    }
                }
                catch (Exception ex)
                {
                    // async void içinde yakalanmayan hata SOLIDWORKS sürecini düşürür.
                    PdmLog.Error("Görev paneli periyodik durum yenilemesi başarısız.", ex);
                }
            };
        }

        private bool _refreshInProgress;

        private void UpdateUnsavedBanner()
        {
            var files = _editWatcher?.Unsaveable ?? (IReadOnlyList<string>)Array.Empty<string>();
            if (files.Count == 0)
            {
                _unsavedBanner.Visible = false;
                return;
            }
            var names = string.Join(", ", files.Take(3).Select(Path.GetFileName)) + (files.Count > 3 ? $" +{files.Count - 3}" : string.Empty);
            _unsavedBanner.Text = $"⚠ Kaydedilemeyecek değişiklik: {names}\nCheck-out edilmedi. Tıklayın: check-out / ne yapmalı";
            _unsavedBanner.Height = 46;
            _unsavedBanner.Visible = true;
        }

        /// <summary>
        /// Olaylar SOLIDWORKS'ün (MFC) mesaj döngüsünden gelir; orada WinForms senkronizasyon bağlamı kurulu olmayabilir.
        /// Bağlam yoksa her await'ten sonra kod iş parçacığı havuzunda devam eder ve SOLIDWORKS COM çağrıları ile
        /// WinForms kontrollerine yanlış iş parçacığından erişilir (log'daki "UI thread dışından" uyarıları).
        /// Bu metot UI iş parçacığında çağrılır ve await'lerin tekrar buraya dönmesini garanti eder.
        /// </summary>
        private static void EnsureUiSyncContext() => SwHostHelper.EnsureUiSyncContext();

        /// <summary>
        /// Buton olayları async void'dir; içlerinden kaçan bir istisna SOLIDWORKS'ü çökertir.
        /// Hepsi buradan geçer: hata loglanır ve kullanıcıya gösterilir.
        /// </summary>
        private async void RunSafe(string operation, Func<Task> action)
        {
            EnsureUiSyncContext();
            // Sonuç artık başarıda pencereyle beklenmiyor; kullanıcı aynı düğmeye tekrar basarsa ikinci istek gitmesin.
            if (_opInProgress)
            {
                ShowOpStatus($"⏳ Önceki işlem sürüyor ({_opName})… bitince tekrar deneyin.", OpBusyColor);
                return;
            }
            _opInProgress = true;
            _opName = operation;
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Görev paneli işlemi başarısız: {operation}", ex);
                ShowOpStatus($"⚠ {operation} tamamlanamadı", OpErrorColor);
                MessageBox.Show(
                    $"{operation} sırasında beklenmeyen hata:\n\n{ex.Message}\n\nAyrıntılar: {PdmLog.LogFolder}",
                    "PDM Bridge — Hata",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                _opInProgress = false;
            }
        }

        private bool _opInProgress;
        private string _opName = string.Empty;
        private static readonly Color OpBusyColor = Color.FromArgb(120, 90, 0);
        private static readonly Color OpOkColor = Color.FromArgb(20, 110, 50);
        private static readonly Color OpErrorColor = Color.FromArgb(170, 30, 20);

        private void ShowOpStatus(string text, Color color)
        {
            _lblOpStatus.Text = text;
            _lblOpStatus.ForeColor = color;
            _lblOpStatus.Visible = !string.IsNullOrEmpty(text);
        }

        /// <summary>
        /// İşlem sonucu: başarıda yalnızca paneldeki durum satırı (açılır pencere yok); hata varsa — ya da yerel değişiklik
        /// yedeklendiyse — pencereyle bildirilir.
        /// </summary>
        private void ReportResult(string title, IpcResponse resp)
        {
            var oneLine = (resp.Message ?? string.Empty).Replace("\n", "  ·  ");
            if (resp.Success)
                ShowOpStatus("✔ " + oneLine, OpOkColor);
            else
                ShowOpStatus($"⚠ {title} tamamlanamadı", OpErrorColor);

            bool backedUp = (resp.Message ?? string.Empty).IndexOf("yedeklendi", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!resp.Success || backedUp)
            {
                MessageBox.Show(resp.Message, "PDM Bridge — " + title, MessageBoxButtons.OK,
                    resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }

        private static bool IsLockedByMeIn(IpcResponse resp, string path) =>
            resp.FileStatuses.Any(s => string.Equals(s.FullLocalPath, path, StringComparison.OrdinalIgnoreCase) && s.IsLockedByMe &&
                                       s.State == WorkflowState.Calismada);

        public void AttachToSolidWorks(object swAppObj)
        {
            _swAppObj = swAppObj;
            _docEvents = new DocumentEvents(swAppObj, _pipeClient);
            _editWatcher = new UncheckedEditWatcher(swAppObj, _pipeClient);
            _pollTimer.Start();
            EnsureUiSyncContext(); // ConnectToSW'den, UI iş parçacığında çağrılır
            _ = RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        public void Detach()
        {
            _pollTimer.Stop();
            SwHostHelper.UnhookClosedDocuments(Array.Empty<string>()); // kaydetme olayı bağlantılarının hepsini kaldır
            _editWatcher = null;
            _swAppObj = null;
        }

        public async Task RefreshActiveDocumentStatusAsync(bool isPeriodicPoll)
        {
            if (_refreshInProgress)
                return;

            _refreshInProgress = true;
            try
            {
                await RefreshActiveDocumentStatusCoreAsync(isPeriodicPoll);
            }
            finally
            {
                _refreshInProgress = false;
            }
        }

        // ConfigureAwait(false) kullanılmaz: devam kodu SOLIDWORKS COM ve WinForms kontrollerine dokunuyor.
        private async Task RefreshActiveDocumentStatusCoreAsync(bool isPeriodicPoll)
        {
            var activePath = SwHostHelper.GetActiveDocumentPath(_swAppObj);
            if (string.IsNullOrWhiteSpace(activePath))
            {
                _lastActivePath = null;
                _lblActiveDoc.Text = "Açık SOLIDWORKS belgesi yok.";
                _lblStateBadge.Text = "Durum: —";
                _depsGrid.Rows.Clear();
                return;
            }

            bool docChanged = !string.Equals(_lastActivePath, activePath, StringComparison.OrdinalIgnoreCase);
            _lastActivePath = activePath;

            if ((docChanged || !isPeriodicPoll) && _docEvents != null)
            {
                await _docEvents.HandleDocumentActivatedOrOpenedAsync(activePath!);
            }

            var allPaths = new List<string> { activePath! };
            var deps = SwHostHelper.GetDocumentDependencies(_swAppObj, activePath);
            allPaths.AddRange(deps);

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.GetStatus,
                FilePaths = allPaths
            });

            if (!resp.Success)
            {
                _lblActiveDoc.Text = Path.GetFileName(activePath);
                _lblStateBadge.Text = resp.Message;
                return;
            }

            _currentRows = resp.FileStatuses;
            var mainStatus = _currentRows.FirstOrDefault();
            if (mainStatus != null)
            {
                _lblActiveDoc.Text = mainStatus.RelativePath;
                var lockLabel = mainStatus.IsLockedByMe
                    ? "Bende Kilitli (Düzenlenebilir)"
                    : (mainStatus.IsLockedByOther ? $"Kilitli: {mainStatus.LockOwnerDisplayName}" : "Salt Okunur");
                _lblStateBadge.Text = $"{mainStatus.StateDisplay} | Rev {mainStatus.Revision} · v{mainStatus.Version} | {lockLabel}";
            }

            RenderRows(docChanged);
        }

        /// <summary>
        /// Tabloyu günceller. Periyodik yenileme (4 sn) kullanıcının seçimini bozmamalı:
        ///  - Satırlar (dosyalar ve sıraları) aynıysa yalnızca hücre değerleri ve renkler yerinde güncellenir; seçim hiç değişmez.
        ///  - Dosya listesi değiştiyse tablo yeniden kurulur, önceki seçim ve kaydırma konumu dosya yoluna göre geri yüklenir.
        ///    Belge değiştiyse (başka montaja geçildi) seçim sıfırlanır.
        /// </summary>
        private void RenderRows(bool docChanged)
        {
            bool sameRows = !docChanged && _depsGrid.Rows.Count == _currentRows.Count;
            for (int i = 0; sameRows && i < _currentRows.Count; i++)
            {
                sameRows = _depsGrid.Rows[i].Tag is IpcFileStatusDto old &&
                           string.Equals(old.RelativePath, _currentRows[i].RelativePath, StringComparison.OrdinalIgnoreCase);
            }

            if (sameRows)
            {
                for (int i = 0; i < _currentRows.Count; i++)
                    ApplyRow(_depsGrid.Rows[i], _currentRows[i]);
                return;
            }

            var selectedBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int firstVisible = 0;
            if (!docChanged)
            {
                foreach (DataGridViewRow r in _depsGrid.SelectedRows)
                {
                    if (r.Tag is IpcFileStatusDto st)
                        selectedBefore.Add(st.RelativePath);
                }
                try { if (_depsGrid.RowCount > 0) firstVisible = Math.Max(0, _depsGrid.FirstDisplayedScrollingRowIndex); }
                catch (InvalidOperationException) { }
            }

            _depsGrid.SuspendLayout();
            try
            {
                _depsGrid.Rows.Clear();
                foreach (var st in _currentRows)
                {
                    int idx = _depsGrid.Rows.Add();
                    ApplyRow(_depsGrid.Rows[idx], st);
                }

                if (selectedBefore.Count > 0)
                {
                    _depsGrid.ClearSelection();
                    DataGridViewRow? firstSelected = null;
                    foreach (DataGridViewRow r in _depsGrid.Rows)
                    {
                        if (r.Tag is IpcFileStatusDto st && selectedBefore.Contains(st.RelativePath))
                        {
                            r.Selected = true;
                            firstSelected ??= r;
                        }
                    }
                    // Hiçbiri kalmadıysa DataGridView'in varsayılanı (ilk satır) geçerli olsun.
                    if (firstSelected == null && _depsGrid.RowCount > 0)
                        _depsGrid.Rows[0].Selected = true;
                }

                if (_depsGrid.RowCount > 0)
                {
                    try { _depsGrid.FirstDisplayedScrollingRowIndex = Math.Min(firstVisible, _depsGrid.RowCount - 1); }
                    catch (InvalidOperationException) { }
                }
            }
            finally
            {
                _depsGrid.ResumeLayout();
            }
        }

        private static void ApplyRow(DataGridViewRow row, IpcFileStatusDto st)
        {
            var lockWho = st.IsLockedByMe
                ? "Bende"
                : (st.IsLockedByOther ? st.LockOwnerDisplayName : "—");

            SetCell(row, 0, Path.GetFileName(st.RelativePath));
            SetCell(row, 1, $"Rev {st.Revision} · v{st.Version}");
            SetCell(row, 2, st.StateDisplay);
            SetCell(row, 3, lockWho);
            row.Tag = st;

            var back = st.IsLockedByMe
                ? Color.FromArgb(225, 245, 225)
                : (st.IsLockedByOther ? Color.FromArgb(255, 235, 235) : Color.Empty);
            if (row.DefaultCellStyle.BackColor != back)
                row.DefaultCellStyle.BackColor = back;
        }

        /// <summary>Değer değişmediyse hücreye dokunma (gereksiz yeniden çizim ve titreme olmasın).</summary>
        private static void SetCell(DataGridViewRow row, int col, string value)
        {
            if (!Equals(row.Cells[col].Value as string, value))
                row.Cells[col].Value = value;
        }

        /// <summary>
        /// İşlem yapılacak dosyalar: seçili satırlar (tablodaki sırayla); seçim yoksa aktif belge.
        /// Satırın kendi kaydı kullanılır; indeksle eşleştirmek, yenileme arada listeyi değiştirdiyse yanlış dosyayı verirdi.
        /// </summary>
        private List<IpcFileStatusDto> GetTargetStatuses()
        {
            var list = _depsGrid.SelectedRows
                .Cast<DataGridViewRow>()
                .OrderBy(r => r.Index)
                .Select(r => r.Tag as IpcFileStatusDto)
                .Where(st => st != null)
                .Cast<IpcFileStatusDto>()
                .ToList();
            if (list.Count == 0 && _currentRows.Count > 0)
                list.Add(_currentRows[0]);
            return list;
        }

        public async Task RunCheckOutAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var paths = targets.Select(t => t.FullLocalPath).ToList();
            paths.AddRange(await AskForAssemblyChildrenAsync(paths));

            ShowOpStatus($"⏳ Check-out alınıyor ({paths.Count} dosya)…", OpBusyColor);
            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckOut,
                FilePaths = paths
            });

            if (resp.Success)
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, false);

            // Montajın içinde zaten yüklü olan parçalar salt-okunur açılmıştı; kilidi alınanları düzenlenebilir yap.
            var lockedNow = resp.Success
                ? paths
                : resp.FileStatuses.Where(s => s.IsLockedByMe).Select(s => s.FullLocalPath).ToList();
            foreach (var p in lockedNow)
                SwHostHelper.SetDocumentReadOnly(_swAppObj, p, false);

            ReportResult("Check-out", resp);
            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        /// <summary>
        /// Seçilenler arasında montaj varsa, içindeki (tüm seviyelerdeki) kasa dosyalarını da check-out etmeyi sorar.
        /// Referanslar SOLIDWORKS'ten canlı okunur; henüz check-in yapılmamış yeni parçalar da görülür ama kasada kaydı
        /// olmadıkları için listeye girmez. "Evet" denirse eklenecek tam yolları döner.
        /// </summary>
        private async Task<List<string>> AskForAssemblyChildrenAsync(IReadOnlyList<string> selectedPaths)
        {
            var assemblies = selectedPaths.Where(AssemblyCheckOutPrompt.IsAssemblyPath).ToList();
            if (assemblies.Count == 0)
                return new List<string>();

            var children = new List<string>();
            foreach (var asm in assemblies)
                children.AddRange(SwHostHelper.GetDocumentDependencies(_swAppObj, asm));
            if (children.Count == 0)
                return new List<string>();

            var statusResp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.GetStatus,
                FilePaths = children.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            });
            if (!statusResp.Success)
                return new List<string>();

            var candidates = AssemblyCheckOutPrompt.Candidates(statusResp.FileStatuses, selectedPaths);
            if (candidates.Count == 0)
                return new List<string>();

            var text = AssemblyCheckOutPrompt.BuildMessage(
                assemblies, candidates, AssemblyCheckOutPrompt.LockedByOthers(statusResp.FileStatuses));
            var answer = MessageBox.Show(text, AssemblyCheckOutPrompt.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            return answer == DialogResult.Yes
                ? candidates.Select(c => c.FullLocalPath).ToList()
                : new List<string>();
        }

        public async Task RunCheckInAsync()
        {
            var activePath = SwHostHelper.GetActiveDocumentPath(_swAppObj);
            if (string.IsNullOrWhiteSpace(activePath))
                return;

            var targetStatuses = GetTargetStatuses();
            var targets = targetStatuses.Select(t => t.FullLocalPath).ToList();

            // Her dosyanın kendi referansları: "Kullanıldığı montajlar" listesi bunlardan kurulur. Montajın listesini
            // seçili parçalara da yazmak, parçaları birbirinin içinde kullanılıyor gibi gösterirdi.
            var depsByFile = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var qtyByFile = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var physicalByFile = new Dictionary<string, PartPhysicalProperties>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                depsByFile[t] = SwHostHelper.GetDocumentDependencies(_swAppObj, t).ToList();
                // Detay penceresindeki "Adet" sütunu için; montaj açık değilse adet bilinmiyor kalır.
                var qty = SwHostHelper.GetComponentQuantities(_swAppObj, t);
                if (qty != null)
                    qtyByFile[t] = qty;
                // Detaylar penceresi için malzeme, ağırlık ve ölçüler (parça SOLIDWORKS'te açıkken).
                var physical = SwHostHelper.GetPartPhysicalProperties(_swAppObj, t);
                if (physical != null)
                    physicalByFile[t] = physical;
            }

            // Sürüm notu + parça/montaj açıklaması (açıklama kasadaki haliyle dolu gelir, zorunlu değil).
            string comment;
            Dictionary<string, string> descriptions;
            using (var prompt = new CheckInPromptForm(targetStatuses, "SOLIDWORKS üzerinden check-in"))
            {
                if (SwHostHelper.ShowModal(prompt) != DialogResult.OK)
                    return;
                comment = prompt.Comment;
                descriptions = prompt.ChangedDescriptions;
            }

            // Açık teknik resimlerin PDF'i şimdi (SOLIDWORKS zaten açıkken ~1 sn) üretilir: üretim paketi / brief bunu
            // kullanır, sonradan SOLIDWORKS'ü açmak gerekmez.
            var drawingPdfs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets.Where(p => string.Equals(Path.GetExtension(p), ".slddrw", StringComparison.OrdinalIgnoreCase)))
            {
                var pdf = Path.Combine(Path.GetTempPath(), "PdmBridgeCheckIn_" + Guid.NewGuid().ToString("N") + ".pdf");
                if (SwHostHelper.ExportOpenDrawingPdf(_swAppObj, t, pdf))
                    drawingPdfs[t] = pdf;
            }

            ShowOpStatus($"⏳ Check-in yapılıyor ({targets.Count} dosya)… SOLIDWORKS'te çalışmaya devam edebilirsiniz.", OpBusyColor);
            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckIn,
                FilePaths = targets,
                ReferencePathsByFile = depsByFile,
                ReferenceQuantitiesByFile = qtyByFile,
                PhysicalPropertiesByFile = physicalByFile,
                Comment = comment,
                DescriptionsByFile = descriptions,
                DrawingPdfPathsByFile = drawingPdfs
            });
            foreach (var p in drawingPdfs.Values) // check-in başarısızsa Agent dokunmadı: geçici dosya kalmasın
            {
                try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { }
            }

            if (resp.Success)
            {
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, true);
                foreach (var t in targets)
                    SwHostHelper.SetDocumentReadOnly(_swAppObj, t, true);
            }

            ReportResult("Check-in", resp);
            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        public async Task RunGetLatestAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var paths = targets.Select(t => t.FullLocalPath).ToList();
            ShowOpStatus($"⏳ Son sürüm indiriliyor ({paths.Count} dosya)…", OpBusyColor);
            // SOLIDWORKS açık belgenin dosyasını kilitli tutar; Agent'ın dosyayı değiştirebilmesi için kilit bırakılır,
            // işlemden sonra belge diskteki yeni halinden yeniden yüklenir (eskiden "dosya başka bir işlemde açık" hatası).
            var released = SwHostHelper.ReleaseFileLocks(_swAppObj, paths);
            IpcResponse resp;
            try
            {
                resp = await _pipeClient.SendAsync(new IpcRequest
                {
                    Command = IpcCommandType.GetLatest,
                    FilePaths = paths
                });
            }
            finally
            {
                SwHostHelper.ReloadDocuments(_swAppObj, released, p => !IsLockedByMeLast(p));
            }

            ReportResult("Son Sürümü Al", resp);
            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);

            bool IsLockedByMeLast(string p) => targets.Any(t => string.Equals(t.FullLocalPath, p, StringComparison.OrdinalIgnoreCase) &&
                                                                t.IsLockedByMe && t.State == WorkflowState.Calismada);
        }

        public async Task RunTransitionAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var first = targets[0];
            var defaultAction = first.State == WorkflowState.Calismada
                ? WorkflowAction.SubmitForReview
                : (first.State == WorkflowState.Kontrolde ? WorkflowAction.Approve : WorkflowAction.StartNewRevision);

            string? comment = PromptForText(
                $"PDM Bridge — Durum Geçişi ({defaultAction})",
                $"Seçili {targets.Count} dosya için '{defaultAction}' açıklaması girin:",
                string.Empty);

            if (comment == null)
                return;

            ShowOpStatus($"⏳ Durum güncelleniyor ({targets.Count} dosya)…", OpBusyColor);
            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.Transition,
                TransitionAction = defaultAction,
                FilePaths = targets.Select(t => t.FullLocalPath).ToList(),
                Comment = comment
            });

            if (resp.Success && resp.FileStatuses.Count > 0)
            {
                CustomPropertySync.SyncDocumentProperties(_swAppObj, resp.FileStatuses[0]);
            }

            ReportResult("Durum Geçişi", resp);
            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        public async Task RunUndoCheckOutAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var names = targets.Select(t => Path.GetFileName(t.RelativePath)).Take(8).ToList();
            var list = string.Join("\n", names.Select(n => "  • " + n));
            if (targets.Count > names.Count)
                list += $"\n  … ve {targets.Count - names.Count} dosya daha";

            var confirm = MessageBox.Show(
                $"Aşağıdaki {targets.Count} dosya için check-out iptal edilecek ve Drive'daki son sürüm geri yüklenecek:\n\n" +
                list + "\n\n" +
                "Check-in yapmadığınız yerel değişiklikler dosyadan geri alınır. Değişmiş dosyaların bir kopyası " +
                "aynı klasöre '<ad>.conflict-<kullanıcı>-<zaman>' olarak yedeklenir.\n\n" +
                "Kaydedilmemiş SOLIDWORKS değişiklikleri yedeğe dahil DEĞİLDİR.\n\nDevam edilsin mi?",
                "PDM Bridge — Undo Check-out Onayı",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (confirm != DialogResult.Yes)
                return;

            var paths = targets.Select(t => t.FullLocalPath).ToList();
            ShowOpStatus($"⏳ Check-out iptal ediliyor ({paths.Count} dosya)…", OpBusyColor);
            // Açık belgenin dosya kilidi bırakılmazsa Agent dosyayı geri yükleyemez (bkz. Son Sürümü Al). Kaydedilmemiş
            // değişikliği olan belgeye dokunulmaz; o dosya için Agent "dosya açık" der ve check-out sizde kalır.
            var released = SwHostHelper.ReleaseFileLocks(_swAppObj, paths);
            IpcResponse resp;
            try
            {
                resp = await _pipeClient.SendAsync(new IpcRequest
                {
                    Command = IpcCommandType.UndoCheckOut,
                    FilePaths = paths
                });
            }
            catch
            {
                // Agent'a ulaşılamadı: dosyalar değişmedi, belgeler eski kilit durumlarıyla yeniden yüklenir.
                SwHostHelper.ReloadDocuments(_swAppObj, released, p => false);
                throw;
            }
            SwHostHelper.ReloadDocuments(_swAppObj, released, p => !IsLockedByMeIn(resp, p));

            ReportResult("Undo Check-out", resp);
            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        /// <summary>
        /// "Kasaya Al": açık montajı (ya da parçayı) ve bağlı olduğu tüm dosyaları toplar, her biri için kasada klasör önerir,
        /// kullanıcı onaylayınca Pack and Go ile kasaya kopyalayıp linkler, kasadaki kopyayı açar ve isterse ilk check-in'i yapar.
        /// </summary>
        public async Task RunImportToVaultAsync()
        {
            // Periyodik durum yenilemesi, belge kapatılıp açılırken araya girmesin.
            _pollTimer.Stop();
            try
            {
                await RunImportToVaultCoreAsync();
            }
            finally
            {
                if (_swAppObj != null)
                    _pollTimer.Start();
            }
        }

        private async Task RunImportToVaultCoreAsync()
        {
            const string title = "PDM Bridge — Kasaya Al";
            if (_swAppObj == null)
                return;

            var activePath = SwHostHelper.GetActiveDocumentPath(_swAppObj);
            if (string.IsNullOrWhiteSpace(activePath))
            {
                MessageBox.Show("Önce kasaya almak istediğiniz montajı, parçayı ya da teknik resmi açın (ve en az bir kez kaydedin).", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var kind = VaultImportPlanner.KindOf(activePath!);
            if (kind != ImportFileKind.Assembly && kind != ImportFileKind.Part && kind != ImportFileKind.Drawing)
            {
                MessageBox.Show("Kasaya Al montaj, parça ve teknik resimler (.SLDDRW) için çalışır.", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (SwHostHelper.IsActiveDocumentDirty(_swAppObj))
            {
                MessageBox.Show("Belgede kaydedilmemiş değişiklikler var. Önce kaydedin (Ctrl+S), sonra tekrar deneyin.", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var layout = await _pipeClient.SendAsync(new IpcRequest { Command = IpcCommandType.GetVaultLayout });
            if (!layout.Success || string.IsNullOrWhiteSpace(layout.LocalVaultRoot))
            {
                MessageBox.Show("Kasa bilgisi alınamadı:\n" + layout.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var ctx = new VaultImportContext
            {
                LocalVaultRoot = layout.LocalVaultRoot,
                FolderOptions = layout.VaultFolders,
                ExistingFiles = layout.VaultFiles
            };

            ImportPlan plan;
            var oldCursor = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                var sources = CollectReferenceTree(activePath!);
                plan = VaultImportPlanner.BuildPlan(activePath!, sources, ctx);
            }
            finally
            {
                Cursor.Current = oldCursor;
            }
            PdmLog.Info($"Kasaya Al planı: {activePath} ({plan.Items.Count} dosya).");

            if (plan.Items.All(i => i.Action == ImportAction.KeepInPlace))
            {
                MessageBox.Show("Bu belge ve bağlı olduğu tüm dosyalar zaten kasada.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dlg = new VaultImportForm(plan, ctx))
            {
                if (SwHostHelper.ShowModal(dlg) != DialogResult.OK)
                    return;
            }

            ImportExecutionResult result;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                result = VaultImportExecutor.Execute(_swAppObj, plan);
            }
            finally
            {
                Cursor.Current = oldCursor;
            }

            foreach (var w in result.Warnings)
                PdmLog.Warn("Kasaya Al: " + w);
            foreach (var e in result.Errors)
                PdmLog.Error("Kasaya Al: " + e);

            if (!result.Success)
            {
                MessageBox.Show(
                    "Kasaya alma tamamlanamadı; kasaya kopyalanan dosyalar geri silindi, asıl dosyalarınıza dokunulmadı.\n\n" +
                    string.Join("\n", result.Errors.Take(8)) +
                    (result.Warnings.Count > 0 ? "\n\nUyarılar:\n" + string.Join("\n", result.Warnings.Take(5)) : string.Empty) +
                    $"\n\nAyrıntılar: {PdmLog.LogFolder}",
                    title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var summary = $"{result.CopiedFiles.Count} dosya kasaya kopyalandı ve linklendi.\n" +
                          (result.OpenedNewTopLevel
                              ? $"Kasadaki kopya açıldı: {result.NewTopLevelPath}\n"
                              : $"Kasadaki montaj: {result.NewTopLevelPath}\n") +
                          (result.Warnings.Count > 0 ? "\nUyarılar:\n" + string.Join("\n", result.Warnings.Take(6)) + "\n" : string.Empty) +
                          "\nYeni dosyalar şimdi Drive'a yüklensin mi (ilk check-in)?";

            var answer = MessageBox.Show(summary, title, MessageBoxButtons.YesNo,
                result.Warnings.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            if (answer == DialogResult.Yes)
                await CheckInImportedAsync(plan);

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        /// <summary>Montajdan başlayarak bütün referans ağacını (her dosyayı kullanan montajlarla birlikte) toplar.</summary>
        private List<ImportSourceFile> CollectReferenceTree(string topPath)
        {
            var files = new Dictionary<string, ImportSourceFile>(StringComparer.OrdinalIgnoreCase);
            // (belge, sahibi): sahibi, belgeyi içeren gerçek dosya. Sanal bileşen ayrı dosya değildir; montajının içinde
            // taşınır. Plana girmez, ama içindeki gerçek referanslar (sanal alt montajın parçaları) onu içeren montaja bağlanır.
            var queue = new Queue<(string Path, string Owner)>();
            queue.Enqueue((topPath, topPath));
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (queue.Count > 0)
            {
                var (current, owner) = queue.Dequeue();
                if (!expanded.Add(current))
                    continue;

                foreach (var dep in SwHostHelper.GetDirectDependencies(_swAppObj, current, useSearchRules: true))
                {
                    if (string.Equals(dep, topPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (VaultImportPlanner.IsVirtualComponentPath(dep))
                    {
                        PdmLog.Info($"Kasaya Al: sanal bileşen montajıyla birlikte taşınacak: {Path.GetFileName(dep)} ({Path.GetFileName(owner)})");
                        queue.Enqueue((dep, owner));
                        continue;
                    }
                    if (!files.TryGetValue(dep, out var src))
                    {
                        src = new ImportSourceFile { SourcePath = dep };
                        files[dep] = src;
                        queue.Enqueue((dep, dep));
                    }
                    if (!src.ParentPaths.Contains(owner, StringComparer.OrdinalIgnoreCase))
                        src.ParentPaths.Add(owner);
                }
            }

            return files.Values.ToList();
        }

        /// <summary>Kasaya alınan yeni dosyalar için ilk check-in: önce parçalar, sonra alt montajlar, en son üst montaj.</summary>
        private async Task CheckInImportedAsync(ImportPlan plan)
        {
            var top = Path.GetFileName(plan.TopLevelPath);
            var failures = new List<string>();
            int ok = 0;

            foreach (var item in plan.CheckInOrder())
            {
                var full = plan.ToFullPath(item.FinalRelativePath!);
                // Görev panelindeki check-in gibi tüm seviyeler (SOLIDWORKS GetDocumentDependencies2 traverse=true).
                var refs = new List<string>();
                var seen = new HashSet<ImportPlanItem>();
                var stack = new Stack<ImportPlanItem>(plan.ChildrenOf(item));
                while (stack.Count > 0)
                {
                    var c = stack.Pop();
                    if (!seen.Add(c))
                        continue;
                    if (c.Action != ImportAction.Exclude && c.FinalRelativePath != null)
                        refs.Add(plan.ToFullPath(c.FinalRelativePath!));
                    foreach (var gc in plan.ChildrenOf(c))
                        stack.Push(gc);
                }

                // Kasaya Al sonunda kasadaki üst montaj açılır; alt montajlar onunla birlikte yüklüdür, adetleri okunabilir.
                var quantities = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
                var qty = SwHostHelper.GetComponentQuantities(_swAppObj, full);
                if (qty != null)
                    quantities[full] = qty;
                var physicals = new Dictionary<string, PartPhysicalProperties>(StringComparer.OrdinalIgnoreCase);
                var phys = SwHostHelper.GetPartPhysicalProperties(_swAppObj, full);
                if (phys != null)
                    physicals[full] = phys;

                var resp = await _pipeClient.SendAsync(new IpcRequest
                {
                    Command = IpcCommandType.CheckIn,
                    FilePaths = new List<string> { full },
                    ReferencePaths = refs,
                    ReferenceQuantitiesByFile = quantities,
                    PhysicalPropertiesByFile = physicals,
                    Comment = $"Kasaya alındı ({top})",
                    DescriptionsByFile = string.IsNullOrEmpty(item.Description)
                        ? new Dictionary<string, string>()
                        : new Dictionary<string, string> { [full] = item.Description }
                });

                if (resp.Success)
                    ok++;
                else
                    failures.Add($"{item.TargetFileName}: {resp.Message}");
            }

            MessageBox.Show(
                $"{ok} dosya Drive'a yüklendi." +
                (failures.Count > 0 ? "\n\nYüklenemeyenler (Kasa Gezgini'nden tekrar check-in yapabilirsiniz):\n" + string.Join("\n", failures.Take(8)) : string.Empty),
                "PDM Bridge — Kasaya Al",
                MessageBoxButtons.OK,
                failures.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        private async Task OpenHistoryOrExplorerAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count > 0)
            {
                await _pipeClient.SendAsync(new IpcRequest
                {
                    Command = IpcCommandType.ShowHistoryDialog,
                    FilePaths = new List<string> { targets[0].FullLocalPath }
                });
            }
            else
            {
                await _pipeClient.SendAsync(new IpcRequest
                {
                    Command = IpcCommandType.ShowExplorerWindow
                });
            }
        }

        private static string? PromptForText(string title, string label, string defaultValue)
        {
            using var form = new Form
            {
                Text = title,
                Size = new Size(420, 190),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };

            var lbl = new Label { Text = label, Location = new Point(12, 14), AutoSize = true };
            var txt = new TextBox { Text = defaultValue, Location = new Point(12, 38), Size = new Size(380, 60), Multiline = true };
            var btnOk = new Button { Text = "Tamam", DialogResult = DialogResult.OK, Location = new Point(216, 108), Size = new Size(85, 30) };
            var btnCancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, Location = new Point(307, 108), Size = new Size(85, 30) };

            form.Controls.AddRange(new Control[] { lbl, txt, btnOk, btnCancel });
            form.AcceptButton = btnOk;
            form.CancelButton = btnCancel;

            return SwHostHelper.ShowModal(form) == DialogResult.OK ? txt.Text.Trim() : null;
        }
    }
}

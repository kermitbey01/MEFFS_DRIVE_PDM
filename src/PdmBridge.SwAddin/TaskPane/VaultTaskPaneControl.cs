using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Ipc;
using PdmBridge.SwAddin.Events;
using PdmBridge.SwAddin.Interop;
using PdmBridge.SwAddin.Properties;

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
        private readonly Label _lblActiveDoc;
        private readonly Label _lblStateBadge;
        private readonly DataGridView _depsGrid;
        private readonly Timer _pollTimer;
        private string? _lastActivePath;
        private List<IpcFileStatusDto> _currentRows = new List<IpcFileStatusDto>();

        public VaultTaskPaneControl()
        {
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
                Height = 112,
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

            AddButton("🔒 Check-out", async (_, __) => await RunCheckOutAsync());
            AddButton("📤 Check-in...", async (_, __) => await RunCheckInAsync());
            AddButton("↩️ Undo Check-out", async (_, __) => await RunSimpleCommandAsync(IpcCommandType.UndoCheckOut));
            AddButton("⬇️ Son Sürümü Al", async (_, __) => await RunGetLatestAsync());
            AddButton("🚦 Kontrole / Onayla", async (_, __) => await RunTransitionAsync());
            AddButton("📜 Geçmiş / Kasa", async (_, __) => await OpenHistoryOrExplorerAsync());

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

            Controls.Add(_depsGrid);
            Controls.Add(buttonPanel);
            Controls.Add(headerPanel);

            _pollTimer = new Timer { Interval = 4000 };
            _pollTimer.Tick += async (_, __) => await RefreshActiveDocumentStatusAsync(isPeriodicPoll: true);
        }

        public void AttachToSolidWorks(object swAppObj)
        {
            _swAppObj = swAppObj;
            _docEvents = new DocumentEvents(swAppObj, _pipeClient);
            _pollTimer.Start();
            _ = RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
        }

        public void Detach()
        {
            _pollTimer.Stop();
            _swAppObj = null;
        }

        public async Task RefreshActiveDocumentStatusAsync(bool isPeriodicPoll)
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

            _depsGrid.Rows.Clear();
            foreach (var st in _currentRows)
            {
                var lockWho = st.IsLockedByMe
                    ? "Bende"
                    : (st.IsLockedByOther ? st.LockOwnerDisplayName : "—");

                int idx = _depsGrid.Rows.Add(
                    Path.GetFileName(st.RelativePath),
                    $"Rev {st.Revision} · v{st.Version}",
                    st.StateDisplay,
                    lockWho);

                var row = _depsGrid.Rows[idx];
                if (st.IsLockedByMe)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(225, 245, 225);
                else if (st.IsLockedByOther)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 235);
            }
        }

        private List<IpcFileStatusDto> GetTargetStatuses()
        {
            var list = new List<IpcFileStatusDto>();
            foreach (DataGridViewRow row in _depsGrid.SelectedRows)
            {
                if (row.Index >= 0 && row.Index < _currentRows.Count)
                    list.Add(_currentRows[row.Index]);
            }
            if (list.Count == 0 && _currentRows.Count > 0)
                list.Add(_currentRows[0]);
            return list;
        }

        public async Task RunCheckOutAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckOut,
                FilePaths = targets.Select(t => t.FullLocalPath).ToList()
            });

            if (resp.Success)
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, false);

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
            MessageBox.Show(resp.Message, "PDM Bridge — Check-out", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        public async Task RunCheckInAsync()
        {
            var activePath = SwHostHelper.GetActiveDocumentPath(_swAppObj);
            if (string.IsNullOrWhiteSpace(activePath))
                return;

            var deps = SwHostHelper.GetDocumentDependencies(_swAppObj, activePath).ToList();
            var targets = GetTargetStatuses().Select(t => t.FullLocalPath).ToList();

            string comment = PromptForText(
                "PDM Bridge — Check-in (Sürüm Yükle)",
                "Yapılan değişikliği kısaca açıklayın:",
                "SOLIDWORKS üzerinden check-in");

            if (comment == null)
                return;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.CheckIn,
                FilePaths = targets,
                ReferencePaths = deps,
                Comment = comment
            });

            if (resp.Success)
                SwHostHelper.SetActiveDocumentReadOnly(_swAppObj, true);

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
            MessageBox.Show(resp.Message, "PDM Bridge — Check-in", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        public async Task RunGetLatestAsync()
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.GetLatest,
                FilePaths = targets.Select(t => t.FullLocalPath).ToList()
            });

            var activePath = SwHostHelper.GetActiveDocumentPath(_swAppObj);
            if (resp.Success && !string.IsNullOrWhiteSpace(activePath))
            {
                SwHostHelper.ReloadActiveDocument(_swAppObj, activePath!, readOnly: true);
            }

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
            MessageBox.Show(resp.Message, "PDM Bridge — Son Sürümü Al", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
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

            string comment = PromptForText(
                $"PDM Bridge — Durum Geçişi ({defaultAction})",
                $"Seçili {targets.Count} dosya için '{defaultAction}' açıklaması girin:",
                string.Empty);

            if (comment == null)
                return;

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

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
            MessageBox.Show(resp.Message, "PDM Bridge — Durum Geçişi", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private async Task RunSimpleCommandAsync(IpcCommandType cmd)
        {
            var targets = GetTargetStatuses();
            if (targets.Count == 0)
                return;

            var resp = await _pipeClient.SendAsync(new IpcRequest
            {
                Command = cmd,
                FilePaths = targets.Select(t => t.FullLocalPath).ToList()
            });

            await RefreshActiveDocumentStatusAsync(isPeriodicPoll: false);
            MessageBox.Show(resp.Message, "PDM Bridge", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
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

            return form.ShowDialog() == DialogResult.OK ? txt.Text.Trim() : null;
        }
    }
}

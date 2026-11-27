using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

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

        public VaultExplorerForm(AgentRuntime runtime)
        {
            _runtime = runtime;
            Text = "PDM Drive Bridge — Kasa Gezgini";
            Size = new Size(1180, 660);
            StartPosition = FormStartPosition.CenterScreen;

            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 46,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(242, 245, 250)
            };

            Button MakeBtn(string text, EventHandler onClick)
            {
                var b = new Button { Text = text, AutoSize = true, Height = 30 };
                b.Click += onClick;
                toolbar.Controls.Add(b);
                return b;
            }

            MakeBtn("🔄 Şimdi Eşitle", async (_, __) => await RunSyncNowAsync());
            MakeBtn("🔒 Check-out", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.CheckOut));
            MakeBtn("📤 Check-in...", async (_, __) => await ShowCheckInForSelectedAsync());
            MakeBtn("↩️ Undo Check-out", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.UndoCheckOut));
            MakeBtn("⬇️ Son Sürümü Al", async (_, __) => await ExecuteSelectedCommandAsync(IpcCommandType.GetLatest));
            MakeBtn("🚦 Durum / Onay...", async (_, __) => await ShowTransitionForSelectedAsync());
            MakeBtn("📜 Sürüm Geçmişi", (_, __) => ShowHistoryForSelected());
            MakeBtn("📊 Depolama (500 GB)", (_, __) => new StorageForm(_runtime).ShowDialog(this));
            MakeBtn("⚙️ Ayarlar & Klasör Yapısı", (_, __) =>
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
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };

            _grid.Columns.Add("RelPath", "Dosya Yolu");
            _grid.Columns.Add("State", "Durum");
            _grid.Columns.Add("Rev", "Rev");
            _grid.Columns.Add("Ver", "Sürüm");
            _grid.Columns.Add("LockedBy", "Kilitleyen");
            _grid.Columns.Add("LocalStatus", "Yerel Durum");
            _grid.Columns.Add("CheckInBy", "Son Check-in");
            _grid.Columns.Add("ApprovedBy", "Onaylayan");

            split.Panel2.Controls.Add(_grid);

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

            _runtime.SyncCompleted += (_, __) =>
            {
                if (IsHandleCreated)
                    BeginInvoke(new Action(RefreshGrid));
            };

            Shown += (_, __) =>
            {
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

        public void RefreshGrid()
        {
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

            _displayedFiles = filtered;
            _grid.Rows.Clear();

            foreach (var f in _displayedFiles)
            {
                string lockText = f.IsLocked
                    ? $"{f.LockOwnerDisplayName} ({f.LockOwnerEmail})"
                    : "—";

                string localStatusText = FormatSyncStatus(f.Status);

                int rowIdx = _grid.Rows.Add(
                    f.RelativePath,
                    f.State.ToDisplayText(),
                    $"Rev {f.Revision}",
                    f.Version > 0 ? $"v{f.Version}" : "Yeni",
                    lockText,
                    localStatusText,
                    string.IsNullOrEmpty(f.LastCheckInBy) ? "—" : f.LastCheckInBy,
                    string.IsNullOrEmpty(f.ApprovedBy) ? "—" : f.ApprovedBy);

                var row = _grid.Rows[rowIdx];
                if (f.IsLockedBy(_runtime.CurrentUser.Email))
                    row.DefaultCellStyle.BackColor = Color.FromArgb(225, 245, 225);
                else if (f.IsLocked)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 235);
                else if (f.State == WorkflowState.Onaylandi)
                    row.DefaultCellStyle.BackColor = Color.FromArgb(228, 240, 255);
            }

            var connState = _runtime.IsConnected ? "Çevrimiçi (Google Drive bağlı)" : "Çevrimdışı / Yapılandırılmadı";
            _statusLabel.Text =
                $"Durum: {connState} | Kullanıcı: {_runtime.CurrentUser.EffectiveName} ({_runtime.CurrentUser.Email}) | " +
                $"Sezon: {_runtime.VaultConfig.SeasonFolder} | Gösterilen Dosya: {_displayedFiles.Count}";
        }

        private List<VaultFile> GetSelectedFiles()
        {
            var list = new List<VaultFile>();
            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                if (row.Index >= 0 && row.Index < _displayedFiles.Count)
                    list.Add(_displayedFiles[row.Index]);
            }
            return list;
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

            var resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
            {
                Command = cmd,
                FilePaths = selected.Select(f => f.RelativePath).ToList()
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

            using var dlg = new TransitionDialog();
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            var resp = await _runtime.HandleIpcRequestAsync(new IpcRequest
            {
                Command = IpcCommandType.Transition,
                FilePaths = selected.Select(s => s.RelativePath).ToList(),
                TransitionAction = dlg.SelectedAction,
                Comment = dlg.Comment
            }, CancellationToken.None);

            RefreshGrid();
            MessageBox.Show(this, resp.Message, "Durum Geçişi Sonucu", MessageBoxButtons.OK,
                resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private void ShowHistoryForSelected()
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

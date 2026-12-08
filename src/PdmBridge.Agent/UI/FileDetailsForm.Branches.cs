using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Detaylar → Sürümler: sürüm grafiği, "Bu sürümden devam et" ve "Bu sürümden yeni dosya oluştur".
    /// </summary>
    internal sealed partial class FileDetailsForm
    {
        private readonly Button _btnContinue;
        private readonly Button _btnFork;
        private bool _branchBusy;

        /// <summary>Bu pencereden kasada bir şey değişti (yeni sürüm/dosya); Gezgin tablosunu yenilesin.</summary>
        public event EventHandler? VaultChanged;

        private VersionRow? SelectedVersion =>
            _versionsGrid.SelectedRows.Count == 1 ? _versionsGrid.SelectedRows[0].Tag as VersionRow : null;

        private void UpdateVersionButtons()
        {
            var v = SelectedVersion;
            bool usable = v != null && v.HasArchive && !_branchBusy;
            _btnOpenVersion.Enabled = usable;
            _btnContinue.Enabled = usable && !v!.IsCurrent;
            _btnFork.Enabled = usable;
        }

        private void SetupVersionGraphAndMenu(DataGridView grid)
        {
            grid.CellPainting += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || grid.Columns[e.ColumnIndex].Name != "Graph" || e.Graphics == null)
                    return;
                bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
                e.PaintBackground(e.CellBounds, selected);
                if (grid.Rows[e.RowIndex].Tag is VersionRow v && v.Graph != null)
                {
                    VersionGraphPainter.Paint(e.Graphics, e.CellBounds, v.Graph, v.IsCurrent, v.ApprovalText != null,
                        LogicalToDeviceUnits(16), DeviceDpi / 96f);
                }
                e.Handled = true;
            };

            // Sağ tık altındaki satırı seçsin.
            grid.CellMouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
                {
                    grid.ClearSelection();
                    grid.Rows[e.RowIndex].Selected = true;
                }
            };

            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Bu sürümü aç (salt-okunur)", null, async (_, __) => await OpenSelectedVersionAsync());
            var cont = new ToolStripMenuItem("↩ Bu sürümden devam et…", null, async (_, __) => await ContinueFromSelectedAsync());
            var fork = new ToolStripMenuItem("⑂ Bu sürümden yeni dosya oluştur…", null, async (_, __) => await ForkFromSelectedAsync());
            open.Font = new Font(open.Font, FontStyle.Bold);
            menu.Items.AddRange(new ToolStripItem[] { open, new ToolStripSeparator(), cont, fork });
            menu.Opening += (_, e) =>
            {
                var v = SelectedVersion;
                if (v == null)
                {
                    e.Cancel = true;
                    return;
                }
                open.Enabled = fork.Enabled = v.HasArchive && !_branchBusy;
                cont.Enabled = v.HasArchive && !v.IsCurrent && !_branchBusy;
                cont.Text = v.IsCurrent ? "↩ Bu sürümden devam et (zaten güncel)" : $"↩ v{v.Version}'ten devam et…";
            };
            grid.ContextMenuStrip = menu;
        }

        private void SetBranchBusy(bool busy, string? status)
        {
            _branchBusy = busy;
            if (status != null)
                _versionsStatus.Text = status;
            UseWaitCursor = busy;
            UpdateVersionButtons();
        }

        private async Task ContinueFromSelectedAsync()
        {
            var f = _file;
            var v = SelectedVersion;
            var service = _runtime.BranchService;
            if (f == null || v == null || v.IsCurrent || service == null)
                return;

            bool isAssembly = AssemblyCheckOutPrompt.IsAssemblyPath(f.RelativePath);
            System.Collections.Generic.List<ChildRevertPlanItem>? plan = null;
            if (isAssembly)
            {
                SetBranchBusy(true, $"⏳ v{v.Version} tarihindeki parça sürümleri okunuyor…");
                try
                {
                    plan = await service.PlanChildRevertAsync(f.RelativePath, v.Version, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"Parça geri alma planı okunamadı: {f.RelativePath} v{v.Version}", ex);
                }
                SetBranchBusy(false, string.Empty);
            }

            using (var dlg = new ContinueFromVersionDialog(Path.GetFileName(f.RelativePath), v.Version, f.Version,
                       isAssembly, plan, item => OtherAssembliesUsing(item, f, plan)))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;

                bool withChildren = dlg.RevertChildren;
                SetBranchBusy(true, withChildren
                    ? $"⏳ Montaj ve parçalar v{v.Version} tarihine döndürülüyor…"
                    : $"⏳ v{v.Version}'ten devam ediliyor…");
                BranchResult res;
                try
                {
                    res = withChildren
                        ? await service.ContinueAssemblyWithChildrenAsync(f.RelativePath, v.Version, dlg.BranchLabel, dlg.Note, CancellationToken.None)
                        : await service.ContinueFromVersionAsync(f.RelativePath, v.Version, dlg.BranchLabel, dlg.Note, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"Sürümden devam başarısız: {f.RelativePath} v{v.Version}", ex);
                    res = new BranchResult { Success = false, Message = ex.Message };
                }
                SetBranchBusy(false, string.Empty);
                AfterBranchOperation(f.RelativePath);

                if (!res.Success)
                {
                    MessageBox.Show(UiOwner.Of(this), res.Message, "PDM Bridge — Bu sürümden devam et", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                _versionsStatus.Text = "✔ " + res.Message;
                var text = res.Message +
                           (res.ChildResults.Count > 0
                               ? "\n\nO tarihteki sürümlerine döndürülen parçalar:\n" + string.Join("\n", res.ChildResults.Select(c => "• " + c))
                               : string.Empty) +
                           (res.BackupPath != null ? $"\n\nCheck-in yapılmamış yerel değişiklikleriniz yedeklendi:\n{res.BackupPath}" : string.Empty) +
                           "\n\nDosya şimdi SOLIDWORKS'te açılsın mı?";
                if (MessageBox.Show(UiOwner.Of(this), text, "PDM Bridge — Bu sürümden devam et", MessageBoxButtons.YesNo, MessageBoxIcon.Information)
                    == DialogResult.Yes && _file != null)
                {
                    _openInSolidWorks(_file);
                }
            }
        }

        private async Task ForkFromSelectedAsync()
        {
            var f = _file;
            var v = SelectedVersion;
            var service = _runtime.BranchService;
            if (f == null || v == null || service == null)
                return;

            var layout = await _runtime.HandleIpcRequestAsync(new IpcRequest { Command = IpcCommandType.GetVaultLayout }, CancellationToken.None);
            var existingNames = _runtime.Db.GetAllFiles().Select(x => Path.GetFileName(x.RelativePath))
                .Concat(layout.VaultFiles.Select(Path.GetFileName))
                .Where(n => !string.IsNullOrEmpty(n))
                .Cast<string>();

            using (var dlg = new ForkFromVersionDialog(f.RelativePath, v.Version, layout.VaultFolders, existingNames))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;

                var target = dlg.TargetRelativePath;
                SetBranchBusy(true, $"⏳ {Path.GetFileName(target)} oluşturuluyor…");
                BranchResult res;
                try
                {
                    res = await service.ForkToNewFileAsync(f.RelativePath, v.Version, target, dlg.Note, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"Sürümden yeni dosya oluşturulamadı: {f.RelativePath} v{v.Version} → {target}", ex);
                    res = new BranchResult { Success = false, Message = ex.Message };
                }
                SetBranchBusy(false, string.Empty);
                AfterBranchOperation(f.RelativePath);

                if (!res.Success || res.File == null)
                {
                    MessageBox.Show(UiOwner.Of(this), res.Message, "PDM Bridge — Bu sürümden yeni dosya", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                _versionsStatus.Text = "✔ " + res.Message;
                if (MessageBox.Show(UiOwner.Of(this), res.Message + "\n\nYeni dosyanın detaylarına geçilsin mi?", "PDM Bridge — Bu sürümden yeni dosya",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    ShowFile(res.File);
                }
            }
        }

        /// <summary>
        /// Parçayı bu montaj ve bu montajın kendi alt montajları dışında kullanan montajlar: parçayı geri almak onları da etkiler.
        /// </summary>
        private System.Collections.Generic.IReadOnlyList<string> OtherAssembliesUsing(
            ChildRevertPlanItem item, VaultFile assembly, System.Collections.Generic.IReadOnlyList<ChildRevertPlanItem>? plan)
        {
            var index = _runtime.ReferenceIndex;
            if (index == null)
                return Array.Empty<string>();
            var inside = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { assembly.FileId };
            foreach (var p in plan ?? (System.Collections.Generic.IReadOnlyList<ChildRevertPlanItem>)Array.Empty<ChildRevertPlanItem>())
            {
                if (!string.IsNullOrEmpty(p.FileId))
                    inside.Add(p.FileId);
            }
            return index.GetParents(item.FileId, item.RelativePath)
                .Where(p => !inside.Contains(p.FileId))
                .Select(p => Path.GetFileName(p.RelativePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>İşlemden sonra: bu dosyanın kaydını tazele, sürüm listesini yeniden yükle, Gezgin'i yenilet.</summary>
        private void AfterBranchOperation(string relativePath)
        {
            var fresh = _runtime.Db.GetByRelativePath(relativePath);
            if (fresh != null && _file != null &&
                string.Equals(_file.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                _file = fresh;
            }
            _versionsLoadedKey = null;
            Render(reloadThumbnail: true);
            VaultChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

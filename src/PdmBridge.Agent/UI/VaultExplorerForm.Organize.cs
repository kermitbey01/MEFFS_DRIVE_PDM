using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Naming;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>Kasa Gezgini: dosyayı başka klasöre taşıma ve açıklama düzenleme.</summary>
    public sealed partial class VaultExplorerForm
    {
        private bool _moving;

        /// <summary>Seçili dosyaları başka bir kasa klasörüne taşır (yanlış klasöre konmuş parçalar için).</summary>
        private async Task MoveSelectedAsync()
        {
            var selected = GetSelectedFiles();
            if (selected.Count == 0 || _moving)
                return;
            if (_runtime.Remote == null || _runtime.SyncEngine == null || _runtime.SyncEngine.IsOffline)
            {
                MessageBox.Show(UiOwner.Of(this), "Taşımak için Drive bağlantısı gerekiyor (şu an çevrimdışı).", "Taşı",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var all = _runtime.Db.GetAllFiles();
            var folderNodes = ExplorerTree.Build(_runtime.VaultConfig, all.Select(f => f.RelativePath)).Skip(1).ToList();

            // Bu dosyaları kullanan montaj ve teknik resimler: SOLIDWORKS onları açarken parçayı eski yerinde arar.
            var users = selected
                .SelectMany(f => FileUsageQuery.Parents(_runtime, f).Select(p => p.FileName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string? target;
            using (var dlg = new MoveFilesDialog(selected, folderNodes, users,
                       folder => selected.Select(f => (f, FileRelocation.Check(_runtime.VaultConfig, f, folder, all.Select(x => x.RelativePath)))).ToList()))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                target = dlg.TargetFolder;
            }
            if (string.IsNullOrEmpty(target))
                return;

            _moving = true;
            var moved = new List<string>();
            int drawingsMoved = 0;
            var failed = new List<string>();
            try
            {
                foreach (var f in selected)
                {
                    var name = Path.GetFileName(f.RelativePath);
                    var check = FileRelocation.Check(_runtime.VaultConfig, f, target!, all.Select(x => x.RelativePath));
                    if (!check.CanMove)
                    {
                        failed.Add($"{name}: {check.Error}");
                        continue;
                    }
                    if (f.Status == LocalSyncStatus.Conflict)
                    {
                        failed.Add($"{name}: dosyada çözülmemiş bir çakışma var (yerelde değişmiş); önce çakışmayı çözün.");
                        continue;
                    }
                    var local = Path.Combine(_runtime.ClientSettings.LocalVaultPath, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    if (IsOpenByAnotherProgram(local))
                    {
                        failed.Add($"{name}: dosya açık (büyük olasılıkla SOLIDWORKS'te). Kapatıp tekrar deneyin.");
                        continue;
                    }

                    SetActionStatus($"⏳ Taşınıyor: {name} → {target}/", TimeSpan.FromMinutes(2));
                    try
                    {
                        var newPath = await FileRelocation.MoveAsync(_runtime.Remote, _runtime.VaultConfig, _runtime.CurrentUser, f, target!,
                            CancellationToken.None);
                        moved.Add(newPath);
                        // Başka alt takıma geçen modelin teknik resimleri de yeni takımın resim klasörüne gider.
                        drawingsMoved += await MoveDrawingsAlongAsync(f.RelativePath, target!,
                            DrawingMapFor(f).Where(d => !selected.Any(s => s.FileId == d.FileId)), failed);
                    }
                    catch (Exception ex)
                    {
                        PdmLog.Error($"Dosya taşınamadı: {f.RelativePath} -> {target}", ex);
                        failed.Add($"{name}: {ex.Message}");
                    }
                }

                if (moved.Count > 0)
                {
                    // Yerel kopya yeni yere iner, eskisi .pdmtrash'e gider; tablo yeni yolu gösterir.
                    SetActionStatus("⏳ Yerel kasa güncelleniyor…", TimeSpan.FromMinutes(2));
                    await _runtime.HandleIpcRequestAsync(new IpcRequest { Command = IpcCommandType.SyncNow }, CancellationToken.None);
                }
            }
            finally
            {
                _moving = false;
            }

            RefreshGrid();
            if (moved.Count > 0)
                SelectFileInGrid(moved[0]);
            SetActionStatus(moved.Count > 0
                ? $"✔ {moved.Count} dosya {target}/ klasörüne taşındı." +
                  (drawingsMoved > 0 ? $" {drawingsMoved} teknik resim de yeni alt takımın resim klasörüne taşındı." : string.Empty)
                : null, TimeSpan.FromSeconds(15));

            if (failed.Count > 0)
            {
                MessageBox.Show(UiOwner.Of(this),
                    (moved.Count > 0 ? $"{moved.Count} dosya taşındı.\n\n" : string.Empty) +
                    "Taşınamayanlar:\n" + string.Join("\n", failed.Take(10)),
                    "Taşı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Seçili parça/montajı isimlendirme kuralına göre yeniden adlandırır (seçim ekranı). Takım ya da tür değiştiyse dosya
        /// doğru klasöre de taşınır; aynı adı taşıyan teknik resmi de istenirse yeniden adlandırılır. Montajlar değiştirilmez:
        /// eklenti eski adı arayan montajlara yeni adı verir.
        /// </summary>
        private async Task RenameSelectedAsync()
        {
            const string title = "Yeniden adlandır";
            var f = GetSelectedFiles().FirstOrDefault();
            if (f == null || _moving)
                return;
            var ext = Path.GetExtension(f.RelativePath).TrimStart('.').ToUpperInvariant();
            if (ext != "SLDPRT" && ext != "SLDASM")
            {
                MessageBox.Show(UiOwner.Of(this), "Yeniden adlandırma parça ve montajlar içindir; teknik resim, modeliyle birlikte adlandırılır.", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var remote = _runtime.Remote;
            if (remote == null || _runtime.SyncEngine == null || _runtime.SyncEngine.IsOffline)
            {
                MessageBox.Show(UiOwner.Of(this), "Yeniden adlandırmak için Drive bağlantısı gerekiyor (şu an çevrimdışı).", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var all = _runtime.Db.GetAllFiles();
            var tree = await remote.GetCachedTreeAsync(CancellationToken.None);
            var allPaths = all.Select(x => x.RelativePath).Concat(tree.Where(i => !i.IsFolder).Select(i => i.RelativePath)).ToList();
            var early = FileRename.Check(f, "_kontrol." + ext, allPaths);
            if (early != null && !early.Contains("aynı"))
            {
                MessageBox.Show(UiOwner.Of(this), early, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await _runtime.Naming.RefreshAsync(remote, _runtime.VaultConfig, force: false, CancellationToken.None);
            var catalog = _runtime.Naming.Current;
            var teamFolders = NamingFolders.TeamFolders(_runtime.VaultConfig, catalog);
            var oldName = Path.GetFileName(f.RelativePath);
            var initial = PartName.TryParse(oldName) ?? GuessName(f, catalog, teamFolders, ext);

            PartName name;
            string targetFolder;
            using (var dlg = new PartNamingDialog(catalog, teamFolders, ext, initial, $"Yeniden adlandır — {oldName}",
                       team => PartNumbers.PeekAsync(remote, _runtime.VaultConfig, team, all.Select(x => x.RelativePath), CancellationToken.None),
                       allowNativeDialog: false, _runtime.Naming.SheetUrl))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                name = dlg.Result;
                targetFolder = dlg.TargetFolder;
                if (dlg.NeedsNewNumber)
                {
                    try
                    {
                        name.Number = await PartNumbers.ReserveAsync(remote, _runtime.VaultConfig, name.Team, all.Select(x => x.RelativePath),
                            _runtime.CurrentUser.Email, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(UiOwner.Of(this), "Parça numarası alınamadı:\n" + ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
            }

            var newName = name.FileName(ext);
            var problem = FileRename.Check(f, newName, allPaths);
            if (problem != null)
            {
                MessageBox.Show(UiOwner.Of(this), problem, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var local = Path.Combine(_runtime.ClientSettings.LocalVaultPath, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (IsOpenByAnotherProgram(local))
            {
                MessageBox.Show(UiOwner.Of(this), $"{oldName} açık (büyük olasılıkla SOLIDWORKS'te). Kapatıp tekrar deneyin.", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Modeli gösteren teknik resimler; aynı adı taşıyanlar (kural: resim, modeliyle aynı adı taşır) yeniden adlandırılabilir.
            var allDrawings = DrawingMapFor(f);
            var drawings = allDrawings
                .Where(d => string.Equals(Path.GetFileNameWithoutExtension(d.RelativePath), Path.GetFileNameWithoutExtension(oldName),
                    StringComparison.OrdinalIgnoreCase) && !d.IsLocked)
                .ToList();
            bool move = !string.IsNullOrEmpty(targetFolder) &&
                        !string.Equals(targetFolder, FileRelocation.FolderOf(f.RelativePath), StringComparison.OrdinalIgnoreCase);
            // Başka alt takıma geçiyorsa resimler de yeni takımın resim klasörüne gider.
            var follow = move ? FileRelocation.DrawingsToFollow(_runtime.VaultConfig, f.RelativePath, targetFolder, allDrawings) : null;
            var summary = $"{oldName}\n→ {newName}" + (move ? $"\n\nDosya ayrıca {targetFolder}/ klasörüne taşınacak." : string.Empty) +
                          (follow != null && follow.Count > 0
                              ? $"\nTeknik resmi de {follow[0].TargetFolder}/ klasörüne taşınacak: " +
                                string.Join(", ", follow.Select(x => Path.GetFileName(x.Drawing.RelativePath)))
                              : string.Empty);
            bool renameDrawings = false;
            if (drawings.Count > 0)
            {
                var ans = MessageBox.Show(UiOwner.Of(this), summary + $"\n\nAynı adlı teknik resim de yeniden adlandırılsın mı?\n" +
                                                string.Join("\n", drawings.Select(d => "  • " + Path.GetFileName(d.RelativePath))),
                    title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (ans == DialogResult.Cancel)
                    return;
                renameDrawings = ans == DialogResult.Yes;
            }
            else if (MessageBox.Show(UiOwner.Of(this), summary + "\n\nDevam edilsin mi?", title, MessageBoxButtons.OKCancel,
                         MessageBoxIcon.Question) != DialogResult.OK)
            {
                return;
            }

            _moving = true;
            var errors = new List<string>();
            string? newPath = null;
            try
            {
                SetActionStatus($"⏳ Yeniden adlandırılıyor: {oldName}", TimeSpan.FromMinutes(2));
                newPath = await FileRename.RenameAsync(remote, _runtime.VaultConfig, _runtime.CurrentUser, f, newName, CancellationToken.None);
                if (move)
                {
                    var renamed = f.Clone();
                    renamed.RelativePath = newPath;
                    newPath = await FileRelocation.MoveAsync(remote, _runtime.VaultConfig, _runtime.CurrentUser, renamed, targetFolder,
                        CancellationToken.None);
                }
                // Resimlerin güncel yolları (önce yeniden adlandırılırsa taşıma yeni adla yapılır).
                var drawingNow = allDrawings.ToDictionary(d => d.FileId, d => d.Clone(), StringComparer.Ordinal);
                if (renameDrawings)
                {
                    foreach (var d in drawings)
                    {
                        try
                        {
                            var renamedPath = await FileRename.RenameAsync(remote, _runtime.VaultConfig, _runtime.CurrentUser, d,
                                name.BaseName + Path.GetExtension(d.RelativePath).ToUpperInvariant(), CancellationToken.None);
                            drawingNow[d.FileId].RelativePath = renamedPath;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{Path.GetFileName(d.RelativePath)}: {ex.Message}");
                        }
                    }
                }
                if (move)
                    await MoveDrawingsAlongAsync(f.RelativePath, targetFolder, drawingNow.Values, errors);
                SetActionStatus("⏳ Yerel kasa güncelleniyor…", TimeSpan.FromMinutes(2));
                await _runtime.HandleIpcRequestAsync(new IpcRequest { Command = IpcCommandType.SyncNow }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Yeniden adlandırılamadı: {f.RelativePath} -> {newName}", ex);
                errors.Insert(0, ex.Message);
            }
            finally
            {
                _moving = false;
            }

            RefreshGrid();
            if (newPath != null)
                SelectFileInGrid(newPath);
            SetActionStatus(newPath != null ? $"✔ Yeni ad: {Path.GetFileName(newPath)}" : null, TimeSpan.FromSeconds(15));
            if (errors.Count > 0)
                MessageBox.Show(UiOwner.Of(this), string.Join("\n", errors), title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>Kurala uymayan eski bir ad için seçim ekranının başlangıcı: takım ve tür klasöründen, açıklama eski addan.</summary>
        private PartName GuessName(VaultFile f, NamingCatalog catalog, Dictionary<string, string> teamFolders, string ext)
        {
            var folder = FileRelocation.FolderOf(f.RelativePath);
            var team = teamFolders.FirstOrDefault(kv => folder.StartsWith(kv.Value, StringComparison.OrdinalIgnoreCase)).Key ?? string.Empty;
            var inner = team.Length > 0 && teamFolders.TryGetValue(team, out var tf) && folder.Length > tf.Length ? folder.Substring(tf.Length + 1) : string.Empty;
            var type = catalog.TypesFor(ext).FirstOrDefault(t => string.Equals(t.Folder, inner, StringComparison.OrdinalIgnoreCase))?.Code ?? string.Empty;
            return new PartName
            {
                Team = team,
                Type = type,
                Description = PartName.CleanDescription(Path.GetFileNameWithoutExtension(f.RelativePath))
            };
        }

        /// <summary>Bu modeli gösteren teknik resimler (kasadaki kayıtlarıyla).</summary>
        private List<VaultFile> DrawingMapFor(VaultFile model)
        {
            var result = new List<VaultFile>();
            if (string.IsNullOrEmpty(model.FileId) || _runtime.ReferenceIndex == null)
                return result;
            var map = DrawingCatalog.BuildMap(_runtime.ReferenceIndex);
            if (!map.TryGetValue(model.FileId, out var links))
                return result;
            foreach (var l in links)
            {
                var d = _runtime.Db.GetByFileId(l.DrawingFileId) ?? _runtime.Db.GetByRelativePath(l.DrawingPath);
                if (d != null && !string.IsNullOrEmpty(d.FileId))
                    result.Add(d);
            }
            return result;
        }

        /// <summary>Seçili montajın yapı ağacını büyük pencerede açar.</summary>
        private void ShowStructureForSelected()
        {
            var f = GetSelectedFiles().FirstOrDefault();
            if (f == null || !AssemblyCheckOutPrompt.IsAssemblyPath(f.RelativePath))
                return;
            var form = new AssemblyStructureForm(_runtime, f, ShowDetailsFor);
            form.Show(this);
        }

        /// <summary>
        /// Model başka bir alt takıma taşındıysa, eski takımda duran teknik resimlerini yeni takımın resim klasörüne taşır
        /// (Master/Layout resimleri Master klasörüne). Check-out'taki ya da açık resimler taşınmaz, nedeni <paramref name="failed"/>'e
        /// yazılır. Taşınan resim sayısını döner.
        /// </summary>
        private async Task<int> MoveDrawingsAlongAsync(string modelOldPath, string modelNewFolder, IEnumerable<VaultFile> drawings,
            List<string> failed)
        {
            var remote = _runtime.Remote;
            if (remote == null)
                return 0;
            int count = 0;
            foreach (var (d, folder) in FileRelocation.DrawingsToFollow(_runtime.VaultConfig, modelOldPath, modelNewFolder, drawings))
            {
                var dn = Path.GetFileName(d.RelativePath);
                if (d.IsLocked)
                {
                    failed.Add($"{dn} (teknik resim): check-out durumunda ({d.LockOwnerDisplayName}); eski klasörde kaldı, check-in sonrası Taşı ile taşıyın.");
                    continue;
                }
                var local = Path.Combine(_runtime.ClientSettings.LocalVaultPath, d.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (IsOpenByAnotherProgram(local))
                {
                    failed.Add($"{dn} (teknik resim): açık (SOLIDWORKS); eski klasörde kaldı, kapatıp Taşı ile taşıyın.");
                    continue;
                }
                try
                {
                    SetActionStatus($"⏳ Teknik resim taşınıyor: {dn} → {folder}/", TimeSpan.FromMinutes(2));
                    await FileRelocation.MoveAsync(remote, _runtime.VaultConfig, _runtime.CurrentUser, d, folder, CancellationToken.None);
                    count++;
                }
                catch (Exception ex)
                {
                    PdmLog.Error($"Teknik resim taşınamadı: {d.RelativePath} -> {folder}", ex);
                    failed.Add($"{dn} (teknik resim): {ex.Message}");
                }
            }
            return count;
        }

        /// <summary>Dosya başka bir programda açık mı (SOLIDWORKS açık dosyayı paylaşıma kapatır)?</summary>
        private static bool IsOpenByAnotherProgram(string path)
        {
            if (!File.Exists(path))
                return false;
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Seçili dosyanın açıklamasını düzenler (Drive'a yazılır, herkes görür).</summary>
        private async Task EditDescriptionForSelectedAsync()
        {
            var f = GetSelectedFiles().FirstOrDefault();
            if (f == null)
                return;
            await EditDescriptionAsync(this, _runtime, f);
            RefreshGrid();
        }

        /// <summary>Açıklama penceresi (Gezgin ve Detaylar ortak). Kaydedildiyse güncel kaydı döner.</summary>
        internal static async Task<VaultFile?> EditDescriptionAsync(IWin32Window owner, AgentRuntime runtime, VaultFile f)
        {
            if (string.IsNullOrEmpty(f.FileId))
            {
                MessageBox.Show(UiOwner.Of(owner), "Bu dosya henüz kasaya yüklenmemiş. Açıklama ilk check-in sırasında girilebilir.", "Açıklama",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            if (runtime.Remote == null || runtime.SyncEngine == null || runtime.SyncEngine.IsOffline)
            {
                MessageBox.Show(UiOwner.Of(owner), "Açıklamayı değiştirmek için Drive bağlantısı gerekiyor (şu an çevrimdışı).", "Açıklama",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }

            string? text = DescriptionDialog.Ask(owner, Path.GetFileName(f.RelativePath), f.Description);
            if (text == null)
                return null;
            try
            {
                return await FileDescriptions.SetAsync(runtime.Remote, runtime.Db, runtime.CurrentUser, f.RelativePath, text, CancellationToken.None);
            }
            catch (Exception ex)
            {
                PdmLog.Error($"Açıklama kaydedilemedi: {f.RelativePath}", ex);
                MessageBox.Show(UiOwner.Of(owner), "Açıklama kaydedilemedi:\n\n" + ex.Message, "Açıklama", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
        }
    }

    /// <summary>Açıklama girme penceresi (çok satırlı, boş bırakılabilir).</summary>
    internal static class DescriptionDialog
    {
        public static string? Ask(IWin32Window owner, string fileName, string current)
        {
            using var form = new Form
            {
                Text = $"Açıklama — {fileName}",
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.Sizable,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                Font = new Font("Segoe UI", 9F),
                AutoScaleMode = AutoScaleMode.Dpi,
                ClientSize = new Size(520, 260),
                MinimumSize = new Size(380, 220),
                Padding = new Padding(12)
            };
            var label = new Label
            {
                Dock = DockStyle.Top,
                Height = 40,
                Text = "Parçanın / montajın ne olduğu, ne işe yaradığı. Herkes görür; Detaylar'da, tabloda ve üretim paketinde çıkar.\n" +
                       "Boş bırakırsanız açıklama silinir."
            };
            var box = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                AcceptsReturn = true,
                MaxLength = FileDescriptions.MaxLength,
                Text = FileDescriptions.Clean(current).Replace("\n", Environment.NewLine)
            };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 6, 0, 0) };
            var cancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, Size = new Size(90, 28) };
            var ok = new Button { Text = "Kaydet", DialogResult = DialogResult.OK, Size = new Size(90, 28) };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            form.Controls.Add(box);
            form.Controls.Add(label);
            form.Controls.Add(buttons);
            form.CancelButton = cancel;
            form.Shown += (_, __) => { box.Focus(); box.SelectionStart = box.TextLength; };
            return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
        }
    }

    /// <summary>"Taşı" penceresi: hedef klasör ağacı, seçilen klasöre göre her dosyanın taşınıp taşınamayacağı.</summary>
    internal sealed class MoveFilesDialog : Form
    {
        private readonly TreeView _tree;
        private readonly Label _result;
        private readonly Button _ok;
        private readonly Func<string, List<(VaultFile File, RelocationCheck Check)>> _check;

        public string? TargetFolder { get; private set; }

        public MoveFilesDialog(IReadOnlyList<VaultFile> files, IReadOnlyList<ExplorerTreeNode> folders, IReadOnlyList<string> usedBy,
            Func<string, List<(VaultFile File, RelocationCheck Check)>> check)
        {
            _check = check;
            Text = files.Count == 1 ? $"Taşı — {Path.GetFileName(files[0].RelativePath)}" : $"Taşı — {files.Count} dosya";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(560, 560);
            MinimumSize = new Size(420, 420);
            Padding = new Padding(12);

            var current = string.Join(", ", files.Select(f => FileRelocation.FolderOf(f.RelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
            var header = new Label
            {
                Dock = DockStyle.Top,
                Height = 58,
                Text = (files.Count == 1 ? Path.GetFileName(files[0].RelativePath) : $"{files.Count} dosya") +
                       $"\nŞu anki klasör: {current}\nYeni klasörü seçin:"
            };

            _tree = new TreeView { Dock = DockStyle.Fill, HideSelection = false, ItemHeight = 22 };
            TreeNode Make(ExplorerTreeNode n)
            {
                // Birden çok klasörü olan alt takımın üst düğümü tek bir klasör değil: seçilemez, yalnızca gruplar.
                var tn = new TreeNode(n.Text) { Tag = n.Folders.Count == 1 ? n.Folders[0] : null };
                if (n.Folders.Count != 1)
                    tn.ForeColor = Color.Gray;
                foreach (var c in n.Children)
                    tn.Nodes.Add(Make(c));
                return tn;
            }
            foreach (var n in folders)
                _tree.Nodes.Add(Make(n));
            // Dosyanın şu anki alt takımı açık gelsin.
            foreach (TreeNode tn in _tree.Nodes)
            {
                if (tn.Tag is string root && files.Any(f => f.RelativePath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
                    tn.Expand();
            }
            _tree.AfterSelect += (_, __) => UpdateResult();

            _result = new Label { Dock = DockStyle.Bottom, Height = 110, ForeColor = Color.FromArgb(60, 60, 60), Padding = new Padding(0, 6, 0, 0) };
            var usage = new Label
            {
                Dock = DockStyle.Bottom,
                Height = usedBy.Count > 0 ? 48 : 0,
                ForeColor = Color.FromArgb(60, 80, 110),
                Text = usedBy.Count == 0 ? string.Empty
                    : "ℹ Kullanıldığı montaj / resimler: " + string.Join(", ", usedBy.Take(5)) +
                      (usedBy.Count > 5 ? $" ve {usedBy.Count - 5} tane daha" : string.Empty) +
                      ". SOLIDWORKS eklentisi onları açarken parçayı yeni yerinde kendisi bulur (kasada bu adla tek dosya olduğu sürece)."
            };

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 6, 0, 0) };
            var cancel = new Button { Text = "İptal", DialogResult = DialogResult.Cancel, Size = new Size(90, 28) };
            _ok = new Button { Text = "📁 Taşı", Size = new Size(100, 28), Enabled = false };
            _ok.Click += (_, __) =>
            {
                TargetFolder = _tree.SelectedNode?.Tag as string;
                DialogResult = DialogResult.OK;
                Close();
            };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_ok);

            Controls.Add(_tree);
            Controls.Add(header);
            Controls.Add(usage);
            Controls.Add(_result);
            Controls.Add(buttons);
            CancelButton = cancel;
            UpdateResult();
        }

        private void UpdateResult()
        {
            if (!(_tree.SelectedNode?.Tag is string folder))
            {
                _result.Text = "Bir klasör seçin.";
                _result.ForeColor = Color.FromArgb(90, 90, 90);
                _ok.Enabled = false;
                return;
            }
            var checks = _check(folder);
            var ok = checks.Where(c => c.Check.CanMove).ToList();
            var bad = checks.Where(c => !c.Check.CanMove).ToList();
            var lines = new List<string> { $"Hedef: {folder}/" };
            if (bad.Count > 0)
                lines.AddRange(bad.Take(3).Select(b => "⛔ " + b.Check.Error));
            lines.AddRange(ok.SelectMany(c => c.Check.Warnings).Distinct().Take(3).Select(w => "⚠ " + w));
            if (ok.Count > 0 && bad.Count > 0)
                lines.Add($"{ok.Count} dosya taşınacak, {bad.Count} dosya taşınmayacak.");
            _result.Text = string.Join("\n", lines);
            _result.ForeColor = ok.Count == 0 ? Color.FromArgb(170, 30, 30) : Color.FromArgb(40, 40, 40);
            _ok.Enabled = ok.Count > 0;
        }
    }
}

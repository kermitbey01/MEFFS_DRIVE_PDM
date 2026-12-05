using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>Detaylar: açıklama satırı (tıkla → düzenle) ve montajlarda "Yapı Ağacı" sekmesi.</summary>
    internal sealed partial class FileDetailsForm
    {
        private LinkLabel _description = null!;
        private TabPage _tabStructure = null!;
        private AssemblyStructurePanel _structure = null!;
        private string? _structureLoadedKey;

        private Control CreateDescriptionLabel()
        {
            _description = new LinkLabel
            {
                Dock = DockStyle.Top,
                Height = 36,
                AutoEllipsis = true,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Padding = new Padding(0, 2, 0, 0)
            };
            HoverTips.SetStatic(_description, "Tıkla: açıklamayı düzenle (herkes görür; tabloda ve üretim paketinde de çıkar)");
            _description.LinkClicked += async (_, __) =>
            {
                var f = _file;
                if (f == null)
                    return;
                var updated = await VaultExplorerForm.EditDescriptionAsync(this, _runtime, f);
                if (updated != null && _file != null && string.Equals(_file.RelativePath, updated.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    _file = updated;
                    Render(reloadThumbnail: false);
                }
            };
            return _description;
        }

        private void UpdateDescription(VaultFile f)
        {
            var text = FileDescriptions.Clean(f.Description);
            if (text.Length == 0)
            {
                _description.Text = "✏ Açıklama ekle…";
                _description.LinkArea = new LinkArea(0, _description.Text.Length);
                _description.LinkColor = Color.FromArgb(90, 110, 150);
            }
            else
            {
                const string edit = "  ✏ düzenle";
                _description.Text = text.Replace("\n", "  ·  ") + edit;
                _description.LinkArea = new LinkArea(_description.Text.Length - edit.Length + 2, edit.Length - 2);
                _description.LinkColor = Color.FromArgb(28, 78, 140);
                _description.ForeColor = Color.FromArgb(40, 40, 40);
            }
        }

        private TabPage BuildStructureTab()
        {
            _structure = new AssemblyStructurePanel(_runtime, showOpenLarge: true);
            _structure.NodeActivated += f => ShowFile(f);
            _structure.OpenLargeButton.Click += (_, __) =>
            {
                if (_file == null)
                    return;
                var form = new AssemblyStructureForm(_runtime, _file, f => { ShowFile(f); Activate(); });
                form.Show(this);
            };
            _tabStructure = new TabPage("Yapı Ağacı") { Padding = new Padding(10, 4, 10, 4) };
            _tabStructure.Controls.Add(_structure);
            return _tabStructure;
        }

        /// <summary>Sekme yalnızca montajlarda görünür (2. sırada).</summary>
        private void UpdateStructureTab(VaultFile f)
        {
            bool isAssembly = AssemblyCheckOutPrompt.IsAssemblyPath(f.RelativePath);
            bool shown = _tabs.TabPages.Contains(_tabStructure);
            if (isAssembly && !shown)
                _tabs.TabPages.Insert(Math.Min(1, _tabs.TabPages.Count), _tabStructure);
            else if (!isAssembly && shown)
                _tabs.TabPages.Remove(_tabStructure);
        }

        private void EnsureStructureLoaded()
        {
            var f = _file;
            if (f == null || _tabs.SelectedTab != _tabStructure)
                return;
            // Montajın sürümü ya da referans dizini değişince yeniden kurulur.
            var key = $"{f.FileId}|{f.Version}|{_runtime.ReferenceIndex?.GetManifest(f.FileId)?.UpdatedUtc.Ticks}";
            if (key == _structureLoadedKey)
                return;
            _structureLoadedKey = key;
            _structure.ShowFile(f);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Önizleme panelinin altındaki kullanım listesi:
    ///   montaj/resim için "Bu montajda kullanılanlar", her dosya için "Kullanıldığı montajlar".
    /// Veri yerel referans dizininden gelir (anında, çevrimdışı da çalışır). Bir satıra çift tıklamak o dosyayı tabloda seçer.
    /// </summary>
    internal sealed class FileUsagePanel : UserControl
    {
        private readonly AgentRuntime _runtime;
        private readonly ListBox _list;
        private ReferenceIndex? _subscribedIndex;
        private VaultFile? _file;
        private string _renderedSignature = string.Empty;

        /// <summary>Kullanıcı listeden bir dosyaya çift tıkladı (kasa-göreli yol).</summary>
        public event EventHandler<string>? NavigateRequested;

        private sealed class Item
        {
            public string Text { get; set; } = string.Empty;
            public string? RelativePath { get; set; }
            public bool IsHeader { get; set; }
            public bool IsNote { get; set; }
            public override string ToString() => Text;
        }

        public FileUsagePanel(AgentRuntime runtime)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            BackColor = Color.FromArgb(248, 249, 252);

            _list = new ListBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = BackColor,
                IntegralHeight = false,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 20
            };
            _list.DrawItem += DrawListItem;
            _list.DoubleClick += (_, __) =>
            {
                if (_list.SelectedItem is Item it && !string.IsNullOrEmpty(it.RelativePath))
                    NavigateRequested?.Invoke(this, it.RelativePath!);
            };
            _list.MouseMove += (_, e) =>
            {
                int idx = _list.IndexFromPoint(e.Location);
                var text = idx >= 0 && idx < _list.Items.Count && _list.Items[idx] is Item it && !string.IsNullOrEmpty(it.RelativePath)
                    ? it.RelativePath + "\nÇift tıkla: tabloda göster"
                    : null;
                HoverTips.Request(_list, text);
            };
            _list.MouseLeave += (_, __) => HoverTips.Request(_list, null);
            _list.MouseDown += (_, __) => HoverTips.Request(_list, null);

            Controls.Add(_list);
        }

        public void ShowFor(VaultFile? file)
        {
            EnsureSubscribed();
            _file = file;
            Render();
        }

        private void EnsureSubscribed()
        {
            var index = _runtime.ReferenceIndex;
            if (ReferenceEquals(index, _subscribedIndex))
                return;
            if (_subscribedIndex != null)
                _subscribedIndex.Changed -= OnIndexChanged;
            _subscribedIndex = index;
            if (index != null)
                index.Changed += OnIndexChanged;
        }

        private void OnIndexChanged(object? sender, EventArgs e)
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(new Action(Render));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _subscribedIndex != null)
                _subscribedIndex.Changed -= OnIndexChanged;
            base.Dispose(disposing);
        }

        private void Render()
        {
            var items = BuildItems(_file);
            var signature = string.Join("\n", items.Select(i => i.Text + "|" + i.RelativePath));
            if (signature == _renderedSignature)
                return;
            _renderedSignature = signature;

            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var it in items)
                _list.Items.Add(it);
            _list.EndUpdate();
        }

        private List<Item> BuildItems(VaultFile? file)
        {
            var items = new List<Item>();
            if (file == null)
                return items;

            if (string.IsNullOrEmpty(file.FileId))
            {
                items.Add(Note("Kullanım bilgisi check-in'den sonra görünür."));
                return items;
            }
            if (_runtime.ReferenceIndex == null)
            {
                items.Add(Note("Drive bağlantısı bekleniyor…"));
                return items;
            }

            bool hasChildren = FileUsageQuery.HasChildren(file.RelativePath);
            if (hasChildren)
            {
                var children = FileUsageQuery.Children(_runtime, file);
                var title = FileUsageQuery.IsDrawing(file.RelativePath) ? "Resimde kullanılanlar" : "Bu montajda kullanılanlar";
                items.Add(Header($"{title} ({children.Count})"));
                if (children.Count == 0)
                    items.Add(Note("Liste yok: SOLIDWORKS'ten check-in yapınca oluşur."));
                items.AddRange(children.Select(Entry));
                items.Add(Note(string.Empty));
            }

            var parents = FileUsageQuery.Parents(_runtime, file);
            var need = FileUsageQuery.TotalRequired(_runtime, parents);
            if (need != null)
            {
                items.Add(Header(need.IsComplete ? $"Toplam ihtiyaç: {need.Total} adet"
                    : need.Total > 0 ? $"Toplam ihtiyaç: en az {need.Total} adet" : "Toplam ihtiyaç: bilinmiyor"));
                items.Add(Note(string.Empty));
            }
            items.Add(Header($"Kullanıldığı montajlar ({parents.Count})"));
            if (parents.Count == 0)
                items.Add(Note("Hiçbir montajda kullanılmıyor."));
            items.AddRange(parents.Select(Entry));
            return items;
        }

        private static Item Entry(UsageRef r) => new Item
        {
            Text = "   " + (r.Quantity > 1 ? $"{r.Quantity}× " : string.Empty) + r.FileName +
                   (r.File == null ? "  (kasada yok)" : $"  · Rev {r.File.Revision}"),
            RelativePath = r.File == null ? null : r.RelativePath
        };

        private static Item Header(string text) => new Item { Text = text, IsHeader = true };
        private static Item Note(string text) => new Item { Text = string.IsNullOrEmpty(text) ? string.Empty : "   " + text, IsNote = true };

        private void DrawListItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || !(_list.Items[e.Index] is Item it))
                return;

            bool selectable = !it.IsHeader && !it.IsNote;
            bool selected = selectable && (e.State & DrawItemState.Selected) != 0;
            using (var bg = new SolidBrush(selected ? Color.FromArgb(210, 225, 245) : _list.BackColor))
                e.Graphics.FillRectangle(bg, e.Bounds);

            var baseFont = e.Font ?? Font;
            using (var bold = it.IsHeader ? new Font(baseFont, FontStyle.Bold) : null)
            {
                var color = it.IsNote ? Color.FromArgb(130, 130, 130)
                    : it.IsHeader ? Color.FromArgb(30, 60, 110)
                    : Color.FromArgb(40, 40, 40);
                TextRenderer.DrawText(e.Graphics, it.Text, bold ?? baseFont, e.Bounds, color,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
    }
}

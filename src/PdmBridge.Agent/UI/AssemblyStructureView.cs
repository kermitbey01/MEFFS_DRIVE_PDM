using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Montajın yapı ağacı (flowchart): soldan sağa ana montaj → alt montajlar → parçalar. Her düğümde önizleme, ad, bu
    /// montajdaki ve ana montajdaki toplam adet, revizyon/sürüm/durum ve açıklama. Alt montajlar sağdaki −/+ ile
    /// daraltılır; çift tık o dosyanın detaylarını açar. Harita gibi: sürükleyerek kaydırılır, tekerlekle imlecin
    /// olduğu yere yakınlaştırılır.
    /// </summary>
    internal sealed class AssemblyStructureView : Control
    {
        // Mantıksal (96 dpi, %100 yakınlaştırma) ölçüler.
        private const float NodeW = 268, NodeH = 86, HGap = 56, VGap = 12, Thumb = 70, Pad = 8;

        private readonly AgentRuntime _runtime;
        private readonly ToolTip _tip = new ToolTip { InitialDelay = 400, ReshowDelay = 100, AutoPopDelay = 15000 };
        private readonly Dictionary<string, Bitmap?> _thumbs = new Dictionary<string, Bitmap?>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _thumbLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _thumbGate = new SemaphoreSlim(2);
        private readonly HashSet<string> _collapsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Placed> _placed = new List<Placed>();

        private StructureNode? _root;
        private Dictionary<string, VaultFile> _files = new Dictionary<string, VaultFile>(StringComparer.OrdinalIgnoreCase);
        private float _zoom = 1f;
        private SizeF _content;
        private Placed? _selected;
        private Placed? _hover;

        // Harita gibi kaydırma: içeriğin ekrandaki sol üst köşesi (piksel).
        private PointF _offset;
        private Point _downAt;
        private PointF _downOffset;
        private MouseButtons _downButton;
        private bool _panning;

        /// <summary>Düğüme çift tıklandı (kasadaki dosya; kasada olmayan düğümlerde tetiklenmez).</summary>
        public event Action<VaultFile>? NodeActivated;

        private sealed class Placed
        {
            public StructureNode Node = null!;
            public string Path = string.Empty; // ağaçtaki yol: aynı parça farklı alt montajlarda ayrı düğümdür
            public RectangleF Bounds;
            public Placed? Parent;
            public VaultFile? File;
            public bool HasToggle => Node.IsAssembly && Node.Children.Count > 0;
            public RectangleF Toggle => new RectangleF(Bounds.Right - 9, Bounds.Top + Bounds.Height / 2 - 9, 18, 18);
        }

        public AssemblyStructureView(AgentRuntime runtime)
        {
            _runtime = runtime;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(246, 248, 251);
            Font = new Font("Segoe UI", 9F);
        }

        private float ViewScale => _zoom * DeviceDpi / 96f;

        public StructureNode? Root => _root;

        /// <summary>Ağacı (yeniden) kurar. Daraltılmış alt montajlar ve yakınlaştırma korunur.</summary>
        public void SetStructure(StructureNode? root)
        {
            if (root == null || _root == null || !string.Equals(root.FileId, _root.FileId, StringComparison.Ordinal))
                _offset = PointF.Empty; // başka montaj: baştan göster
            _root = root;
            _files = _runtime.Db.GetAllFiles()
                .SelectMany(f => new[] { (Key: "id:" + f.FileId, f), (Key: "path:" + VaultPathResolver.Normalize(f.RelativePath), f) })
                .Where(x => x.Key != "id:")
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().f, StringComparer.OrdinalIgnoreCase);
            _selected = null;
            _hover = null;
            Relayout();
        }

        public void ExpandAll()
        {
            _collapsed.Clear();
            Relayout();
        }

        /// <summary>Yalnızca ana montajın doğrudan alt elemanları görünsün.</summary>
        public void CollapseAll()
        {
            _collapsed.Clear();
            foreach (var p in _placed.Where(p => p.Parent != null && p.HasToggle))
                _collapsed.Add(p.Path);
            Relayout();
        }

        /// <summary>Yakınlaştırır; <paramref name="anchor"/> (ekran noktası) altındaki içerik yerinde kalır.</summary>
        public void SetZoom(float zoom, Point? anchor = null)
        {
            var at = anchor ?? new Point(ClientSize.Width / 2, ClientSize.Height / 2);
            var before = ToLogical(at);
            _zoom = Math.Max(0.2f, Math.Min(3f, zoom));
            _offset = new PointF(at.X - before.X * ViewScale, at.Y - before.Y * ViewScale);
            ClampOffset();
            Invalidate();
        }

        /// <summary>%100 yakınlaştırma, ağacın başı (sol üst) görünür.</summary>
        public void ResetView()
        {
            _zoom = 1f;
            _offset = PointF.Empty;
            Invalidate();
        }

        public float Zoom => _zoom;

        public VaultFile? FileOf(StructureNode n) =>
            (!string.IsNullOrEmpty(n.FileId) && _files.TryGetValue("id:" + n.FileId, out var f)) ||
            _files.TryGetValue("path:" + VaultPathResolver.Normalize(n.RelativePath), out f)
                ? f
                : null;

        // ───────────────────────── Yerleşim ─────────────────────────

        private void Relayout()
        {
            _placed.Clear();
            if (_root == null)
            {
                _content = SizeF.Empty;
                UpdateScrollSize();
                Invalidate();
                return;
            }

            float maxRight = 0;
            float Place(StructureNode n, string path, Placed? parent, int depth, float top)
            {
                var p = new Placed { Node = n, Path = path, Parent = parent, File = FileOf(n) };
                _placed.Add(p);
                float x = 16 + depth * (NodeW + HGap);
                maxRight = Math.Max(maxRight, x + NodeW);

                bool open = n.Children.Count > 0 && !_collapsed.Contains(path);
                float height;
                if (open)
                {
                    float y = top;
                    foreach (var c in n.Children)
                        y += Place(c, path + "/" + c.Key, p, depth + 1, y) + VGap;
                    height = Math.Max(NodeH, y - VGap - top);
                }
                else
                {
                    height = NodeH;
                }
                p.Bounds = new RectangleF(x, top + (height - NodeH) / 2, NodeW, NodeH);
                return height;
            }

            float total = Place(_root, _root.Key, null, 0, 16);
            _content = new SizeF(maxRight + 24, total + 32);
            UpdateScrollSize();
            Invalidate();
        }

        private void UpdateScrollSize() => ClampOffset();

        /// <summary>Ağaç ekrandan tamamen kaçmasın: her kenarda en az bir parçası görünür kalır.</summary>
        private void ClampOffset()
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return; // henüz yerleşmedi
            float w = _content.Width * ViewScale, h = _content.Height * ViewScale;
            float keep = 80 * DeviceDpi / 96f;
            float kx = Math.Min(keep, w), ky = Math.Min(keep, h);
            _offset = new PointF(
                Math.Max(kx - w, Math.Min(ClientSize.Width - kx, _offset.X)),
                Math.Max(ky - h, Math.Min(ClientSize.Height - ky, _offset.Y)));
        }

        private PointF ToLogical(Point client) =>
            new PointF((client.X - _offset.X) / ViewScale, (client.Y - _offset.Y) / ViewScale);

        private Placed? HitTest(Point client)
        {
            var pt = ToLogical(client);
            return _placed.LastOrDefault(p => p.Bounds.Contains(pt) || (p.HasToggle && p.Toggle.Contains(pt)));
        }

        // ───────────────────────── Çizim ─────────────────────────

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.Clear(BackColor);
            if (_root == null)
                return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.TranslateTransform(_offset.X, _offset.Y);
            g.ScaleTransform(ViewScale, ViewScale);
            DrawAll(g);
        }

        private void DrawAll(Graphics g)
        {
            using var linePen = new Pen(Color.FromArgb(150, 160, 175), 1.4f);
            foreach (var p in _placed.Where(p => p.Parent != null))
                DrawConnector(g, p, linePen);
            foreach (var p in _placed)
                DrawNode(g, p);
        }

        private void DrawConnector(Graphics g, Placed p, Pen pen)
        {
            var a = p.Parent!.Bounds;
            var b = p.Bounds;
            float x1 = a.Right + (p.Parent.HasToggle ? 9 : 0), y1 = a.Top + a.Height / 2;
            float x2 = b.Left, y2 = b.Top + b.Height / 2;
            float mx = x1 + (x2 - x1) * 0.45f;
            using (var path = new GraphicsPath())
            {
                path.AddLine(x1, y1, mx, y1);
                path.AddLine(mx, y1, mx, y2);
                path.AddLine(mx, y2, x2, y2);
                g.DrawPath(pen, path);
            }

            // Adet rozeti çizginin üzerinde (bu montajda doğrudan kaç adet).
            var qty = p.Node.QuantityInParent > 0 ? "×" + p.Node.QuantityInParent : "×?";
            using var f = new Font(Font.FontFamily, 8.5f, FontStyle.Bold);
            var size = g.MeasureString(qty, f);
            var r = new RectangleF(x2 - size.Width - 10, y2 - size.Height / 2 - 1, size.Width + 6, size.Height + 2);
            using (var back = new SolidBrush(p.Node.QuantityInParent > 0 ? Color.FromArgb(28, 78, 140) : Color.FromArgb(150, 150, 150)))
                FillRound(g, back, r, 6);
            g.DrawString(qty, f, Brushes.White, r.X + 3, r.Y + 1);
        }

        private void DrawNode(Graphics g, Placed p)
        {
            var n = p.Node;
            var f = p.File;
            var r = p.Bounds;
            bool isRoot = p.Parent == null;
            bool outdated = f != null && n.RecordedVersion > 0 && f.Version > n.RecordedVersion;

            // Kutu: durum rengine göre zemin; montajlarda üstte renkli şerit.
            Color back = f == null ? Color.FromArgb(238, 238, 238)
                : f.State == WorkflowState.Onaylandi ? Color.FromArgb(232, 242, 255)
                : f.State == WorkflowState.Kontrolde ? Color.FromArgb(255, 248, 220)
                : f.State == WorkflowState.Iptal ? Color.FromArgb(240, 232, 232)
                : Color.White;
            Color border = outdated ? Color.FromArgb(230, 130, 30)
                : p == _selected ? Color.FromArgb(28, 78, 140)
                : p == _hover ? Color.FromArgb(110, 140, 190)
                : Color.FromArgb(190, 196, 206);
            float borderW = outdated || p == _selected ? 2.2f : 1.2f;

            using (var shadow = new SolidBrush(Color.FromArgb(28, 0, 0, 0)))
                FillRound(g, shadow, new RectangleF(r.X + 2, r.Y + 3, r.Width, r.Height), 8);
            using (var bb = new SolidBrush(back))
                FillRound(g, bb, r, 8);
            if (n.IsAssembly)
            {
                using var strip = new SolidBrush(isRoot ? Color.FromArgb(28, 78, 140) : Color.FromArgb(90, 130, 190));
                g.FillRectangle(strip, r.X + 1, r.Y + 6, 4, r.Height - 12);
            }
            using (var pen = new Pen(border, borderW))
            {
                if (f == null)
                    pen.DashStyle = DashStyle.Dash;
                DrawRound(g, pen, r, 8);
            }

            // Önizleme.
            var thumbRect = new RectangleF(r.X + Pad + 2, r.Y + (r.Height - Thumb) / 2, Thumb, Thumb);
            g.FillRectangle(Brushes.White, thumbRect);
            using (var tp = new Pen(Color.FromArgb(225, 228, 233)))
                g.DrawRectangle(tp, thumbRect.X, thumbRect.Y, thumbRect.Width, thumbRect.Height);
            var img = GetThumb(n);
            if (img != null)
            {
                float s = Math.Min((Thumb - 4) / img.Width, (Thumb - 4) / img.Height);
                float iw = img.Width * s, ih = img.Height * s;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, thumbRect.X + (Thumb - iw) / 2, thumbRect.Y + (Thumb - ih) / 2, iw, ih);
            }
            else
            {
                using var mf = new Font(Font.FontFamily, 7f);
                var kind = n.IsAssembly ? "MONTAJ" : "PARÇA";
                var ks = g.MeasureString(kind, mf);
                g.DrawString(kind, mf, Brushes.Gray, thumbRect.X + (Thumb - ks.Width) / 2, thumbRect.Y + (Thumb - ks.Height) / 2);
            }

            // Yazılar.
            float tx = thumbRect.Right + 8, tw = r.Right - tx - (p.HasToggle ? 14 : 8), ty = r.Y + 6;
            var name = Path.GetFileNameWithoutExtension(n.RelativePath);
            using var nameFont = new Font(Font.FontFamily, 9.5f, FontStyle.Bold);
            using var small = new Font(Font.FontFamily, 8f);
            using var smallBold = new Font(Font.FontFamily, 8f, FontStyle.Bold);
            using var descFont = new Font(Font.FontFamily, 8f, FontStyle.Italic);
            var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };

            g.DrawString(name, nameFont, Brushes.Black, new RectangleF(tx, ty, tw, 18), fmt);
            ty += 18;

            string qtyLine;
            if (isRoot)
            {
                qtyLine = SummaryLine();
            }
            else
            {
                var inParent = n.QuantityInParent > 0 ? n.QuantityInParent + " adet" : "adet ?";
                qtyLine = n.TotalInRoot > 0 && n.TotalInRoot != n.QuantityInParent
                    ? $"{inParent} · toplam {n.TotalInRoot}"
                    : inParent;
            }
            using (var qb = new SolidBrush(Color.FromArgb(28, 78, 140)))
                g.DrawString(qtyLine, smallBold, qb, new RectangleF(tx, ty, tw, 15), fmt);
            ty += 15;

            string stateLine;
            Color stateColor = Color.FromArgb(70, 75, 85);
            if (f == null)
            {
                stateLine = "Kasada yok";
                stateColor = Color.Gray;
            }
            else
            {
                stateLine = outdated
                    ? $"Rev {f.Revision} · v{n.RecordedVersion} → v{f.Version} · güncellenmeli"
                    : $"Rev {f.Revision} · v{f.Version} · {f.State.ToDisplayText()}";
                if (f.IsLocked)
                    stateLine += " · 🔒 " + f.LockOwnerDisplayName;
                if (outdated)
                    stateColor = Color.FromArgb(180, 90, 0);
            }
            using (var sb = new SolidBrush(stateColor))
                g.DrawString(stateLine, small, sb, new RectangleF(tx, ty, tw, 15), fmt);
            ty += 15;

            string? extra = n.Cycle ? "↻ döngü: bu montaj üst seviyede zaten var"
                : n.MissingList ? "İçeriği bilinmiyor (SOLIDWORKS'ten check-in yapılınca dolar)"
                : !string.IsNullOrEmpty(f?.Description) ? FileDescriptions.OneLine(f!.Description)
                : null;
            if (extra != null)
            {
                using var eb = new SolidBrush(n.MissingList || n.Cycle ? Color.FromArgb(160, 90, 0) : Color.FromArgb(95, 100, 110));
                g.DrawString(extra, descFont, eb, new RectangleF(tx, ty, tw, 15), fmt);
            }

            // Daralt / aç düğmesi.
            if (p.HasToggle)
            {
                var t = p.Toggle;
                bool collapsed = _collapsed.Contains(p.Path);
                g.FillEllipse(Brushes.White, t);
                using (var tp = new Pen(Color.FromArgb(120, 130, 150), 1.2f))
                {
                    g.DrawEllipse(tp, t);
                    g.DrawLine(tp, t.X + 5, t.Y + t.Height / 2, t.Right - 5, t.Y + t.Height / 2);
                    if (collapsed)
                        g.DrawLine(tp, t.X + t.Width / 2, t.Y + 5, t.X + t.Width / 2, t.Bottom - 5);
                }
                if (collapsed)
                {
                    using var cf = new Font(Font.FontFamily, 7.5f);
                    var hidden = $"{n.Children.Count} alt eleman";
                    g.DrawString(hidden, cf, Brushes.Gray, t.Right + 4, t.Y + 2);
                }
            }
        }

        private string SummaryLine()
        {
            if (_root == null)
                return string.Empty;
            var parts = _root.SelfAndDescendants().Skip(1).Where(x => !x.IsAssembly)
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(gr => gr.First())
                .ToList();
            var subs = _root.SelfAndDescendants().Skip(1).Where(x => x.IsAssembly)
                .Select(x => x.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            bool known = parts.All(x => x.TotalInRoot > 0);
            var total = known ? parts.Sum(x => x.TotalInRoot).ToString() : "?";
            return $"{parts.Count} çeşit parça · {total} adet" + (subs > 0 ? $" · {subs} alt montaj" : string.Empty);
        }

        private static void FillRound(Graphics g, Brush b, RectangleF r, float rad)
        {
            using var path = Round(r, rad);
            g.FillPath(b, path);
        }

        private static void DrawRound(Graphics g, Pen p, RectangleF r, float rad)
        {
            using var path = Round(r, rad);
            g.DrawPath(p, path);
        }

        private static GraphicsPath Round(RectangleF r, float rad)
        {
            var path = new GraphicsPath();
            float d = rad * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ───────────────────────── Önizlemeler ─────────────────────────

        private Bitmap? GetThumb(StructureNode n)
        {
            var full = LocalPath(n);
            if (full == null)
                return null;
            if (_thumbs.TryGetValue(full, out var bmp))
                return bmp;
            if (_thumbLoading.Add(full))
                _ = LoadThumbAsync(full);
            return null;
        }

        private string? LocalPath(StructureNode n)
        {
            var rel = FileOf(n)?.RelativePath ?? n.RelativePath;
            if (string.IsNullOrEmpty(rel))
                return null;
            var full = Path.Combine(_runtime.ClientSettings.LocalVaultPath, rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? full : null;
        }

        private async Task LoadThumbAsync(string full)
        {
            Bitmap? result = null;
            await _thumbGate.WaitAsync();
            try
            {
                var raw = await ShellThumbnail.GetAsync(full, 160);
                if (raw != null)
                {
                    result = await Task.Run(() =>
                    {
                        using (raw)
                        using (var trimmed = ShellThumbnail.TrimWhite(raw, 4))
                            return ShellThumbnail.Shrink(trimmed, 140);
                    });
                }
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Yapı ağacı önizlemesi alınamadı ({full}): {ex.Message}");
            }
            finally
            {
                _thumbGate.Release();
            }
            if (IsDisposed)
            {
                result?.Dispose();
                return;
            }
            _thumbs[full] = result;
            _thumbLoading.Remove(full);
            Invalidate();
        }

        // ───────────────────────── Fare / klavye ─────────────────────────

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            _downAt = e.Location;
            _downOffset = _offset;
            _downButton = e.Button;
            _panning = false;
            if (e.Button == MouseButtons.Left)
            {
                var hit = HitTest(e.Location);
                if (hit == null || !(hit.HasToggle && hit.Toggle.Contains(ToLogical(e.Location))))
                {
                    _selected = hit;
                    Invalidate();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool wasPanning = _panning;
            _panning = false;
            _downButton = MouseButtons.None;
            Cursor = Cursors.Default;
            if (wasPanning || e.Button != MouseButtons.Left)
                return;
            // Sürüklenmeden bırakıldıysa tık: −/+ düğmesi alt montajı açar / daraltır.
            var hit = HitTest(e.Location);
            if (hit != null && hit.HasToggle && hit.Toggle.Contains(ToLogical(e.Location)))
            {
                if (!_collapsed.Remove(hit.Path))
                    _collapsed.Add(hit.Path);
                Relayout();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            var hit = HitTest(e.Location);
            if (hit?.File != null && !(hit.HasToggle && hit.Toggle.Contains(ToLogical(e.Location))))
                NodeActivated?.Invoke(hit.File);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_downButton != MouseButtons.None && (e.Button & (MouseButtons.Left | MouseButtons.Middle | MouseButtons.Right)) != 0)
            {
                int dx = e.X - _downAt.X, dy = e.Y - _downAt.Y;
                if (!_panning && (Math.Abs(dx) > SystemInformation.DragSize.Width || Math.Abs(dy) > SystemInformation.DragSize.Height))
                {
                    _panning = true;
                    Cursor = Cursors.SizeAll;
                    _tip.SetToolTip(this, null);
                }
                if (_panning)
                {
                    _offset = new PointF(_downOffset.X + dx, _downOffset.Y + dy);
                    ClampOffset();
                    Invalidate();
                    return;
                }
            }
            var hit = HitTest(e.Location);
            if (hit == _hover)
                return;
            _hover = hit;
            Invalidate();
            if (hit == null)
            {
                _tip.SetToolTip(this, null);
                return;
            }
            var lines = new List<string> { hit.Node.RelativePath };
            if (!string.IsNullOrEmpty(hit.File?.Description))
                lines.Add(FileDescriptions.Clean(hit.File!.Description));
            if (hit.Parent != null)
                lines.Add($"Bu montajda: {(hit.Node.QuantityInParent > 0 ? hit.Node.QuantityInParent.ToString() : "bilinmiyor")} adet" +
                          (hit.Node.TotalInRoot > 0 ? $" · ana montajda toplam {hit.Node.TotalInRoot}" : string.Empty));
            lines.Add("Çift tık: detaylar");
            _tip.SetToolTip(this, string.Join("\n", lines));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != null)
            {
                _hover = null;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            // Harita gibi: tekerlek imlecin olduğu yere yakınlaştırır / uzaklaştırır.
            var steps = e.Delta / 120f;
            SetZoom(_zoom * (float)Math.Pow(1.15, steps), e.Location);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ClampOffset();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            UpdateScrollSize();
        }

        /// <summary>Ağacın tamamını (görünen haliyle) PNG olarak kaydeder.</summary>
        public void SaveImage(string path)
        {
            const float scale = 2f; // baskı/paylaşım için 2x
            int w = (int)Math.Ceiling(_content.Width * scale), h = (int)Math.Ceiling(_content.Height * scale);
            if (w <= 0 || h <= 0)
                return;
            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(BackColor);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.ScaleTransform(scale, scale);
                var sel = _selected;
                var hov = _hover;
                _selected = _hover = null;
                try { DrawAll(g); }
                finally { _selected = sel; _hover = hov; }
            }
            bmp.Save(path, ImageFormat.Png);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var b in _thumbs.Values)
                    b?.Dispose();
                _thumbs.Clear();
                _tip.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Yapı ağacı paneli: üstte araç çubuğu (aç/daralt, yakınlaştır, PNG), altında ağaç.</summary>
    internal sealed class AssemblyStructurePanel : Panel
    {
        private readonly AgentRuntime _runtime;
        private readonly AssemblyStructureView _view;
        private readonly Label _status;
        private VaultFile? _file;

        public event Action<VaultFile>? NodeActivated
        {
            add => _view.NodeActivated += value;
            remove => _view.NodeActivated -= value;
        }

        /// <summary>"Büyük pencerede aç" düğmesi (Detaylar sekmesinde gösterilir).</summary>
        public Button OpenLargeButton { get; }

        public AssemblyStructurePanel(AgentRuntime runtime, bool showOpenLarge)
        {
            _runtime = runtime;
            Dock = DockStyle.Fill;
            _view = new AssemblyStructureView(runtime) { Dock = DockStyle.Fill };

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
            Button B(string text, EventHandler click)
            {
                var b = new Button { Text = text, AutoSize = true, Height = 26, Margin = new Padding(0, 0, 6, 0) };
                b.Click += click;
                bar.Controls.Add(b);
                return b;
            }
            B("⊞ Tümünü aç", (_, __) => _view.ExpandAll());
            B("⊟ Daralt", (_, __) => _view.CollapseAll());
            B("%100", (_, __) => _view.ResetView());
            B("🖼 PNG kaydet…", (_, __) => SavePng());
            OpenLargeButton = B("⛶ Büyük pencerede aç", (_, __) => { });
            OpenLargeButton.Visible = showOpenLarge;
            _status = new Label { AutoSize = true, Margin = new Padding(8, 6, 0, 0), ForeColor = Color.FromArgb(90, 90, 90) };
            bar.Controls.Add(_status);

            var legend = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                ForeColor = Color.FromArgb(100, 100, 100),
                Text = "Çizgideki ×n: o montajda doğrudan adet · \"toplam\": ana montajdaki toplam · turuncu çerçeve: parça montajdan sonra " +
                       "değişti · kesikli: kasada yok · sürükle: kaydır · tekerlek: yakınlaştır · çift tık: detaylar"
            };

            Controls.Add(_view);
            Controls.Add(legend);
            Controls.Add(bar);
        }

        public void ShowFile(VaultFile f)
        {
            _file = f;
            Reload();
        }

        public void Reload()
        {
            var f = _file;
            if (f == null)
                return;
            var index = _runtime.ReferenceIndex;
            if (index == null || string.IsNullOrEmpty(f.FileId))
            {
                _view.SetStructure(null);
                _status.Text = string.IsNullOrEmpty(f.FileId) ? "Montaj henüz kasaya yüklenmemiş." : "Referans listesi henüz yüklenmedi.";
                return;
            }
            var root = AssemblyStructure.Build(f.FileId, f.RelativePath, id => index.GetManifest(id));
            _view.SetStructure(root);
            _status.Text = root.MissingList
                ? "Bu montajın parça listesi yok: montajı SOLIDWORKS'ten check-in yapınca oluşur."
                : root.SelfAndDescendants().Any(n => n.QuantityInParent == 0 && n != root)
                    ? "Bazı adetler bilinmiyor (montaj SOLIDWORKS'te açıkken check-in yapınca dolar)."
                    : string.Empty;
        }

        private void SavePng()
        {
            if (_view.Root == null || _file == null)
                return;
            using var dlg = new SaveFileDialog
            {
                Filter = "PNG resmi (*.png)|*.png",
                FileName = Path.GetFileNameWithoutExtension(_file.RelativePath) + "_yapi.png"
            };
            if (dlg.ShowDialog(FindForm()) != DialogResult.OK)
                return;
            try
            {
                _view.SaveImage(dlg.FileName);
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Yapı ağacı resmi kaydedilemedi.", ex);
                MessageBox.Show(FindForm(), "Kaydedilemedi:\n" + ex.Message, "Yapı ağacı", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>Yapı ağacının büyük penceresi (Gezgin sağ tık ya da Detaylar → Büyük pencerede aç).</summary>
    internal sealed class AssemblyStructureForm : Form
    {
        private readonly AssemblyStructurePanel _panel;

        public AssemblyStructureForm(AgentRuntime runtime, VaultFile f, Action<VaultFile> openDetails)
        {
            Text = $"Yapı Ağacı — {Path.GetFileName(f.RelativePath)}";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1280, 800);
            MinimumSize = new Size(640, 400);
            Font = new Font("Segoe UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Padding = new Padding(8, 4, 8, 4);
            _panel = new AssemblyStructurePanel(runtime, showOpenLarge: false);
            _panel.NodeActivated += openDetails;
            Controls.Add(_panel);
            _panel.ShowFile(f);
            KeyPreview = true;
            KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        }
    }
}

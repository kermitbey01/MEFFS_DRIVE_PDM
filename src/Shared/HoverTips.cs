using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PdmBridge.Shared.UI
{
    /// <summary>
    /// Uygulamanın tek ipucu (tooltip) sistemi.
    ///
    /// WinForms'un kendi ipuçları (DataGridView hücre ipucu, Label.AutoEllipsis, ToolStrip öğe ipucu) "her zaman üstte"
    /// açılır ve fare başka pencereye geçtiğinde ya da pencere arkaya düştüğünde gizlenmeyebilir: ipucu kutusu başka
    /// uygulamaların üzerinde asılı kalır. Bu sınıf yerleşik ipuçlarını kapatır ve yerine kendi kutusunu gösterir;
    /// kutu açıkken her 150 ms'de fare hâlâ sahibinin üzerinde mi ve ön plandaki pencere bizim mi diye bakar, değilse kapatır.
    ///
    /// Kullanım: formun/kontrolün kurucusunda <c>HoverTips.Install(this)</c>. Tablolar, araç çubukları ve
    /// <see cref="EllipsisLabel"/>'lar otomatik bağlanır; diğer kontroller için <see cref="SetStatic"/> ya da
    /// <see cref="Request"/> kullanılır.
    /// </summary>
    internal sealed class HoverTips : IDisposable
    {
        private static readonly ConditionalWeakTable<Control, HoverTips> s_byRoot = new ConditionalWeakTable<Control, HoverTips>();

        private readonly Control _root;
        private readonly ToolTip _tip;
        private readonly Timer _showTimer;
        private readonly Timer _watchTimer;
        private readonly HashSet<Control> _attached = new HashSet<Control>();
        private Control? _pendingOwner;
        private string? _pendingText;
        private Control? _shownOwner;
        private string? _shownText;
        private bool _disposed;

        private HoverTips(Control root)
        {
            _root = root;
            // ShowAlways: SOLIDWORKS içindeki görev panelinde "aktif form" yok; gizlemeyi izleme zamanlayıcısı garanti ediyor.
            _tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
            _showTimer = new Timer { Interval = 550 };
            _showTimer.Tick += (_, __) => ShowPending();
            _watchTimer = new Timer { Interval = 150 };
            _watchTimer.Tick += (_, __) => { if (!StillValid(_shownOwner)) HideNow(); };

            if (root is Form form)
            {
                form.Deactivate += (_, __) => HideNow();
                form.Move += (_, __) => HideNow();
                form.FormClosed += (_, __) => Dispose();
            }
            root.VisibleChanged += (_, __) => { if (!root.Visible) HideNow(); };
            root.Disposed += (_, __) => Dispose();
            root.ControlAdded += (_, e) => AttachTree(e.Control);
            if (root.IsHandleCreated)
                AttachTree(root);
            else
                root.HandleCreated += (_, __) => AttachTree(root);
        }

        /// <summary>Bir form ya da üst düzey kontrol için ipucu sistemini kurar (ikinci çağrı aynı örneği döndürür).</summary>
        public static HoverTips Install(Control root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            return s_byRoot.GetValue(root, r => new HoverTips(r));
        }

        /// <summary>Sahibinin üzerinde bekleyince gösterilecek metin; null/boş: ipucunu kapat.</summary>
        public static void Request(Control owner, string? text)
        {
            var root = FindRoot(owner);
            if (root != null)
                Install(root).RequestCore(owner, text);
        }

        /// <summary>Kontrole sabit bir ipucu bağlar (ToolTip.SetToolTip yerine).</summary>
        public static void SetStatic(Control control, string text)
        {
            control.MouseEnter += (_, __) => Request(control, text);
            control.MouseMove += (_, __) => Request(control, text);
            control.MouseLeave += (_, __) => Request(control, null);
            control.MouseDown += (_, __) => Request(control, null);
        }

        private static Control? FindRoot(Control? c)
        {
            Control? last = null;
            while (c != null)
            {
                if (s_byRoot.TryGetValue(c, out _))
                    return c;
                last = c;
                c = c.Parent;
            }
            return last;
        }

        private void AttachTree(Control? c)
        {
            if (c == null || _disposed)
                return;
            AttachOne(c);
            c.ControlAdded -= OnChildAdded;
            c.ControlAdded += OnChildAdded;
            foreach (Control child in c.Controls)
                AttachTree(child);
        }

        private void OnChildAdded(object? sender, ControlEventArgs e) => AttachTree(e.Control);

        private void AttachOne(Control c)
        {
            if (!_attached.Add(c))
                return;

            if (c is DataGridView grid)
                AttachGrid(grid);
            else if (c is ToolStrip strip)
                AttachToolStrip(strip);
            else if (c is EllipsisLabel label)
                AttachLabel(label);

            c.Disposed += (_, __) => _attached.Remove(c);
        }

        private void AttachGrid(DataGridView grid)
        {
            grid.ShowCellToolTips = false;
            grid.CellMouseEnter += (_, e) => RequestCore(grid, GridCellTip(grid, e.RowIndex, e.ColumnIndex));
            grid.CellMouseLeave += (_, __) => RequestCore(grid, null);
            grid.MouseLeave += (_, __) => RequestCore(grid, null);
            grid.MouseDown += (_, __) => RequestCore(grid, null);
            grid.Scroll += (_, __) => RequestCore(grid, null);
        }

        /// <summary>Hücre için ipucu: açık ToolTipText varsa o, yoksa sadece hücreye sığmayan metnin tamamı.</summary>
        private static string? GridCellTip(DataGridView grid, int row, int col)
        {
            if (row == -1 && col >= 0 && col < grid.ColumnCount)
            {
                var headerTip = grid.Columns[col].HeaderCell.ToolTipText;
                return string.IsNullOrEmpty(headerTip) ? null : headerTip;
            }
            if (row < 0 || col < 0 || row >= grid.RowCount || col >= grid.ColumnCount)
                return null;
            var cell = grid.Rows[row].Cells[col];
            if (!string.IsNullOrEmpty(cell.ToolTipText))
                return cell.ToolTipText;
            if (!(cell.FormattedValue is string text) || string.IsNullOrEmpty(text))
                return null;

            var rect = grid.GetCellDisplayRectangle(col, row, false);
            var style = cell.InheritedStyle;
            var font = style.Font ?? grid.Font;
            int available = rect.Width - style.Padding.Horizontal - 6;
            var needed = TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
            return needed.Width > available ? text : null;
        }

        private void AttachToolStrip(ToolStrip strip)
        {
            strip.ShowItemToolTips = false;
            strip.MouseMove += (_, e) =>
            {
                var item = strip.GetItemAt(e.Location);
                var text = item?.ToolTipText;
                // AutoToolTip açıkken ToolTipText düğme yazısının aynısını döndürür; onu tekrar göstermeye gerek yok.
                RequestCore(strip, item != null && !string.IsNullOrEmpty(text) && text != item.Text ? text : null);
            };
            strip.MouseLeave += (_, __) => RequestCore(strip, null);
            strip.MouseDown += (_, __) => RequestCore(strip, null);
        }

        private void AttachLabel(EllipsisLabel label)
        {
            label.MouseEnter += (_, __) => RequestCore(label, label.IsTruncated ? label.Text : null);
            label.MouseMove += (_, __) => RequestCore(label, label.IsTruncated ? label.Text : null);
            label.MouseLeave += (_, __) => RequestCore(label, null);
        }

        private void RequestCore(Control owner, string? text)
        {
            if (_disposed)
                return;

            if (string.IsNullOrEmpty(text))
            {
                if (_pendingOwner == owner || _shownOwner == owner)
                    HideNow();
                return;
            }

            if (_shownOwner == owner && _shownText == text)
                return; // aynı ipucu zaten açık
            if (_pendingOwner == owner && _pendingText == text && _showTimer.Enabled)
                return; // aynı ipucu zaten bekliyor

            HideNow();
            _pendingOwner = owner;
            _pendingText = text;
            _showTimer.Start();
        }

        private void ShowPending()
        {
            _showTimer.Stop();
            var owner = _pendingOwner;
            var text = _pendingText;
            _pendingOwner = null;
            _pendingText = null;
            if (owner == null || string.IsNullOrEmpty(text) || !StillValid(owner))
                return;

            var pt = owner.PointToClient(Cursor.Position);
            _tip.Show(text, owner, pt.X + 14, pt.Y + 22, 10000);
            _shownOwner = owner;
            _shownText = text;
            _watchTimer.Start();
        }

        public void HideNow()
        {
            _showTimer.Stop();
            _watchTimer.Stop();
            _pendingOwner = null;
            _pendingText = null;
            var shown = _shownOwner;
            _shownOwner = null;
            _shownText = null;
            if (shown != null && !shown.IsDisposed)
            {
                try { _tip.Hide(shown); } catch (Exception) { /* kapanırken olabilir */ }
            }
        }

        /// <summary>İpucu açık kalabilir mi: sahibi görünür, fare onun üzerinde ve ön plandaki pencere bu süreçte.</summary>
        private static bool StillValid(Control? owner)
        {
            if (owner == null || owner.IsDisposed || !owner.Visible || !owner.IsHandleCreated)
                return false;
            if (!owner.RectangleToScreen(owner.ClientRectangle).Contains(Cursor.Position))
                return false;
            return ForegroundIsThisProcess();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private static readonly uint s_pid = (uint)Process.GetCurrentProcess().Id;

        private static bool ForegroundIsThisProcess()
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return false;
            GetWindowThreadProcessId(hwnd, out var pid);
            return pid == s_pid;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            HideNow();
            _disposed = true;
            _showTimer.Dispose();
            _watchTimer.Dispose();
            _tip.Dispose();
            s_byRoot.Remove(_root);
        }
    }

    /// <summary>
    /// Sığmayan metni "…" ile kısaltan etiket (Label.AutoEllipsis yerine). Yerleşik AutoEllipsis ipucu asılı kalabildiği
    /// için onu kullanmaz; tam metin <see cref="HoverTips"/> ile gösterilir.
    /// </summary>
    internal sealed class EllipsisLabel : Label
    {
        public EllipsisLabel()
        {
            AutoEllipsis = false;
            AutoSize = false;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        private TextFormatFlags Flags
        {
            get
            {
                var f = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.WordBreak;
                switch (TextAlign)
                {
                    case ContentAlignment.MiddleLeft: f |= TextFormatFlags.VerticalCenter | TextFormatFlags.Left; break;
                    case ContentAlignment.MiddleCenter: f |= TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter; break;
                    case ContentAlignment.MiddleRight: f |= TextFormatFlags.VerticalCenter | TextFormatFlags.Right; break;
                    case ContentAlignment.TopCenter: f |= TextFormatFlags.HorizontalCenter; break;
                    case ContentAlignment.TopRight: f |= TextFormatFlags.Right; break;
                    case ContentAlignment.BottomLeft: f |= TextFormatFlags.Bottom; break;
                    case ContentAlignment.BottomCenter: f |= TextFormatFlags.Bottom | TextFormatFlags.HorizontalCenter; break;
                    case ContentAlignment.BottomRight: f |= TextFormatFlags.Bottom | TextFormatFlags.Right; break;
                }
                return f;
            }
        }

        private Rectangle TextBounds =>
            new Rectangle(Padding.Left, Padding.Top,
                Math.Max(0, ClientSize.Width - Padding.Horizontal),
                Math.Max(0, ClientSize.Height - Padding.Vertical));

        /// <summary>Metin kutuya sığmıyor mu (ipucu yalnızca o zaman gösterilir).</summary>
        public bool IsTruncated
        {
            get
            {
                if (string.IsNullOrEmpty(Text))
                    return false;
                var bounds = TextBounds;
                var flags = Flags & ~TextFormatFlags.EndEllipsis;
                var needed = TextRenderer.MeasureText(Text, Font, new Size(bounds.Width, int.MaxValue), flags);
                bool tooTall = needed.Height > bounds.Height;
                // Tek kelimelik (boşluksuz) uzun satırlar WordBreak ile de taşar; genişliği ayrıca ölç.
                bool tooWide = false;
                foreach (var line in Text.Split('\n'))
                {
                    var w = TextRenderer.MeasureText(line, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Width;
                    if (w > bounds.Width && line.IndexOf(' ') < 0) { tooWide = true; break; }
                }
                return tooTall || tooWide;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var bg = new SolidBrush(BackColor))
                e.Graphics.FillRectangle(bg, ClientRectangle);
            TextRenderer.DrawText(e.Graphics, Text, Font, TextBounds, Enabled ? ForeColor : SystemColors.GrayText, Flags);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }
    }
}

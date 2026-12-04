using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using PdmBridge.Core.Notifications;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Kasa Gezgini'nin sağ altında sarı bildirim kutuları. Kutu, kullanıcı ✕'e basana kadar kalır; kutuya tıklamak ilgili
    /// dosyaya / pencereye götürür. En yeni en altta; en fazla <see cref="MaxVisible"/> kutu görünür.
    /// </summary>
    internal sealed class NotificationStack : Panel
    {
        private const int MaxVisible = 5;
        private readonly NotificationCenter _center;
        private readonly Action<AppNotification> _open;
        private readonly Func<int, int> _px;

        private static readonly Color Back = Color.FromArgb(255, 244, 180);
        private static readonly Color Border = Color.FromArgb(222, 190, 80);

        /// <summary>Boyutu değişti; form yerini yeniden hesaplasın.</summary>
        public event EventHandler? Relayout;

        public NotificationStack(NotificationCenter center, Action<AppNotification> open, Func<int, int> logicalToDevice)
        {
            _center = center;
            _open = open;
            _px = logicalToDevice;
            BackColor = Color.Transparent;
            Visible = false;
        }

        public void Rebuild()
        {
            SuspendLayout();
            foreach (Control c in Controls)
                c.Dispose();
            Controls.Clear();

            var items = _center.Items; // en yeni önce
            int width = _px(340), gap = _px(6), y = 0;
            var visible = items.Take(MaxVisible).Reverse().ToList(); // en yeni en altta

            if (items.Count > 1)
            {
                var header = HeaderCard(items.Count, width);
                header.Location = new Point(0, y);
                Controls.Add(header);
                y += header.Height + gap;
            }
            foreach (var n in visible)
            {
                var card = Card(n, width);
                card.Location = new Point(0, y);
                Controls.Add(card);
                y += card.Height + gap;
            }

            Size = new Size(width, Math.Max(0, y - gap));
            Visible = items.Count > 0;
            ResumeLayout();
            Relayout?.Invoke(this, EventArgs.Empty);
        }

        private Control HeaderCard(int count, int width)
        {
            var panel = new Panel { Width = width, Height = _px(26), BackColor = Color.FromArgb(250, 236, 160) };
            panel.Paint += PaintBorder;
            var label = new Label
            {
                AutoSize = false,
                Location = new Point(_px(8), 0),
                Size = new Size(width - _px(110), _px(26)),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(90, 70, 0),
                BackColor = Color.Transparent,
                Text = count > MaxVisible ? $"Bildirimler ({count}, son {MaxVisible} gösteriliyor)" : $"Bildirimler ({count})"
            };
            var all = new LinkLabel
            {
                AutoSize = false,
                Location = new Point(width - _px(100), 0),
                Size = new Size(_px(92), _px(26)),
                TextAlign = ContentAlignment.MiddleRight,
                Text = "Tümünü kapat",
                LinkColor = Color.FromArgb(120, 80, 0),
                BackColor = Color.Transparent
            };
            all.LinkClicked += (_, __) => _center.DismissAll();
            panel.Controls.Add(label);
            panel.Controls.Add(all);
            return panel;
        }

        private Control Card(AppNotification n, int width)
        {
            int pad = _px(9), closeW = _px(26);
            var textFont = new Font("Segoe UI", 9F);
            var textWidth = width - pad * 2 - closeW;
            var textSize = TextRenderer.MeasureText(n.Text, textFont, new Size(textWidth, int.MaxValue), TextFormatFlags.WordBreak);

            var panel = new Panel
            {
                Width = width,
                Height = pad + _px(20) + textSize.Height + pad,
                BackColor = Back,
                Cursor = Cursors.Hand
            };
            panel.Paint += PaintBorder;

            var title = new Label
            {
                AutoSize = false,
                Location = new Point(pad, pad - _px(2)),
                Size = new Size(textWidth - _px(60), _px(20)),
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(70, 55, 0),
                BackColor = Color.Transparent,
                Text = n.Title
            };
            var time = new Label
            {
                AutoSize = false,
                Location = new Point(pad + textWidth - _px(60), pad - _px(2)),
                Size = new Size(_px(60), _px(20)),
                TextAlign = ContentAlignment.TopRight,
                Font = new Font("Segoe UI", 7.5F),
                ForeColor = Color.FromArgb(130, 110, 50),
                BackColor = Color.Transparent,
                Text = When(n.CreatedUtc)
            };
            var text = new Label
            {
                AutoSize = false,
                Location = new Point(pad, pad + _px(20)),
                Size = new Size(textWidth, textSize.Height),
                Font = textFont,
                ForeColor = Color.FromArgb(50, 45, 20),
                BackColor = Color.Transparent,
                Text = n.Text
            };
            var close = new Label
            {
                AutoSize = false,
                Location = new Point(width - closeW - _px(4), _px(4)),
                Size = new Size(closeW, closeW),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(120, 95, 20),
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand,
                Text = "✕"
            };
            close.MouseEnter += (_, __) => close.ForeColor = Color.FromArgb(180, 40, 20);
            close.MouseLeave += (_, __) => close.ForeColor = Color.FromArgb(120, 95, 20);
            close.Click += (_, __) => _center.Dismiss(n.Id);

            EventHandler open = (_, __) => _open(n);
            panel.Click += open;
            title.Click += open;
            text.Click += open;
            time.Click += open;

            panel.Controls.Add(title);
            panel.Controls.Add(time);
            panel.Controls.Add(text);
            panel.Controls.Add(close);
            close.BringToFront();
            return panel;
        }

        private static void PaintBorder(object? sender, PaintEventArgs e)
        {
            if (!(sender is Control c))
                return;
            using (var pen = new Pen(Border))
                e.Graphics.DrawRectangle(pen, 0, 0, c.Width - 1, c.Height - 1);
        }

        private static string When(DateTime utc)
        {
            var local = utc.ToLocalTime();
            var age = DateTime.Now - local;
            if (age.TotalMinutes < 1)
                return "şimdi";
            if (age.TotalMinutes < 60)
                return $"{(int)age.TotalMinutes} dk önce";
            return local.Date == DateTime.Today
                ? local.ToString("HH:mm", CultureInfo.CurrentCulture)
                : local.ToString("dd.MM HH:mm", CultureInfo.CurrentCulture);
        }
    }
}

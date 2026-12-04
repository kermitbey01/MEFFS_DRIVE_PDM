using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Sürüm grafiğinin bir satırını (Git log --graph benzeri) çizer: geçen çizgiler, dallanma noktasına eğik bağlantılar,
    /// düğüm. Şerit 0 = ana hat (mavi); diğer şeritler terk edilmiş dallar (soluk renkler).
    /// Düğüm: güncel sürüm halkalı, onaylı sürüm elmas, terk edilmiş sürüm içi boş daire.
    /// </summary>
    internal static class VersionGraphPainter
    {
        private static readonly Color[] SideColors =
        {
            Color.FromArgb(234, 88, 12),   // turuncu
            Color.FromArgb(22, 163, 74),   // yeşil
            Color.FromArgb(147, 51, 234),  // mor
            Color.FromArgb(219, 39, 119),  // pembe
            Color.FromArgb(13, 148, 136)   // camgöbeği
        };
        private static readonly Color MainColor = Color.FromArgb(37, 99, 235);

        public static Color LaneColor(int lane) =>
            lane == 0 ? MainColor : Color.FromArgb(170, SideColors[(lane - 1) % SideColors.Length]);

        /// <summary>Sütun genişliği (piksel): şerit sayısı kadar şerit + kenar boşluğu.</summary>
        public static int ColumnWidth(int laneCount, int laneWidth) => laneWidth * Math.Max(1, laneCount) + laneWidth;

        public static void Paint(Graphics g, Rectangle cell, VersionGraphRow row, bool isCurrent, bool isApproved, int laneWidth, float scale)
        {
            var oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                float X(int lane) => cell.Left + laneWidth * 0.5f + lane * laneWidth + laneWidth * 0.25f;
                float top = cell.Top, bottom = cell.Bottom, mid = cell.Top + cell.Height / 2f;
                float width = Math.Max(2f, 2.2f * scale);

                // Satırdan kesintisiz geçen dallar.
                foreach (var l in row.PassThroughLanes)
                {
                    using var p = new Pen(LaneColor(l), width);
                    g.DrawLine(p, X(l), top, X(l), bottom);
                }

                // Yukarıdan bu düğüme gelen çocuklar: aynı şeritten dik, başka şeritten (dallanma noktası) eğri.
                foreach (var l in row.IncomingFromLanes)
                {
                    using var p = new Pen(LaneColor(l), width);
                    if (l == row.Lane)
                        g.DrawLine(p, X(l), top, X(l), mid);
                    else
                        g.DrawBezier(p, X(l), top, X(l), mid - (mid - top) * 0.15f, X(row.Lane), mid - (mid - top) * 0.45f, X(row.Lane), mid);
                }

                // Düğümden ebeveynine doğru aşağı.
                if (row.HasLineBelow)
                {
                    using var p = new Pen(LaneColor(row.Lane), width);
                    g.DrawLine(p, X(row.Lane), mid, X(row.Lane), bottom);
                }

                // Düğüm.
                float r = 5.5f * scale;
                var c = LaneColor(row.Lane);
                float cx = X(row.Lane);
                if (isApproved)
                {
                    var pts = new[] { new PointF(cx, mid - r - 1), new PointF(cx + r + 1, mid), new PointF(cx, mid + r + 1), new PointF(cx - r - 1, mid) };
                    using var b = new SolidBrush(row.IsMainLine ? c : Color.White);
                    using var p = new Pen(c, width);
                    g.FillPolygon(b, pts);
                    g.DrawPolygon(p, pts);
                }
                else
                {
                    using var b = new SolidBrush(row.IsMainLine ? c : Color.White);
                    using var p = new Pen(c, width);
                    g.FillEllipse(b, cx - r, mid - r, 2 * r, 2 * r);
                    g.DrawEllipse(p, cx - r, mid - r, 2 * r, 2 * r);
                }
                if (isCurrent)
                {
                    float rr = r + 3.5f * scale;
                    using var ring = new Pen(c, Math.Max(1.5f, 1.6f * scale));
                    g.DrawEllipse(ring, cx - rr, mid - rr, 2 * rr, 2 * rr);
                }
            }
            finally
            {
                g.SmoothingMode = oldMode;
            }
        }
    }
}

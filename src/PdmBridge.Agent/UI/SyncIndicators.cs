using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Sync;

namespace PdmBridge.Agent.UI
{
    /// <summary>Yerel dosyanın Drive'daki son sürüme göre durumu (Senk. sütunundaki ana simge).</summary>
    internal enum SyncKind
    {
        /// <summary>Henüz karşılaştırılıyor (MD5 hesaplanıyor ya da Drive listesi yükleniyor).</summary>
        Checking,
        /// <summary>Yerel dosya Drive'daki son sürümle birebir aynı.</summary>
        UpToDate,
        /// <summary>Check-out sende, yerelde değiştirilmiş; check-in yapılmamış.</summary>
        Modified,
        /// <summary>Drive'da daha yeni sürüm var, bu bilgisayara henüz inmedi.</summary>
        Behind,
        /// <summary>Dosya bu bilgisayarda yok.</summary>
        Missing,
        /// <summary>Sadece bu bilgisayarda; kasaya hiç yüklenmemiş.</summary>
        LocalOnly,
        /// <summary>Çakışma: check-out edilmeden değiştirilmiş ya da hem yerelde hem Drive'da değişmiş.</summary>
        Conflict,
        /// <summary>Dosya okunamadı (ör. başka bir programda kilitli).</summary>
        Unknown
    }

    internal enum LockKind
    {
        None,
        Mine,
        Other
    }

    internal sealed class SyncIndicator
    {
        public SyncKind Kind { get; set; }
        public LockKind Lock { get; set; }
        public string LockOwner { get; set; } = string.Empty;
        /// <summary>Montajın içindeki bir parça/alt montaj montajın son check-in'inden sonra güncellendi (turuncu satır).</summary>
        public bool AssemblyOutdated { get; set; }

        public string Tooltip
        {
            get
            {
                var lines = new List<string> { KindText(Kind) };
                if (Lock == LockKind.Mine)
                    lines.Add("🔒 Check-out sende (düzenleyebilirsin).");
                else if (Lock == LockKind.Other)
                    lines.Add($"🔒 {LockOwner} tarafından check-out edilmiş (salt-okunur).");
                if (AssemblyOutdated)
                    lines.Add("↻ İçindeki bir parça/alt montaj güncellendi; montaj açılıp kaydedilmeli.");
                return string.Join("\n", lines);
            }
        }

        public static string KindText(SyncKind kind)
        {
            switch (kind)
            {
                case SyncKind.UpToDate: return "✓ Drive ile güncel.";
                case SyncKind.Modified: return "✎ Değiştirildi, check-in yapılmadı (değişiklik sadece bu bilgisayarda).";
                case SyncKind.Behind: return "↓ Drive'da daha yeni sürüm var, bu bilgisayara inmedi (\"Son Sürümü Al\").";
                case SyncKind.Missing: return "☁ Bu bilgisayarda yok; \"Son Sürümü Al\" ile indirilir.";
                case SyncKind.LocalOnly: return "↑ Sadece bu bilgisayarda; kasaya henüz yüklenmedi (ilk check-in).";
                case SyncKind.Conflict: return "! Çakışma: dosya check-out edilmeden değiştirilmiş ya da Drive'daki sürümle çelişiyor.";
                case SyncKind.Unknown: return "? Dosya okunamadı (SOLIDWORKS'te açık olabilir); sonra tekrar denenecek.";
                default: return "… Drive ile karşılaştırılıyor.";
            }
        }

        public const string Legend =
            "Senkron durumu (Drive'a göre):\n" +
            "✓ yeşil: Drive ile güncel\n" +
            "✎ sarı: değiştirildi, check-in yapılmadı\n" +
            "↓ mavi: Drive'da daha yeni sürüm var\n" +
            "☁ gri: bu bilgisayarda yok\n" +
            "↑ mor: kasaya henüz yüklenmedi\n" +
            "! kırmızı: çakışma\n" +
            "🔒 yeşil: check-out sende · 🔒 kırmızı: başkasında\n" +
            "↻ turuncu: montaj güncellenmeli";
    }

    /// <summary>
    /// Senk. sütununun hesaplanması. Yerel dosyanın MD5'i, Drive'daki dosyanın MD5'iyle karşılaştırılır. Dosyanın değişme
    /// zamanı ve boyutu son senkronla aynıysa senkron motorunun hesapladığı MD5 kullanılır; değilse arka planda hesaplanır
    /// ve (yol, değişme zamanı, boyut) için saklanır.
    /// </summary>
    internal sealed class SyncIndicatorCache
    {
        private readonly Dictionary<string, (long Ticks, long Size, string Md5)> _localMd5 =
            new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _hashGate = new SemaphoreSlim(1, 1);
        private Dictionary<string, string>? _remoteMd5ByFileId;

        public bool HasRemoteTree => _remoteMd5ByFileId != null;

        public void SetRemoteTree(IEnumerable<RemoteItem> items)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var i in items)
            {
                if (!i.IsFolder && !string.IsNullOrEmpty(i.FileId) && !string.IsNullOrEmpty(i.Md5Checksum))
                    map[i.FileId] = i.Md5Checksum;
            }
            _remoteMd5ByFileId = map;
        }

        /// <summary>
        /// Durumu hesaplar. MD5 henüz bilinmiyorsa <see cref="SyncKind.Checking"/> döner ve <paramref name="needsHash"/> true olur;
        /// çağıran <see cref="ComputeAsync"/> ile hesaplatıp tekrar değerlendirmeli.
        /// </summary>
        public SyncIndicator Evaluate(VaultFile f, string fullPath, string myEmail, bool assemblyOutdated, out bool needsHash)
        {
            needsHash = false;
            var ind = new SyncIndicator
            {
                AssemblyOutdated = assemblyOutdated,
                Lock = f.IsLockedBy(myEmail) ? LockKind.Mine : f.IsLocked ? LockKind.Other : LockKind.None,
                LockOwner = string.IsNullOrEmpty(f.LockOwnerDisplayName) ? f.LockOwnerEmail : f.LockOwnerDisplayName
            };

            FileInfo fi;
            try { fi = new FileInfo(fullPath); }
            catch (Exception) { ind.Kind = SyncKind.Unknown; return ind; }

            if (string.IsNullOrEmpty(f.FileId) || f.Status == LocalSyncStatus.LocalOnly)
            {
                ind.Kind = fi.Exists ? SyncKind.LocalOnly : SyncKind.Missing;
                return ind;
            }
            if (f.Status == LocalSyncStatus.Conflict)
            {
                ind.Kind = SyncKind.Conflict;
                return ind;
            }
            if (!fi.Exists)
            {
                ind.Kind = SyncKind.Missing;
                return ind;
            }

            string? remoteMd5 = null;
            if (_remoteMd5ByFileId != null)
                _remoteMd5ByFileId.TryGetValue(f.FileId, out remoteMd5);
            if (string.IsNullOrEmpty(remoteMd5))
            {
                if (_remoteMd5ByFileId == null)
                {
                    ind.Kind = SyncKind.Checking;
                    return ind;
                }
                remoteMd5 = f.Md5; // Drive listesinde yok (ör. az önce yüklendi): son senkronun bildiği
            }

            long ticks = fi.LastWriteTimeUtc.Ticks, size = fi.Length;
            string? localMd5 = null;
            if (_localMd5.TryGetValue(fullPath, out var c) && c.Ticks == ticks && c.Size == size)
                localMd5 = c.Md5;
            else if (ticks == f.LocalMtimeTicks && size == f.Size && !string.IsNullOrEmpty(f.Md5))
                localMd5 = f.Md5; // senkron motoru bu değişme zamanı ve boyut için MD5'i hesaplamıştı

            if (localMd5 == null)
            {
                needsHash = true;
                ind.Kind = SyncKind.Checking;
                return ind;
            }
            if (localMd5.Length == 0)
            {
                ind.Kind = SyncKind.Unknown;
                return ind;
            }

            if (string.Equals(localMd5, remoteMd5, StringComparison.OrdinalIgnoreCase))
                ind.Kind = SyncKind.UpToDate;
            else if (ind.Lock == LockKind.Mine)
                ind.Kind = SyncKind.Modified;
            else
                // Check-out edilmemiş kasa dosyaları salt-okunurdur: salt-okunursa kullanıcı değiştirmemiş, Drive ilerlemiş.
                ind.Kind = fi.IsReadOnly ? SyncKind.Behind : SyncKind.Conflict;
            return ind;
        }

        /// <summary>Yerel MD5'i arka planda hesaplar; zaten hesaplanıyorsa false döner.</summary>
        public async Task<bool> ComputeAsync(string fullPath)
        {
            if (!_pending.Add(fullPath))
                return false;
            try
            {
                await _hashGate.WaitAsync().ConfigureAwait(true);
                try
                {
                    var result = await Task.Run(() =>
                    {
                        try
                        {
                            var fi = new FileInfo(fullPath);
                            long ticks = fi.LastWriteTimeUtc.Ticks, size = fi.Length;
                            return (ticks, size, SyncEngine.ComputeFileMd5(fullPath));
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            PdmLog.Info($"Senk. durumu için dosya okunamadı: {fullPath} ({ex.Message})");
                            var fi = new FileInfo(fullPath);
                            return (fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0, fi.Exists ? fi.Length : 0, string.Empty);
                        }
                    }).ConfigureAwait(true);
                    _localMd5[fullPath] = result;
                }
                finally
                {
                    _hashGate.Release();
                }
                return true;
            }
            finally
            {
                _pending.Remove(fullPath);
            }
        }
    }

    /// <summary>Senk. sütununu çizer: ana simge + (varsa) kilit + (varsa) montaj güncellenmeli.</summary>
    internal static class SyncIndicatorPainter
    {
        private static readonly Lazy<string?> IconFont = new Lazy<string?>(() =>
        {
            using (var fonts = new InstalledFontCollection())
            {
                foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
                {
                    foreach (var fam in fonts.Families)
                    {
                        if (string.Equals(fam.Name, name, StringComparison.OrdinalIgnoreCase))
                            return name;
                    }
                }
            }
            return null;
        });

        private static (Color Color, string Glyph, string Fallback) Style(SyncKind kind)
        {
            switch (kind)
            {
                case SyncKind.UpToDate: return (Color.FromArgb(46, 160, 67), "", "✓");
                case SyncKind.Modified: return (Color.FromArgb(232, 150, 0), "", "✎");
                case SyncKind.Behind: return (Color.FromArgb(0, 120, 212), "", "↓");
                case SyncKind.Missing: return (Color.FromArgb(140, 140, 140), "", "☁");
                case SyncKind.LocalOnly: return (Color.FromArgb(135, 80, 200), "", "↑");
                case SyncKind.Conflict: return (Color.FromArgb(210, 40, 40), "!", "!");
                case SyncKind.Unknown: return (Color.FromArgb(140, 140, 140), "?", "?");
                default: return (Color.FromArgb(200, 200, 200), "", "…");
            }
        }

        /// <summary>Simge sayısı: ana durum + (varsa) kilit + (varsa) montaj güncellenmeli.</summary>
        public static int BadgeCount(SyncIndicator ind) =>
            1 + (ind.Lock != LockKind.None ? 1 : 0) + (ind.AssemblyOutdated ? 1 : 0);

        /// <summary>Sütunun <paramref name="badges"/> simgeyi tam sığdıran genişliği (kenarlarda <see cref="Pad"/> boşluk).</summary>
        public static int ColumnWidth(int badgePx, int badges) =>
            Pad(badgePx) * 2 + badgePx * badges + Gap(badgePx) * Math.Max(0, badges - 1) + 1;

        private static int Gap(int badgePx) => Math.Max(2, badgePx / 4);
        private static int Pad(int badgePx) => Math.Max(3, badgePx / 4);

        /// <summary>
        /// Glifi dairenin tam ortasına çizer. DrawString yazı tipinin satır boşluklarına göre hizaladığı için simge kayık
        /// durur; burada glifin çizilen şeklinin sınırları ölçülüp şekil ortalanır.
        /// </summary>
        private static void DrawCentered(Graphics g, string text, string family, FontStyle style, float emPx, Rectangle circle)
        {
            using (var fam = new FontFamily(family))
            using (var path = new GraphicsPath())
            {
                path.AddString(text, fam, (int)style, emPx, PointF.Empty, StringFormat.GenericTypographic);
                var b = path.GetBounds();
                if (b.Width <= 0 || b.Height <= 0)
                    return;
                float cx = circle.X + circle.Width / 2f, cy = circle.Y + circle.Height / 2f;
                using (var m = new Matrix())
                {
                    m.Translate(cx - (b.X + b.Width / 2f), cy - (b.Y + b.Height / 2f));
                    path.Transform(m);
                }
                g.FillPath(Brushes.White, path);
            }
        }

        public static void Paint(Graphics g, Rectangle bounds, SyncIndicator ind, int badgePx)
        {
            var badges = new List<(Color, string, string)> { Style(ind.Kind) };
            if (ind.Lock == LockKind.Mine)
                badges.Add((Color.FromArgb(46, 125, 50), "", "🔒"));
            else if (ind.Lock == LockKind.Other)
                badges.Add((Color.FromArgb(200, 50, 50), "", "🔒"));
            if (ind.AssemblyOutdated)
                badges.Add((Color.FromArgb(240, 130, 40), "", "↻"));

            var oldMode = g.SmoothingMode;
            var oldHint = g.TextRenderingHint;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            try
            {
                int gap = Gap(badgePx);
                int x = bounds.Left + Pad(badgePx);
                int y = bounds.Top + (bounds.Height - badgePx) / 2;
                var iconFont = IconFont.Value;
                foreach (var (color, glyph, fallback) in badges)
                {
                    var r = new Rectangle(x, y, badgePx, badgePx);
                    using (var b = new SolidBrush(color))
                        g.FillEllipse(b, r);

                    bool textGlyph = glyph.Length == 1 && glyph[0] < 0xE000; // "!" ve "?" düz yazı
                    var family = textGlyph || iconFont == null ? "Segoe UI" : iconFont;
                    var text = textGlyph || iconFont != null ? glyph : fallback;
                    float size = badgePx * (textGlyph ? 0.68f : 0.52f);
                    DrawCentered(g, text, family, textGlyph ? FontStyle.Bold : FontStyle.Regular, size, r);
                    x += badgePx + gap;
                }
            }
            finally
            {
                g.SmoothingMode = oldMode;
                g.TextRenderingHint = oldHint;
            }
        }
    }
}

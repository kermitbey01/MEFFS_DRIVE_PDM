using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Dosyanın Windows Gezgini'nde görünen önizlemesini alır. SOLIDWORKS dosyaları için bu, SOLIDWORKS'ün
    /// dosyanın içine kaydettiği önizleme resmidir (SOLIDWORKS'ün kurduğu küçük resim sağlayıcısı üzerinden).
    /// </summary>
    internal static class ShellThumbnail
    {
        [Flags]
        private enum SIIGBF
        {
            ResizeToFit = 0x00,
            BiggerSizeOk = 0x01,
            ThumbnailOnly = 0x08
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize
        {
            public int Width;
            public int Height;
        }

        [ComImport]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(NativeSize size, SIIGBF flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(
            string pszPath,
            IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        private static readonly Guid ImageFactoryIid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");

        /// <summary>
        /// Önizlemeyi ayrı bir STA iş parçacığında alır (arayüz donmasın diye). Dosyanın önizlemesi yoksa null döner.
        /// </summary>
        public static Task<Bitmap?> GetAsync(string fullPath, int sizePx)
        {
            var tcs = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { tcs.SetResult(Get(fullPath, sizePx)); }
                catch (Exception ex) { tcs.SetException(ex); }
            })
            {
                IsBackground = true,
                Name = "PdmBridge-Thumbnail"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        private static Bitmap? Get(string fullPath, int sizePx)
        {
            SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ImageFactoryIid, out var factory);
            try
            {
                var size = new NativeSize { Width = sizePx, Height = sizePx };
                // Sadece gerçek önizleme: önizleme yoksa dosya türü simgesini göstermek yerine "önizleme yok" diyoruz.
                int hr = factory.GetImage(size, SIIGBF.ThumbnailOnly | SIIGBF.BiggerSizeOk, out var hbm);
                if (hr != 0 || hbm == IntPtr.Zero)
                    return null;

                try { return ToBitmapOnWhite(hbm); }
                finally { DeleteObject(hbm); }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }

        /// <summary>
        /// Kenarlardaki beyaz boşluğu kırpar (SOLIDWORKS önizlemelerinde parça ortada küçük kalır; satırda daha iyi görünsün).
        /// Kırpılacak bir şey yoksa ya da resim tamamen beyazsa kaynağın kopyasını döner.
        /// </summary>
        public static Bitmap TrimWhite(Image source, int marginPx = 4)
        {
            using var argb = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(argb))
                g.DrawImage(source, 0, 0, source.Width, source.Height);

            int w = argb.Width, h = argb.Height;
            var data = argb.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var row = new byte[w * 4];
            int minX = w, minY = h, maxX = -1, maxY = -1;
            try
            {
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        // Neredeyse beyaz (ya da saydam) pikseller boşluk sayılır.
                        bool blank = row[i + 3] < 16 || (row[i] > 240 && row[i + 1] > 240 && row[i + 2] > 240);
                        if (blank)
                            continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            finally
            {
                argb.UnlockBits(data);
            }

            if (maxX < 0)
                return new Bitmap(source);

            var crop = Rectangle.FromLTRB(
                Math.Max(0, minX - marginPx), Math.Max(0, minY - marginPx),
                Math.Min(w, maxX + 1 + marginPx), Math.Min(h, maxY + 1 + marginPx));

            var result = new Bitmap(crop.Width, crop.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Color.White);
                g.DrawImage(argb, new Rectangle(0, 0, crop.Width, crop.Height), crop, GraphicsUnit.Pixel);
            }
            return result;
        }

        /// <summary>Resmi en-boy oranını koruyarak en fazla maxPx × maxPx kutuya sığacak şekilde küçültür (her zaman yeni kopya).</summary>
        public static Bitmap Shrink(Image source, int maxPx)
        {
            double scale = Math.Min(1.0, Math.Min((double)maxPx / source.Width, (double)maxPx / source.Height));
            int w = Math.Max(1, (int)Math.Round(source.Width * scale));
            int h = Math.Max(1, (int)Math.Round(source.Height * scale));

            var result = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(source, 0, 0, w, h);
            }
            return result;
        }

        /// <summary>
        /// Image.FromHbitmap saydamlığı atar ve saydam kısımlar siyah görünür; saydamlık varsa resmi beyaz zemine oturtur.
        /// </summary>
        private static Bitmap ToBitmapOnWhite(IntPtr hbm)
        {
            using var raw = Image.FromHbitmap(hbm);
            if (Image.GetPixelFormatSize(raw.PixelFormat) != 32)
                return new Bitmap(raw);

            int width = raw.Width, height = raw.Height, rowBytes = width * 4;
            var pixels = new byte[rowBytes * height];

            // Satır satır kopyala: alttan-üste (bottom-up) resimlerde Stride negatiftir; tek parça kopya
            // bellek sınırını aşıp uygulamayı çökertiyordu.
            var src = raw.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, raw.PixelFormat);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(IntPtr.Add(src.Scan0, y * src.Stride), pixels, y * rowBytes, rowBytes);
            }
            finally
            {
                raw.UnlockBits(src);
            }

            bool hasAlpha = false, allOpaque = true;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0) hasAlpha = true;
                if (pixels[i] != 255) allOpaque = false;
            }
            if (!hasAlpha || allOpaque)
                return new Bitmap(raw);

            using var argb = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var dst = argb.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(pixels, y * rowBytes, IntPtr.Add(dst.Scan0, y * dst.Stride), rowBytes);
            }
            finally
            {
                argb.UnlockBits(dst);
            }

            var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Color.White);
                g.DrawImage(argb, 0, 0, width, height);
            }
            return result;
        }
    }
}

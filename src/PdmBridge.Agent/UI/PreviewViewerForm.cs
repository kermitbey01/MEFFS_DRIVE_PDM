using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Önizlemeyi büyük gösteren pencere. Windows SOLIDWORKS dosyalarından 1280 px'e kadar net önizleme verebiliyor (yan panel
    /// ve detaylar küçük boyut istiyor). Tek pencere: açıkken başka dosyaya tıklanırsa aynı pencerede o dosya gösterilir.
    /// Esc kapatır, çift tık dosyayı SOLIDWORKS'te açar.
    /// </summary>
    internal sealed class PreviewViewerForm : Form
    {
        private static PreviewViewerForm? _instance;

        private readonly PictureBox _picture;
        private readonly Label _message;
        private string? _fullPath;
        private Action? _openInSolidWorks;
        private int _request;

        private PreviewViewerForm()
        {
            HoverTips.Install(this);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9F);
            BackColor = Color.White;
            KeyPreview = true;
            ShowInTaskbar = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(320, 240);

            _picture = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White
            };
            _message = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(120, 120, 120),
                BackColor = Color.Transparent
            };
            _picture.Controls.Add(_message);
            Controls.Add(_picture);

            var hint = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 24,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(130, 130, 130),
                Text = "Çift tık: SOLIDWORKS'te aç  ·  Esc: kapat"
            };
            Controls.Add(hint);

            EventHandler open = (_, __) => _openInSolidWorks?.Invoke();
            _picture.DoubleClick += open;
            _message.DoubleClick += open;
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                    Close();
            };
            FormClosed += (_, __) =>
            {
                var img = _picture.Image;
                _picture.Image = null;
                img?.Dispose();
                if (ReferenceEquals(_instance, this))
                    _instance = null;
            };
        }

        /// <summary>Dosyanın önizlemesini büyük pencerede gösterir (pencere açıksa onu kullanır).</summary>
        public static void ShowFor(IWin32Window? owner, string fullPath, string title, Action? openInSolidWorks)
        {
            var form = _instance;
            bool isNew = form == null || form.IsDisposed;
            if (isNew)
            {
                form = _instance = new PreviewViewerForm();
                var screen = owner is Control c ? Screen.FromControl(c) : Screen.PrimaryScreen ?? Screen.AllScreens[0];
                var area = screen.WorkingArea;
                // Önizlemeler 4:3; ekranın büyük kısmını kaplasın.
                int h = (int)(area.Height * 0.75), w = Math.Min((int)(h * 4 / 3.0), (int)(area.Width * 0.85));
                form.Bounds = new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h);
            }

            form!.Text = title + " — Önizleme";
            form._openInSolidWorks = openInSolidWorks;
            if (isNew)
                form.Show(owner);
            else
                form.Activate();
            _ = form.LoadAsync(fullPath);
        }

        /// <summary>Pencere açıksa (odağı çalmadan) başka dosyayı gösterir; listede gezinirken büyük önizleme takip etsin.</summary>
        public static void FollowIfOpen(string fullPath, string title, Action? openInSolidWorks)
        {
            var form = _instance;
            if (form == null || form.IsDisposed || !form.Visible)
                return;
            form.Text = title + " — Önizleme";
            form._openInSolidWorks = openInSolidWorks;
            _ = form.LoadAsync(fullPath);
        }

        private async Task LoadAsync(string fullPath)
        {
            if (string.Equals(fullPath, _fullPath, StringComparison.OrdinalIgnoreCase) && _picture.Image != null)
                return;
            _fullPath = fullPath;
            int request = ++_request;

            SetImage(null, "Önizleme yükleniyor...");
            if (!File.Exists(fullPath))
            {
                SetImage(null, "Dosya bu bilgisayarda yok.\n\"Son Sürümü Al\" ile indirin.");
                return;
            }

            Bitmap? image = null;
            try
            {
                var raw = await ShellThumbnail.GetAsync(fullPath, 1280);
                if (raw != null)
                {
                    // Kenar boşluklarını kırp: parça pencereyi doldursun.
                    image = await Task.Run(() =>
                    {
                        using (raw)
                            return ShellThumbnail.TrimWhite(raw, 24);
                    });
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Büyük önizleme alınamadı: {fullPath}", ex);
            }

            if (IsDisposed || request != _request)
            {
                image?.Dispose();
                return;
            }
            SetImage(image, image == null ? "Bu dosyanın önizlemesi yok." : null);
        }

        private void SetImage(Image? image, string? message)
        {
            var old = _picture.Image;
            _picture.Image = image;
            old?.Dispose();
            _message.Text = message ?? string.Empty;
            _message.Visible = !string.IsNullOrEmpty(message);
        }
    }
}

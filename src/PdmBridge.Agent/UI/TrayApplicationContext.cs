using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using PdmBridge.Agent.Shell;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent.UI
{
    public sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly AgentRuntime _runtime;
        private readonly NotifyIcon _trayIcon;
        private readonly SynchronizationContext _uiSyncContext;
        private VaultExplorerForm? _explorerForm;

        public TrayApplicationContext(ClientSettings settings, bool openExplorerOnStart)
        {
            _uiSyncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _runtime = new AgentRuntime(settings);

            var menu = new ContextMenuStrip();
            menu.Items.Add("📂 Kasa Gezgini'ni Aç", null, (_, __) => ShowExplorer());
            menu.Items.Add("🔄 Şimdi Eşitle (Sync Now)", null, async (_, __) =>
            {
                if (_runtime.SyncEngine != null)
                    await _runtime.SyncEngine.RunFullSyncAsync(CancellationToken.None);
            });
            menu.Items.Add("📊 Depolama Paneli (500 GB)", null, (_, __) =>
            {
                using var sf = new StorageForm(_runtime);
                sf.ShowDialog();
            });
            menu.Items.Add("⚙️ Ayarlar ve Klasör Yapısı (vault.json)", null, (_, __) =>
            {
                using var af = new SetupAndAdminForm(_runtime);
                af.ShowDialog();
            });
            menu.Items.Add("📄 Log Klasörünü Aç", null, (_, __) => LogFolderOpener.Open());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("❌ Çıkış", null, (_, __) => ExitThread());

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "PDM Drive Bridge — Başlatılıyor...",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, __) => ShowExplorer();

            // Toplu senkronda (ör. klasör geçişi, yüzlerce dosya) her dosya için ayrı balon çıkıyordu. 1,5 sn içinde gelenler
            // tek balonda birleştirilir.
            var pendingBalloons = new List<string>();
            var balloonTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            balloonTimer.Tick += (_, __) =>
            {
                balloonTimer.Stop();
                if (pendingBalloons.Count == 0)
                    return;
                var text = pendingBalloons.Count == 1
                    ? pendingBalloons[0]
                    : string.Join("\n", pendingBalloons.Take(3)) +
                      (pendingBalloons.Count > 3 ? $"\n… ve {pendingBalloons.Count - 3} bildirim daha" : string.Empty);
                pendingBalloons.Clear();
                _trayIcon.ShowBalloonTip(3500, "PDM Drive Bridge", text, ToolTipIcon.Info);
            };
            _runtime.NotificationRaised += (_, msg) =>
            {
                _uiSyncContext.Post(__ =>
                {
                    pendingBalloons.Add(msg);
                    if (!balloonTimer.Enabled)
                        balloonTimer.Start();
                }, null);
            };

            // Çakışma: bilgisayardaki ile kasadaki farklı; hangisinin kasaya gideceği hemen sorulur.
            _runtime.ConflictDetected += (_, rel) =>
                _uiSyncContext.Post(__ => _ = ConflictPrompt.ShowAsync(null, _runtime, rel), null);

            _runtime.SyncCompleted += (_, sum) =>
            {
                _uiSyncContext.Post(__ =>
                {
                    if (sum.IsOffline)
                    {
                        _trayIcon.Icon = SystemIcons.Warning;
                        _trayIcon.Text = "PDM Drive Bridge — Çevrimdışı";
                    }
                    else
                    {
                        _trayIcon.Icon = SystemIcons.Shield;
                        _trayIcon.Text = $"PDM Drive Bridge — Güncel ({_runtime.VaultConfig.SeasonFolder})";
                    }
                }, null);
            };

            _runtime.ShowExplorerRequested += (_, __) =>
            {
                _uiSyncContext.Post(___ => ShowExplorer(), null);
            };

            _runtime.ShowHistoryRequested += (_, relOrFullPath) =>
            {
                _uiSyncContext.Post(___ =>
                {
                    var rel = _runtime.ToRelativePath(relOrFullPath);
                    if (string.IsNullOrEmpty(rel)) return;
                    var vf = _runtime.Db.GetByRelativePath(rel!);
                    if (vf == null) return;

                    // Ayrı, sahipsiz bir pencere açmak yerine Kasa Gezgini'nde dosyanın geçmişini aç.
                    // (Sahipsiz pencere, Gezgin küçültülünce de ekranda kalıyordu.)
                    ShowExplorer();
                    _explorerForm?.ExpandHistoryFor(vf.RelativePath);
                }, null);
            };

            if (settings.RegisterExplorerMenu)
                ContextMenuRegistrar.RegisterExplorerContextMenu(Application.ExecutablePath);
            ContextMenuRegistrar.SetStartWithWindows(Application.ExecutablePath, settings.StartWithWindows);

            _ = InitializeAsync(openExplorerOnStart);
        }

        private async System.Threading.Tasks.Task InitializeAsync(bool openExplorerOnStart)
        {
            var cs = _runtime.ClientSettings;

            // Eski kurulumlar: istemci dosyası hâlâ İndirilenler'deyse şimdi uygulama klasörüne al.
            if (cs.AuthMode == AuthMode.OAuthUser)
            {
                try
                {
                    if (cs.AdoptClientSecretsFile())
                    {
                        cs.Save();
                        PdmLog.Info($"OAuth istemci dosyası uygulama klasörüne kopyalandı: {ClientSettings.ManagedClientSecretsPath}");
                    }
                }
                catch (Exception ex)
                {
                    PdmLog.Warn("OAuth istemci dosyası uygulama klasörüne kopyalanamadı.", ex);
                }
            }

            if (!cs.IsConfigured)
            {
                if (cs.IsClientSecretsFileMissing)
                {
                    // Sessizce ayar penceresi açmak yerine neyin eksik olduğunu söyle.
                    PdmLog.Warn($"OAuth istemci dosyası bulunamadı, Drive'a bağlanılamıyor: {cs.ClientSecretsFilePath}");
                    MessageBox.Show(
                        "Google Drive'a bağlanmak için gereken OAuth istemci dosyası bulunamadı:\n\n" +
                        cs.ClientSecretsFilePath + "\n\n" +
                        "Dosya silinmiş ya da taşınmış olabilir (ör. İndirilenler temizlendi). Google Cloud Console → " +
                        "API'ler ve Hizmetler → Kimlik Bilgileri'nden OAuth istemcisinin JSON dosyasını yeniden indirin ve açılacak " +
                        "pencerede \"1. Bağlantı ve Yerel Kasa\" sekmesinden seçip \"Google ile Giriş Yap ve Kasaya Bağlan\"a basın.\n\n" +
                        "Seçtiğiniz dosya uygulama klasörüne kopyalanacak; bir daha silinirse bağlantı kopmaz.",
                        "PDM Bridge — Bağlantı Dosyası Eksik",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }

                using var setup = new SetupAndAdminForm(_runtime);
                setup.ShowDialog();
            }
            else
            {
                try
                {
                    await _runtime.InitializeAndStartSyncAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PdmLog.Error("Google Drive bağlantısı başlatılamadı.", ex);
                    _trayIcon.ShowBalloonTip(5000, "PDM Drive Bridge Bağlantı Uyarısı", ex.Message, ToolTipIcon.Warning);
                }
            }

            if (openExplorerOnStart)
                ShowExplorer();
        }

        public void ShowExplorer()
        {
            if (_explorerForm == null || _explorerForm.IsDisposed)
            {
                _explorerForm = new VaultExplorerForm(_runtime);
                _explorerForm.Show();
            }
            else
            {
                if (_explorerForm.WindowState == FormWindowState.Minimized)
                    _explorerForm.WindowState = FormWindowState.Normal;
                _explorerForm.BringToFront();
                _explorerForm.Activate();
                _explorerForm.RefreshGrid();
            }
        }

        protected override void ExitThreadCore()
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _runtime.Dispose();
            base.ExitThreadCore();
        }
    }
}

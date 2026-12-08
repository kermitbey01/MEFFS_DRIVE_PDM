using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Agent.UI;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

namespace PdmBridge.Agent
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool isCliVerb = args.Length > 0 && !string.Equals(args[0], "--background", StringComparison.OrdinalIgnoreCase);
            PdmLog.Initialize(isCliVerb ? "cli" : "agent");
            InstallGlobalExceptionLogging();

            if (isCliVerb)
            {
                PdmLog.Info($"CLI komutu: {args[0]} ({args.Length - 1} dosya)");
                HandleCliVerbAsync(args).GetAwaiter().GetResult();
                return;
            }

            using var mutex = new Mutex(true, @"Local\PdmBridgeAgentSingleInstanceMutex", out bool isFirstInstance);
            if (!isFirstInstance)
            {
                var client = new PipeClient();
                client.SendAsync(new IpcRequest { Command = IpcCommandType.ShowExplorerWindow }).GetAwaiter().GetResult();
                return;
            }

            var settings = ClientSettings.LoadOrCreate();
            bool openExplorer = args.Length == 0;
            Application.Run(new TrayApplicationContext(settings, openExplorer));
        }

        private static void InstallGlobalExceptionLogging()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                // İşlem (Drive isteği) sürerken kullanıcı pencereyi kapattı; devam kodu kapanmış pencereye dokundu. İşlem
                // tamamlanmıştır, kullanıcıya hata penceresi göstermek yanıltıcı olur: yalnızca log'a yazılır.
                if (e.Exception is ObjectDisposedException)
                {
                    PdmLog.Warn("Kapanmış pencereye erişildi (işlem sürerken pencere kapatıldı); kullanıcıya gösterilmedi.", e.Exception);
                    return;
                }
                PdmLog.Error("UI thread'de yakalanmamış hata.", e.Exception);
                MessageBox.Show(
                    $"Beklenmeyen bir hata oluştu:\n\n{e.Exception.Message}\n\nAyrıntılar log klasöründe:\n{PdmLog.LogFolder}",
                    "PDM Bridge — Hata",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                PdmLog.Error($"Yakalanmamış hata (sonlanıyor={e.IsTerminating}).", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                PdmLog.Error("Gözlenmemiş Task hatası.", e.Exception);
                e.SetObserved();
            };
        }

        private static async Task HandleCliVerbAsync(string[] args)
        {
            var verb = args[0].ToLowerInvariant();
            var client = new PipeClient();

            switch (verb)
            {
                case "checkout":
                {
                    var paths = args.Skip(1).ToList();
                    paths.AddRange(await AssemblyChildCheckOut.AskAsync(null, paths, r => client.SendAsync(r)));
                    var resp = await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.CheckOut,
                        FilePaths = paths
                    });
                    MessageBox.Show(resp.Message, "PDM Bridge — Check-out", MessageBoxButtons.OK,
                        resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    break;
                }

                case "checkin":
                {
                    var paths = args.Skip(1).ToList();
                    using var dlg = new CheckInDialog(paths);
                    if (dlg.ShowDialog() != DialogResult.OK || dlg.SelectedPaths.Count == 0)
                        return;

                    var resp = await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.CheckIn,
                        FilePaths = dlg.SelectedPaths.ToList(),
                        Comment = dlg.Comment
                    });
                    MessageBox.Show(resp.Message, "PDM Bridge — Check-in", MessageBoxButtons.OK,
                        resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    break;
                }

                case "undo":
                {
                    var paths = args.Skip(1).ToList();
                    if (!UndoCheckOutConfirmation.Confirm(null, paths))
                        return;

                    var resp = await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.UndoCheckOut,
                        FilePaths = paths
                    });
                    MessageBox.Show(resp.Message, "PDM Bridge — Undo Check-out", MessageBoxButtons.OK,
                        resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    break;
                }

                case "latest":
                {
                    var paths = args.Skip(1).ToList();
                    var resp = await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.GetLatest,
                        FilePaths = paths
                    });
                    MessageBox.Show(resp.Message, "PDM Bridge — Son Sürümü Al", MessageBoxButtons.OK,
                        resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    break;
                }

                case "transition":
                {
                    var defaultAction = WorkflowAction.SubmitForReview;
                    var pathStartIdx = 1;
                    if (args.Length > 1 && Enum.TryParse<WorkflowAction>(args[1], true, out var parsedAction))
                    {
                        defaultAction = parsedAction;
                        pathStartIdx = 2;
                    }

                    var paths = args.Skip(pathStartIdx).ToList();
                    using var dlg = new TransitionDialog(defaultAction);
                    if (dlg.ShowDialog() != DialogResult.OK)
                        return;

                    var resp = await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.Transition,
                        TransitionAction = dlg.SelectedAction,
                        FilePaths = paths,
                        Comment = dlg.Comment
                    });
                    MessageBox.Show(resp.Message, "PDM Bridge — Durum Geçişi", MessageBoxButtons.OK,
                        resp.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    break;
                }

                case "history":
                {
                    var paths = args.Skip(1).ToList();
                    await client.SendAsync(new IpcRequest
                    {
                        Command = IpcCommandType.ShowHistoryDialog,
                        FilePaths = paths
                    });
                    break;
                }

                case "diag":
                {
                    // Salt-okunur Drive teşhisi; çalışan Agent'tan bağımsız, aynı Google girişini kullanır.
                    bool noUi = args.Any(a => string.Equals(a, "--no-ui", StringComparison.OrdinalIgnoreCase));
                    var settings = ClientSettings.LoadOrCreate();
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var reportPath = await PdmBridge.Agent.Diagnostics.DriveDiagnostics.RunAsync(settings, cts.Token);

                    if (!noUi)
                    {
                        MessageBox.Show(
                            $"Tanı raporu hazır:\n{reportPath}",
                            "PDM Bridge — Tanı",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                            "explorer.exe", $"/select,\"{reportPath}\"") { UseShellExecute = true });
                    }
                    break;
                }

                default:
                {
                    await client.SendAsync(new IpcRequest { Command = IpcCommandType.ShowExplorerWindow });
                    break;
                }
            }
        }
    }
}

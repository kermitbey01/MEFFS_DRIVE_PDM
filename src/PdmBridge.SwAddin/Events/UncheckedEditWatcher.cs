using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Ipc;
using PdmBridge.SwAddin.Interop;

namespace PdmBridge.SwAddin.Events
{
    /// <summary>
    /// Unutulan check-out'a karşı iki katman:
    ///  1) Görev panelinin yoklamasında açık belgelerin "değişti" bayrağı izlenir; check-out edilmemiş bir kasa dosyası
    ///     değiştirilince hemen sorulur ("şimdi check-out yapılsın mı?"). Evet: kilit alınır, belge yazılabilir olur,
    ///     kullanıcı kaldığı yerden devam eder.
    ///  2) Her açık belgenin kaydetme öncesi olayına bağlanılır; 1. katman atlandıysa Ctrl+S'de aynı soru gelir.
    /// Check-out yapılamıyorsa (başkasında, onaylı, Drive'da daha yeni sürüm) değişikliklerin kaybolmaması için
    /// Farklı Kaydet ile kenara alınması söylenir. Metotlar SOLIDWORKS UI thread'inden çağrılır.
    /// </summary>
    public sealed class UncheckedEditWatcher
    {
        private readonly object _swAppObj;
        private readonly PipeClient _pipe;
        private readonly UncheckedEditTracker _tracker = new UncheckedEditTracker();
        private readonly Dictionary<string, UncheckedEditKind> _kinds = new Dictionary<string, UncheckedEditKind>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _busy;

        public UncheckedEditWatcher(object swAppObj, PipeClient pipe)
        {
            _swAppObj = swAppObj;
            _pipe = pipe;
        }

        /// <summary>Değiştirilmiş ama kaydedilemeyecek (check-out edilmemiş) kasa dosyaları: uyarı şeridi için.</summary>
        public IReadOnlyList<string> Unsaveable =>
            _dirty.Where(p => _kinds.TryGetValue(p, out var k) && k != UncheckedEditKind.None).OrderBy(p => p).ToList();

        public async Task PollAsync()
        {
            if (_busy)
                return;
            var docs = SwHostHelper.GetOpenDocumentsDirtyState(_swAppObj);
            SwHostHelper.UnhookClosedDocuments(docs.Select(d => d.Path));
            foreach (var d in docs)
            {
                var path = d.Path;
                SwHostHelper.HookBeforeSave(_swAppObj, path, _ => BeforeSave(path));
            }

            _dirty = new HashSet<string>(docs.Where(d => d.Dirty).Select(d => d.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var clean in _kinds.Keys.Where(p => !_dirty.Contains(p)).ToList())
                _kinds.Remove(clean);

            var newlyDirty = _tracker.Observe(docs);
            if (newlyDirty.Count == 0)
                return;
            foreach (var p in newlyDirty)
                _tracker.MarkHandled(p);
            await PromptAsync(newlyDirty);
        }

        /// <summary>Uyarı şeridine tıklanınca: kaydedilemeyen değişiklikler için tekrar sor.</summary>
        public Task RePromptAsync() => _busy ? Task.CompletedTask : PromptAsync(Unsaveable.ToList());

        private async Task PromptAsync(List<string> paths)
        {
            if (paths.Count == 0)
                return;
            _busy = true;
            try
            {
                var resp = await _pipe.SendAsync(new IpcRequest { Command = IpcCommandType.GetStatus, FilePaths = paths });
                var statuses = paths
                    .Select(p => (Path: p, Status: resp.FileStatuses.FirstOrDefault(s =>
                        SamePath(s.FullLocalPath, p))))
                    .ToList();
                foreach (var (p, s) in statuses)
                    _kinds[p] = UncheckedEditTracker.Classify(s);

                var canCheckOut = statuses.Where(x => _kinds[x.Path] == UncheckedEditKind.CanCheckOut).ToList();
                var blocked = statuses.Where(x => _kinds[x.Path] != UncheckedEditKind.CanCheckOut &&
                                                  _kinds[x.Path] != UncheckedEditKind.None).ToList();

                if (canCheckOut.Count > 0)
                {
                    var names = string.Join("\n", canCheckOut.Select(x => "  • " + Path.GetFileName(x.Path)));
                    var answer = MessageBox.Show(
                        $"Şu dosyalar check-out edilmeden değiştirildi:\n{names}\n\n" +
                        "Check-out edilmeyen dosyaya kaydedilemez; belge bu haliyle kapatılırsa değişiklikler kaybolur.\n\n" +
                        "Şimdi check-out yapılsın mı? (Değişiklikleriniz korunur, kaldığınız yerden devam edersiniz.)",
                        "PDM Bridge — Check-out unutuldu",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (answer == DialogResult.Yes)
                        await CheckOutAsync(canCheckOut.Select(x => x.Path).ToList());
                }

                foreach (var (p, s) in blocked)
                {
                    MessageBox.Show(UncheckedEditTracker.Explain(s!, _kinds[p]), "PDM Bridge — Değişiklik kaydedilemez",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Error("Check-out edilmeden yapılan değişiklik kontrolü başarısız.", ex);
            }
            finally
            {
                _busy = false;
            }
        }

        private async Task CheckOutAsync(List<string> paths)
        {
            var resp = await _pipe.SendAsync(new IpcRequest { Command = IpcCommandType.CheckOut, FilePaths = paths });
            AfterCheckOut(paths, resp);
        }

        private void AfterCheckOut(List<string> paths, IpcResponse resp)
        {
            var ok = paths.Where(p => resp.FileStatuses.Any(s =>
                SamePath(s.FullLocalPath, p) && s.IsLockedByMe)).ToList();
            foreach (var p in ok)
            {
                // Diskteki dosya check-out ile yazılabilir oldu; SOLIDWORKS'teki belge de yazılabilir olsun.
                SwHostHelper.SetDocumentReadOnly(_swAppObj, p, false);
                _kinds.Remove(p);
            }
            if (ok.Count == paths.Count)
            {
                PdmLog.Info($"Unutulan check-out yapıldı: {string.Join(", ", ok.Select(Path.GetFileName))}");
                return;
            }
            MessageBox.Show(
                "Check-out yapılamadı:\n" + resp.Message + "\n\nDeğişikliklerinizi kaybetmemek için belgeyi kapatmadan Dosya → " +
                "Farklı Kaydet ile kasa dışına kaydedin.",
                "PDM Bridge — Check-out unutuldu", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>
        /// Kaydetme öncesi (SOLIDWORKS UI thread'i, eşzamanlı): belge check-out edilmemişse sorar. Her durumda 0 döner;
        /// kaydı SOLIDWORKS sürdürür (check-out olduysa normal kaydeder, olmadıysa kendi "salt-okunur" uyarısını gösterir).
        /// </summary>
        private int BeforeSave(string path)
        {
            if (_busy)
                return 0;
            _busy = true;
            try
            {
                var status = SendSync(new IpcRequest { Command = IpcCommandType.GetStatus, FilePaths = new List<string> { path } })
                    .FileStatuses.FirstOrDefault();
                var kind = UncheckedEditTracker.Classify(status);
                _kinds[path] = kind;
                _tracker.MarkHandled(path);
                if (kind == UncheckedEditKind.None)
                    return 0;

                if (kind == UncheckedEditKind.CanCheckOut)
                {
                    var answer = MessageBox.Show(
                        $"{Path.GetFileName(path)} check-out edilmemiş; bu haliyle kasaya kaydedilemez.\n\n" +
                        "Şimdi check-out yapılıp kaydedilsin mi?",
                        "PDM Bridge — Kaydetmeden önce check-out",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (answer == DialogResult.Yes)
                    {
                        var paths = new List<string> { path };
                        AfterCheckOut(paths, SendSync(new IpcRequest { Command = IpcCommandType.CheckOut, FilePaths = paths }));
                        if (!_kinds.ContainsKey(path))
                        {
                            MessageBox.Show(
                                "Check-out yapıldı. SOLIDWORKS kaydı yine \"salt-okunur\" diye reddederse Ctrl+S'ye bir kez daha basın.",
                                "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                    }
                    else
                    {
                        MessageBox.Show(
                            "Check-out yapılmadığı için kasadaki dosyaya kaydedilemez. Değişikliklerinizi kaybetmemek için " +
                            "Dosya → Farklı Kaydet ile kasa dışına kaydedin.",
                            "PDM Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return 0;
                }

                MessageBox.Show(UncheckedEditTracker.Explain(status!, kind), "PDM Bridge — Değişiklik kaydedilemez",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 0;
            }
            catch (Exception ex)
            {
                // Bu olaydan kaçan hata SOLIDWORKS'ün kaydını engellememeli.
                PdmLog.Error($"Kaydetme öncesi check-out kontrolü başarısız: {path}", ex);
                return 0;
            }
            finally
            {
                _busy = false;
            }
        }

        private static bool SamePath(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
                return false;
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>Kaydetme olayı eşzamanlıdır; boru istemcisi UI thread'ine dönmediği için iş parçacığı havuzunda beklenir.</summary>
        private IpcResponse SendSync(IpcRequest request) =>
            Task.Run(() => _pipe.SendAsync(request)).GetAwaiter().GetResult();
    }
}

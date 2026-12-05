using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Ipc;
using SolidWorks.Interop.sldworks;

namespace PdmBridge.SwAddin.Events
{
    /// <summary>
    /// Kasada taşınan parçalar: SOLIDWORKS bir montajın / resmin referansını kayıtlı yolunda bulamayınca
    /// (ReferenceNotFoundNotify) Agent'a sorulur; dosya kasada tek ve bu bilgisayarda varsa yeni yeri SOLIDWORKS'e verilir,
    /// kullanıcıya "dosyayı bul" sorusu çıkmaz. Bulunamazsa SOLIDWORKS her zamanki gibi sorar.
    /// Montaj check-out edilip kaydedilince yeni yol dosyaya da yazılır.
    /// </summary>
    internal sealed class MissingReferenceHandler : IDisposable
    {
        private readonly SldWorks _app;
        private readonly PipeClient _pipe = new PipeClient();
        private readonly DSldWorksEvents_ReferenceNotFoundNotifyEventHandler _handler;
        // Aynı oturumda aynı eksik yol birçok montajda tekrar sorulur: sonuç saklanır.
        private readonly Dictionary<string, string?> _cache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        public MissingReferenceHandler(object swApp)
        {
            _app = (SldWorks)swApp;
            _handler = OnReferenceNotFound;
            _app.ReferenceNotFoundNotify += _handler;
        }

        private int OnReferenceNotFound(string fileName)
        {
            try
            {
                var found = Resolve(fileName);
                if (found == null)
                    return 0; // SOLIDWORKS kendi bildiği gibi devam etsin (sorar)
                _app.SetMissingReferencePathName(found);
                PdmLog.Info($"Taşınmış referans otomatik bulundu: {fileName} -> {found}");
                return 1;
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Eksik referans çözülürken hata: {fileName}", ex);
                return 0;
            }
        }

        private string? Resolve(string missing)
        {
            if (_cache.TryGetValue(missing, out var cached) && (cached == null || File.Exists(cached)))
                return cached;

            // SOLIDWORKS bu olayı kendi arayüz thread'inde bekleyerek çağırır: Agent'a kısa süreli, eşzamanlı sorulur.
            var task = Task.Run(() => _pipe.SendAsync(new IpcRequest
            {
                Command = IpcCommandType.ResolveMissingReference,
                FilePaths = new List<string> { missing }
            }, timeoutMs: 2000));
            string? result = null;
            if (task.Wait(TimeSpan.FromSeconds(4)) && task.Result.Success)
            {
                var path = task.Result.FileStatuses.FirstOrDefault()?.FullLocalPath;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    result = path;
            }
            else if (task.IsCompleted)
            {
                PdmLog.Info($"Eksik referans kasada bulunamadı: {missing} ({task.Result.Message})");
            }
            _cache[missing] = result;
            return result;
        }

        public void Dispose()
        {
            try { _app.ReferenceNotFoundNotify -= _handler; }
            catch (Exception) { /* SOLIDWORKS kapanıyor */ }
        }
    }
}

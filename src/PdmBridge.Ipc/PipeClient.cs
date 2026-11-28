using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;

namespace PdmBridge.Ipc
{
    public sealed class PipeClient
    {
        private readonly string _pipeName;
        private static DateTime _lastTimeoutLogUtc = DateTime.MinValue;

        public PipeClient(string? pipeName = null)
        {
            _pipeName = string.IsNullOrWhiteSpace(pipeName)
                ? IpcPipeNames.GetPipeNameForCurrentUser()
                : pipeName!;
        }

        public async Task<IpcResponse> SendAsync(IpcRequest request, int timeoutMs = 15000, CancellationToken ct = default)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

                var jsonReq = JsonSerializer.Serialize(request);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true))
                {
                    await writer.WriteLineAsync(jsonReq).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);
                }

                using (var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true))
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        return new IpcResponse
                        {
                            Success = false,
                            Message = "PDM Bridge Agent'tan boş yanıt alındı."
                        };
                    }

                    return JsonSerializer.Deserialize<IpcResponse>(line) ?? new IpcResponse
                    {
                        Success = false,
                        Message = "PDM Bridge Agent yanıtı çözümlenemedi."
                    };
                }
            }
            catch (TimeoutException)
            {
                // Agent kapalıyken görev paneli her 4 sn'de bir dener; log'u dakikada bir satırla sınırla.
                var now = DateTime.UtcNow;
                if (now - _lastTimeoutLogUtc > TimeSpan.FromMinutes(1))
                {
                    _lastTimeoutLogUtc = now;
                    PdmLog.Warn($"IPC zaman aşımı: Agent'a bağlanılamadı ({request.Command}, {timeoutMs} ms).");
                }
                return new IpcResponse
                {
                    Success = false,
                    Message = "PDM Bridge Agent çalışmıyor veya yanıt vermiyor. Lütfen tepsi uygulamasını başlatın."
                };
            }
            catch (Exception ex)
            {
                PdmLog.Error($"IPC bağlantı hatası ({request.Command}).", ex);
                return new IpcResponse
                {
                    Success = false,
                    Message = $"IPC bağlantı hatası: {ex.Message}"
                };
            }
        }
    }
}

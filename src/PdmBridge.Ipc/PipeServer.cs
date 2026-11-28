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
    public sealed class PipeServer : IDisposable
    {
        private readonly string _pipeName;
        private readonly Func<IpcRequest, CancellationToken, Task<IpcResponse>> _handler;
        private CancellationTokenSource? _cts;

        public PipeServer(Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler, string? pipeName = null)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _pipeName = string.IsNullOrWhiteSpace(pipeName)
                ? IpcPipeNames.GetPipeNameForCurrentUser()
                : pipeName!;
        }

        public void Start()
        {
            Stop();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => ListenLoopAsync(ct), ct);
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;
            }
            catch (Exception ex)
            {
                PdmLog.Warn("IPC sunucusu durdurulurken hata.", ex);
            }
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var connectedStream = server;
                    server = null; // Ownership transferred to client task
                    _ = Task.Run(() => HandleClientAsync(connectedStream, ct), ct);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"IPC bağlantısı kabul edilemedi ({_pipeName}).", ex);
                    server?.Dispose();
                    try
                    {
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
        {
            using (stream)
            {
                try
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line))
                        return;

                    var req = JsonSerializer.Deserialize<IpcRequest>(line);
                    IpcResponse resp;
                    if (req == null)
                    {
                        resp = new IpcResponse { Success = false, Message = "Geçersiz IPC isteği." };
                    }
                    else
                    {
                        resp = await _handler(req, ct).ConfigureAwait(false);
                    }

                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(resp)).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PdmLog.Error("IPC isteği işlenirken hata.", ex);
                    try
                    {
                        var err = new IpcResponse { Success = false, Message = ex.Message };
                        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(err)).ConfigureAwait(false);
                        await writer.FlushAsync().ConfigureAwait(false);
                    }
                    catch (Exception writeEx)
                    {
                        // İstemci bağlantıyı kapatmış olabilir.
                        PdmLog.Debug($"IPC hata yanıtı gönderilemedi: {writeEx.GetType().Name}: {writeEx.Message}");
                    }
                }
            }
        }

        public void Dispose() => Stop();
    }
}

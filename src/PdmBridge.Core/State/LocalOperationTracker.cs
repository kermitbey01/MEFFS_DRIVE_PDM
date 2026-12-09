using System;
using System.Collections.Generic;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.State
{
    /// <summary>
    /// Bir dosya üzerinde süren kullanıcı işlemlerini (check-in, check-out, undo, çakışma çözümü, son sürümü al) izler.
    /// Arka plan senkronu bu işlemlerle aynı anda çalışır: check-in yükleme yaparken poll Drive'daki yeni sürümü görüp
    /// yereldeki değişikliği "çakışma" sanıyor ya da işlemden önce okuduğu kilit / durum bilgisini işlem bittikten sonra
    /// kayda geri yazıyordu (check-in edilen dosya tekrar check-out görünüyordu). Senkron, turu başlarken
    /// <see cref="Stamp"/> alır ve <see cref="TouchedSince"/> true olan dosyalara o turda dokunmaz; bir sonraki tur
    /// güncel bilgiyle yeniden planlar.
    /// </summary>
    public sealed class LocalOperationTracker
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _active = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lastEnded = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private long _clock;

        /// <summary>Senkron turunun başında alınır; tur sonunda bu andan beri dokunulan dosyalar atlanır.</summary>
        public long Stamp
        {
            get { lock (_gate) return _clock; }
        }

        /// <summary>Dosya üzerinde işlem başlar; dönen nesne dispose edilince biter. İç içe çağrılabilir.</summary>
        public IDisposable Begin(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath ?? string.Empty);
            lock (_gate)
            {
                _active.TryGetValue(norm, out var n);
                _active[norm] = n + 1;
            }
            return new Scope(this, norm);
        }

        /// <summary>Dosya şu an işlemde mi ya da <paramref name="stamp"/> alındıktan sonra bir işlem bitti mi.</summary>
        public bool TouchedSince(string relativePath, long stamp)
        {
            var norm = VaultPathResolver.Normalize(relativePath ?? string.Empty);
            lock (_gate)
            {
                return _active.ContainsKey(norm) ||
                       (_lastEnded.TryGetValue(norm, out var ended) && ended > stamp);
            }
        }

        private void End(string norm)
        {
            lock (_gate)
            {
                if (_active.TryGetValue(norm, out var n))
                {
                    if (n <= 1) _active.Remove(norm);
                    else _active[norm] = n - 1;
                }
                _lastEnded[norm] = ++_clock;
            }
        }

        private sealed class Scope : IDisposable
        {
            private LocalOperationTracker? _owner;
            private readonly string _norm;

            public Scope(LocalOperationTracker owner, string norm)
            {
                _owner = owner;
                _norm = norm;
            }

            public void Dispose()
            {
                var owner = System.Threading.Interlocked.Exchange(ref _owner, null);
                owner?.End(_norm);
            }
        }
    }
}

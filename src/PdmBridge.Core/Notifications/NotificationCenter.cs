using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Notifications
{
    public enum NotificationKind
    {
        /// <summary>Başka biri bir dosyayı check-out etti.</summary>
        CheckedOutByOther,
        /// <summary>Kontrole gönderdiğiniz dosya onaylandı.</summary>
        Approved,
        /// <summary>Kontrole gönderdiğiniz dosya reddedildi (elle ya da otomatik).</summary>
        Rejected,
        /// <summary>Onaylayabileceğiniz yeni bir dosya kontrole geldi.</summary>
        AwaitingYourApproval,
        /// <summary>Sizdeki check-out başka biri tarafından kaldırıldı (zorla kilit açma).</summary>
        LockRemoved,
        /// <summary>Senkron, check-out edilmeden değiştirilmiş bir dosyanın kopyasını sakladı.</summary>
        Conflict,
        /// <summary>Güvenlik / ayar uyarısı.</summary>
        Warning
    }

    public sealed class AppNotification
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public NotificationKind Kind { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string FileId { get; set; } = string.Empty;
    }

    /// <summary>Bir dosyanın bildirim için gereken son bilinen hali.</summary>
    public sealed class FileSnapshot
    {
        public string RelativePath { get; set; } = string.Empty;
        public string LockOwnerEmail { get; set; } = string.Empty;
        public WorkflowState State { get; set; }
        public int Version { get; set; }

        public static FileSnapshot Of(VaultFile f) => new FileSnapshot
        {
            RelativePath = f.RelativePath,
            LockOwnerEmail = f.LockOwnerEmail ?? string.Empty,
            State = f.State,
            Version = f.Version
        };
    }

    /// <summary>
    /// Son bilinen hal ile senkron sonrası hal karşılaştırılarak bildirim üretilir. Kendi işlemlerinizden bildirim gelmez:
    /// her işlemden sonra son bilinen hal yerel kayıtlarla güncellenir (<see cref="NotificationCenter.Rebaseline"/>).
    /// </summary>
    public static class NotificationDetector
    {
        public static List<AppNotification> Detect(
            IReadOnlyDictionary<string, FileSnapshot> previous,
            IEnumerable<VaultFile> current,
            string myEmail,
            Func<VaultFile, bool> canApprove,
            ICollection<string> mySubmitted)
        {
            var result = new List<AppNotification>();
            bool Me(string? email) => !string.IsNullOrWhiteSpace(email) &&
                                      string.Equals(email!.Trim(), myEmail?.Trim(), StringComparison.OrdinalIgnoreCase);

            foreach (var f in current)
            {
                if (string.IsNullOrEmpty(f.FileId) || !previous.TryGetValue(f.FileId, out var p))
                    continue; // yeni dosya ya da ilk görüş: bildirim yok
                var name = Path.GetFileName(f.RelativePath);
                AppNotification N(NotificationKind kind, string title, string text) => new AppNotification
                {
                    Kind = kind,
                    Title = title,
                    Text = text,
                    RelativePath = f.RelativePath,
                    FileId = f.FileId
                };

                // Check-out: başka biri kilitledi (isim yazılır).
                bool lockedNow = !string.IsNullOrWhiteSpace(f.LockOwnerEmail);
                if (lockedNow && !Me(f.LockOwnerEmail) &&
                    !string.Equals(p.LockOwnerEmail, f.LockOwnerEmail, StringComparison.OrdinalIgnoreCase))
                {
                    var who = string.IsNullOrWhiteSpace(f.LockOwnerDisplayName) ? f.LockOwnerEmail : f.LockOwnerDisplayName;
                    result.Add(N(NotificationKind.CheckedOutByOther, "✎ Check-out",
                        $"{who}, {name} dosyasını check-out etti."));
                }

                // Sizdeki kilit başkası tarafından kaldırıldı (kendi check-in / undo işlemleriniz bildirim üretmez).
                if (Me(p.LockOwnerEmail) && !Me(f.LockOwnerEmail) && f.Version == p.Version)
                {
                    result.Add(N(NotificationKind.LockRemoved, "⚠ Check-out'unuz kaldırıldı",
                        $"{name} dosyasındaki check-out'unuz başka biri tarafından kaldırıldı. Kaydedilmemiş değişiklikleriniz varsa " +
                        "dosyayı kapatmadan önce Farklı Kaydet ile kenara alın."));
                }

                // Kontrole gönderdiğiniz dosya onaylandı / reddedildi.
                bool mine = mySubmitted.Contains(f.FileId) || Me(f.LastCheckInBy);
                if (p.State != WorkflowState.Onaylandi && f.State == WorkflowState.Onaylandi && mine && !Me(f.ApprovedBy))
                {
                    result.Add(N(NotificationKind.Approved, "✔ Onaylandı", $"{name} onaylandı (Rev {f.Revision})."));
                    mySubmitted.Remove(f.FileId);
                }
                if (p.State == WorkflowState.Kontrolde && f.State == WorkflowState.Calismada && Me(f.RejectedFor))
                {
                    result.Add(N(NotificationKind.Rejected, "↩ Reddedildi",
                        $"{name} kontrolden geri döndü. Notu görmek için tıklayın."));
                    mySubmitted.Remove(f.FileId);
                }

                // Onaylayabileceğiniz yeni dosya kontrole geldi.
                if (p.State != WorkflowState.Kontrolde && f.State == WorkflowState.Kontrolde && canApprove(f) && !Me(f.LastCheckInBy))
                {
                    result.Add(N(NotificationKind.AwaitingYourApproval, "✉ Onay bekliyor",
                        $"{name} kontrole gönderildi; onayınızı bekliyor."));
                }
            }
            return result;
        }
    }

    /// <summary>
    /// Bildirimler ve son bilinen dosya halleri; %LOCALAPPDATA%\PdmBridge\notifications.json'da saklanır. Bildirim kullanıcı
    /// kapatana kadar kalır (uygulama kapanıp açılsa da). Uygulama kapalıyken olan değişiklikler de açılışta bildirilir.
    /// </summary>
    public sealed class NotificationCenter
    {
        private sealed class State
        {
            public List<AppNotification> Items { get; set; } = new List<AppNotification>();
            public Dictionary<string, FileSnapshot> Snapshot { get; set; } = new Dictionary<string, FileSnapshot>();
            public List<string> MySubmitted { get; set; } = new List<string>();
            public bool HasBaseline { get; set; }
        }

        private const int MaxItems = 200;
        private readonly string _path;
        private readonly object _gate = new object();
        private State _state;

        public event EventHandler? Changed;

        public NotificationCenter(string path)
        {
            _path = path;
            _state = Load(path);
        }

        public IReadOnlyList<AppNotification> Items
        {
            get
            {
                lock (_gate)
                    return _state.Items.OrderByDescending(i => i.CreatedUtc).ToList();
            }
        }

        /// <summary>Senkron sonrası: değişiklikleri bildirime çevirir. İlk çalıştırmada yalnızca son bilinen hal kaydedilir.</summary>
        public List<AppNotification> ProcessSync(IReadOnlyCollection<VaultFile> files, string myEmail, Func<VaultFile, bool> canApprove)
        {
            List<AppNotification> added;
            lock (_gate)
            {
                if (_state.HasBaseline)
                {
                    var submitted = new HashSet<string>(_state.MySubmitted, StringComparer.Ordinal);
                    added = NotificationDetector.Detect(_state.Snapshot, files, myEmail, canApprove, submitted);
                    _state.MySubmitted = submitted.ToList();
                    _state.Items.AddRange(added);
                }
                else
                {
                    added = new List<AppNotification>();
                }
                TakeSnapshot(files);
                Trim();
                Save();
            }
            if (added.Count > 0)
                Changed?.Invoke(this, EventArgs.Empty);
            return added;
        }

        /// <summary>
        /// Kendi işleminizden sonra: dokunulan dosyaların son bilinen hali yerel kayıtlara eşitlenir, o değişiklikten
        /// bildirim gelmez. Diğer dosyalara dokunulmaz (aynı anda başkasının yaptığı değişiklik bildirilmeye devam eder).
        /// </summary>
        public void Rebaseline(IEnumerable<VaultFile> touched)
        {
            lock (_gate)
            {
                if (!_state.HasBaseline)
                    return;
                foreach (var f in touched.Where(x => !string.IsNullOrEmpty(x.FileId)))
                    _state.Snapshot[f.FileId] = FileSnapshot.Of(f);
                Save();
            }
        }

        /// <summary>Kontrole gönderdiğiniz dosyalar: onaylanınca bildirim gelir.</summary>
        public void RememberSubmitted(IEnumerable<string> fileIds)
        {
            lock (_gate)
            {
                foreach (var id in fileIds.Where(i => !string.IsNullOrEmpty(i)))
                {
                    if (!_state.MySubmitted.Contains(id))
                        _state.MySubmitted.Add(id);
                }
                Save();
            }
        }

        public void Add(NotificationKind kind, string title, string text, string relativePath = "", string fileId = "")
        {
            lock (_gate)
            {
                _state.Items.Add(new AppNotification { Kind = kind, Title = title, Text = text, RelativePath = relativePath, FileId = fileId });
                Trim();
                Save();
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Dismiss(string id)
        {
            lock (_gate)
            {
                if (_state.Items.RemoveAll(i => i.Id == id) == 0)
                    return;
                Save();
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Bir dosyanın belirli türdeki bildirimlerini kapatır (ör. çakışmaya karar verildi).</summary>
        public void DismissFor(NotificationKind kind, string relativePath)
        {
            lock (_gate)
            {
                if (_state.Items.RemoveAll(i => i.Kind == kind &&
                        string.Equals(i.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)) == 0)
                    return;
                Save();
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void DismissAll()
        {
            lock (_gate)
            {
                if (_state.Items.Count == 0)
                    return;
                _state.Items.Clear();
                Save();
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void TakeSnapshot(IReadOnlyCollection<VaultFile> files)
        {
            _state.Snapshot = files.Where(f => !string.IsNullOrEmpty(f.FileId))
                .GroupBy(f => f.FileId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => FileSnapshot.Of(g.First()), StringComparer.Ordinal);
            _state.HasBaseline = true;
        }

        private void Trim()
        {
            if (_state.Items.Count > MaxItems)
                _state.Items = _state.Items.OrderByDescending(i => i.CreatedUtc).Take(MaxItems).ToList();
        }

        private static State Load(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State();
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Bildirimler okunamadı, sıfırdan başlanıyor: {path}", ex);
            }
            return new State();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
                if (File.Exists(_path))
                    File.Replace(tmp, _path, null);
                else
                    File.Move(tmp, _path);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Bildirimler kaydedilemedi: {_path}", ex);
            }
        }
    }
}

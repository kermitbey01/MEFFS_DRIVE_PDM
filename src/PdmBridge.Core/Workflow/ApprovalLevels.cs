using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Workflow
{
    /// <summary>Bekleyen Onaylar'da bir dosyanın seviyesi ve neden beklediği.</summary>
    public sealed class ApprovalItem
    {
        public VaultFile File { get; set; } = new VaultFile();

        /// <summary>
        /// 1 = birincil: onaylanmamış alt dosyası yok (parça ya da bütün parçaları onaylı montaj), hemen onaylanabilir.
        /// 2 = ikincil: onaylanmamış alt dosyaları birincil seviyede bekliyor. 3 = üçüncül … (alt montajların üstü).
        /// </summary>
        public int Level { get; set; } = 1;

        /// <summary>Kontrolde bekleyen, önce onaylanması gereken alt dosyalar.</summary>
        public List<VaultFile> WaitingFor { get; } = new List<VaultFile>();

        /// <summary>Onaylanamamasının, kontrolde olmayan nedenleri (alt dosya Çalışmada/İptal ya da kasada yok).</summary>
        public List<string> Blockers { get; } = new List<string>();

        public bool CanApproveNow => WaitingFor.Count == 0 && Blockers.Count == 0;
    }

    /// <summary>"Alt parçaları da kontrole gönder" seçeneğinde hangi alt dosyanın ne olacağı.</summary>
    public sealed class ChildSubmitPlan
    {
        /// <summary>Çalışmada, kilitsiz: montajla birlikte kontrole gönderilecek.</summary>
        public List<VaultFile> ToSubmit { get; } = new List<VaultFile>();
        /// <summary>Zaten onaylı: tekrar onaya gelmez, revizyonu değişmez.</summary>
        public List<VaultFile> AlreadyApproved { get; } = new List<VaultFile>();
        /// <summary>Zaten kontrolde.</summary>
        public List<VaultFile> AlreadyInReview { get; } = new List<VaultFile>();
        /// <summary>Gönderilemeyenler ve nedeni (check-out durumda, iptal edilmiş, kasada yok).</summary>
        public List<(string Name, string Reason)> CannotSubmit { get; } = new List<(string, string)>();

        public bool IsEmpty => ToSubmit.Count + AlreadyApproved.Count + AlreadyInReview.Count + CannotSubmit.Count == 0;
    }

    /// <summary>
    /// Katmanlı onay: bir montaj ya da çizim, kullandığı her dosya onaylanmadan onaylanamaz (bkz. WorkflowEngine).
    /// Bekleyen Onaylar bu kurala göre seviyelere ayrılır; onaylı alt dosyalar hesaba katılmaz.
    /// <paramref name="depsOf"/> dosyanın (tüm seviyelerdeki) bağımlılıklarını verir (referans dizini).
    /// </summary>
    public static class ApprovalLevels
    {
        public static List<ApprovalItem> Compute(
            IReadOnlyCollection<VaultFile> pending,
            IReadOnlyCollection<VaultFile> allFiles,
            Func<VaultFile, IEnumerable<FileReferenceRecord>> depsOf)
        {
            var byId = Index(allFiles, out var byPath);
            var pendingIds = new HashSet<string>(pending.Select(p => p.FileId), StringComparer.Ordinal);
            var items = pending.ToDictionary(p => p.FileId, p => new ApprovalItem { File = p }, StringComparer.Ordinal);

            foreach (var item in items.Values)
            {
                foreach (var d in depsOf(item.File))
                {
                    var dep = Resolve(d, byId, byPath);
                    if (dep == null)
                    {
                        item.Blockers.Add($"{Path.GetFileName(d.RelativePath)} kasada bulunamadı");
                        continue;
                    }
                    if (dep.FileId == item.File.FileId || dep.State == WorkflowState.Onaylandi)
                        continue;
                    if (pendingIds.Contains(dep.FileId))
                    {
                        if (!item.WaitingFor.Any(w => w.FileId == dep.FileId))
                            item.WaitingFor.Add(dep);
                    }
                    else
                    {
                        item.Blockers.Add(dep.State == WorkflowState.Iptal
                            ? $"{Path.GetFileName(dep.RelativePath)} iptal edilmiş"
                            : $"{Path.GetFileName(dep.RelativePath)} {dep.State.ToDisplayText()} (kontrole gönderilmemiş ya da reddedilmiş)");
                    }
                }
            }

            // Seviye: 1 + bekleyen alt dosyaların en yüksek seviyesi (döngüye karşı korumalı).
            var memo = new Dictionary<string, int>(StringComparer.Ordinal);
            int LevelOf(string id, HashSet<string> visiting)
            {
                if (memo.TryGetValue(id, out var l))
                    return l;
                if (!visiting.Add(id))
                    return 1;
                var it = items[id];
                int level = 1 + it.WaitingFor.Select(w => LevelOf(w.FileId, visiting)).DefaultIfEmpty(0).Max();
                visiting.Remove(id);
                memo[id] = level;
                return level;
            }
            foreach (var item in items.Values)
                item.Level = LevelOf(item.File.FileId, new HashSet<string>(StringComparer.Ordinal));

            return items.Values
                .OrderBy(i => i.Level)
                .ThenBy(i => i.File.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Seçili montajların alt dosyalarından hangileri birlikte kontrole gönderilecek.</summary>
        public static ChildSubmitPlan PlanChildSubmit(
            IReadOnlyCollection<VaultFile> roots,
            IReadOnlyCollection<VaultFile> allFiles,
            Func<VaultFile, IEnumerable<FileReferenceRecord>> depsOf)
        {
            var plan = new ChildSubmitPlan();
            var byId = Index(allFiles, out var byPath);
            var rootIds = new HashSet<string>(roots.Select(r => r.FileId), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in roots)
            {
                foreach (var d in depsOf(root))
                {
                    var dep = Resolve(d, byId, byPath);
                    var key = dep?.FileId ?? d.RelativePath;
                    if (string.IsNullOrEmpty(key) || !seen.Add(key) || (dep != null && rootIds.Contains(dep.FileId)))
                        continue;
                    if (dep == null)
                    {
                        plan.CannotSubmit.Add((Path.GetFileName(d.RelativePath), "kasada bulunamadı"));
                        continue;
                    }
                    var name = Path.GetFileName(dep.RelativePath);
                    switch (dep.State)
                    {
                        case WorkflowState.Onaylandi:
                            plan.AlreadyApproved.Add(dep);
                            break;
                        case WorkflowState.Kontrolde:
                            plan.AlreadyInReview.Add(dep);
                            break;
                        case WorkflowState.Iptal:
                            plan.CannotSubmit.Add((name, "iptal edilmiş; bu montaj onaylanamaz, montajdan çıkarılmalı ya da geri alınmalı"));
                            break;
                        default:
                            if (dep.IsLocked)
                            {
                                var who = string.IsNullOrEmpty(dep.LockOwnerDisplayName) ? dep.LockOwnerEmail : dep.LockOwnerDisplayName;
                                plan.CannotSubmit.Add((name, $"{who} tarafından check-out edilmiş; önce check-in yapılmalı"));
                            }
                            else
                                plan.ToSubmit.Add(dep);
                            break;
                    }
                }
            }
            return plan;
        }

        public static string LevelTitle(int level)
        {
            switch (level)
            {
                case 1: return "Birincil onaylar";
                case 2: return "İkincil onaylar";
                case 3: return "Üçüncül onaylar";
                case 4: return "Dördüncül onaylar";
                default: return $"{level}. seviye onaylar";
            }
        }

        private static Dictionary<string, VaultFile> Index(IReadOnlyCollection<VaultFile> allFiles, out Dictionary<string, VaultFile> byPath)
        {
            var byId = new Dictionary<string, VaultFile>(StringComparer.Ordinal);
            byPath = new Dictionary<string, VaultFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in allFiles)
            {
                if (!string.IsNullOrEmpty(f.FileId))
                    byId[f.FileId] = f;
                byPath[VaultPathResolver.Normalize(f.RelativePath)] = f;
            }
            return byId;
        }

        private static VaultFile? Resolve(FileReferenceRecord d, Dictionary<string, VaultFile> byId, Dictionary<string, VaultFile> byPath)
        {
            if (!string.IsNullOrEmpty(d.FileId) && byId.TryGetValue(d.FileId, out var f))
                return f;
            return !string.IsNullOrEmpty(d.RelativePath) && byPath.TryGetValue(VaultPathResolver.Normalize(d.RelativePath), out var p) ? p : null;
        }
    }
}

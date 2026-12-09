using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Sync;

namespace PdmBridge.Core.Vault
{
    /// <summary>"Kasaya Al": kasa dışındaki bir dosya için ne yapılacağı.</summary>
    public enum ImportAction
    {
        /// <summary>Dosya kasaya, seçilen klasöre kopyalanır; montajlar bu kopyaya bağlanır.</summary>
        CopyToVault = 0,
        /// <summary>Dosya zaten kasada; olduğu yerde kalır.</summary>
        KeepInPlace = 1,
        /// <summary>Kasada aynı isimli (genelde aynı içerikli) dosya var; montajlar ona bağlanır, dışarıdaki kopya kullanılmaz.</summary>
        UseExisting = 2,
        /// <summary>Kasaya alınmaz; montaj bu dosyayı kasa dışındaki yerinden aramaya devam eder.</summary>
        Exclude = 3
    }

    public enum ImportFileKind
    {
        Part,
        Assembly,
        Drawing,
        Other
    }

    public enum ImportIssueSeverity
    {
        Warning,
        Error
    }

    public sealed class ImportIssue
    {
        public ImportIssue(ImportIssueSeverity severity, string message)
        {
            Severity = severity;
            Message = message;
        }

        public ImportIssueSeverity Severity { get; }
        public string Message { get; }
        public override string ToString() => Message;
    }

    /// <summary>SOLIDWORKS'ten toplanan bir dosya: tam yolu ve onu kullanan montajlar.</summary>
    public sealed class ImportSourceFile
    {
        public string SourcePath { get; set; } = string.Empty;
        public List<string> ParentPaths { get; set; } = new List<string>();
    }

    /// <summary>Kasa hakkında planlayıcının bilmesi gerekenler (Agent'tan gelir).</summary>
    public sealed class VaultImportContext
    {
        public string LocalVaultRoot { get; set; } = string.Empty;
        /// <summary>Dosya konabilecek kasa klasörleri (kasa köküne göre, "/" ile).</summary>
        public IReadOnlyList<string> FolderOptions { get; set; } = Array.Empty<string>();
        /// <summary>Kasadaki mevcut dosyalar (kasa köküne göre, "/" ile).</summary>
        public IReadOnlyList<string> ExistingFiles { get; set; } = Array.Empty<string>();
        /// <summary>İçerik karşılaştırması (testlerde değiştirilebilir).</summary>
        public Func<string, string>? ComputeHash { get; set; }
        /// <summary>Hedef dosya diskte var mı (testlerde değiştirilebilir).</summary>
        public Func<string, bool>? FileExists { get; set; }
    }

    public sealed class ImportPlanItem
    {
        public string SourcePath { get; set; } = string.Empty;
        public string SourceFileName => Path.GetFileName(SourcePath);
        public ImportFileKind Kind { get; set; }
        public bool IsTopLevel { get; set; }
        /// <summary>Üst montajdan uzaklık (üst montaj 0). Check-in sırası için: en derindekiler önce.</summary>
        public int Depth { get; set; }
        public List<string> ParentPaths { get; set; } = new List<string>();

        public ImportAction Action { get; set; }
        /// <summary>Hedef klasör (kasa köküne göre). Boşsa seçilmemiş demektir.</summary>
        public string TargetFolder { get; set; } = string.Empty;
        /// <summary>Hedef dosya adı. İleride dosya adı oluşturucu burayı dolduracak.</summary>
        public string TargetFileName { get; set; } = string.Empty;
        /// <summary>Kasaya alınırken girilen açıklama (isteğe bağlı); ilk check-in'de kasaya yazılır.</summary>
        public string Description { get; set; } = string.Empty;

        /// <summary>Dosya zaten kasadaysa kasa köküne göre yolu.</summary>
        public string? InVaultRelativePath { get; set; }
        /// <summary>Kasada aynı isimli dosya varsa yolu.</summary>
        public string? ExistingSameNameRelativePath { get; set; }
        public bool ExistingIsIdentical { get; set; }
        public bool IsToolbox { get; set; }

        /// <summary>Kullanıcı klasörü elle değiştirdiyse true; üst montajın klasörü değişince bu satır izlemez.</summary>
        public bool FolderSetByUser { get; set; }
        /// <summary>Klasör, üst montajın klasöründen alındıysa true (üst değişince birlikte değişir).</summary>
        public bool FolderFollowsParent { get; set; }

        public string SuggestionReason { get; set; } = string.Empty;
        public List<ImportIssue> Issues { get; } = new List<ImportIssue>();

        public bool HasErrors => Issues.Any(i => i.Severity == ImportIssueSeverity.Error);

        /// <summary>İşlemden sonra montajların bağlanacağı yol (kasa köküne göre). Exclude için null.</summary>
        public string? FinalRelativePath
        {
            get
            {
                switch (Action)
                {
                    case ImportAction.CopyToVault:
                        return string.IsNullOrWhiteSpace(TargetFileName)
                            ? null
                            : VaultPathResolver.Normalize(
                                string.IsNullOrEmpty(TargetFolder) ? TargetFileName : TargetFolder + "/" + TargetFileName);
                    case ImportAction.KeepInPlace:
                        return InVaultRelativePath;
                    case ImportAction.UseExisting:
                        return ExistingSameNameRelativePath;
                    default:
                        return null;
                }
            }
        }

        public IEnumerable<ImportAction> AllowedActions
        {
            get
            {
                if (InVaultRelativePath != null)
                {
                    yield return ImportAction.KeepInPlace;
                    yield break;
                }

                yield return ImportAction.CopyToVault;
                if (ExistingSameNameRelativePath != null)
                    yield return ImportAction.UseExisting;
                if (!IsTopLevel)
                    yield return ImportAction.Exclude;
            }
        }
    }

    public sealed class ImportPlan
    {
        public string TopLevelPath { get; set; } = string.Empty;
        public List<ImportPlanItem> Items { get; } = new List<ImportPlanItem>();
        public IReadOnlyList<string> FolderOptions { get; set; } = Array.Empty<string>();
        public string LocalVaultRoot { get; set; } = string.Empty;

        public ImportPlanItem? TopLevel => Items.FirstOrDefault(i => i.IsTopLevel);
        public bool HasErrors => Items.Any(i => i.HasErrors);

        public string ToFullPath(string relativePath) =>
            Path.Combine(LocalVaultRoot, VaultPathResolver.Normalize(relativePath).Replace('/', Path.DirectorySeparatorChar));

        /// <summary>Check-in sırası: önce parçalar, sonra alt montajlar, en son üst montaj.</summary>
        public IReadOnlyList<ImportPlanItem> CheckInOrder() =>
            Items.Where(i => i.Action == ImportAction.CopyToVault)
                 .OrderByDescending(i => i.Depth)
                 .ThenBy(i => i.Kind == ImportFileKind.Drawing ? 2 : i.Kind == ImportFileKind.Assembly ? 1 : 0) // resimler en son
                 .ToList();

        public ImportPlanItem? Find(string sourcePath) =>
            Items.FirstOrDefault(i => string.Equals(i.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));

        public IEnumerable<ImportPlanItem> ChildrenOf(ImportPlanItem parent) =>
            Items.Where(i => i.ParentPaths.Any(p => string.Equals(p, parent.SourcePath, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Kasa dışındaki bir montajı ve parçalarını kasaya almak için plan çıkarır: her dosya için ne yapılacağını ve
    /// hangi klasöre gideceğini önerir, sorunları (aynı isim, klasör seçilmemiş, çakışma) işaretler.
    /// Kullanıcı öneriyi değiştirdikten sonra <see cref="Validate"/> tekrar çağrılır.
    /// </summary>
    public static class VaultImportPlanner
    {
        private static readonly string[] ToolboxMarkers =
        {
            @"\SOLIDWORKS Data\",
            @"\SolidWorks Data\",
            @"\Toolbox\"
        };

        // Alt takım klasörlerinin altındaki tür klasörleri (standart: 01_Parts, 02_Subassemblies, 03_Drawings; eski adlar da tanınır).
        private static readonly IReadOnlyList<string> PartFolderNames = StandardVaultLayout.PartFolderNames;
        private static readonly IReadOnlyList<string> AssemblyFolderNames = StandardVaultLayout.AssemblyFolderNames;
        private static readonly IReadOnlyList<string> DrawingFolderNames = StandardVaultLayout.DrawingFolderNames;
        private static readonly IReadOnlyList<string> KindFolderNames = StandardVaultLayout.AllKindFolderNames;

        /// <summary>
        /// Montajın klasöründen, alt dosyanın türüne uygun klasörü türetir: "MEF27/20_SU_Suspension" (ya da
        /// "MEF27/20_SU_Suspension/00_Master") altındaki bir parça için kasada "MEF27/20_SU_Suspension/01_Parts" varsa orası.
        /// Uygun tür klasörü yoksa montajın klasörü.
        /// </summary>
        internal static string KindFolder(string baseFolder, ImportFileKind kind, IReadOnlyList<string> folderOptions)
        {
            var norm = VaultPathResolver.Normalize(baseFolder);
            if (string.IsNullOrEmpty(norm))
                return norm;

            var names = kind == ImportFileKind.Part ? PartFolderNames
                : kind == ImportFileKind.Assembly ? AssemblyFolderNames
                : kind == ImportFileKind.Drawing ? DrawingFolderNames
                : null;
            if (names == null)
                return norm;

            var root = KindFolderNames.Contains(LastSegment(norm), StringComparer.OrdinalIgnoreCase) ? Parent(norm) : norm;
            foreach (var n in names)
            {
                var candidate = string.IsNullOrEmpty(root) ? n : root + "/" + n;
                var match = folderOptions.FirstOrDefault(f =>
                    string.Equals(VaultPathResolver.Normalize(f), candidate, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return VaultPathResolver.Normalize(match);
            }
            return norm;
        }

        public static ImportFileKind KindOf(string path)
        {
            switch ((Path.GetExtension(path) ?? string.Empty).ToLowerInvariant())
            {
                case ".sldprt": return ImportFileKind.Part;
                case ".sldasm": return ImportFileKind.Assembly;
                case ".slddrw": return ImportFileKind.Drawing;
                default: return ImportFileKind.Other;
            }
        }

        public static bool LooksLikeToolbox(string path) =>
            ToolboxMarkers.Any(m => path.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>
        /// SOLIDWORKS sanal bileşeni mi? Sanal bileşenler montaj dosyasının içinde saklanır; montaj açıkken SOLIDWORKS onları
        /// geçici klasöre ("%TEMP%\swxNNNN\VC~~\Montaj\Bileşen^Montaj.SLDPRT") açar. Ayrı bir dosya değildir: kasaya
        /// kopyalanmaz, Pack and Go'da hedef yolu verilmez (verilirse SetDocumentSaveToNames tüm listeyi reddeder).
        /// </summary>
        public static bool IsVirtualComponentPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            var p = path!.Replace('/', '\\');
            if (p.IndexOf(@"\VC~~\", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // Sanal bileşen adı "Bileşen^ÜstMontaj.uzantı" biçimindedir; geçici klasör dışında '^' içeren ad gerçek bir dosya olabilir.
            var name = p.Substring(p.LastIndexOf('\\') + 1);
            if (name.IndexOf('^') < 0)
                return false;
            if (!Path.IsPathRooted(p))
                return true;
            var temp = Path.GetTempPath().Replace('/', '\\').TrimEnd('\\') + "\\";
            return p.StartsWith(temp, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Tam yol kasanın içindeyse kasa köküne göre yolunu döner, değilse null.</summary>
        public static string? ToVaultRelative(string localVaultRoot, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(localVaultRoot) || string.IsNullOrWhiteSpace(fullPath))
                return null;

            var root = Path.GetFullPath(localVaultRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(fullPath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return null;

            var rel = VaultPathResolver.Normalize(full.Substring(root.Length));
            return VaultPathResolver.IsLocalTrashPath(rel) ? null : rel;
        }

        public static ImportPlan BuildPlan(string topLevelPath, IReadOnlyList<ImportSourceFile> sources, VaultImportContext ctx)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            var hash = ctx.ComputeHash ?? SyncEngine.ComputeFileMd5;

            var plan = new ImportPlan
            {
                TopLevelPath = topLevelPath,
                FolderOptions = ctx.FolderOptions,
                LocalVaultRoot = ctx.LocalVaultRoot
            };

            var existingByName = ctx.ExistingFiles
                .GroupBy(f => Path.GetFileName(f) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            // Üst montaj listede yoksa ekle; aynı dosya iki kez gelirse birleştir.
            var all = new List<ImportSourceFile>();
            var seen = new Dictionary<string, ImportSourceFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in new[] { new ImportSourceFile { SourcePath = topLevelPath } }.Concat(sources))
            {
                if (string.IsNullOrWhiteSpace(s.SourcePath))
                    continue;
                // Sanal bileşenler montajın içinde taşınır; ayrı dosya olarak plana girmez.
                if (IsVirtualComponentPath(s.SourcePath))
                    continue;
                if (seen.TryGetValue(s.SourcePath, out var prev))
                {
                    foreach (var p in s.ParentPaths)
                        if (!IsVirtualComponentPath(p) && !prev.ParentPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                            prev.ParentPaths.Add(p);
                    continue;
                }
                var copy = new ImportSourceFile
                {
                    SourcePath = s.SourcePath,
                    ParentPaths = s.ParentPaths.Where(p => !IsVirtualComponentPath(p)).ToList()
                };
                seen[s.SourcePath] = copy;
                all.Add(copy);
            }

            // 1) Klasörden bağımsız kararlar: kasada mı, toolbox mu, kasada aynı isimli var mı.
            foreach (var s in all)
            {
                var item = new ImportPlanItem
                {
                    SourcePath = s.SourcePath,
                    Kind = KindOf(s.SourcePath),
                    IsTopLevel = string.Equals(s.SourcePath, topLevelPath, StringComparison.OrdinalIgnoreCase),
                    ParentPaths = s.ParentPaths.Where(p => !string.Equals(p, s.SourcePath, StringComparison.OrdinalIgnoreCase)).ToList(),
                    TargetFileName = Path.GetFileName(s.SourcePath)
                };
                plan.Items.Add(item);

                item.InVaultRelativePath = ToVaultRelative(ctx.LocalVaultRoot, s.SourcePath);
                if (item.InVaultRelativePath != null)
                {
                    item.Action = ImportAction.KeepInPlace;
                    item.TargetFolder = Parent(item.InVaultRelativePath);
                    item.SuggestionReason = "Zaten kasada";
                    continue;
                }

                if (!item.IsTopLevel && LooksLikeToolbox(s.SourcePath))
                {
                    item.IsToolbox = true;
                    item.Action = ImportAction.Exclude;
                    item.SuggestionReason = "Toolbox parçası, ortak kütüphanede kalır";
                    continue;
                }

                if (existingByName.TryGetValue(item.SourceFileName, out var sameName) && sameName.Count > 0)
                {
                    item.ExistingSameNameRelativePath = sameName[0];
                    item.ExistingIsIdentical = SafeIdentical(hash, s.SourcePath, Path.Combine(ctx.LocalVaultRoot,
                        sameName[0].Replace('/', Path.DirectorySeparatorChar)));

                    if (item.ExistingIsIdentical && !item.IsTopLevel)
                    {
                        item.Action = ImportAction.UseExisting;
                        item.TargetFolder = Parent(sameName[0]);
                        item.SuggestionReason = "Kasada birebir aynısı var: " + sameName[0];
                        continue;
                    }
                }

                item.Action = ImportAction.CopyToVault;
            }

            // 2) Derinlik (üst montajdan uzaklık) ve klasör önerisi: üstten aşağı.
            AssignDepths(plan);
            foreach (var item in plan.Items.OrderBy(i => i.Depth))
            {
                if (item.Action != ImportAction.CopyToVault)
                    continue;
                SuggestFolder(plan, item);
            }

            Validate(plan, ctx);
            return plan;
        }

        /// <summary>Üst montajın klasörü değişince, klasörünü ondan alan alt dosyaları da günceller (elle seçilenlere dokunmaz).</summary>
        public static void PropagateFolder(ImportPlan plan, ImportPlanItem parent)
        {
            var queue = new Queue<ImportPlanItem>();
            queue.Enqueue(parent);
            var visited = new HashSet<ImportPlanItem>();
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (!visited.Add(p))
                    continue;
                foreach (var child in plan.ChildrenOf(p))
                {
                    if (child.Action != ImportAction.CopyToVault || child.FolderSetByUser || !child.FolderFollowsParent)
                        continue;
                    var parentFolder = p.Action == ImportAction.CopyToVault ? p.TargetFolder : Parent(p.FinalRelativePath ?? string.Empty);
                    child.TargetFolder = KindFolder(parentFolder, child.Kind, plan.FolderOptions);
                    child.SuggestionReason = FollowReason(p, child);
                    queue.Enqueue(child);
                }
            }
        }

        /// <summary>Planın tamamını kontrol eder ve her satırın sorun listesini yeniler.</summary>
        public static void Validate(ImportPlan plan, VaultImportContext ctx)
        {
            var fileExists = ctx.FileExists ?? File.Exists;
            var hash = ctx.ComputeHash ?? SyncEngine.ComputeFileMd5;
            var folderSet = new HashSet<string>(ctx.FolderOptions.Select(VaultPathResolver.Normalize), StringComparer.OrdinalIgnoreCase);

            foreach (var item in plan.Items)
                item.Issues.Clear();

            // Planın sonunda kasada aynı isimle kaç farklı dosya olacak? (SOLIDWORKS aynı isimli iki dosyayı aynı anda açamaz.)
            var finalPathsByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            void AddFinal(string rel)
            {
                var name = Path.GetFileName(rel) ?? string.Empty;
                if (!finalPathsByName.TryGetValue(name, out var set))
                    finalPathsByName[name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(VaultPathResolver.Normalize(rel));
            }
            foreach (var f in ctx.ExistingFiles)
                AddFinal(f);
            foreach (var item in plan.Items)
            {
                var final = item.FinalRelativePath;
                if (final != null && item.Action == ImportAction.CopyToVault)
                    AddFinal(final);
            }

            var targetCounts = plan.Items
                .Where(i => i.Action == ImportAction.CopyToVault && i.FinalRelativePath != null)
                .GroupBy(i => i.FinalRelativePath!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            foreach (var item in plan.Items)
            {
                if (!item.AllowedActions.Contains(item.Action))
                    item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Bu dosya için geçersiz işlem."));

                switch (item.Action)
                {
                    case ImportAction.CopyToVault:
                        ValidateCopy(plan, item, folderSet, fileExists, hash, finalPathsByName, targetCounts);
                        break;

                    case ImportAction.UseExisting:
                        if (!item.ExistingIsIdentical)
                        {
                            item.Issues.Add(new ImportIssue(ImportIssueSeverity.Warning,
                                "Kasadaki dosya bu dosyayla aynı değil; montaj kasadaki sürüme bağlanacak."));
                        }
                        break;

                    case ImportAction.Exclude:
                        if (!item.IsToolbox)
                        {
                            item.Issues.Add(new ImportIssue(ImportIssueSeverity.Warning,
                                "Kasaya alınmayacak; montaj bu dosyayı şu anki yerinde arar, başka bilgisayarlarda bulunamaz."));
                        }
                        break;
                }
            }

            // Kasadaki bir montajın alt dosyası yer değiştirecekse o montajın da yeniden kaydedilmesi gerekir; bu sürümde desteklenmiyor.
            foreach (var item in plan.Items.Where(i => i.Action == ImportAction.KeepInPlace && i.Kind == ImportFileKind.Assembly))
            {
                var moving = plan.ChildrenOf(item)
                    .Where(c => c.Action == ImportAction.CopyToVault || c.Action == ImportAction.UseExisting)
                    .Select(c => c.SourceFileName)
                    .ToList();
                if (moving.Count > 0)
                {
                    item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error,
                        "Bu montaj zaten kasada ama kasa dışındaki dosyalara bağlı (" + string.Join(", ", moving.Take(3)) +
                        (moving.Count > 3 ? ", ..." : "") + "). Bu montajın linkleri şimdilik otomatik düzeltilemiyor: " +
                        "bu dosyaları kasaya ayrıca alıp montajda elle değiştirin."));
                }
            }
        }

        private static void ValidateCopy(
            ImportPlan plan,
            ImportPlanItem item,
            HashSet<string> folderSet,
            Func<string, bool> fileExists,
            Func<string, string> hash,
            Dictionary<string, HashSet<string>> finalPathsByName,
            Dictionary<string, int> targetCounts)
        {
            if (string.IsNullOrWhiteSpace(item.TargetFolder))
            {
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Hedef klasör seçin."));
                return;
            }

            if (folderSet.Count > 0 && !folderSet.Contains(VaultPathResolver.Normalize(item.TargetFolder)))
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Hedef klasör kasanın klasör listesinde yok."));

            var name = (item.TargetFileName ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Hedef dosya adı boş."));
                return;
            }
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Dosya adında geçersiz karakter var."));
                return;
            }
            if (!string.Equals(Path.GetExtension(name), Path.GetExtension(item.SourcePath), StringComparison.OrdinalIgnoreCase))
            {
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error,
                    $"Dosya uzantısı değişmemeli ({Path.GetExtension(item.SourcePath)})."));
                return;
            }

            var final = item.FinalRelativePath!;
            if (targetCounts.TryGetValue(final, out var count) && count > 1)
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error, "Listede aynı hedefe giden başka bir dosya var."));

            var fullTarget = plan.ToFullPath(final);
            if (fileExists(fullTarget) && !string.Equals(Path.GetFullPath(fullTarget), Path.GetFullPath(item.SourcePath), StringComparison.OrdinalIgnoreCase))
            {
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error,
                    SafeIdentical(hash, item.SourcePath, fullTarget)
                        ? "Hedefte birebir aynı dosya zaten var: 'Kasadakini kullan' seçin."
                        : "Hedefte aynı isimde başka bir dosya var."));
                return;
            }

            if (finalPathsByName.TryGetValue(name, out var samePaths) && samePaths.Count > 1)
            {
                var others = samePaths.Where(p => !string.Equals(p, final, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                item.Issues.Add(new ImportIssue(ImportIssueSeverity.Error,
                    "Kasada aynı isimde başka dosya olacak (" + string.Join(", ", others) + "). SOLIDWORKS aynı isimli iki dosyayı " +
                    "aynı anda açamaz: adı değiştirin" + (item.ExistingSameNameRelativePath != null ? " ya da 'Kasadakini kullan' seçin." : ".")));
            }
        }

        private static void SuggestFolder(ImportPlan plan, ImportPlanItem item)
        {
            // a) Kaynak klasör adlarından biri kasadaki bir klasörün adıyla eşleşiyorsa oraya.
            var byName = MatchFolderByName(item.SourcePath, plan.FolderOptions);
            if (byName != null)
            {
                item.TargetFolder = byName;
                item.SuggestionReason = $"Kaynak klasör adı kasadaki '{byName}' ile eşleşti";
                return;
            }

            // b) Montajının gideceği klasöre.
            foreach (var parentPath in item.ParentPaths)
            {
                var parent = plan.Find(parentPath);
                if (parent == null)
                    continue;

                if (parent.Action == ImportAction.CopyToVault)
                {
                    // Montajın klasörü henüz belli olmasa da onu izlesin: kullanıcı montaja klasör seçince bu da gelir.
                    item.TargetFolder = KindFolder(parent.TargetFolder, item.Kind, plan.FolderOptions);
                    item.FolderFollowsParent = true;
                    item.SuggestionReason = string.IsNullOrEmpty(parent.TargetFolder)
                        ? $"Montajının ({Path.GetFileName(parent.SourcePath)}) klasörüne göre ayarlanacak"
                        : FollowReason(parent, item);
                    return;
                }

                var parentFolder = Parent(parent.FinalRelativePath ?? string.Empty);
                if (!string.IsNullOrEmpty(parentFolder))
                {
                    item.TargetFolder = KindFolder(parentFolder, item.Kind, plan.FolderOptions);
                    item.FolderFollowsParent = true;
                    item.SuggestionReason = FollowReason(parent, item);
                    return;
                }
            }

            // c) Üst montaj: parçalarının çoğu kasada hangi klasördeyse oraya.
            var common = plan.ChildrenOf(item)
                .Where(c => c.Action == ImportAction.KeepInPlace || c.Action == ImportAction.UseExisting)
                .Select(c => Parent(c.FinalRelativePath ?? string.Empty))
                .Where(f => !string.IsNullOrEmpty(f))
                .GroupBy(f => f, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();
            if (common != null)
            {
                // Teknik resim: gösterdiği modelin alt takımının Drawings klasörüne (varsa).
                item.TargetFolder = item.Kind == ImportFileKind.Drawing ? KindFolder(common, item.Kind, plan.FolderOptions) : common;
                item.SuggestionReason = item.Kind == ImportFileKind.Drawing
                    ? "Gösterdiği modelin alt takımındaki resim klasörü"
                    : "Kasadaki parçalarının çoğu bu klasörde";
                return;
            }

            item.TargetFolder = string.Empty;
            item.SuggestionReason = "Öneri yok, klasör seçin";
        }

        /// <summary>Kaynak yolun klasör adlarını (en derinden başlayarak) kasa klasörlerinin son adıyla karşılaştırır.</summary>
        internal static string? MatchFolderByName(string sourcePath, IReadOnlyList<string> folderOptions)
        {
            var dir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            var segments = dir.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var seg = segments[i];
                if (seg.EndsWith(":", StringComparison.Ordinal))
                    continue;
                var matches = folderOptions
                    .Select(VaultPathResolver.Normalize)
                    .Where(f => string.Equals(LastSegment(f), seg, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                // "Parts" gibi her alt takımda olan bir ad belirsizdir; öneri yapma, üst klasörlere bak.
                if (matches.Count == 1)
                    return matches[0];
            }
            return null;
        }

        private static string FollowReason(ImportPlanItem parent, ImportPlanItem child)
        {
            var parentFolder = parent.Action == ImportAction.CopyToVault ? parent.TargetFolder : Parent(parent.FinalRelativePath ?? string.Empty);
            var parentName = Path.GetFileName(parent.SourcePath);
            if (string.IsNullOrEmpty(parentFolder))
                return $"Montajının ({parentName}) klasörüne göre ayarlanacak";
            return string.Equals(VaultPathResolver.Normalize(parentFolder), child.TargetFolder, StringComparison.OrdinalIgnoreCase)
                ? $"Montajıyla aynı klasör ({parentName})"
                : $"Montajının ({parentName}) alt takımındaki '{LastSegment(child.TargetFolder)}' klasörü";
        }

        private static void AssignDepths(ImportPlan plan)
        {
            foreach (var i in plan.Items)
                i.Depth = int.MaxValue;
            var top = plan.TopLevel;
            if (top == null)
                return;

            top.Depth = 0;
            var queue = new Queue<ImportPlanItem>();
            queue.Enqueue(top);
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                foreach (var c in plan.ChildrenOf(p))
                {
                    if (c.Depth > p.Depth + 1)
                    {
                        c.Depth = p.Depth + 1;
                        queue.Enqueue(c);
                    }
                }
            }

            // Bağlantısı bulunamayanlar (veri eksikse) en sona.
            foreach (var i in plan.Items.Where(i => i.Depth == int.MaxValue))
                i.Depth = 1;
        }

        private static bool SafeIdentical(Func<string, string> hash, string a, string b)
        {
            try
            {
                return string.Equals(hash(a), hash(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string Parent(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var idx = norm.LastIndexOf('/');
            return idx < 0 ? string.Empty : norm.Substring(0, idx);
        }

        private static string LastSegment(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var idx = norm.LastIndexOf('/');
            return idx < 0 ? norm : norm.Substring(idx + 1);
        }
    }
}

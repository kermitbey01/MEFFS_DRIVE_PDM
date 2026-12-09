using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Vault;
using PdmBridge.SwAddin.Interop;

namespace PdmBridge.SwAddin.TaskPane
{
    public sealed class ImportExecutionResult
    {
        public bool Success { get; set; }
        public string? NewTopLevelPath { get; set; }
        public bool OpenedNewTopLevel { get; set; }
        public List<string> CopiedFiles { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>
    /// "Kasaya Al" planını SOLIDWORKS içinde uygular (SOLIDWORKS UI thread'inde çağrılmalı):
    /// 1) Pack and Go ile kasaya gidecek dosyalar hedef klasörlerine kopyalanır ve birbirine linklenir.
    ///    Kasaya alınmayan / kasadakini kullanan dosyalar geçici bir klasöre paketlenir (asıl yerlerine dokunulmaz).
    /// 2) Yeni kopyalardaki linkler, geçici klasöre gidenler yerine olması gereken yere (kasadaki dosya ya da
    ///    dışarıdaki asıl yer) yönlendirilir.
    /// 3) Linkler doğrulanır, geçici klasör silinir, eski montaj kapatılıp kasadaki açılır.
    /// Kaynak dosyalar silinmez ve değiştirilmez.
    /// </summary>
    public static class VaultImportExecutor
    {
        public static ImportExecutionResult Execute(object swAppObj, ImportPlan plan)
        {
            var result = new ImportExecutionResult();
            var top = plan.TopLevel ?? throw new InvalidOperationException("Planda üst belge yok.");
            var tempRoot = Path.Combine(Path.GetTempPath(), "PdmBridgeImport", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));

            // Geçici kopya yolu -> asıl kaynak yolu
            var tempToSource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool closedSourceTop = false;
            var byFileName = plan.Items
                .GroupBy(i => i.SourceFileName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            ImportPlanItem? Resolve(string swPath)
            {
                return plan.Find(swPath) ??
                       (byFileName.TryGetValue(Path.GetFileName(swPath), out var byName) ? byName : null);
            }

            string FinalFullPath(ImportPlanItem item) =>
                item.Action == ImportAction.Exclude || item.FinalRelativePath == null
                    ? item.SourcePath
                    : plan.ToFullPath(item.FinalRelativePath);

            // Bu işlemin oluşturacağı dosyalar (hata olursa geri alınır). Önceden var olanlara asla dokunulmaz.
            var newTargets = plan.Items
                .Where(i => i.Action == ImportAction.CopyToVault)
                .Select(i => plan.ToFullPath(i.FinalRelativePath!))
                .Where(p => !File.Exists(p))
                .ToList();

            try
            {
                foreach (var item in plan.Items.Where(i => i.Action == ImportAction.CopyToVault))
                {
                    var dir = Path.GetDirectoryName(plan.ToFullPath(item.FinalRelativePath!));
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                }

                int tempIndex = 0;
                string? MapTarget(string swPath)
                {
                    // Sanal bileşen: montajıyla birlikte taşınır, SOLIDWORKS'ün kendi hedefi kalır.
                    if (VaultImportPlanner.IsVirtualComponentPath(swPath))
                        return null;

                    var item = Resolve(swPath);
                    if (item != null && item.Action == ImportAction.CopyToVault)
                        return plan.ToFullPath(item.FinalRelativePath!);

                    if (item == null)
                    {
                        result.Warnings.Add($"Listede olmayan bir referans bulundu, kasaya alınmadı: {swPath}");
                    }

                    // Kasaya gitmeyenler: geçici klasöre (aynı adlı dosyalar çakışmasın diye ayrı alt klasörlere).
                    var tempPath = Path.Combine(tempRoot, (tempIndex++).ToString("D3"), Path.GetFileName(swPath));
                    Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
                    tempToSource[tempPath] = item?.SourcePath ?? swPath;
                    return tempPath;
                }

                var statuses = SwHostHelper.RunPackAndGo(swAppObj, plan.TopLevelPath, MapTarget, out var docNames);
                for (int i = 0; i < statuses.Length; i++)
                {
                    if (statuses[i] != 0)
                    {
                        var name = i < docNames.Count ? docNames[i] : "?";
                        PdmLog.Warn($"Pack and Go durumu {statuses[i]}: {name}");
                    }
                }

                // Kasaya gitmesi gereken her dosya gerçekten yazıldı mı?
                foreach (var item in plan.Items.Where(i => i.Action == ImportAction.CopyToVault))
                {
                    var target = plan.ToFullPath(item.FinalRelativePath!);
                    if (File.Exists(target))
                        result.CopiedFiles.Add(target);
                    else
                        result.Errors.Add($"Kopyalanamadı: {item.SourceFileName} -> {target}");
                }
                if (result.Errors.Count > 0)
                    return result;

                // SOLIDWORKS belgeleri dosya adıyla tanır: kaynak montaj (ör. masaüstündeki) açıkken kasadaki aynı adlı
                // kopyanın linkleri sorulursa bellekteki KAYNAK belgenin linkleri döner. Bu yüzden önce kaynak üst belge
                // kapatılır; kopyaların linkleri ancak o zaman dosyadan okunur ve değiştirilir.
                // (Hata: geçici klasöre giden linkler "düzeltilecek bir şey yok" sanılıp kasadaki montajda kalıyordu.)
                if (!string.Equals(FinalFullPath(top), plan.TopLevelPath, StringComparison.OrdinalIgnoreCase))
                {
                    SwHostHelper.CloseDocument(swAppObj, plan.TopLevelPath);
                    closedSourceTop = true;
                }

                var clashing = plan.Items
                    .Where(i => i.Action == ImportAction.CopyToVault)
                    .Where(i => SwHostHelper.IsDocumentOpen(swAppObj, i.SourcePath) ||
                                SwHostHelper.IsDocumentOpen(swAppObj, plan.ToFullPath(i.FinalRelativePath!)))
                    .Select(i => i.SourceFileName)
                    .ToList();
                if (clashing.Count > 0)
                {
                    result.Errors.Add(
                        "Şu dosyalar başka bir açık belge tarafından kullanıldığı için SOLIDWORKS'te hâlâ açık: " +
                        string.Join(", ", clashing.Take(5)) +
                        ". Linkler güvenle değiştirilemez. Diğer belgeleri kapatıp Kasaya Al'ı yalnızca bu montaj açıkken tekrar çalıştırın.");
                    return result;
                }

                // Linkleri olması gereken yere yönlendir.
                var copiedSet = new HashSet<string>(result.CopiedFiles, StringComparer.OrdinalIgnoreCase);
                foreach (var item in plan.Items.Where(i => i.Action == ImportAction.CopyToVault))
                {
                    var referencing = plan.ToFullPath(item.FinalRelativePath!);
                    foreach (var stored in SwHostHelper.GetDirectDependencies(swAppObj, referencing, useSearchRules: false))
                    {
                        if (copiedSet.Contains(stored) || VaultImportPlanner.IsVirtualComponentPath(stored))
                            continue;

                        string? desired = null;
                        if (tempToSource.TryGetValue(stored, out var src))
                        {
                            var srcItem = Resolve(src);
                            desired = srcItem != null ? FinalFullPath(srcItem) : src;
                        }
                        else
                        {
                            var refItem = Resolve(stored);
                            if (refItem != null)
                                desired = FinalFullPath(refItem);
                        }

                        if (desired != null && !string.Equals(desired, stored, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!SwHostHelper.ReplaceReference(swAppObj, referencing, stored, desired))
                                result.Errors.Add($"{Path.GetFileName(referencing)}: '{Path.GetFileName(stored)}' linki '{desired}' yoluna yönlendirilemedi.");
                        }
                    }
                }

                // Doğrula: yeni kopyalar geçici klasöre ya da beklenmeyen bir yere bağlı kalmasın.
                var excludedSources = new HashSet<string>(
                    plan.Items.Where(i => i.Action == ImportAction.Exclude).Select(i => i.SourcePath), StringComparer.OrdinalIgnoreCase);
                var vaultRoot = Path.GetFullPath(plan.LocalVaultRoot).TrimEnd('\\') + "\\";
                foreach (var referencing in result.CopiedFiles)
                {
                    var storedLinks = SwHostHelper.GetDirectDependencies(swAppObj, referencing, useSearchRules: false);
                    PdmLog.Info($"Kasaya Al link kontrolü: {Path.GetFileName(referencing)} -> " +
                                (storedLinks.Count == 0 ? "(link yok)" : string.Join(" | ", storedLinks)));
                    foreach (var stored in storedLinks)
                    {
                        if (VaultImportPlanner.IsVirtualComponentPath(stored))
                            continue; // montajın içinde saklanır, dosya olarak aranmaz
                        if (stored.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                            result.Errors.Add($"{Path.GetFileName(referencing)} hâlâ geçici klasöre bağlı: {Path.GetFileName(stored)}");
                        else if (!File.Exists(stored))
                            result.Errors.Add($"{Path.GetFileName(referencing)} var olmayan bir dosyaya bağlı: {stored}");
                        else if (!stored.StartsWith(vaultRoot, StringComparison.OrdinalIgnoreCase) && !excludedSources.Contains(stored))
                            result.Warnings.Add($"{Path.GetFileName(referencing)} kasa dışındaki bir dosyaya bağlı: {stored}");
                    }
                }

                result.NewTopLevelPath = FinalFullPath(top);
                result.Success = result.Errors.Count == 0;
                if (!result.Success)
                    return result;

                // Eski montajı kapat, kasadakini aç. Taşınan dosyalardan biri hâlâ açıksa (başka bir belge kullanıyorsa)
                // SOLIDWORKS yeni montajı açarken bellekteki eski dosyayı kullanır; o durumda açmayı kullanıcıya bırak.
                if (!string.Equals(result.NewTopLevelPath, plan.TopLevelPath, StringComparison.OrdinalIgnoreCase))
                {
                    var stillOpen = plan.Items
                        .Where(i => i.Action == ImportAction.CopyToVault || i.Action == ImportAction.UseExisting)
                        .Where(i => SwHostHelper.IsDocumentOpen(swAppObj, i.SourcePath))
                        .Select(i => i.SourceFileName)
                        .ToList();

                    if (stillOpen.Count == 0)
                    {
                        result.OpenedNewTopLevel = SwHostHelper.OpenDocument(swAppObj, result.NewTopLevelPath);
                    }
                    else
                    {
                        result.Warnings.Add("Şu dosyalar başka bir açık belge tarafından kullanıldığı için hâlâ açık: " +
                                            string.Join(", ", stillOpen.Take(5)) +
                                            ". Tüm belgeleri kapatıp kasadaki montajı açın: " + result.NewTopLevelPath);
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                PdmLog.Error("Kasaya Al uygulanamadı.", ex);
                result.Errors.Add(ex.Message);
                result.Success = false;
                return result;
            }
            finally
            {
                if (!result.Success)
                {
                    // Kaynak montajı biz kapattıysak, işlem geri alınınca kullanıcıya geri açalım.
                    if (closedSourceTop && File.Exists(plan.TopLevelPath))
                        SwHostHelper.OpenDocument(swAppObj, plan.TopLevelPath);

                    foreach (var path in newTargets)
                    {
                        try
                        {
                            if (File.Exists(path))
                            {
                                File.SetAttributes(path, FileAttributes.Normal);
                                File.Delete(path);
                                PdmLog.Info($"Kasaya Al geri alındı, kopya silindi: {path}");
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Warnings.Add($"Yarım kalan kopya silinemedi: {path}");
                            PdmLog.Warn($"Yarım kalan kopya silinemedi: {path}", ex);
                        }
                    }
                }

                try
                {
                    if (Directory.Exists(tempRoot))
                        Directory.Delete(tempRoot, recursive: true);
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"Geçici Kasaya Al klasörü silinemedi: {tempRoot}", ex);
                }
            }
        }
    }
}

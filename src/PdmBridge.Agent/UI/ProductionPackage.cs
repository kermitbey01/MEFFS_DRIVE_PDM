using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

namespace PdmBridge.Agent.UI
{
    /// <summary>Brief'teki bir teknik resim sayfası.</summary>
    internal sealed class DrawingSheet
    {
        public string Name { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string ModelName { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Freshness { get; set; } = string.Empty;
        public bool Stale { get; set; }
        /// <summary>SOLIDWORKS'ün kaydettiği resim önizlemesi (yoksa null).</summary>
        public Bitmap? Image { get; set; }
        /// <summary>SOLIDWORKS'ün vektör PDF çıktısı (her sayfa = bir resim sayfası, kağıt boyutunda). Yoksa Image kullanılır.</summary>
        public byte[]? Pdf { get; set; }
        /// <summary>Orijinal çizimin yeri (sayfa altındaki notta): "pakette: Teknik_Resimler\x.SLDDRW" ya da "kasada: ...".</summary>
        public string Source { get; set; } = string.Empty;
    }

    /// <summary>Brief PDF'inde gösterilenler.</summary>
    internal sealed class BriefData
    {
        public string FileName { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string KindText { get; set; } = string.Empty;
        public string Subteam { get; set; } = string.Empty;
        public string Season { get; set; } = string.Empty;
        public string Revision { get; set; } = "00";
        public int Version { get; set; }
        public string State { get; set; } = string.Empty;
        public bool Approved { get; set; }
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAt { get; set; }
        public string LastCheckInBy { get; set; } = string.Empty;
        public DateTime? LastCheckInAt { get; set; }
        public PartPhysicalProperties? Physical { get; set; }
        public bool IsPart { get; set; }
        public bool IsAssembly { get; set; }
        public Bitmap? Preview { get; set; }
        public string TotalNeed { get; set; } = string.Empty;
        public List<(string Name, string Label, string State, string Freshness, bool Stale)> Drawings { get; } =
            new List<(string, string, string, string, bool)>();
        /// <summary>Brief'e sayfa olarak eklenen resim görüntüleri (montajın kendisininki önce, sonra parçalarınki).</summary>
        public List<DrawingSheet> DrawingSheets { get; } = new List<DrawingSheet>();
        public List<(string Name, string Quantity)> UsedIn { get; } = new List<(string, string)>();
        public List<(string Name, string Quantity, string Material, string Mass, string Revision, string State)> Bom { get; } =
            new List<(string, string, string, string, string, string)>();
        public List<(DateTime When, string Kind, string Who, string Text)> Notes { get; } = new List<(DateTime, string, string, string)>();
        public List<(int Version, string Revision, DateTime When, string Who, string Note)> Versions { get; } =
            new List<(int, string, DateTime, string, string)>();
        public List<(string Path, long Size)> Contents { get; } = new List<(string, long)>();
        public List<string> Warnings { get; } = new List<string>();
        public string PreparedBy { get; set; } = string.Empty;
        public DateTime PreparedAt { get; set; } = DateTime.Now;
        /// <summary>Üretim paketinin içindeki brief mi (true) yoksa tek başına indirilen yazdırılabilir brief mi.</summary>
        public bool IsPackage { get; set; } = true;
    }

    /// <summary>
    /// Üretim paketi: seçili parça (montajda tüm alt parçalar) + teknik resimleri + tasarım brief'i (PDF), tek zip.
    /// Dosyalar kasadaki son sürümden (Drive) indirilir; bilgisayardaki kaydedilmemiş hal pakete girmez.
    /// </summary>
    internal static class ProductionPackage
    {
        /// <summary>Paketin konusu: seçili dosya; resim seçildiyse gösterdiği model.</summary>
        public static VaultFile? SubjectFor(AgentRuntime runtime, VaultFile selected)
        {
            if (!DrawingCatalog.IsDrawing(selected.RelativePath))
                return selected;
            var index = runtime.ReferenceIndex;
            var m = index?.GetManifest(selected.FileId);
            if (index == null || m == null)
                return null;
            var model = DrawingCatalog.DirectModels(m, id => index.GetChildren(id)).FirstOrDefault();
            return model == null ? null : runtime.Db.GetByFileId(model.FileId) ?? runtime.Db.GetByRelativePath(model.RelativePath);
        }

        /// <summary>Teknik resim PDF'lerinin bu bilgisayardaki önbelleği (Drive'daki &lt;sistem&gt;/pdf/ kopyası).</summary>
        internal static string LocalPdfCacheDir => Path.Combine(ClientSettings.DefaultAppDataFolder, "cache", "resim-pdf");

        public static string DefaultBriefFileName(VaultFile f) =>
            $"{Path.GetFileNameWithoutExtension(f.RelativePath)}_Rev{f.Revision}_v{f.Version}_brief.pdf";

        public static string DefaultFileName(VaultFile f) =>
            $"{Path.GetFileNameWithoutExtension(f.RelativePath)}_Rev{f.Revision}_v{f.Version}.zip";

        public static async Task<BriefData> BuildAsync(AgentRuntime runtime, VaultFile main, string outputPath, IProgress<string>? progress,
            CancellationToken ct, bool briefOnly = false)
        {
            var remote = runtime.Remote ?? throw new InvalidOperationException("Drive bağlantısı yok.");
            var index = runtime.ReferenceIndex;
            var drawingMap = index != null ? DrawingCatalog.BuildMap(index) : new Dictionary<string, List<DrawingLink>>();
            var name = Path.GetFileName(main.RelativePath);
            var resolver = new VaultPathResolver(runtime.VaultConfig);

            var data = new BriefData
            {
                FileName = name,
                RelativePath = main.RelativePath,
                Description = FileDescriptions.Clean(main.Description),
                KindText = FileUsageQuery.KindText(main.RelativePath),
                Subteam = resolver.MatchSubteam(main.RelativePath).SubteamName ?? "—",
                Season = runtime.VaultConfig.SeasonFolder,
                Revision = main.Revision,
                Version = main.Version,
                State = main.State.ToDisplayText(),
                Approved = main.State == WorkflowState.Onaylandi,
                ApprovedBy = main.ApprovedBy,
                ApprovedAt = main.ApprovedAtUtc?.ToLocalTime(),
                LastCheckInBy = main.LastCheckInBy,
                IsPart = string.Equals(Path.GetExtension(name), ".sldprt", StringComparison.OrdinalIgnoreCase),
                IsAssembly = AssemblyCheckOutPrompt.IsAssemblyPath(name),
                PreparedBy = runtime.CurrentUser.EffectiveName,
                PreparedAt = DateTime.Now,
                IsPackage = !briefOnly
            };

            // ── Geçmiş: sürümler, notlar, malzeme/kütle ──
            progress?.Report("Geçmiş okunuyor…");
            var history = await remote.GetHistoryAsync(main.FileId, ct);
            data.Physical = history.Where(h => h.Version == main.Version && h.Physical != null)
                .OrderBy(h => h.TimestampUtc).LastOrDefault()?.Physical;
            var checkIns = history.Where(h => h.EventType == "CheckIn").OrderByDescending(h => h.TimestampUtc).ToList();
            data.LastCheckInAt = checkIns.FirstOrDefault()?.TimestampUtc.ToLocalTime();
            foreach (var h in checkIns.Take(6))
                data.Versions.Add((h.Version, h.Revision, h.TimestampUtc.ToLocalTime(), Who(h), h.Comment));
            foreach (var n in FileDetailsForm.AllNotes(history).Take(5))
            {
                bool manual = n.EventType == FileDetailsForm.ManualNoteEvent;
                data.Notes.Add((n.TimestampUtc.ToLocalTime(), manual ? "Not" : n.AutoRejected ? "Otomatik red" : "Red",
                    manual ? Who(n) : "—", n.Comment));
            }

            // ── Kullanım ──
            var parents = FileUsageQuery.Parents(runtime, main).Where(p => !DrawingCatalog.IsDrawing(p.RelativePath)).ToList();
            foreach (var p in parents)
                data.UsedIn.Add((p.FileName, p.QuantityText));
            data.TotalNeed = FileUsageQuery.TotalRequired(runtime, parents)?.Describe() ?? string.Empty;

            // ── Modeller: dosyanın kendisi; montajda tüm alt parça / alt montajlar ──
            var models = new List<(VaultFile File, int Quantity)> { (main, 1) };
            if (data.IsAssembly && index != null)
            {
                foreach (var c in index.GetChildren(main.FileId))
                {
                    var f = runtime.Db.GetByFileId(c.FileId) ?? runtime.Db.GetByRelativePath(c.RelativePath);
                    if (f == null || string.IsNullOrEmpty(f.FileId) || models.Any(m => m.File.FileId == f.FileId))
                        continue;
                    models.Add((f, c.Quantity));
                }
                progress?.Report("Parça listesi hazırlanıyor…");
                var bomModels = models.Skip(1).OrderBy(m => m.File.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
                // Parçaların malzeme/kütle kayıtları paralel okunur (büyük montajda sırayla okumak dakikalar sürüyordu).
                var physByFile = new PartPhysicalProperties?[bomModels.Count];
                using (var gate = new SemaphoreSlim(6))
                {
                    await Task.WhenAll(bomModels.Select(async (m, i) =>
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            physByFile[i] = (await remote.GetHistoryAsync(m.File.FileId, ct))
                                .Where(h => h.Version == m.File.Version && h.Physical != null).OrderBy(h => h.TimestampUtc).LastOrDefault()?.Physical;
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            PdmLog.Debug($"Paket: {m.File.RelativePath} geçmişi okunamadı: {ex.Message}");
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }));
                }
                for (int bi = 0; bi < bomModels.Count; bi++)
                {
                    var (f, qty) = bomModels[bi];
                    var phys = physByFile[bi];
                    data.Bom.Add((Path.GetFileName(f.RelativePath), qty > 0 ? qty.ToString() : "—",
                        phys?.HasMaterial == true ? phys.Material : "—",
                        phys?.MassKg is double kg ? PartPhysicalProperties.FormatMass(kg) : "—",
                        f.Revision, f.State.ToDisplayText()));
                    if (f.State != WorkflowState.Onaylandi)
                        data.Warnings.Add($"{Path.GetFileName(f.RelativePath)} onaylı değil ({f.State.ToDisplayText()}).");
                }
            }

            // ── Teknik resimler (doğrudan gösterdikleri modele göre) ──
            var drawings = new List<(VaultFile File, DrawingSheet Sheet, VaultFile Model)>();
            // Montajın kendisi önce, sonra parçalar (parça listesiyle aynı sırada).
            var drawingOrder = models.Take(1).Concat(models.Skip(1).OrderBy(m => m.File.RelativePath, StringComparer.OrdinalIgnoreCase));
            foreach (var (model, _) in drawingOrder)
            {
                if (!drawingMap.TryGetValue(model.FileId, out var links))
                    continue;
                foreach (var link in links)
                {
                    var d = runtime.Db.GetByFileId(link.DrawingFileId) ?? runtime.Db.GetByRelativePath(link.DrawingPath);
                    if (d == null || drawings.Any(x => x.File.FileId == d.FileId))
                        continue;
                    string label = $"v{d.Version}";
                    try
                    {
                        var labels = await DrawingCatalog.LabelsAsync(remote, d.FileId, new[] { d.Version }, model.FileId, ct);
                        if (labels.TryGetValue(d.Version, out var l))
                            label = l == $"v{d.Version}" ? l : $"{l} (v{d.Version})";
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        PdmLog.Debug($"Paket: resim etiketi hesaplanamadı ({d.RelativePath}): {ex.Message}");
                    }
                    bool stale = link.IsOutdated(model.Version);
                    var fresh = link.RecordedModelVersion <= 0 ? "bilinmiyor"
                        : stale ? $"ESKİ: v{link.RecordedModelVersion} gösteriyor ({Path.GetFileName(model.RelativePath)} v{model.Version})"
                        : $"güncel (v{link.RecordedModelVersion})";
                    data.Drawings.Add((Path.GetFileName(d.RelativePath), label, $"{d.State.ToDisplayText()} · Rev {d.Revision}", fresh, stale));
                    drawings.Add((d, new DrawingSheet
                    {
                        Name = Path.GetFileName(d.RelativePath),
                        Label = label,
                        ModelName = Path.GetFileName(model.RelativePath),
                        State = $"{d.State.ToDisplayText()} · Rev {d.Revision}",
                        Freshness = fresh,
                        Stale = stale
                    }, model));
                    if (stale)
                        data.Warnings.Add($"{Path.GetFileName(d.RelativePath)} modelin eski sürümünü gösteriyor; resim güncellenmeli.");
                }
            }

            // ── Uyarılar ──
            if (!data.Approved)
                data.Warnings.Insert(0, $"{name} onaylı değil ({data.State}). Üretime gönderilmeden önce onaylanmalı.");
            if (main.IsLocked)
                data.Warnings.Add($"{name} şu an {main.LockOwnerDisplayName} tarafından check-out edilmiş; değişiyor olabilir.");
            if (!drawingMap.ContainsKey(main.FileId))
                data.Warnings.Add($"{name} için teknik resim yok.");
            if (data.IsPart && data.Physical == null)
                data.Warnings.Add("Malzeme / kütle bilgisi yok (parça SOLIDWORKS görev panelinden check-in yapılmamış).");
            else if (data.IsPart && data.Physical != null && !data.Physical.HasMaterial)
                data.Warnings.Add("Malzeme atanmamış; kütle hesaplanmadı.");

            // ── Önizleme (bilgisayardaki dosyadan) ──
            var local = Path.Combine(runtime.ClientSettings.LocalVaultPath, main.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(local))
            {
                try
                {
                    var raw = await ShellThumbnail.GetAsync(local, 800);
                    if (raw != null)
                    {
                        using (raw)
                            data.Preview = ShellThumbnail.TrimWhite(raw, 16);
                    }
                }
                catch (Exception ex)
                {
                    PdmLog.Debug($"Paket önizlemesi alınamadı: {ex.Message}");
                }
            }

            // ── Çıktı: üretim paketinde zip (önce geçici dosyaya, bitince hedefe: yarım paket kalmasın); tek başına
            //    brief'te yalnızca PDF. Brief ikisinde de aynıdır (paket içeriği tablosu yalnızca pakette). ──
            var tempOut = outputPath + ".tmp";
            if (File.Exists(tempOut))
                File.Delete(tempOut);
            ZipArchive? zip = briefOnly ? null : ZipFile.Open(tempOut, ZipArchiveMode.Create);
            try
            {
                if (zip != null)
                {
                    foreach (var (model, _) in models)
                    {
                        var entry = (models.Count > 1 ? "Model/" : string.Empty) + Path.GetFileName(model.RelativePath);
                        progress?.Report($"İndiriliyor: {Path.GetFileName(model.RelativePath)}");
                        data.Contents.Add((entry, await AddFromDriveAsync(remote, zip, entry, model.FileId, ct)));
                    }
                }
                var sheetDir = Path.Combine(Path.GetTempPath(), "PdmBridgePaket", Guid.NewGuid().ToString("N"));
                try
                {
                    // Vektör PDF (bulanık önizleme yerine). Önce hazır PDF (check-in'de eklentinin ürettiği ya da daha önce paket hazırlanırken üretilen; Drive'da
                    // herkesle paylaşılır): varsa SOLIDWORKS hiç açılmaz. Yalnızca eksikler SOLIDWORKS'e çevrilir.
                    var cached = new byte[]?[drawings.Count];
                    if (drawings.Count > 0)
                    {
                        progress?.Report("Hazır teknik resim PDF'leri aranıyor…");
                        await Task.WhenAll(drawings.Select(async (x, i) =>
                        {
                            try
                            {
                                cached[i] = await DrawingPdfCache.TryGetAsync(remote, runtime.VaultConfig, LocalPdfCacheDir,
                                    x.File.FileId, x.File.Version, x.Model.Version, ct);
                            }
                            catch (Exception ex) when (!(ex is OperationCanceledException))
                            {
                                PdmLog.Debug($"Hazır PDF okunamadı ({x.File.RelativePath}): {ex.Message}");
                            }
                        }));
                        for (int i = 0; i < drawings.Count; i++)
                        {
                            if (cached[i] != null)
                                drawings[i].Sheet.Pdf = cached[i];
                        }
                    }
                    // Resim dosyaları: pakete girer; hazır PDF'i olmayanlarda SOLIDWORKS'e verilecek kopya ve önizleme
                    // görüntüsü de buradan çıkar. Tek başına brief'te hazır PDF'i olan resim hiç indirilmez.
                    for (int i = 0; i < drawings.Count; i++)
                    {
                        var (d, sheet, _) = drawings[i];
                        sheet.Source = zip != null ? "pakette: Teknik_Resimler\\" + sheet.Name : "kasada: " + d.RelativePath;
                        data.DrawingSheets.Add(sheet);
                        if (zip == null && cached[i] != null)
                            continue;
                        var entry = "Teknik_Resimler/" + Path.GetFileName(d.RelativePath);
                        progress?.Report($"İndiriliyor: {Path.GetFileName(d.RelativePath)}");
                        var copy = Path.Combine(sheetDir, Path.GetFileName(d.RelativePath));
                        var size = await AddFromDriveAsync(remote, zip, entry, d.FileId, ct, copy);
                        if (zip != null)
                            data.Contents.Add((entry, size));
                        if (cached[i] == null)
                            sheet.Image = await SheetImageAsync(copy); // PDF üretilemezse yedek
                    }

                    // Hazır PDF'i olmayanlar SOLIDWORKS'le çevrilir. Yerel kopya Drive'daki son sürümle aynıysa o açılır
                    // (modeller kasadaki yerlerinden bulunur); değilse Drive'dan indirilen kopya.
                    var missing = Enumerable.Range(0, drawings.Count).Where(i => cached[i] == null).ToList();
                    if (missing.Count > 0)
                    {
                        var jobs = missing.Select(i => drawings[i]).Select(x =>
                        {
                            var drawingLocal = Path.Combine(runtime.ClientSettings.LocalVaultPath, x.File.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                            bool localIsLatest = File.Exists(drawingLocal) && x.File.Status == LocalSyncStatus.Synced;
                            var job = new SolidWorksPdfExporter.Job
                            {
                                DrawingPath = localIsLatest ? drawingLocal : Path.Combine(sheetDir, Path.GetFileName(x.File.RelativePath))
                            };
                            // Resmin modeli kasadaki güncel yerinden önce açılır: model taşınmışsa (resim eski yolunu
                            // arıyorsa) da SOLIDWORKS bellekteki aynı adlı modeli kullanır ve görünümler çizilir.
                            job.ModelPaths.Add(Path.Combine(runtime.ClientSettings.LocalVaultPath, x.Model.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                            return job;
                        }).ToList();
                        progress?.Report($"{jobs.Count} teknik resim PDF'e çevriliyor (SOLIDWORKS; hazır PDF'i olmayanlar)…");
                        await SolidWorksPdfExporter.ExportAsync(jobs, progress, ct);
                        var uploads = new List<Task>();
                        for (int j = 0; j < missing.Count; j++)
                        {
                            var (d, sheet, model) = drawings[missing[j]];
                            if (jobs[j].Pdf == null)
                            {
                                data.Warnings.Add($"{sheet.Name} vektör PDF'e çevrilemedi ({jobs[j].Error ?? "bilinmiyor"}); brief'te önizleme görüntüsü var.");
                                continue;
                            }
                            sheet.Pdf = jobs[j].Pdf;
                            // Bir dahakine (ve herkes için) hazır olsun. Model bu bilgisayarda kasadakiyle aynıysa: PDF onu gösteriyor.
                            if (model.Status == LocalSyncStatus.Synced)
                                uploads.Add(DrawingPdfCache.SaveAsync(remote, runtime.VaultConfig, LocalPdfCacheDir,
                                    d.FileId, d.Version, model.Version, sheet.Pdf!, ct));
                        }
                        await Task.WhenAll(uploads);
                    }

                    // Pakette resimlerin PDF'leri de ayrıca bulunsun.
                    if (zip != null)
                    {
                        foreach (var (d, sheet, _) in drawings.Where(x => x.Sheet.Pdf != null))
                        {
                            var pdfEntry = "Teknik_Resimler/" + Path.GetFileNameWithoutExtension(d.RelativePath) + ".pdf";
                            var ze = zip.CreateEntry(pdfEntry, CompressionLevel.Optimal);
                            using (var s = ze.Open())
                                s.Write(sheet.Pdf!, 0, sheet.Pdf!.Length);
                            data.Contents.Add((pdfEntry, sheet.Pdf!.LongLength));
                        }
                    }
                }
                finally
                {
                    try { if (Directory.Exists(sheetDir)) Directory.Delete(sheetDir, true); } catch (IOException) { }
                }

                progress?.Report("Brief hazırlanıyor…");
                var briefName = Path.GetFileNameWithoutExtension(name) + "_brief.pdf";
                if (zip != null)
                    data.Contents.Insert(0, (briefName, 0));
                var pdf = BriefPdf.Render(data);
                if (zip != null)
                {
                    var briefEntry = zip.CreateEntry(briefName, CompressionLevel.Optimal);
                    using (var s = briefEntry.Open())
                        s.Write(pdf, 0, pdf.Length);
                }
                else
                {
                    File.WriteAllBytes(tempOut, pdf);
                }
            }
            finally
            {
                zip?.Dispose();
            }
            if (File.Exists(outputPath))
                File.Delete(outputPath);
            File.Move(tempOut, outputPath);
            PdmLog.Info(briefOnly
                ? $"Yazdırılabilir brief oluşturuldu: {outputPath}"
                : $"Üretim paketi oluşturuldu: {outputPath} ({data.Contents.Count} dosya)");
            return data;
        }

        private static async Task<long> AddFromDriveAsync(Core.Remote.IRemoteStore remote, ZipArchive? zip, string entryName,
            string fileId, CancellationToken ct, string? saveCopyTo = null)
        {
            using (var ms = new MemoryStream())
            {
                await remote.DownloadAsync(fileId, ms, ct);
                if (saveCopyTo != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(saveCopyTo)!);
                    File.WriteAllBytes(saveCopyTo, ms.ToArray());
                }
                if (zip == null)
                    return ms.Length;
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using (var s = entry.Open())
                {
                    ms.Position = 0;
                    await ms.CopyToAsync(s, 81920, ct);
                }
                return ms.Length;
            }
        }

        /// <summary>Teknik resmin SOLIDWORKS önizlemesi, yüksek çözünürlükte (kenar boşlukları kırpılmış).</summary>
        private static async Task<Bitmap?> SheetImageAsync(string path)
        {
            try
            {
                var raw = await ShellThumbnail.GetAsync(path, 2400);
                if (raw == null)
                    return null;
                using (raw)
                    return ShellThumbnail.TrimWhite(raw, 8);
            }
            catch (Exception ex)
            {
                PdmLog.Debug($"Resim görüntüsü alınamadı ({path}): {ex.Message}");
                return null;
            }
        }

        private static string Who(HistoryEntry h) => string.IsNullOrEmpty(h.UserDisplayName) ? h.UserEmail : h.UserDisplayName;
    }
}

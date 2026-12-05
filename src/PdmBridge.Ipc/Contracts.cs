using System;
using System.Collections.Generic;
using PdmBridge.Core.Models;

namespace PdmBridge.Ipc
{
    public enum IpcCommandType
    {
        GetStatus = 0,
        CheckOut = 1,
        CheckIn = 2,
        UndoCheckOut = 3,
        GetLatest = 4,
        Transition = 5,
        GetHistory = 6,
        SyncNow = 7,
        ShowHistoryDialog = 8,
        ShowExplorerWindow = 9,
        /// <summary>"Kasaya Al" için: kasanın klasör listesi ve mevcut dosyaları (çevrimdışı da çalışır).</summary>
        GetVaultLayout = 10,
        /// <summary>
        /// Montajların son check-in'de kaydedilen referansları (alt montajlar dahil, tüm seviyeler).
        /// FileStatuses'ta referans verilen kasa dosyalarının durumu döner; montajların kendisi dönmez.
        /// </summary>
        GetReferences = 11,
        /// <summary>
        /// SOLIDWORKS bir referansı kayıtlı yolunda bulamadı (FilePaths[0]: aranan tam yol). Dosya kasada taşındıysa yeni
        /// yeri FileStatuses[0].FullLocalPath'te döner; bulunamazsa Success=false (çevrimdışı da çalışır).
        /// </summary>
        ResolveMissingReference = 12,
        /// <summary>İsimlendirme listeleri (NamingCatalog), takım klasörleri ve NamingTeam verildiyse o takımın sıradaki numarası (tahmini).</summary>
        GetNamingCatalog = 13,
        /// <summary>NamingTeam için sıradaki parça numarasını Drive'da rezerve eder (PartNumber).</summary>
        ReservePartNumber = 14
    }

    public sealed class IpcRequest
    {
        public IpcCommandType Command { get; set; }
        public List<string> FilePaths { get; set; } = new List<string>();
        /// <summary>
        /// Check-in: tek dosya gönderilirken onun referansları. Birden çok dosya varsa <see cref="ReferencePathsByFile"/>
        /// kullanılmalı; aksi halde aynı liste her dosyaya yazılır.
        /// </summary>
        public List<string> ReferencePaths { get; set; } = new List<string>();
        /// <summary>Check-in: dosya başına referanslar (anahtar: FilePaths'teki yol). Varsa ReferencePaths'in yerine geçer.</summary>
        public Dictionary<string, List<string>> ReferencePathsByFile { get; set; } = new Dictionary<string, List<string>>();
        /// <summary>
        /// Check-in: dosya başına referans adetleri (anahtar: FilePaths'teki yol → referans yolu → adet).
        /// Montaj SOLIDWORKS'te açıkken bileşenler sayılarak doldurulur; yoksa adet "bilinmiyor" kaydedilir.
        /// </summary>
        public Dictionary<string, Dictionary<string, int>> ReferenceQuantitiesByFile { get; set; } = new Dictionary<string, Dictionary<string, int>>();

        /// <summary>
        /// Check-in: parçaların SOLIDWORKS'ün hesapladığı malzeme, kütle ve ölçüleri (dosya yolu → özellikler). Parça
        /// SOLIDWORKS'te açıkken görev panelinden doldurulur; Detaylar penceresinde gösterilir.
        /// </summary>
        public Dictionary<string, PartPhysicalProperties> PhysicalPropertiesByFile { get; set; } = new Dictionary<string, PartPhysicalProperties>();
        public string Comment { get; set; } = string.Empty;

        /// <summary>
        /// Check-in: dosya başına açıklama (anahtar: FilePaths'teki yol). Listede olmayan dosyanın açıklaması değişmez;
        /// boş metin açıklamayı siler. Check-in başarılı olunca kasaya yazılır.
        /// </summary>
        public Dictionary<string, string> DescriptionsByFile { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// Check-in: teknik resimlerin eklentinin o an ürettiği PDF'leri (resim yolu → geçici PDF dosyası). Check-in başarılı
        /// olunca hazır PDF olarak saklanır; üretim paketi / brief SOLIDWORKS'ü açmadan kullanır. Geçici dosyayı Agent siler.
        /// </summary>
        public Dictionary<string, string> DrawingPdfPathsByFile { get; set; } = new Dictionary<string, string>();

        /// <summary>GetNamingCatalog / ReservePartNumber: takım kodu (ör. "SU").</summary>
        public string NamingTeam { get; set; } = string.Empty;
        public WorkflowAction TransitionAction { get; set; }
    }

    public sealed class IpcFileStatusDto
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FullLocalPath { get; set; } = string.Empty;
        public string FileId { get; set; } = string.Empty;
        public WorkflowState State { get; set; }
        public string StateDisplay => State.ToDisplayText();
        public string Revision { get; set; } = "00";
        public int Version { get; set; } = 1;
        public string LockOwnerEmail { get; set; } = string.Empty;
        public string LockOwnerDisplayName { get; set; } = string.Empty;
        public bool IsLockedByMe { get; set; }
        public bool IsLockedByOther { get; set; }
        public bool IsUpToDate { get; set; } = true;
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAtUtc { get; set; }
        public LocalSyncStatus SyncStatus { get; set; }
        /// <summary>Parçanın/montajın kasadaki açıklaması (boş olabilir).</summary>
        public string Description { get; set; } = string.Empty;
    }

    public sealed class IpcResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool IsOffline { get; set; }
        public string CurrentUserEmail { get; set; } = string.Empty;
        public string CurrentUserDisplayName { get; set; } = string.Empty;
        public string LocalVaultRoot { get; set; } = string.Empty;
        public List<IpcFileStatusDto> FileStatuses { get; set; } = new List<IpcFileStatusDto>();
        public List<HistoryEntry> HistoryEntries { get; set; } = new List<HistoryEntry>();
        /// <summary>GetVaultLayout: dosya konabilecek kasa klasörleri (kasa köküne göre, "/" ile).</summary>
        public List<string> VaultFolders { get; set; } = new List<string>();
        /// <summary>GetVaultLayout: kasadaki dosyalar (kasa köküne göre, "/" ile).</summary>
        public List<string> VaultFiles { get; set; } = new List<string>();

        /// <summary>GetNamingCatalog: isimlendirme listeleri.</summary>
        public PdmBridge.Core.Naming.NamingCatalog? Naming { get; set; }
        /// <summary>GetNamingCatalog: takım kodu → kasadaki takım klasörü (göreli).</summary>
        public Dictionary<string, string> TeamFolders { get; set; } = new Dictionary<string, string>();
        /// <summary>Listenin Google Sheet adresi (düzenlemek için); yoksa boş.</summary>
        public string NamingSheetUrl { get; set; } = string.Empty;
        /// <summary>GetNamingCatalog (NamingTeam verildiyse, tahmini) / ReservePartNumber (kesin): parça numarası; 0 = yok.</summary>
        public int PartNumber { get; set; }
    }

    public static class IpcPipeNames
    {
        public static string GetPipeNameForCurrentUser()
        {
            var user = Environment.UserName ?? "default";
            return $"PdmBridge-{user}";
        }
    }
}

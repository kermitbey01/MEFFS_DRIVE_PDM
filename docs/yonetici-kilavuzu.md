# PDM Drive Bridge — Yönetici ve Klasör Yapısı Kılavuzu

## 0. Standart Klasör Yapısı
Takımın standart kasa yapısı budur (`MEF27` sezon klasörüdür):

```
MEF27/
├─ 00_VH_Vehicle/
├─ 10_CH_Chassis/                 ┐
├─ 20_SU_Suspension/              │ her birinde:
├─ 30_PT_Powertrain_Drivetrain/   │   00_Master/        alt takımın ana montajı, iskelet
├─ 40_EL_Electronics/             │   01_Parts/         parçalar (.SLDPRT)
├─ 50_SW_Software/                ┘   02_Subassemblies/ alt montajlar (.SLDASM)
│                                     03_Drawings/      teknik resimler (.SLDDRW)
└─ 99_SP_Standard_Parts/
```

`vault.json`'daki alt takım adları kısadır (`Vehicle`, `Chassis`, `Suspension`, `Powertrain_Drivetrain`, `Electronics`, `Software`, `Standard_Parts`). Rollerde ve filtrelerde bu adlar görünür; klasör adı `folders` alanındadır.

### Eski yapıdan geçiş (dosyaları yeni yerlerine taşıma)
1. **Ayarlar → Klasör Yapısı** sekmesinde **"📐 Standart Klasör Yapısını Yükle"** düğmesine basın. Metin kutusundaki `vault.json` standart yapıya çevrilir. Kontrolcüler ve isimlendirme kuralları eşleşen alt takıma aktarılır (`Vehicle_Assembly` → `Vehicle`, `Powertrain&Drivetrain` → `Powertrain_Drivetrain`). Henüz Drive'a bir şey yazılmaz.
2. **"📁 Klasör Yapısını Önizle ve Onaylayarak Oluştur..."** düğmesine basın. Pencerenin altında her dosyanın şu anki ve yeni klasörü listelenir. Dosyalar türüne göre yerleşir: parça → `01_Parts`, montaj → `02_Subassemblies`, resim → `03_Drawings`, eski `MainAssembly` → `00_Master`. `Vehicle` ve `Standard_Parts`'ın alt klasörü yoktur; dosyalar doğrudan alt takım klasörüne gider.
3. Onaylayınca dosyalar Drive'da **taşınır** (kopyalanmaz). Dosya kimliği, sürüm geçmişi, durum ve revizyon korunur. Eski `_Versiyonlar` arşivi yeni alt takımın `_Versiyonlar` klasörüne taşınır. Boşalan eski klasörler silinir.
4. **Taşınmayan dosyalar** kırmızıyla gösterilir: check-out durumundaki dosyalar (önce check-in yapılmalı) ve hedefte aynı isimli dosyası olanlar. Bunların eski klasörü silinmez; check-in sonrası işlemi tekrarlayabilirsiniz.

> **Önemli — montaj ve resim bağlantıları:** SOLIDWORKS montajları ve resimleri alt dosyalarının yolunu kendi içlerinde saklar. Parça `Parts`'tan `01_Parts`'a taşınınca montaj / resim ilk açılışta parçayı bulamayabilir. Taşımadan sonra montajı açın. SOLIDWORKS dosyayı sorarsa yeni klasördekini gösterin, ardından montajı check-out → kaydet → check-in yapın.

## 1. Klasör Yapısını İstediğiniz Zaman Değiştirme (`vault.json`)
Sistemde hiçbir klasör adı koda sabitlenmemiştir. **Ayarlar & Klasör Yapısı → 2. Klasör Yapısı ve Alt Takımlar (`vault.json`)** sekmesinden istediğiniz zaman:

- **Sezon klasörünü** (`"seasonFolder": "FS2026"` → `"FS2027"`),
- **Alt takımları ve klasör yollarını** (`Vehicle`, `Chassis`, `Suspension`, `Powertrain_Drivetrain`, `Electronics`, `Software`, `Standard_Parts` veya yeni alt takımlar),
- **Alt takım içindeki varsayılan alt klasörleri** (`defaultSubfolders`: `["00_Master", "01_Parts", "02_Subassemblies", "03_Drawings"]`),
- **Versiyon klasörü adını ve konumunu** (`"versionsFolderName": "_Versiyonlar"`, `"versionPlacement": "PerSubteam"` / `"VaultRoot"` / `"BesideFile"`),
- **Dosya isimlendirme kurallarını** (`"namingRegex"` ve `"namingDescription"`)

değiştirebilirsiniz.

> **İmza kapsamı ve sürüm geçişi:** `vault.json`'daki *tüm* ayarlar (yok sayma desenleri, isimlendirme kuralları, depolama kotası, poll/settle süreleri dahil) Yönetici imzası kapsamındadır (`"signatureVersion": 2`). Bu sürüme geçtikten sonra Yönetici, ayarlar ekranından `vault.json`'ı **bir kez yeniden kaydetmelidir**. O yapılana kadar istemciler eski biçimli imzayı reddeder ve "eski imza biçimi" uyarısı gösterir.

### Örnek `vault.json`:
```json
{
  "vaultName": "Formula Student PDM Kasası",
  "seasonFolder": "FS2026",
  "systemFolder": ".pdmbridge",
  "versionsFolderName": "_Versiyonlar",
  "versionPlacement": "PerSubteam",
  "syncVersionsLocally": false,
  "revisionScheme": "numeric2",
  "initialRevision": "00",
  "selfApprovalAllowed": false,
  "adminSelfApprovalAllowed": true,
  "pollSeconds": 15,
  "settleDelayMs": 1500,
  "maxParallelDownloads": 4,
  "storageQuotaBytes": 536870912000,
  "admins": [
    "teknik.direktor@gmail.com"
  ],
  "subteams": {
    "Vehicle": {
      "folders": ["FS2026/00_VH_Vehicle"],
      "defaultSubfolders": [],
      "reviewers": []
    },
    "Chassis": {
      "folders": ["FS2026/10_CH_Chassis"],
      "defaultSubfolders": ["00_Master", "01_Parts", "02_Subassemblies", "03_Drawings"],
      "reviewers": ["chassis.lead@ogrenci.univ.edu.tr"],
      "namingRegex": null,
      "namingDescription": null
    },
    "Suspension": {
      "folders": ["FS2026/20_SU_Suspension"],
      "defaultSubfolders": ["00_Master", "01_Parts", "02_Subassemblies", "03_Drawings"],
      "reviewers": ["susp.lead@gmail.com"]
    },
    "Standard_Parts": {
      "folders": ["FS2026/99_SP_Standard_Parts"],
      "defaultSubfolders": [],
      "reviewers": []
    }
  }
}
```

---

## 2. Klasör Oluşturma Onay Mekanizması
Uygulama Drive'da kendi başına çalışma klasörü oluşturmaz.
- **2. Sekmede** bulunan **"📁 Klasör Yapısını Önizle ve Onaylayarak Oluştur..."** düğmesine tıkladığınızda, oluşturulacak bütün klasörler onay kutularıyla listelenir.
- İstemediğiniz klasörlerin işaretini kaldırabilir, yalnızca onayladığınız klasörlerin oluşturulmasını sağlayabilirsiniz.
- Ayrıca Windows Gezgini'nde yerel kasa klasörünüzün (`C:\PDMBridge\Kasa\FS2026\10_CH_Chassis\...`) içine istediğiniz yeni alt klasörü açıp içine dosya koyup Check-in yaptığınızda, uygulama o alt klasörü ve `_Versiyonlar` karşılığını otomatik tanır.

---

## 3. Zorla Kilit Açma (Force Unlock)
Bir üye dosyayı check-out edip uzun süre ulaşılamaz duruma gelirse:
1. **Ayarlar → 3. Aktif Kilitler (Yönetici Force Unlock)** sekmesini açın.
2. Kilidi seçip **"🔓 Seçili Kilidi Zorla Aç"** düğmesine basın.
3. İşlem dosya geçmişine (`ForceUnlock`) olarak kaydedilir.

## 4. Hata Düzeltme Modu (🛠)
Kasa Gezgini'ndeki **🛠 Hata Düzeltme** düğmesi yalnızca Yöneticiler içindir. Açılırken Drive'da `.pdmbridge/debug-yedekleri/` altına kasadaki tüm dosyaların revizyon/sürüm/durum bilgisi ve `vault.json` yedeklenir. Mod açıkken:
- **Revizyon / sürüm düzeltme:** Rev veya Sürüm hücresine tıklayın (ya da sağ tık → *Revizyon / sürümü düzelt*). Dosya check-out edilmişse reddedilir.
- **"Güncellenmeli" işaretini kaldırma:** Turuncu (alt dosyası değişmiş) bir montaja sağ tıklayıp *'Güncellenmeli' işaretini kaldır*'ı seçin. Montaj, içindeki dosyaların bugünkü sürümleriyle güncel kabul edilir ve işaret tüm ekipte kalkar; montaj dosyasının kendisi değişmez. Bunu yalnızca alt dosyadaki değişikliğin montajı etkilemediğinden eminseniz yapın (ör. sadece özellik veya renk değişikliği); emin değilseniz montajı SOLIDWORKS'te açıp kaydettirin ve check-in yaptırın. Birden çok turuncu montaj seçilip birlikte kaldırılabilir. Sürüm geçmişinden eski bir montaj dışa aktarılırken o günkü alt sürümler kullanılmaya devam eder.

Her düzeltme, girdiğiniz gerekçeyle birlikte dosyanın geçmişine `ManualFix` olarak yazılır.

## 5. Bekleyen Onaylar (✅)
Kasa Gezgini araç çubuğundaki **✅ Bekleyen Onaylar** düğmesi yalnızca yöneticilere (`admins`) ve en az bir alt takımın onaylayıcısına (`reviewers`) görünür; bekleyen dosya varsa sayısı düğmede kalın yazılır.
- Listede **Kontrolde** durumundaki dosyalar (parça, montaj, çizim) vardır: yönetici tüm kasayı, alt takım onaylayıcısı yalnızca kendi alt takımının dosyalarını görür.
- Her satırda kontrole kimin, ne zaman, hangi notla gönderdiği ve ne kadar süredir beklediği yazar. Çift tık dosyanın Detaylar penceresini açar.
- **Onayla** (not isteğe bağlı) revizyonu artırır; **Reddet** (gerekçe zorunlu) dosyayı tasarımcıya, Çalışmada durumuna geri gönderir.
- **Katmanlı onay:** liste seviyelere ayrılır. **Birincil onaylar**: alt parçası olmayan ya da bütün alt parçaları onaylı dosyalar; hemen onaylanabilir. **İkincil onaylar**: alt parçaları birincil listede bekleyen montaj ve çizimler. Alt montajı olan bir montaj **üçüncül** (ve gerekirse daha üst) seviyede bekler. Üst seviye, alt seviyedekiler onaylanmadan onaylanamaz (Onayla düğmesi kapalı, "Onay durumu" sütununda neyi beklediği yazar); bir montajın bütün alt dosyaları onaylanınca montaj birincil listeye iner. Onaylı alt parçalar ve alt montajlar listeye tekrar gelmez ve beklenmez. Reddetmek her seviyede mümkündür.
- **Otomatik red:** bir dosyayı reddettiğinizde (ya da yeni revizyona açtığınızda, iptal ettiğinizde) onu kullanan ve kontrolde bekleyen bütün montajlar (tüm seviyeler, başka alt takımdakiler dahil) otomatik reddedilir; nota hangi dosya yüzünden olduğu yazılır, geçmişte "otomatik red" olarak işaretlenir.
- Reddedilen dosyanın uyarısı yalnızca onu kontrole gönderen kişinin Gezgin'inde görünür; notlar Detaylar → Notlar sekmesinde isimsiz listelenir. Red gerekçesini tasarımcının ne düzelteceğini anlayacağı şekilde yazın.
- Alt dosyası reddedilen (Çalışmada) ya da iptal edilen montaj ⛔ ile işaretlenir; o alt dosya yeniden kontrole gönderilip onaylanmadan montaj onaylanamaz.
- **Değişmeyen dosyada revizyon artmaz:** son onaydan beri yeni sürüm yoksa (ör. Yeni Revizyon Başlat sonrası değişiklik yapılmadan tekrar onay) aynı revizyon yeniden onaylanır.
- Kendi check-in yaptığınız dosyalar gri görünür; `selfApprovalAllowed` / `adminSelfApprovalAllowed` ayarları izin vermiyorsa onay reddedilir.

## 6. Yetki Seviyeleri ve Kural Dışı Geçişler
Üç seviye vardır: **Tasarımcı** (herkes), **Alt takım onaylayıcısı** (`reviewers`, yalnızca kendi alt takımında) ve **Yönetici** (`admins`, tüm kasada). Durum / Onay penceresi yalnızca sizin yapabileceğiniz işlemleri gösterir.

| Dosya durumu | Tasarımcı | Alt takım onaylayıcısı | Yönetici |
|---|---|---|---|
| Çalışmada | Kontrole Gönder | Kontrole Gönder | Kontrole Gönder, İptal Et, ⚠ Doğrudan Onayla |
| Kontrolde | — | Onayla, Reddet | Onayla, Reddet, ⚠ İptal Et |
| Onaylandı | — | Yeni Revizyon Başlat | Yeni Revizyon Başlat, İptal Et, ⚠ Tekrar Kontrole Al |
| İptal | — | — | İptalden Geri Al, ⚠ Kontrole Al, ⚠ Doğrudan Onayla |

**⚠ ile işaretliler kural dışı geçişlerdir:** normal onay akışını atlar, yalnızca yönetici yapabilir. Pencerede turuncu uyarı çıkar, gerekçe zorunludur, onaylamadan önce bir kez daha sorulur ve dosyanın geçmişine "⚠ Kural dışı geçiş (yönetici, …)" olarak işlenir. Kural dışı geçişlerde de şu kurallar geçerlidir: montaj/çizim onaylanırken kullandığı parçalar onaylı olmalı (ya da birlikte seçilmeli) ve birinde check-out durumdaki dosyanın durumu değiştirilemez (gerekirse önce Zorla Kilit Açma).

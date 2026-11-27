# PDM Drive Bridge — Yönetici ve Klasör Yapısı Kılavuzu

## 1. Klasör Yapısını İstediğiniz Zaman Değiştirme (`vault.json`)
Sistemde hiçbir klasör adı koda sabitlenmemiştir. **Ayarlar & Klasör Yapısı → 2. Klasör Yapısı ve Alt Takımlar (`vault.json`)** sekmesinden istediğiniz zaman:

- **Sezon klasörünü** (`"seasonFolder": "FS2026"` → `"FS2027"`),
- **Alt takımları ve klasör yollarını** (`Chassis`, `Suspension`, `Powertrain&Drivetrain`, `Electronics`, `Software`, `Vehicle_Assembly`, `Standard_Parts` veya yeni alt takımlar),
- **Alt takım içindeki varsayılan alt klasörleri** (`defaultSubfolders`: `["Subassemblies", "Parts", "Drawings"]`),
- **Versiyon klasörü adını ve konumunu** (`"versionsFolderName": "_Versiyonlar"`, `"versionPlacement": "PerSubteam"` / `"VaultRoot"` / `"BesideFile"`),
- **Dosya isimlendirme kurallarını** (`"namingRegex"` ve `"namingDescription"`)

değiştirebilirsiniz.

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
    "Chassis": {
      "folders": ["FS2026/Chassis"],
      "defaultSubfolders": ["Subassemblies", "Parts", "Drawings"],
      "reviewers": ["chassis.lead@ogrenci.univ.edu.tr"],
      "namingRegex": null,
      "namingDescription": null
    },
    "Suspension": {
      "folders": ["FS2026/Suspension"],
      "defaultSubfolders": ["Subassemblies", "Parts", "Drawings"],
      "reviewers": ["susp.lead@gmail.com"]
    },
    "Powertrain&Drivetrain": {
      "folders": ["FS2026/Powertrain&Drivetrain"],
      "defaultSubfolders": ["Subassemblies", "Parts", "Drawings"],
      "reviewers": []
    },
    "Electronics": {
      "folders": ["FS2026/Electronics"],
      "defaultSubfolders": ["Enclosures", "PCBs", "Harness", "Drawings"],
      "reviewers": []
    },
    "Software": {
      "folders": ["FS2026/Software"],
      "defaultSubfolders": ["Models", "Docs"],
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
- Ayrıca Windows Gezgini'nde yerel kasa klasörünüzün (`C:\PDMBridge\Kasa\FS2026\Chassis\...`) içine istediğiniz yeni alt klasörü açıp içine dosya koyup Check-in yaptığınızda, uygulama o alt klasörü ve `_Versiyonlar` karşılığını otomatik tanır.

---

## 3. Zorla Kilit Açma (Force Unlock)
Bir üye dosyayı check-out edip uzun süre ulaşılamaz duruma gelirse:
1. **Ayarlar → 3. Aktif Kilitler (Yönetici Force Unlock)** sekmesini açın.
2. Kilidi seçip **"🔓 Seçili Kilidi Zorla Aç"** düğmesine basın.
3. İşlem dosya geçmişine (`ForceUnlock`) olarak kaydedilir.

# PDM Drive Bridge — Tüm Özellikler, Mimari ve Adım Adım Kurulum Özeti

Formula Student takımınız için **Google Shared Drive (500 GB)** üzerinde sunucusuz çalışan, **SOLIDWORKS 2025 SP5 Student** eklentili PDM sisteminin tüm bileşenleri ve son eklenen özelliklerin tam özetidir.

---

## 1. Son Eklenen ve Tamamlanan Tüm Özellikler

### A. Tek Tıkla "Google ile Giriş Yap" ve Hazır Takım Paketi (`team-config.json`)
- **Sorun:** Takımdaki 10+ kişinin Google Cloud, OAuth JSON dosyası veya Drive Klasör ID'si ile uğraşmaması gerekiyordu.
- **Çözüm ([ClientSettings.cs](src/PdmBridge.Core/Vault/ClientSettings.cs), [AuthProviders.cs](src/PdmBridge.Core/Auth/AuthProviders.cs)):**
  - Yönetici yalnızca 1 kez `client_secret.json` ve `PDM_VAULTS` klasör ID'sini girip **"📦 Takım İçin Hazır Pakete Kaydet (`team-config.json`)"** butonuna basar.
  - Uygulama klasörü ZIP yapılıp dağıtıldığında, diğer üyeler hiçbir ayar yapmadan sadece **"🔵 Google ile Giriş Yap ve Kasaya Bağlan"** butonuna basıp kendi Google hesaplarıyla giriş yapar.

### B. Otomatik Kullanıcı Kayıt Listesi ve Görsel Rol Atama Sekmesi
- **Sorun:** Sisteme giriş yapan kişilerin listede otomatik görünmesi ve rollerin uygulama içinden atanabilmesi gerekiyordu.
- **Çözüm ([GoogleDriveStore.cs](src/PdmBridge.Core/Remote/GoogleDriveStore.cs), [Dialogs.cs](src/PdmBridge.Agent/UI/Dialogs.cs)):**
  - Uygulamaya Google ile giriş yapan her üye otomatik olarak `.pdmbridge/users/` altına kaydedilir.
  - **Ayarlar → 2. Kullanıcı ve Rol Yönetimi (Drive)** sekmesinde giriş yapan herkesin **Ad Soyad, E-posta, Mevcut Rol, Yetkili Alt Takımlar ve Son Giriş/Bilgisayar** bilgisi tabloda listelenir.
  - Yönetici tablodan kişiye tıklayıp `Yönetici (Admin)`, `Kontrolcü (Alt Takım Lideri)` veya `Tasarımcı` rolünü ve alt takımlarını (`Chassis`, `Suspension`, `Powertrain&Drivetrain`, `Electronics`, `Software`, `Vehicle_Assembly`, `Standard_Parts`) seçerek tek tıkla Drive'a kaydeder.

### C. Rol ve Kasa Formatı Güvenliği (RSA-2048 Dijital İmza + Yönetici Kilidi)
- **Sorun:** Rolleri ve klasör yapısını Drive'daki `.pdmbridge/vault.json` dosyasında tuttuğumuzda başka bir kullanıcının bu dosyayı değiştirip kendine yetki vermesi engellenmeliydi.
- **Çözüm ([VaultSecurity.cs](src/PdmBridge.Core/Vault/VaultSecurity.cs), [SyncEngine.cs](src/PdmBridge.Core/Sync/SyncEngine.cs)):**
  - Yönetici ilk kurulumu yaptığında yalnızca yöneticinin bilgisayarında (`%LOCALAPPDATA%\PdmBridge\admin-signing-key.dpapi` içinde Windows DPAPI şifreli) bir **RSA-2048 Özel İmza Anahtarı (Private Key)** üretilir. Bu özel anahtar asla Drive'a yüklenmez.
  - Takıma dağıtılan `team-config.json` içine ise yalnızca **Doğrulama Anahtarı (Public Key)** gömülür.
  - Yönetici rol veya klasör yapısını kaydettiğinde `vault.json` bu özel anahtarla kriptografik olarak imzalanır (`adminSignature`).
  - Başka biri Drive üzerinden `vault.json` dosyasını elle değiştirirse dijital imza bozulur; tüm istemciler `"🚨 GÜVENLİK UYARISI: Yetkisiz değişiklik reddedildi"` uyarısı vererek sahte rolü reddeder.
  - Ayrıca uygulama arayüzünde 2. ve 3. sekmeler yönetici dışındaki tüm kullanıcılar için **kilitli (Salt Okunur)** durumdadır.

### D. Dinamik Sezon (`MEF27` / `MEF28`) ve Güvenli Klasör Formatı Değiştirme
- **Sorun:** Klasör yapısı sonradan değiştirildiğinde eski klasör yapısının temizlenmesi, ancak bu sırada içinde CAD dosyası olan klasörlerin kazara silinmemesi gerekiyordu.
- **Çözüm ([VaultSetup.cs](src/PdmBridge.Core/Vault/VaultSetup.cs), [VaultConfig.cs](src/PdmBridge.Core/Vault/VaultConfig.cs)):**
  - Varsayılan sezon klasörü **`MEF27`** olarak ayarlandı; üstteki hızlı kutudan tek tıkla `MEF28` veya başka bir sezon adına geçirilebilir.
  - Klasör yapısı değiştirildiğinde 3 aşamalı koruma çalışır:
    1. İşlemden önce otomatik tam `.zip` yedeği alır,
    2. Eski klasörlerde CAD dosyası varsa onları **asla silmez**; dosya ID'lerini ve sürüm geçmişlerini koruyarak yeni alt takım klasörlerine taşır,
    3. Eski yapıdan kalan klasörlerin içinde **0 dosya** olduğunu Drive üzerinde doğruladıktan sonra (`DeleteFolderIfEmptyAsync`) sadece **boş** eski klasörleri temizler.

### E. Tam Kasa ZIP Yedekleme Sistemi
- **Sorun:** Kasadaki tüm dosyaların düzenli yedeklenmesi gerekiyordu.
- **Çözüm ([VaultBackupService.cs](src/PdmBridge.Core/Vault/VaultBackupService.cs)):**
  - **Ayarlar → 5. Kasa Yedekleme (Backup)** sekmesinden yerel diske veya harici diske (varsayılan `C:\PDMBridge\Yedekler`) tek tıkla tarihli tam yedek (`PDM_Kasa_Yedek_MEF27_YYYY-MM-DD_HHMMSS.zip`) alınır.
  - Aktif çalışma dosyalarını, `.pdmbridge/` geçmiş/referans kayıtlarını ve istenirse Drive'daki tüm `_Versiyonlar` arşivini tek ZIP paketinde toplar; son 10 yedeği otomatik korur.

### F. Check-out / Check-in, `_Versiyonlar` Arşivi, Durum Akışı (`00 → 01, 02`) ve SOLIDWORKS 2025 Eklentisi
- **3 Katmanlı Check-out Kilidi ([LockService.cs](src/PdmBridge.Core/Vault/LockService.cs)):** Check-out edilen dosya diğer tüm bilgisayarlarda salt okunur olur ve kimin kilitlediği görünür.
- **Alt Takım İçi `_Versiyonlar` Arşivi ([VersionArchive.cs](src/PdmBridge.Core/Vault/VersionArchive.cs), [CheckInService.cs](src/PdmBridge.Core/Vault/CheckInService.cs)):** Her check-in'de dosyanın kopyası `MEF27/<AltTakım>/_Versiyonlar/<alt-yol>/<dosyaAdı>/v001_R00/<dosyaAdı>` yoluna orijinal adıyla kaydedilir; hiçbir sürüm silinmez.
- **Durum ve Revizyon Akışı ([WorkflowEngine.cs](src/PdmBridge.Core/Workflow/WorkflowEngine.cs)):** `Çalışmada (Rev 00) → Kontrolde → Onaylandı (Rev 01, 02...)`. Kontrolcü kendi check-in yaptığı dosyayı onaylayamaz; onaylanmamış alt parçası olan montajlar onaylanamaz.
- **SOLIDWORKS 2025 Eklentisi ([SwAddin.cs](src/PdmBridge.SwAddin/SwAddin.cs), [VaultTaskPaneControl.cs](src/PdmBridge.SwAddin/TaskPane/VaultTaskPaneControl.cs)):** Sağ görev panelinden Check-out/Check-in, referans ağacı takibi ve çizim antetleri için özel özellik (`Revizyon`, `Surum`, `Durum`, `Onaylayan`, `OnayTarihi`) senkronizasyonu.

---

## 2. Kurulu Dosyaların Konumu

- **Çalıştırılabilir Tepsi Uygulaması & Kasa Gezgini:**
  `C:\Users\emree\AppData\Local\PdmBridge\bin\Agent\PdmBridge.Agent.exe`
- **SOLIDWORKS 2025 Eklenti DLL'i:**
  `C:\Users\emree\AppData\Local\PdmBridge\bin\SwAddin\PdmBridge.SwAddin.dll`
- **Yeniden Derleme ve Güncelleme Betiği:**
  `powershell -ExecutionPolicy Bypass -File scripts\install.ps1`

---

## 3. Adım Adım Kullanım Özeti

### Yöneticinin (Sizin) Yapacağı Kurulum:
1. **Google Drive'da Ortak Drive (Shared Drive) içinde `PDM_VAULTS` klasörü açın**, takım üyelerini **"Katkıda Bulunan (Contributor)"** yetkisiyle ekleyin *(böylece üyeler yeni dosya ve sürüm yükleyebilir ama Google Drive üzerinden hiçbir dosyayı veya klasörü silemez/çöpe atamaz!)* ve klasör URL'sindeki ID'yi kopyalayın.
2. `PdmBridge.Agent.exe`'yi açın → **1. Sekmede** yerel kasa klasörünüzü, Drive klasör ID'sini ve Google Cloud'dan indirdiğiniz `client_secret.json` dosyasını seçip **"🔵 Google ile Giriş Yap ve Kasaya Bağlan"** butonuna basın.
3. **2. Sekmeye (Kullanıcı ve Rol Yönetimi)** geçip **"👑 Aktif Hesabımı Yönetici (Admin) Yap"** butonuna basın.
4. **3. Sekmeye (Klasör Yapısı ve Format)** geçip **"📁 Klasör Yapısını Önizle ve Onaylayarak Oluştur..."** butonuna basarak `MEF27` ve alt takım klasörlerini Drive'da oluşturun.
5. **1. Sekmeye** dönüp **"📦 Takım İçin Hazır Pakete Kaydet (`team-config.json`)"** butonuna basın ve `C:\Users\emree\AppData\Local\PdmBridge\bin\` klasörünü ZIP yapıp takıma gönderin.
6. Takım üyeleri giriş yaptıkça **2. Sekmeden** kişileri listeden seçip `Kontrolcü` veya `Yönetici` rollerini atayın.

### Takım Üyelerinin Yapacağı İşlem:
1. Gönderdiğiniz ZIP'i çıkartıp `Agent\PdmBridge.Agent.exe`'yi açarlar.
2. Sadece adlarını yazıp **"🔵 Google ile Giriş Yap ve Kasaya Bağlan"** butonuna basarlar (ayarlar `team-config.json` içinden hazır gelir).
3. Dosyalar otomatik olarak yerel kasa klasörlerine salt-okunur olarak iner.

# PDM Drive Bridge — Kullanıcı Kılavuzu (Tasarımcı & Kontrolcü)

## 1. Önemli Kurallar
- **SOLIDWORKS 2025 SP5 Student:** Tüm takım aynı SOLIDWORKS sürümünü kullanmalıdır.
- **Google Drive for Desktop Kullanmayın:** Kasa klasörünü (`C:\PDMBridge\Kasa`) kesinlikle Google Drive masaüstü uygulamasıyla senkronlamayın. PDM Drive Bridge dosyaları doğrudan kendisi indirir ve yönetir.
- **Salt Okunur (Read-Only) Kuralı:** Check-out etmediğiniz bütün dosyalar bilgisayarınızda salt okunurdur.

---

## 2. İlk Kurulum ve Giriş
1. `PdmBridge.Agent.exe` uygulamasını çalıştırın.
2. Açılan **Bağlantı ve Yerel Kasa** ekranında:
   - **Yerel Kasa Klasörü:** `C:\PDMBridge\Kasa` (varsayılan)
   - **Google Drive Kasa Kök Klasör ID'si:** Takım yöneticisinin verdiği klasör ID'si
   - **OAuth JSON Dosyası:** Takım yöneticisinin paylaştığı `client_secret.json`
   - **Görünen Adınız:** Adınız ve Soyadınız (ör. `Emre Yılmaz`)
3. **Kaydet ve Google Drive'a Bağlan** düğmesine basın; tarayıcıda Google hesabınızla giriş yapın.
4. Uygulama açılışta Drive'daki tüm güncel çalışma dosyalarını yerel klasörünüze indirir ve her 15 saniyede bir değişiklikleri kontrol eder.

---

## 3. Günlük Çalışma Akışı (Check-out / Check-in)

### Bir Parça veya Montaj Üzerinde Çalışmak:
1. **Check-out (Kilitleme):**
   - SOLIDWORKS sağ taraftaki **PDM Drive Bridge Görev Paneli**nden, **Kasa Gezgini**nden veya Windows Gezgini'nde dosyaya sağ tıklayıp **PDM Bridge → Check-out** diyerek dosyayı kilitleyin.
   - Dosyanın salt okunur özelliği kalkar; diğer tüm takım üyelerinde dosya **"Kilitli: <Adınız>"** olarak görünür.
2. **Çevrimdışı Çalışma:**
   - Check-out ettiğiniz dosyaları internet bağlantınız kesilse bile SOLIDWORKS'te düzenleyip kaydedebilirsiniz.
3. **Check-in (Yeni Sürüm Yükleme):**
   - İşiniz bittiğinde dosyayı kaydedin ve **Check-in** düğmesine basın.
   - Açıklamanızı yazıp onaylayın.
   - Uygulama:
     - Dosyanın güncel halini çalışma klasörüne yükler (`v1 → v2`),
     - Orijinal dosya adıyla alt takımın `_Versiyonlar` klasörüne (`FS2026/<AltTakım>/_Versiyonlar/.../v002_R00/<dosya>`) kalıcı bir kopya kaydeder,
     - Montaj referanslarını kaydeder ve kilidi kaldırır.
4. **Undo Check-out (Değişiklikleri İptal Etme):**
   - Yaptığınız değişiklikten vazgeçerseniz **Undo Check-out** yapın; kilit kalkar ve Drive'daki temiz sürüm geri indirilir.

---

## 4. Durum ve Revizyon Akışı (`00 → 01 → 02`)
- **Çalışmada (`Rev 00`):** Yeni veya revize edilen dosyaların başlangıç durumudur. Sadece bu durumda Check-out yapılabilir.
- **Kontrole Gönder (`Kontrolde`):** Tasarımcı check-in yaptıktan sonra dosyayı kontrole gönderir.
- **Onayla (`Onaylandı` — `Rev 01`, `02`...):**
  - Alt takımın **Kontrolcüsü** (veya **Yönetici**) dosyayı inceler ve onaylar.
  - Onaylandığında revizyon numarası otomatik artar (`00 → 01`, `01 → 02`) ve SOLIDWORKS çizim antet özellikleri (`Revizyon`, `Durum`, `Onaylayan`, `OnayTarihi`) güncellenir.
  - **Önemli Kural:** Kontrolcü, son onaydan bu yana kendisinin check-in yaptığı bir dosyayı onaylayamaz (başka bir kontrolcü veya Teknik Direktör onaylamalıdır).
  - **Montaj Kuralı:** Bir montajın onaylanabilmesi için altındaki tüm referans parçaların da onaylanmış olması (veya aynı anda birlikte onaylanması) gerekir.
- **Yeni Revizyon Başlat:** Onaylanmış bir parçada değişiklik gerekiyorsa Kontrolcü veya Yönetici **"Yeni Revizyon Başlat"** diyerek durumu tekrar `Çalışmada` yapar.

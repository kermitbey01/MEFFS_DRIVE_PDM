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
   - **Montaj check-out ederken** içindeki parçaları da check-out etmek isteyip istemediğiniz sorulur. Montajın kendisini (parça yerleşimi, mate'ler) düzenlemek için montajı check-out etmek yeterlidir; parçaların geometrisini değiştirecekseniz onları da check-out etmeniz gerekir. **Evet**, listelenen tüm parçaları ve alt montajları birlikte kilitler; **Hayır**, yalnızca montajı kilitler. Başkasında kilitli olanlar listede ayrıca gösterilir ve alınmaz.
     - SOLIDWORKS görev panelinde liste montajın o anki halinden okunur. Kasa Gezgini ve sağ tık menüsü ise montajın son check-in'inde kaydedilen listeyi kullanır; montaj hiç SOLIDWORKS'ten check-in yapılmamışsa soru çıkmaz.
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
   - Yaptığınız değişiklikten vazgeçerseniz **Undo Check-out** yapın; onay verdikten sonra kilit kalkar ve Drive'daki temiz sürüm geri indirilir.
   - Dosyayı yerelde değiştirdiyseniz, ezilmeden önce aynı klasöre `<ad>.conflict-<kullanıcı>-<zaman>.<uzantı>` olarak yedeklenir. SOLIDWORKS'te **kaydedilmemiş** değişiklikler bu yedeğe dahil değildir.

### Kasa Dışındaki Bir Montajı Kasaya Almak (📥 Kasaya Al)
Montajı ve parçalarını kasa dışında (masaüstü, indirilenler vb.) kaydettiyseniz bunları tek tek taşımayın: dosyaları Windows'ta taşırsanız montaj parçaları eski yerlerinde arar ve linkler kopar.
1. Montajı SOLIDWORKS'te açın ve kaydedin.
2. Görev panelinde **📥 Kasaya Al**'a basın. Montaj ve bağlı olduğu tüm dosyalar (alt montajlar, parçalar, bastırılmış bileşenler dahil) listelenir.
3. Her dosya için önerilen işlemi ve kasadaki hedef klasörü kontrol edin:
   - Montaja klasör seçtiğinizde parçaları o alt takımın **Parts**, alt montajları **Subassemblies** klasörüne otomatik önerilir. Elle seçtiğiniz klasörler değişmez.
   - Kaynak klasörün adı kasadaki bir klasörle aynıysa (ör. `...\Suspension\`) o klasör önerilir.
   - Kasada **birebir aynısı** olan dosya için "Kasadakini kullan" önerilir; montaj kasadaki dosyaya bağlanır.
   - Toolbox (cıvata, somun) parçaları kasaya alınmaz, ortak kütüphanede kalır.
   - Birden fazla satırı seçip alttaki listeden hepsini aynı klasöre taşıyabilirsiniz.
4. Kırmızı satırlar düzeltilmeden devam edilemez. En sık sebep **aynı isim**: SOLIDWORKS aynı isimli iki dosyayı aynı anda açamaz, bu yüzden kasada aynı adla ikinci bir dosya oluşturulmaz. Adı değiştirin ya da "Kasadakini kullan"ı seçin.
5. **Kasaya Al ve Linkle**'ye basın. Dosyalar kasaya kopyalanır, kopyalar birbirine linklenir, eski montaj kapatılır ve kasadaki açılır. **Asıl dosyalarınız silinmez ve değiştirilmez.** Bir hata olursa kasaya kopyalanan dosyalar geri silinir.
6. Sorulduğunda **Evet** derseniz yeni dosyalar Drive'a yüklenir (ilk check-in: önce parçalar, en son üst montaj).

### Bir Parça Nerede Kullanılıyor?
Kasa Gezgini'nde bir dosya seçince sağdaki önizleme panelinin altında:
- **Bu montajda kullanılanlar** (montaj ve resimlerde): içindeki tüm parçalar ve alt montajlar, alt montajların parçaları dahil.
- **Kullanıldığı montajlar**: bu dosyayı içeren montajlar (ve resimler).

Daha ayrıntılı görünüm için dosyaya sağ tıklayıp **ℹ️ Detaylar**'ı açın:
- **Adet:** her parçanın montajda kaç tane kullanıldığı (alt montajların içindekiler dahil, bastırılmışlar hariç).
- **Toplam ihtiyaç:** parçadan toplam kaç adet gerektiği. En üst montajlardaki adetlerin toplamıdır; alt montajlar üst montajın içinde zaten sayıldığı için ikinci kez eklenmez.
- Adetler, montaj **SOLIDWORKS'te açıkken görev panelinden check-in** yapıldığında kaydedilir. Adedi bilinmeyenlerde "—" görünür.

**Turuncu satır = montaj güncellenmeli:** Bir montajın son check-in'inden sonra içindeki bir parçanın ya da alt montajın yeni sürümü yüklendiyse montaj Kasa Gezgini'nde turuncu görünür (parça değişince hem alt montaj hem ana montaj turuncu olur). Satırın üzerine gelince hangi dosyanın hangi sürümden hangisine geçtiği yazar; Detaylar penceresinde değişen alt dosyalar da turuncu ve "v3 → v5" olarak gösterilir. Gidermek için montajı check-out edin, SOLIDWORKS'te açıp kaydedin ve check-in yapın. Birlikte check-in yapılan dosyalar otomatik olarak alttan üste (parça → alt montaj → ana montaj) yüklenir; böylece ana montaj kendi alt dosyaları yüzünden turuncu kalmaz.

Listedeki bir dosyaya çift tıklarsanız tabloda o dosyaya gidilir. Bilgi, montajın **SOLIDWORKS'ten yapılan son check-in'inden** gelir: montaja parça ekleyip check-in yapmadıysanız yeni parça listede henüz görünmez. Bir parçayı değiştirmeden önce "Kullanıldığı montajlar"a bakın; o parça listedeki tüm montajları etkiler.

### Drive'dan Silinen Dosyalar (`.pdmtrash`)
- Bir dosya Drive kasasından silinirse yerel kopyası kalıcı olarak silinmez; kasa klasörünüzdeki gizli `.pdmtrash\<tarih-saat>\` klasörüne taşınır. Yanlışlıkla silinen bir dosyayı oradan geri alabilirsiniz.
- Drive'da bulunamayan dosyayı **yerelde değiştirdiyseniz** veya **check-out sizdeyse** uygulama dosyaya hiç dokunmaz ve durumunu **Çakışma** olarak gösterir.

### Hata Durumunda Log Dosyaları
- Tüm bileşenler `%LOCALAPPDATA%\PdmBridge\logs\` klasörüne günlük log yazar (`agent-*.log`, `swaddin-*.log`, `cli-*.log`). Bir sorun bildirirken ilgili günün log dosyasını ekleyin. Loglar 14 gün saklanır.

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

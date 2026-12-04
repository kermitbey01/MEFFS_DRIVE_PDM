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

### Bildirimler
Kasa Gezgini'nin sağ altında **sarı kutular** halinde bildirimler çıkar; siz ✕'e basana kadar kalırlar (uygulama kapanıp açılsa da). Kutuya tıklamak ilgili dosyaya götürür; birden fazla bildirim varsa üstte **Tümünü kapat** vardır. Uygulama kapalıyken olanlar da açılınca bildirilir.
- **✎ Check-out:** başka biri bir dosyayı check-out etti (adıyla).
- **✔ Onaylandı / ↩ Reddedildi:** kontrole gönderdiğiniz dosya onaylandı ya da geri döndü (reddedilene tıklayınca not açılır).
- **✉ Onay bekliyor:** (onaylayıcılar ve yöneticiler) onaylayabileceğiniz yeni bir dosya kontrole geldi; tıklayınca Bekleyen Onaylar açılır.
- **⚠ Check-out'unuz kaldırıldı:** sizdeki kilit başka biri (ör. yönetici) tarafından kaldırıldı.
- **⚠ Değişiklik kenara alındı:** check-out edilmeden değiştirilen dosyanın sizin haliniz `.conflict` kopyası olarak saklandı.
- **⚠ Ayar uyarısı:** kasa ayarlarıyla ilgili güvenlik uyarısı.
Kendi yaptığınız işlemler için bildirim gelmez.

### Check-out'u Unutursanız
Check-out edilmemiş bir kasa dosyasını SOLIDWORKS'te değiştirmeye başladığınızda birkaç saniye içinde **"Check-out unutuldu"** sorusu çıkar. **Evet** derseniz dosya check-out edilir ve kaldığınız yerden devam edersiniz; değişiklikleriniz korunur. Soruyu atlarsanız görev panelinin üstünde kırmızı bir uyarı şeridi kalır (tıklayınca soru tekrar gelir) ve **Ctrl+S**'de aynı soru bir kez daha sorulur.
- Dosya başkasında check-out'taysa, onaylıysa ya da Drive'da daha yeni sürümü varsa check-out yapılamaz: değişikliklerinizi kaybetmemek için belgeyi kapatmadan **Dosya → Farklı Kaydet** ile kasa dışına kaydedin, sonra ne yapılacağına karar verin.
- Açılırken SOLIDWORKS'ün kendiliğinden "değişti" saydığı montajlar (yeniden oluşturma gerektiğinde) sorulmaz; bunlar kaydetme anında yakalanır.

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

### Senk. Sütunu ve Önizleme
Kasa Gezgini'ndeki **Senk.** sütunu, bilgisayarınızdaki dosyanın Drive'daki son sürümle aynı olup olmadığını gösterir (simgenin üzerine gelince açıklaması, sütun başlığının üzerine gelince tüm simgeler çıkar):
- **✓ yeşil:** Drive ile güncel.
- **✎ sarı:** değiştirdiniz ama check-in yapmadınız; değişiklik sadece sizin bilgisayarınızda.
- **↓ mavi:** Drive'da daha yeni sürüm var, size inmedi ("Son Sürümü Al").
- **☁ gri:** dosya bu bilgisayarda yok. **↑ mor:** kasaya henüz yüklenmedi. **! kırmızı:** çakışma (check-out edilmeden değiştirilmiş).
- Yanındaki **🔒** yeşilse check-out sizde, kırmızıysa başkasında; **↻ turuncu** montajın güncellenmesi gerektiğini gösterir.

Sağdaki önizlemeye **tek tıklarsanız** büyük açılır (açıkken listede gezdikçe seçili dosyayı gösterir, Esc kapatır); **çift tıklarsanız** dosya SOLIDWORKS'te açılır.

### Malzeme, Ağırlık ve Ölçüler
Parçanın Detaylar penceresinde SOLIDWORKS'te atanan **malzeme**, SOLIDWORKS'ün o malzemeye göre hesapladığı **ağırlık** ve **ölçüler** (parça eksenlerine göre sınır kutusu, mm) yazar. Değerler parça SOLIDWORKS'te açıkken **görev panelinden check-in** yapıldığında okunur ve o sürüme kaydedilir; dosya değişmemiş olsa da check-in değerleri günceller. Malzeme atanmamışsa ağırlık boş kalır ve "⚠ Malzeme atanmamış" uyarısı çıkar: SOLIDWORKS'te malzeme atayıp check-in yapın. Kasa Gezgini'nden yapılan check-in'lerde bu bilgi okunamaz.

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

### Sürümler, Eski Sürüme Dönme ve Dallar
Detaylar penceresinin **Sürümler** sekmesinde dosyanın her check-in'i önizlemesi, sürüm notu, kim/ne zaman ve onay bilgisiyle listelenir. Solda Git benzeri bir grafik vardır: **mavi çizgi** bugünkü sürümün geçmişi (ana hat), **renkli soluk çizgiler** terk edilmiş dallardır; güncel sürüm halkalı, onaylı sürümler elmas işaretlidir.
- **Bir sürümü açmak:** çift tıklayın. Sürüm salt-okunur açılır (parçalar `pim_v3.SLDPRT` gibi sürüm numaralı adla; montajlar o tarihteki parçalarıyla birlikte ayrı bir klasörde).
- **↩ Bu sürümden devam et:** Eski bir sürüm daha iyiyse onu seçin. Dosya o sürümün içeriğine döner ve yeni bir sürüm olarak yüklenir (ör. v8, "v3'ten devam edildi"). Aradaki sürümler silinmez, grafikte yan dal olarak kalır; isterseniz dala bir ad verin (ör. "hafif gövde"). Dosyanın adı ve yeri değişmez, montaj linkleri bozulmaz; işlemden sonra dosya sizde check-out kalır. Yalnızca **Çalışmada** durumundaki dosyada yapılabilir (onaylıysa önce "Yeni Revizyon Başlat"). Beğenmediğiniz bir daldan vazgeçmek için istediğiniz sürümden yine "devam et" yapın; o dal da grafikte soluk yan dal olarak kalır.
  - **Montajda** pencerede "İçindeki parçalar güncel sürümlerinde devam etsin" kutusu vardır. İşaretliyken (varsayılan) yalnızca montaj dosyası (yerleşim, mate'ler) geri alınır. İşareti kaldırırsanız içindeki parçalar ve alt montajlar da montajın o sürümünde kullandığı sürümlerine döner; her biri yeni sürüm olarak yüklenir ve sizde check-out kalır. Pencere hangi parçanın hangi sürüme döneceğini, başka montajlarda da kullanılan parçaları (onlar da etkilenir) ve geri alınamayanları (onaylı ya da başkasında check-out) önceden gösterir. Geri alınamayan bir parça varsa hiçbir şey değiştirilmez. Bu şekilde geri alınan parçanın Sürümler listesinde nedeni yazar, ör. "↩ v3 içeriğiyle yeni dal: Assem1.SLDASM v5 (12.11.2026) sürümünden açılan montaj dalı yüzünden".
- **⑂ Bu sürümden yeni dosya oluştur:** İki tasarım aynı anda yaşayacaksa (ör. A ve B alternatifleri farklı montajlarda) seçilen sürüm yeni adla (ör. `pim_B.SLDPRT`) ayrı bir dosya olarak kasaya eklenir. Kaynak dosyaya dokunulmaz, iki dosyanın sürüm listesinde de bağlantı görünür. Ad kasada benzersiz olmalıdır.

### Drive'dan Silinen Dosyalar (`.pdmtrash`)
- Bir dosya Drive kasasından silinirse yerel kopyası kalıcı olarak silinmez; kasa klasörünüzdeki gizli `.pdmtrash\<tarih-saat>\` klasörüne taşınır. Yanlışlıkla silinen bir dosyayı oradan geri alabilirsiniz.
- Drive'da bulunamayan dosyayı **yerelde değiştirdiyseniz** veya **check-out sizdeyse** uygulama dosyaya hiç dokunmaz ve durumunu **Çakışma** olarak gösterir.

### Hata Durumunda Log Dosyaları
- Tüm bileşenler `%LOCALAPPDATA%\PdmBridge\logs\` klasörüne günlük log yazar (`agent-*.log`, `swaddin-*.log`, `cli-*.log`). Bir sorun bildirirken ilgili günün log dosyasını ekleyin. Loglar 14 gün saklanır.

---

## 4. Durum ve Revizyon Akışı (`00 → 01 → 02`)
- **Çalışmada (`Rev 00`):** Yeni veya revize edilen dosyaların başlangıç durumudur. Sadece bu durumda Check-out yapılabilir.
- **Kontrole Gönder (`Kontrolde`):** Tasarımcı check-in yaptıktan sonra dosyayı kontrole gönderir. Montaj gönderirken pencerede **"Alt parçaları ve alt montajları da kontrole gönder"** kutusu çıkar (varsayılan işaretli): Çalışmada olan alt dosyalar montajla birlikte gönderilir; zaten onaylı olanlar tekrar onaya gelmez, revizyonları değişmez; check-out durumdaki ya da iptal edilmiş olanlar nedeniyle listelenir. Onaylayıcı önce parçaları, sonra montajı onaylar.
- **Kontrolden geri dönen dosyalar:** Gönderdiğiniz bir dosya reddedilirse Kasa Gezgini'nde o satırın Durum hücresinde **"⚠ Reddedildi (Çalışmada)"** yazar; üzerine gelince onaylayıcının notu görünür, durum çubuğunda da sayısı yazar. Tüm notlar **Detaylar → Notlar** sekmesindedir (notu yazanın adı gösterilmez). Dosyayı düzeltip tekrar kontrole gönderince uyarı kalkar.
- **Otomatik red:** Bir parça reddedilir, yeni revizyona açılır ya da iptal edilirse, onu kullanan ve kontrolde bekleyen montajlar otomatik reddedilir; notunda hangi parça yüzünden olduğu yazar (ör. "pim.SLDPRT parçasının reddinden dolayı otomatik reddedilmiştir. Parça tamamlandıktan sonra tekrar onaya gönderin.").
- **Onayla (`Onaylandı` — `Rev 01`, `02`...):**
  - Alt takımın **Kontrolcüsü** (veya **Yönetici**) dosyayı inceler ve onaylar.
  - Onaylandığında revizyon numarası otomatik artar (`00 → 01`, `01 → 02`) ve SOLIDWORKS çizim antet özellikleri (`Revizyon`, `Durum`, `Onaylayan`, `OnayTarihi`) güncellenir.
  - **Önemli Kural:** Kontrolcü, son onaydan bu yana kendisinin check-in yaptığı bir dosyayı onaylayamaz (başka bir kontrolcü veya Teknik Direktör onaylamalıdır).
  - **Montaj Kuralı:** Bir montajın onaylanabilmesi için altındaki tüm referans parçaların da onaylanmış olması (veya aynı anda birlikte onaylanması) gerekir.
- **Yeni Revizyon Başlat:** Onaylanmış bir parçada değişiklik gerekiyorsa Kontrolcü veya Yönetici **"Yeni Revizyon Başlat"** diyerek durumu tekrar `Çalışmada` yapar.

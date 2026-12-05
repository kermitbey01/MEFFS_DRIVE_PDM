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
Kasaya Al montaj, parça ve **teknik resim** (.SLDDRW) için çalışır. Resim açıkken basılırsa resim ve gösterdiği model(ler) listelenir: model zaten kasadaysa olduğu yerde kalır ve resim ona linklenir; resim, modelin alt takımındaki **03_Drawings** klasörüne önerilir.
Montajı ve parçalarını kasa dışında (masaüstü, indirilenler vb.) kaydettiyseniz bunları tek tek taşımayın: dosyaları Windows'ta taşırsanız montaj parçaları eski yerlerinde arar ve linkler kopar.
1. Montajı SOLIDWORKS'te açın ve kaydedin.
2. Görev panelinde **📥 Kasaya Al**'a basın. Montaj ve bağlı olduğu tüm dosyalar (alt montajlar, parçalar, bastırılmış bileşenler dahil) listelenir.
3. Her dosya için önerilen işlemi ve kasadaki hedef klasörü kontrol edin:
   - Montaja klasör seçtiğinizde parçaları o alt takımın **01_Parts**, alt montajları **02_Subassemblies** klasörüne otomatik önerilir. Elle seçtiğiniz klasörler değişmez.
   - Kaynak klasörün adı kasadaki bir klasörle aynıysa (ör. `...\20_SU_Suspension\`) o klasör önerilir.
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

### Teknik Resimler
Teknik resimler (.SLDDRW) ayrı dosyalardır; alt takımın **03_Drawings** klasöründe, modelle aynı adla durmaları önerilir (ör. `MEF27/10_CH_Chassis/03_Drawings/pim.SLDDRW`). Kasaya Al resimleri bu klasöre önerir. Bir resim, gösterdiği parçaya / montaja SOLIDWORKS referansıyla bağlıdır; resmi **SOLIDWORKS görev panelinden** check-in yapınca bağlantı kaydedilir.
- **Detaylar → Teknik Resimler** sekmesi (Kullanım, Sürümler ve Notlar'ın yanında): üstte resim seçici (birden fazla resim varsa) ve "modele göre güncel mi" şeridi; altında seçili resmin sürüm **zaman çizelgesi**: grafik, önizleme, 9.1 etiketi, hangi model sürümüyle yapıldığı, not, kim, tarih, onay. Aynı model sürümüyle yapılan resim sürümleri aynı renk tonundadır. Çift tık o sürümü salt-okunur açar; büyük önizleme, SOLIDWORKS'te açma ve resmin kendi detayları da buradan.
- **Sürüm etiketi 9.1:** modelin v9'u için resmin 1. sürümü. Resim aynı model sürümünde düzeltilirse 9.2, model v10 olup resim güncellenince 10.1 olur. Resmin kendi sürüm geçmişi (v1, v2…) ayrıca durur.
- **⚠ Güncel değil:** model, resmin son check-in'inden sonra değişmiştir; resim eski sürümü gösteriyor, güncellenmeli.
- Sol paneldeki **"Teknik resimleri göster"** kutucuğuyla resim dosyaları tabloda gösterilir / gizlenir (tercih bu bilgisayarda saklanır).
- Kasa Gezgini'ndeki **Resim** sütunu: ✔ resmi var ve güncel · ⚠ resmi eski sürümü gösteriyor · — resmi yok. Çift tık Detaylar'ı Teknik Resimler sekmesinde açar.
- Bir parçanın genellikle tek resmi olur (birden fazla sayfa aynı dosyada); montajların birden fazla resmi olabilir (montaj, patlatılmış görünüş/BOM, kaynak). Montaj resmi yalnızca montajın kendisi için sayılır, içindeki parçalar için değil.

### Üretim Paketi (📦)
Bir parçayı ya da montajı seçip araç çubuğundaki **📦 Üretim Paketi** düğmesine (veya sağ tık → Üretim paketi oluştur) basın, zip'in kaydedileceği yeri seçin. Paket adı dosyadan gelir (ör. `pim_Rev02_v8.zip`) ve içinde:
- **3D model** (montajda montaj ve tüm alt parçaları, `Model/` altında),
- **teknik resimler** (`Teknik_Resimler/`; montajda montajın kendi resimleri ve tüm alt parçalarının resimleri),
- **teknik resimlerin PDF'leri** (`Teknik_Resimler/<ad>.pdf`, SOLIDWORKS'ün kendi vektör çıktısı),
- **tasarım brief'i (PDF):** başlık bloğu (rev, sürüm, durum, alt takım), önizleme, açıklama, malzeme / kütle / ölçüler, toplam ihtiyaç, uyarılar (onaylı değil, resim eski, malzeme yok…), teknik resimler, montajda parça listesi, kullanıldığı montajlar, notlar, sürüm geçmişi ve paket içeriği. Köşede takım logosu bulunur. Brief'in sonunda **her teknik resim A4 dikey bir sayfada**, takım çerçevesi ve bilgi şeridiyle yer alır. Resim **vektördür** (yakınlaştırınca bulanıklaşmaz) ve A4'e sığdırılır; yatay bir resim (ör. A3 yatay) çevrilince daha büyük sığıyorsa açıklamaları ve anteti dahil tamamı **90° çevrilir** (okumak için sayfayı saat yönünde çevirin), çerçeve ve şerit aynı kalır. Şeritteki "ÖLÇEK" hücresi küçültme oranını ve çevrildiyse "90° çevrik" yazar; kağıttan cetvelle ölçmeyin, ölçüleri resimden okuyun. Her resim sayfasının altında **"Sadece önizleme içindir. Üretim için orijinal teknik çizimleri kullanın"** notu bulunur: üretimde paketteki `Teknik_Resimler\` dosyaları kullanılmalıdır.
- Resimlerin PDF'leri **hazır olarak saklanır** ve herkes kullanır: bir teknik resmi SOLIDWORKS görev panelinden check-in yaptığınızda PDF'i o an üretilip kasaya konur. Paket / brief önce bu hazır PDF'e bakar; varsa SOLIDWORKS hiç açılmaz ve birkaç saniyede biter. Resim ya da gösterdiği model yeni sürüm alınca yeni PDF gerekir.
- Hazır PDF yoksa (ör. eski check-in'ler) SOLIDWORKS kullanılır: açıksa ona bağlanılır (resim bir anlığına açılıp kapanır), kapalıysa arka planda görünmez başlatılıp iş bitince kapatılır (~20 sn). Üretilen PDF de saklanır; aynı resim için bir dahaki sefer hızlıdır. SOLIDWORKS yoksa ya da çeviri başarısız olursa brief'te eskisi gibi önizleme görüntüsü kullanılır ve uyarılarda yazar.
Yalnızca brief lazımsa **🖨 Yazdırılabilir Brief (PDF)** düğmesi (veya sağ tık → Yazdırılabilir brief indir) aynı brief'i tek bir PDF olarak kaydeder; içerik paketteki brief'in birebir aynısıdır, yalnızca "paket içeriği" tablosu yoktur ve resim sayfalarındaki not orijinal çizimin kasadaki yerini gösterir.
Dosyalar **kasadaki son sürümden** alınır; bilgisayarınızdaki kaydedilmemiş değişiklikler pakete girmez. Teknik resim seçiliyse gösterdiği modelin paketi hazırlanır.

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

### Parça Adı Seçimi
Dosya adları şu kuralla verilir: `[ALT TAKIM]-[ALT SİSTEM]-[TÜR]-[NUMARA](-[YÖN])_[Açıklama]`, ör. `SU-FC-P-012-FL_UprightKnuckle.SLDPRT`.
- **SOLIDWORKS'te:** yeni bir parça ya da montajı ilk kez kaydederken (Ctrl+S / Kaydet) SOLIDWORKS'ün kaydet penceresi yerine seçim ekranı açılır. Alt takım, alt sistem (yalnızca seçilen takımınkiler), tür ve isterseniz yön seçilir, açıklama yazılır; dosya kasadaki doğru klasöre (ör. `20_SU_Suspension/01_Parts`) kaydedilir. Kasa dışına kaydetmek ya da kural dışı ad vermek için **SOLIDWORKS penceresiyle kaydet**'e basın. Daha önce kaydedilmiş dosyaların "Farklı Kaydet"i (kopya, STEP/DXF) eskisi gibidir.
- **Numara** sistem tarafından verilir (gri kutu) ve her alt takımın kendi sayacıdır: şasinin ilk parçası da süspansiyonun ilk parçası da 001 olabilir. Numara kaydederken Drive'da kesinleşir; iki kişi aynı anda kaydetse de aynı numarayı almaz. Master'ın numarası her alt takımda 000'dır.
- **Açıklama** zorunludur, en çok 30 karakter. Türkçe harfler ve boşluklar otomatik düzeltilir ("ön braket" → `OnBraket`); ekranın altında son hali görünür.
- **Kasa Gezgini'nde yeniden adlandırma:** sağ tık → **✎ Yeniden adlandır…** (ya da araç çubuğu). Aynı alt takımda kalırsa numara değişmez. Tür ya da alt takım değişirse dosya doğru klasöre de taşınır; aynı adı taşıyan teknik resmi de istenirse birlikte adlandırılır. Dosyayı kullanan montajlar değiştirilmez: SOLIDWORKS onları açarken eski adı bulamazsa eklenti yeni adı verir.
- **Listeler** (alt takımlar, alt sistemler, türler, yön belirteçleri) kasadaki **PDM_Isimlendirme** Google Sheet'indedir; Ayarlar → **Listeyi Aç** ile açılır ya da seçim ekranındaki "Listeyi düzenle" bağlantısıyla. Sheet'e eklenen satır birkaç dakika içinde herkesin seçim ekranına gelir. İlk kurulumda yönetici şablonu Ayarlar → **İsimlendirme Listesini Yükle** ile yükler.

### Montaj Yapı Ağacı (🧩)
Montaja sağ tık → **🧩 Yapı ağacı** (ya da Detaylar → **Yapı Ağacı** sekmesi) montajı soldan sağa bir akış şeması olarak gösterir: ana montaj → alt montajlar → parçalar. Her kutuda önizleme, ad, revizyon / sürüm / durum ve açıklama; çizgideki **×n** o montajda doğrudan kaç adet kullanıldığını, kutudaki **toplam** ana montajdaki toplam adedi gösterir. Ana montaj kutusunda kaç çeşit parça ve toplam kaç adet olduğu yazar. Turuncu çerçeve: parça montajın son check-in'inden sonra değişti. Alt montajları sağdaki −/+ ile daraltın; çift tık o dosyanın detaylarını açar. Harita gibi kullanılır: fareyle sürükleyerek kaydırın, tekerlekle imlecin olduğu yere yakınlaştırın; **%100** ilk görünüme döner; **🖼 PNG kaydet** ile resmini alabilirsiniz. Bilgi montajın SOLIDWORKS'ten yapılan son check-in'inden gelir; adetleri bilinmeyen eski check-in'lerde bir parçanın hangi seviyede olduğu kesin bilinemez.

### Açıklama
Her parça / montajın serbest bir **açıklaması** olabilir (ne olduğu, ne işe yaradığı). Zorunlu değildir.
- SOLIDWORKS görev panelinden **check-in** yaparken sürüm notunun altında açıklama alanı çıkar (kasadaki açıklamayla dolu gelir; değiştirmezseniz bir şey yazılmaz). **📥 Kasaya Al** listesinde de "Açıklama" sütunu vardır.
- Kasa Gezgini'nde: sağ tık → **✏ Açıklamayı düzenle…**, ya da Detaylar'da başlığın altındaki açıklamaya tıklayın. Değişiklik herkese görünür ve geçmişe "Açıklama değişti" olarak yazılır.
- Açıklama tabloda dosya yolunun üzerine gelince, Detaylar'da, yapı ağacında ve üretim paketinin brief'inde görünür; **Dosya Ara** kutusu açıklamada da arar.

### Dosyayı Başka Klasöre Taşımak (📁)
Yanlış klasöre konmuş bir parçayı seçip araç çubuğunda **📁 Taşı…** (ya da sağ tık → Başka klasöre taşı) deyin ve yeni klasörü seçin. Dosya Drive'da taşınır; geçmişi, sürümleri ve onay durumu aynen kalır, geçmişe "Taşındı" yazılır. Bilgisayarınızdaki kopya hemen yeni yerine iner (eskisi `.pdmtrash`'e gider); diğer bilgisayarlarda bir sonraki eşitlemede taşınır.
- **Check-out durumundaki** dosya taşınamaz (önce check-in ya da Undo Check-out); SOLIDWORKS'te açık dosyayı önce kapatın.
- Dosyayı kullanan montaj / resimler değiştirilmez. SOLIDWORKS onları açarken parçayı eski yerinde bulamazsa PDM eklentisi kasadaki yeni yerini kendisi verir; "dosyayı bul" sorusu çıkmaz. Bu, kasada o adla **tek dosya** olduğu sürece çalışır (aynı adlı iki dosya varsa SOLIDWORKS eskisi gibi sorar; bu yüzden kasada dosya adlarını benzersiz tutun). Montajı bir sonraki check-out → kaydet → check-in'de yeni yol dosyaya da yazılır.
- Başka bir alt takımın klasörüne taşırsanız onaylayıcılar da değişir; isimlendirme kuralına uymuyorsa uyarı çıkar.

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
- **Elle not:** Detaylar → Notlar sekmesindeki **+ Not ekle** ile herkes dosyaya not ekleyebilir (üretim notu, dikkat edilecek nokta…). Not, adınızla ve dosyanın o anki sürümüyle kaydedilir; sonradan silinemez.
- **Otomatik red:** Bir parça reddedilir, yeni revizyona açılır ya da iptal edilirse, onu kullanan ve kontrolde bekleyen montajlar otomatik reddedilir; notunda hangi parça yüzünden olduğu yazar (ör. "pim.SLDPRT parçasının reddinden dolayı otomatik reddedilmiştir. Parça tamamlandıktan sonra tekrar onaya gönderin.").
- **Onayla (`Onaylandı` — `Rev 01`, `02`...):**
  - Alt takımın **Kontrolcüsü** (veya **Yönetici**) dosyayı inceler ve onaylar.
  - Onaylandığında revizyon numarası otomatik artar (`00 → 01`, `01 → 02`) ve SOLIDWORKS çizim antet özellikleri (`Revizyon`, `Durum`, `Onaylayan`, `OnayTarihi`) güncellenir.
  - **Önemli Kural:** Kontrolcü, son onaydan bu yana kendisinin check-in yaptığı bir dosyayı onaylayamaz (başka bir kontrolcü veya Teknik Direktör onaylamalıdır).
  - **Montaj Kuralı:** Bir montajın onaylanabilmesi için altındaki tüm referans parçaların da onaylanmış olması (veya aynı anda birlikte onaylanması) gerekir.
- **Yeni Revizyon Başlat:** Onaylanmış bir parçada değişiklik gerekiyorsa Kontrolcü veya Yönetici **"Yeni Revizyon Başlat"** diyerek durumu tekrar `Çalışmada` yapar.

# PDM Drive Bridge — İki Kişilik Kullanım Test Planı

Bu plan, iki kişinin iki ayrı bilgisayarda birlikte yürüteceği uçtan uca kullanım testleridir. Amaç, gerçek kullanımda ortaya çıkabilecek hataları (özellikle iki kişinin aynı anda çalıştığı durumları) sahaya çıkmadan yakalamaktır.

- **A** — Yönetici (admin). Aynı zamanda tasarımcı olarak da çalışır.
- **B** — Tasarımcı. Bazı bölümlerde Suspension alt takımının **onaylayıcısı** yapılır (bölüm 2'de).
- **⏱** işaretli adımlar iki kişinin **aynı anda** (sesli sayarak, "3-2-1-şimdi") yapması gereken adımlardır.
- Her testin sonucunu **✓ (geçti) / ✗ (kaldı) / ~ (kısmen)** olarak işaretleyin. Kalanlar için en alttaki hata kaydı şablonunu doldurun ve ilgili günün log dosyalarını ekleyin (`%LOCALAPPDATA%\PdmBridge\logs\`).

---

## 0. Hazırlık

| # | Hazırlık | Kim |
|---|---|---|
| H1 | İki bilgisayarda aynı SOLIDWORKS 2025 sürümü kurulu. | A, B |
| H2 | Test için **ayrı bir kasa** kullanın (ayrı `PDM_VAULTS` klasörü / sezon klasörü ör. `TEST27`). Gerçek kasada test yapmayın. | A |
| H3 | B, Ortak Drive'a **Contributor** olarak eklenmiş. | A |
| H4 | Kasa klasörü Google Drive for Desktop ile **eşitlenmiyor**. | A, B |
| H5 | İki bilgisayarın saatleri doğru (otomatik saat açık). | A, B |
| H6 | Test verisi (kasa dışında, masaüstünde) hazır: **Montaj `TestAssy`** → alt montaj `TestSub` (2 parça: `ParcaA`, `ParcaB`) + 1 doğrudan parça `ParcaC` (3 adet kullanılmış) + `ParcaA` için teknik resim + montaj için teknik resim. En az bir Toolbox cıvatası içersin. | A |
| H7 | Ekran kaydı (Win+G) açık tutulursa hataların yeniden üretimi kolaylaşır. | A, B |

---

## E. Eşzamanlı testler (iki kişi aynı anda) — kritiklik sırasına göre

Bu bölümdeki testler sistemin **iki kişi aynı anda çalışırken** tutarlı kalıp kalmadığını ölçer ve tek kişiyle yapılamaz. En kritikten en az kritiğe sıralanmıştır: listenin başındakiler başarısız olursa **veri kaybı** veya **yanlış onaylı parça** riski vardır.

**Nasıl yapılır:** İki kişi telefonda/yan yana olsun. Herkes son tıklamadan önceki adıma kadar gelsin, biri sesli "3-2-1-şimdi" saysın, ikisi aynı anda tıklasın. Her testi **en az 3 kez** tekrarlayın (zamanlama her seferinde farklı düşer). Sonuçları iki bilgisayarda ayrı ayrı kontrol edin ve **Şimdi Eşitle** sonrası tekrar bakın. Bölümlerdeki ⏱ işaretli testler buradakilerle aynıdır; `EŞ-` kodlu testler yalnızca bu bölümde yer alır.

### Seviye 1 — Kritik (veri kaybı / üzerine yazma riski)

| Sıra | ID | Aynı anda yapılacak | Beklenen sonuç | Başarısız olursa | Sonuç |
|---|---|---|---|---|---|
| 1 | KLT-04 | A ve B **aynı dosyaya** aynı anda Check-out. | Yalnızca biri kilidi alır; diğeri kilit sahibinin adıyla reddedilir. İki bilgisayarda da kilit sahibi aynı görünür. | İki kişi aynı dosyayı düzenler, sonra check-in yapan diğerinin işini ezer. | |
| 2 | KLT-05 | KLT-04'ü üç farklı dosyayla, ayrıca biri Kasa Gezgini'nden diğeri SOLIDWORKS görev panelinden olacak şekilde tekrarla. | Her denemede tek kazanan; hiçbir anda iki kişide aynı kilit yok. | Kilit, giriş noktasına göre farklı davranıyor demektir. | |
| 3 | CIN-10 | Kasa dışında **aynı adlı** iki farklı dosya; ikisi aynı klasöre aynı anda **ilk check-in**. | Biri yüklenir; diğeri "Kasada bu yolda zaten bir dosya var" alır. İlk yüklenenin içeriği değişmez. | Bir kişinin parçası sessizce diğerininkiyle değiştirilir. | |
| 4 | EŞ-01 | B check-out'lu dosyasını değiştirip **Check-in**'e basarken A aynı anda o kilidi **Zorla Aç**. | Tek tutarlı sonuç: ya B'nin check-in'i tamamlanır ya da reddedilir ve B'nin dosyası `.conflict`/çakışma olarak korunur. Sürüm numarası atlamaz veya çift artmaz. | B'nin işi kaybolur ya da yarım sürüm oluşur. | |
| 5 | EŞ-02 | A `TestAssy`'yi check-out edip alt parçalar sorusuna **Evet** derken B aynı anda `ParcaB`'yi check-out. | `ParcaB` yalnızca birinde kilitli; A'nın sonuç listesinde "başkasında" olarak görünür ya da B reddedilir. Hiçbir parça iki kişide kilitli değil. | Toplu kilitleme tekli kilitle yarışıp çift kilit üretir. | |
| 6 | EŞ-03 | A bir dosyaya **Undo Check-out** yaparken B aynı anda o dosyayı **Check-out**. | Ya B kilidi alır ve A'nın Undo'su tamamlanmış olur ya da B reddedilir. B kilidi aldıysa elindeki dosya Drive'daki son temiz sürümdür (A'nın değişiklikleri değil). | B, A'nın vazgeçtiği yarım değişiklikler üzerinde çalışmaya başlar. | |

### Seviye 2 — Yüksek (iş akışı ve isimlendirme bütünlüğü)

| Sıra | ID | Aynı anda yapılacak | Beklenen sonuç | Başarısız olursa | Sonuç |
|---|---|---|---|---|---|
| 7 | ONY-16 | Aynı Kontrolde dosyada A **Onayla**, B **Reddet** (B onaylayıcı). | Tek işlem geçerli; diğerine "Başka bir kullanıcı aynı anda işlem yapıyor". Revizyon en fazla bir kez artar. Geçmişte tek kayıt. | Revizyon iki kez artar ya da dosya hem onaylı hem reddedilmiş görünür. | |
| 8 | EŞ-04 | A bir parçayı **Reddet**, B aynı anda o parçayı kullanan montajı **Onayla**. | Montaj, reddedilen parçayla **onaylı kalamaz**: ya montaj onayı reddedilir ya da otomatik red montajı geri döndürür. | Onaysız parça içeren montaj "Onaylandı" olur ve üretime gider. | |
| 9 | EŞ-05 | İkisi de aynı montajı (alt parçalarla) aynı anda **Kontrole Gönder**. | Montaj ve alt parçalar bir kez Kontrolde; Bekleyen Onaylar'da her dosya tek satır; geçmişte çift kayıt yok. | Onay listesinde mükerrer satırlar, karışık durumlar. | |
| 10 | ISM-05 | **Aynı alt takımda** ikisi aynı anda yeni parça kaydetsin (isimlendirme ekranı). | Farklı numaralar (ör. 002 ve 003). | İki parça aynı numarayı alır; ad çakışması, ileride kayıp referans. | |
| 11 | EŞ-06 | İkisi aynı anda, **aynı standart parçayı** (aynı ad ve içerik) içeren farklı montajları **Kasaya Al** ile alsın. | Standart parça kasada **tek** dosya olur; ikinci kişi "Kasadakini kullan"a yönlenir ya da çakışmayı kırmızı satırda görür. | Aynı adlı iki dosya oluşur; montajlar yanlış parçayı açar. | |
| 12 | EŞ-07 | Aynı dosyayı A **📁 Taşı**, B **✎ Yeniden adlandır** aynı anda. | Biri tamamlanır, diğeri reddedilir veya güncel konum/adla sonuçlanır. Dosya tek yerde, tek adla; geçmiş korunur. | Dosya kopyalanır, kaybolur ya da iki bilgisayarda farklı yerde görünür. | |
| 13 | EŞ-08 | A bir parçayı **Taşı** ile taşırken B aynı anda o parçayı kullanan montajı SOLIDWORKS'te **aç**. | Montaj ya eski konumdan (taşıma bitmeden) ya da eklentinin verdiği yeni konumdan açılır; "dosyayı bul" sorusu ve kırık referans yok. | Montaj açılışında kayıp parça. | |

### Seviye 3 — Orta (eşitleme ve görünürlük)

| Sıra | ID | Aynı anda yapılacak | Beklenen sonuç | Başarısız olursa | Sonuç |
|---|---|---|---|---|---|
| 14 | EŞ-09 | A bir dosyanın yeni sürümünü **check-in** ederken B aynı dosyada **Son Sürümü Al** / dosyayı SOLIDWORKS'te aç. | B'de yarım/bozuk dosya açılmaz; ya önceki tam sürüm ya da yeni tam sürüm. Kısa süre sonra Senk. ✓. | Bozuk dosya açılır veya SOLIDWORKS çöker. | |
| 15 | CIN-09 | İkisi **farklı dosyaları** aynı anda check-in. | İkisi de başarılı; sürümler, geçmiş ve `_Versiyonlar` doğru dosyaya yazılır. | Bir kişinin sürüm kaydı diğerinin dosyasına düşer. | |
| 16 | EŞ-10 | A Ayarlar'da B'nin **onaylayıcı rolünü kaldırıp kaydederken** B aynı anda bir dosyayı **Onayla**. | Ya onay rol değişmeden önce geçerli sayılır ya da reddedilir; sonuç iki bilgisayarda aynı ve geçmişte açık. İmza uyarısı çıkmaz. | Yetkisi kalkmış kişinin onayı belirsiz durumda kalır. | |
| 17 | EŞ-11 | İkisi aynı anda **Şimdi Eşitle** (her birinde 3–4 bekleyen değişiklik varken). | İkisi de hatasız biter; sonunda iki kasa aynı. | Eşitleme takılır ya da bir değişiklik bir tarafa hiç inmez. | |
| 18 | DAY-09 | Yarım saat boyunca ikisi de normal çalışsın; sonra iki kasayı karşılaştırın. | Dosya listesi, Rev/Sürüm, durum, kilitler iki bilgisayarda birebir aynı. | Yukarıdaki testlerin yakalamadığı genel bir tutarsızlık var demektir. | |

### Seviye 4 — Düşük (bilgi alanları)

| Sıra | ID | Aynı anda yapılacak | Beklenen sonuç | Başarısız olursa | Sonuç |
|---|---|---|---|---|---|
| 19 | EŞ-12 | İkisi aynı dosyaya aynı anda **+ Not ekle**. | İki not da kaydedilir, ikisi de iki bilgisayarda görünür. | Notlardan biri kaybolur. | |
| 20 | EŞ-13 | İkisi aynı dosyanın **açıklamasını** aynı anda farklı metinle değiştirsin. | Son kaydeden geçerli; iki bilgisayarda aynı metin; geçmişte iki değişiklik. Dosya bozulmaz. | İki bilgisayarda farklı açıklama kalır. | |
| 21 | ISM-06 | **Farklı alt takımlarda** aynı anda yeni parça kaydet. | Her alt takım kendi sayacından numara alır (ikisi de 001 olabilir). | Sayaçlar birbirini etkiliyor demektir. | |

---

## 1. Kurulum ve ilk giriş

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| KUR-01 | A | `install.ps1 -RegisterSolidWorksAddin` çalıştır. | Agent ve eklenti hatasız kurulur. | |
| KUR-02 | A | Agent'ı aç, 1. sekmede kasa yolu, Drive ID, `client_secret.json`, ad gir → Google ile Giriş. | Tarayıcı açılır, izin sonrası bağlanır, tepsi simgesi çevrimiçi olur. | |
| KUR-03 | A | "Aktif Hesabımı Yönetici Yap". | A yönetici olur; imzalama anahtarı oluşur. | |
| KUR-04 | A | Standart klasör yapısını yükle → Önizle ve Oluştur. | Drive'da sezon klasörü ve alt takım klasörleri oluşur; önizlemede listelenenle birebir aynı. | |
| KUR-05 | A | İsimlendirme listesini yükle → Listeyi Aç. | Google Sheet oluşur ve tarayıcıda açılır. | |
| KUR-06 | A | team-config.json paketini kaydet, `bin` klasörünü ZIP yapıp B'ye gönder. | ZIP oluşur; içinde `client_secret` ve genel anahtar var, **özel anahtar yok**. | |
| KUR-07 | B | ZIP'i çıkar, Agent'ı aç. | Ayarlar hazır gelir; yalnızca ad girmek yeterli. | |
| KUR-08 | B | Google ile Giriş; "doğrulanmamış uygulama" uyarısında Gelişmiş → İlerle. | Bağlanır; kasa (boş klasör yapısı) iner. | |
| KUR-09 | B | "Windows açılışında başlat" ve "sağ tık menüsü" kutularını işaretle, bilgisayarı yeniden başlat. | Agent açılışta tepside başlar (pencere açmadan); kasa dosyasına sağ tıkta "PDM Bridge" menüsü var. | |
| KUR-10 | B | SOLIDWORKS'ü aç. | Görev panelinde PDM Drive Bridge sekmesi görünür. | |
| KUR-11 | B | Agent kapalıyken SOLIDWORKS'te görev paneline bak, sonra Agent'ı aç. | Panel bağlantı yok durumunu anlaşılır gösterir; Agent açılınca kendiliğinden toparlanır. | |
| KUR-12 | B | Yanlış Drive ID ile bağlanmayı dene (sonra düzelt). | Anlaşılır hata mesajı; uygulama çökmez. | |
| KUR-13 | B | Kasa yolu olarak Google Drive for Desktop klasörü seçmeyi dene. | Uyarı verir / engeller. | |

## 2. Roller, yetkiler ve güvenlik

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| ROL-01 | A | Kullanıcı ve Rol Yönetimi sekmesini aç. | B listede: ad, e-posta, rol (Tasarımcı), son giriş, bilgisayar adı. | |
| ROL-02 | B | Ayarlar'da rol ve klasör yapısı sekmelerini aç. | Salt okunur; kaydet düğmeleri pasif. | |
| ROL-03 | B | Kasa Gezgini araç çubuğuna bak. | "Bekleyen Onaylar" görünmez; "Hata Düzeltme" kullanılamaz. | |
| ROL-04 | A | B'yi **Suspension onaylayıcısı** yap, kaydet. | Kayıt başarılı. B'de bir sonraki eşitlemede "Bekleyen Onaylar" düğmesi belirir. | |
| ROL-05 | B | Drive web arayüzünden `.pdmbridge/vault.json`'ı indir, kendini `admins`'e ekleyip geri yükle (Contributor buna izin veriyorsa). | Tüm istemcilerde "Yetkisiz değişiklik reddedildi" uyarısı; B yönetici **olmaz**; eski ayarlar geçerli kalır. | |
| ROL-06 | A | ROL-05 sonrası ayarları kendi bilgisayarından yeniden kaydet. | Uyarı kalkar; ayarlar düzelir. | |
| ROL-07 | B | Drive web arayüzünden bir kasa dosyasını silmeyi / çöpe atmayı dene. | Contributor yetkisi buna izin vermez. | |
| ROL-08 | A | B'nin rolünü Tasarımcı'ya geri al (bölüm 12 bitince). | B'de onay yetkisi ve düğme kaybolur. | |

## 3. Eşitleme (senkron)

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| SNK-01 | A | Kasaya bir parça ekleyip check-in yap. | B'de ≤ ~15–30 sn içinde dosya **salt okunur** olarak iner, Senk. ✓. | |
| SNK-02 | B | Dosyanın Windows özelliklerine bak. | "Salt okunur" işaretli. | |
| SNK-03 | A | Aynı dosyayı check-out → değiştir → check-in. | B'de yeni sürüm kendiliğinden iner; Rev/Sürüm sütunu güncellenir. | |
| SNK-04 | B | SNK-03 sırasında dosya B'de SOLIDWORKS'te **açıkken** A check-in yapsın. | B'de dosya açıkken ezilmez / SOLIDWORKS çökmez; Senk. ↓ gösterir; dosya kapatılınca iner. | |
| SNK-05 | B | "Şimdi Eşitle" düğmesi. | Beklemeden eşitler; ilerleme/sonuç görünür. | |
| SNK-06 | B | Agent'ı kapat; A bu sırada 3 dosya check-in yapsın; B Agent'ı aç. | Açılışta 3 dosya iner; kaçırılan bildirimler de gösterilir. | |
| SNK-07 | B | Senk. sütun başlığının üzerine gel. | Tüm simgelerin açıklaması çıkar. | |
| SNK-08 | A | Büyük bir dosya (≥ 100 MB) check-in yap. | B'de indirme sırasında yarım dosya açılmaz; tamamlanınca ✓. | |
| SNK-09 | A | Drive web'den (yönetici olarak) bir kasa dosyasını sil. | B'de dosya kalıcı silinmez, `.pdmtrash\<tarih>\` altına taşınır. | |
| SNK-10 | B | Check-out'u B'de olan bir dosyayı A Drive'dan silsin. | B'de dosyaya dokunulmaz; durumu **Çakışma** olur. | |
| SNK-11 | B | Kasadaki bir dosyayı başka programda (ör. Excel ile `.xlsx` / bir dosyayı kilitleyen program) açık tut; A o dosyanın yeni sürümünü yüklesin. | Yalnızca o dosya beklemede kalır; diğer dosyaların eşitlemesi devam eder. | |

## 4. Check-out ve kilit

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| KLT-01 | A | Parçayı Kasa Gezgini'nden check-out. | A'da 🔒 yeşil, dosya yazılabilir. | |
| KLT-02 | B | Aynı dosyaya bak. | 🔒 kırmızı, "Kilitli: A"; dosya salt okunur. B'ye "✎ Check-out" bildirimi gelir. | |
| KLT-03 | B | Aynı dosyayı check-out etmeyi dene. | Reddedilir; mesajda kilit sahibinin adı yazar. | |
| KLT-04 | A, B | ⏱ **Aynı dosyayı aynı anda** check-out et. | Yalnızca biri kazanır; diğeri "başkasında" mesajı alır. İkisinde de kilit sahibi aynı görünür. | |
| KLT-05 | A, B | ⏱ KLT-04'ü 3 kez farklı dosyalarla tekrarla. | Her seferinde tek kazanan; hiçbir zaman iki kişide aynı anda kilit yok. | |
| KLT-06 | A | Zaten sizde olan dosyayı tekrar check-out. | "Zaten sizde check-out durumunda" — hata değil. | |
| KLT-07 | A | SOLIDWORKS görev panelinden check-out. | Panel durumu ve Kasa Gezgini aynı anda güncellenir. | |
| KLT-08 | A | Windows Gezgini sağ tık → PDM Bridge → Check-out. | Aynı sonuç. | |
| KLT-09 | A | Montaj `TestAssy` check-out → alt parçalar sorusuna **Hayır**. | Yalnızca montaj kilitlenir. | |
| KLT-10 | A | Undo sonrası tekrar check-out → **Evet**. | Montaj + tüm alt montaj ve parçalar kilitlenir. | |
| KLT-11 | B → A | B önce `ParcaB`'yi check-out etsin; sonra A montajı check-out edip **Evet** desin. | `ParcaB` "başkasında kilitli" olarak ayrıca listelenir ve alınmaz; diğerleri alınır. | |
| KLT-12 | A | Görev panelinden montaj check-out (montaj açık, son haline yeni parça eklenmiş, kaydedilmemiş). | Liste montajın **o anki** halinden gelir (yeni parça dahil). | |
| KLT-13 | A | Kasa Gezgini'nden aynı montaj check-out. | Liste son check-in'deki halinden gelir. Hiç SOLIDWORKS'ten check-in yapılmamışsa soru çıkmaz. | |
| KLT-14 | B | **Kontrolde** durumundaki bir dosyayı check-out etmeyi dene. | Reddedilir, nedeni yazar. | |
| KLT-15 | B | **Onaylandı** durumundaki dosyayı check-out etmeyi dene. | Reddedilir; "Yeni Revizyon Başlat" gerektiği anlaşılır. | |
| KLT-16 | B | Drive'da B'dekinden daha yeni sürümü olan dosyayı (B Agent kapalıyken A güncellemiş) check-out etmeyi dene. | Reddedilir veya önce son sürüm alınır; eski sürüm üzerinden çalışmaya izin verilmez. | |

## 5. Check-in ve sürümler

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| CIN-01 | A | Parçayı değiştir, kaydet, görev panelinden check-in, sürüm notu yaz. | v1 → v2; kilit kalkar; dosya tekrar salt okunur. | |
| CIN-02 | A | Drive'da `_Versiyonlar/.../v002_R00/` klasörüne bak. | Orijinal adla kopya var. | |
| CIN-03 | A | Hiçbir şey değiştirmeden check-out → check-in. | **Sürüm artmaz**; uyarı/bilgi mesajı anlaşılır. | |
| CIN-04 | A | Parçaya malzeme ata, görev panelinden check-in. | Detaylar'da malzeme, kütle, ölçüler (mm) görünür. B'de de aynı. | |
| CIN-05 | A | Malzemesiz parçayı check-in. | "⚠ Malzeme atanmamış" uyarısı; kütle boş. | |
| CIN-06 | A | Aynı parçayı Kasa Gezgini'nden check-in. | Check-in olur; malzeme bilgisi okunamaz (beklenen kısıt). | |
| CIN-07 | A | Montaj + değişen 2 parçayı birlikte check-in. | Yükleme sırası parça → alt montaj → ana montaj; sonunda montaj turuncu **değil**. | |
| CIN-08 | A | Check-in penceresinde açıklama alanını değiştir. | Açıklama B'de de görünür; geçmişe "Açıklama değişti" yazılır. | |
| CIN-09 | A, B | ⏱ İki kişi **farklı dosyaları aynı anda** check-in. | İkisi de başarılı; sürümler karışmaz. | |
| CIN-10 | A, B | ⏱ İki kişi kasa dışında **aynı adlı** yeni dosyayı aynı klasöre koyup aynı anda ilk check-in yapsın. | Biri yüklenir; diğeri "Kasada bu yolda zaten bir dosya var" mesajı alır, **üzerine yazılmaz**. | |
| CIN-11 | A | Check-in sırasında interneti kes (Wi-Fi kapat). | Anlaşılır hata; dosya ve kilit tutarlı kalır (yarım sürüm yok); internet gelince tekrar check-in başarılı. | |
| CIN-12 | A | Check-out'u kendisinde olmayan dosyayı check-in etmeyi dene. | Reddedilir. | |

## 6. Undo Check-out ve çakışmalar

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| CAK-01 | A | Check-out → değiştir, kaydet → Undo Check-out → onayla. | Kilit kalkar, Drive sürümü geri iner; yanına `.conflict-A-<zaman>` yedeği oluşur. | |
| CAK-02 | A | Check-out → değiştirmeden Undo. | Yedek oluşmaz; kilit kalkar. | |
| CAK-03 | A | Check-out → SOLIDWORKS'te değiştir ama **kaydetme** → Undo. | Kaydedilmemiş değişiklikler yedeğe girmez (dokümante kısıt); uygulama uyarır veya dosyanın kapatılmasını ister. | |
| CAK-04 | B | Salt okunur bir kasa dosyasının özniteliğini elle kaldırıp (Özellikler → Salt okunur kapat) dosyayı değiştir. | Senk. **!** (çakışma); eşitleme dosyaya dokunmaz. | |
| CAK-05 | A → B | CAK-04 sonrası A aynı dosyanın yeni sürümünü yüklesin. | B'de Çakışma penceresi: iki taraf (sürüm, kim, tarih, boyut) gösterilir. | |
| CAK-06 | B | Çakışma → "Sonra karar ver". | Pencere kapanır; dosya ! olarak kalır; sonra tekrar açılabilir. | |
| CAK-07 | B | Çakışma → "↓ Kasadaki sürümü tut". | Kasadaki iner; B'nin hali `.conflict` kopyası olur; "⚠ Değişiklik kenara alındı" bildirimi. | |
| CAK-08 | B | Yeni bir çakışma oluştur → "↑ Bilgisayardaki sürümü kasaya at". | B'nin hali yeni sürüm olur; A'nın sürümü geçmişte kalır; A'ya iner. | |
| CAK-09 | B | Dosya A'da check-out iken çakışmada "↑ kasaya at" dene. | "Yapılamaz: …" nedeniyle seçenek kapalı/reddedilir. | |
| CAK-10 | B | Elektrik kesintisi senaryosu: check-out'lu dosyayı değiştir, kaydet, bilgisayarı **kapat** (Agent'ı zorla öldür). Açınca check-in. | Değişiklik kaybolmaz; check-in başarılı. | |

## 7. Unutulan check-out koruması

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| UNT-01 | B | Check-out edilmemiş parçayı SOLIDWORKS'te aç, bir özelliği değiştir (kaydetme). | Birkaç saniye içinde "Check-out unutuldu" sorusu. | |
| UNT-02 | B | UNT-01'de **Evet**. | Dosya check-out edilir; değişiklikler korunur; kaydedilebilir. | |
| UNT-03 | B | Soruyu atla (Hayır/kapat). | Görev panelinde kırmızı "Kaydedilemeyecek değişiklik" şeridi; tıklayınca soru tekrar gelir. | |
| UNT-04 | B | UNT-03 sonrası Ctrl+S. | Soru bir kez daha sorulur. | |
| UNT-05 | A → B | A dosyayı check-out etmişken B aynı dosyada değişiklik yapsın. | B'ye check-out yapılamayacağı ve **Farklı Kaydet ile kasa dışına kaydetmesi** gerektiği söylenir; veri kaybı yok. | |
| UNT-06 | B | Onaylı dosyada değişiklik yap. | UNT-05'teki gibi yönlendirme. | |
| UNT-07 | B | Yeniden oluşturma gerektiren (alt parçası değişmiş) montajı yalnızca **aç**. | Sırf açtığı için soru çıkmaz; ancak kaydetmeye çalışınca yakalanır. | |

## 8. Yeni dosya ve isimlendirme

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| ISM-01 | A | SOLIDWORKS'te yeni parça → Ctrl+S. | Standart kaydet yerine isimlendirme ekranı açılır. | |
| ISM-02 | A | Alt takım SU seç. | Alt sistem listesi yalnızca SU'nunkiler. | |
| ISM-03 | A | Tür P, yön FL, açıklama "ön braket" yaz. | Önizleme `SU-xx-P-001-FL_OnBraket`; dosya `20_SU_Suspension/01_Parts`'a kaydedilir. | |
| ISM-04 | A | Açıklamayı boş bırak / 31+ karakter yaz. | Kayda izin vermez; anlaşılır uyarı. | |
| ISM-05 | A, B | ⏱ İkisi de **aynı alt takımda** yeni parçayı aynı anda kaydetsin. | **Farklı numaralar** alırlar (ör. 002 ve 003). | |
| ISM-06 | A, B | ⏱ Farklı alt takımlarda aynı anda kaydet. | Her alt takımın kendi sayacı; ikisi de 001 olabilir. | |
| ISM-07 | A | Tür M (Master) ile kaydet. | Numara 000, klasör `00_Master`. | |
| ISM-08 | A | "SOLIDWORKS penceresiyle kaydet" ile masaüstüne kaydet. | Standart pencere açılır; kural uygulanmaz. | |
| ISM-09 | A | Kaydedilmiş dosyada Farklı Kaydet → STEP. | Eskisi gibi standart pencere; isimlendirme ekranı çıkmaz. | |
| ISM-10 | A | Sheet'e yeni bir alt sistem satırı ekle. | Birkaç dakika içinde **B'nin** isimlendirme ekranında da görünür. | |
| ISM-11 | B | İnternet yokken yeni parça kaydetmeyi dene. | Numara Drive'da kesinleşemediği için anlaşılır mesaj / yerleşik liste; çökme yok. | |
| ISM-12 | A | Yeni dosyanın Senk. durumuna bak, sonra ilk check-in. | Önce ↑ (yüklenmedi); check-in sonrası ✓; B'ye iner. | |

## 9. Kasaya Al

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| KAL-01 | A | Masaüstündeki `TestAssy`'yi aç, kaydet, 📥 Kasaya Al. | Montaj, alt montaj, parçalar (bastırılmışlar dahil) listelenir; Toolbox parçaları hariç tutulur. | |
| KAL-02 | A | Montaja hedef olarak `20_SU_Suspension` seç. | Parçalar `01_Parts`, alt montaj `02_Subassemblies` önerilir. | |
| KAL-03 | A | Bir parçanın klasörünü elle değiştir, sonra montaj klasörünü değiştir. | Elle seçilen klasör değişmez. | |
| KAL-04 | A | Birden çok satır seç, toplu klasör ata. | Hepsi aynı klasöre atanır. | |
| KAL-05 | A | Kasada aynı adlı (farklı içerikli) dosya olan bir parça ekle. | Satır kırmızı; ad değiştirilmeden devam edilemez. | |
| KAL-06 | A | Kasada birebir aynısı olan dosyayla Kasaya Al. | "Kasadakini kullan" önerilir; montaj kasadakine bağlanır. | |
| KAL-07 | A | Kasaya Al ve Linkle → ilk check-in'e Evet. | Eski montaj kapanır, kasadaki açılır; tüm linkler kasadaki dosyaları gösterir; orijinal dosyalar değişmemiş. Yükleme sırası parçalar → üst montaj. | |
| KAL-08 | B | KAL-07 sonrası `TestAssy`'yi aç. | Tüm parçalar bulunur; "dosyayı bul" sorusu yok. | |
| KAL-09 | A | Kasaya Al ortasında hata oluştur (ör. hedef klasördeki bir dosyayı başka programda kilitle). | Kopyalanan dosyalar geri silinir; kasada yarım iş kalmaz. | |
| KAL-10 | A | Teknik resim açıkken Kasaya Al. | Resim + model listelenir; model kasadaysa yerinde kalır, resim `03_Drawings`'e önerilir ve modele linklenir. | |
| KAL-11 | A | Açıklama sütununa açıklama yaz. | Check-in sonrası açıklamalar kasada görünür. | |

## 10. Montaj takibi

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| MON-01 | B | `TestAssy`'yi seç; sağ paneldeki "Bu montajda kullanılanlar". | Alt montaj, alt montajın parçaları ve `ParcaC` listelenir. | |
| MON-02 | B | `ParcaA`'yı seç; "Kullanıldığı montajlar". | `TestSub` ve `TestAssy` listelenir. | |
| MON-03 | B | Detaylar → Kullanım: adetler. | `ParcaC` ×3; toplam ihtiyaç doğru (alt montaj iki kez sayılmaz, bastırılmış hariç). | |
| MON-04 | A | `ParcaA`'yı check-out → değiştir → check-in. | B'de `TestSub` ve `TestAssy` **turuncu**; üzerine gelince "ParcaA v2 → v3". | |
| MON-05 | A | `TestSub` ve `TestAssy`'yi check-out → aç, kaydet → check-in. | Turuncu kalkar (her iki bilgisayarda). | |
| MON-06 | B | Montaja sağ tık → 🧩 Yapı ağacı. | Akış şeması; ×n ve toplam adetler doğru; turuncu çerçeve (varsa) doğru parçada. | |
| MON-07 | B | Yapı ağacında sürükle, tekerlekle yakınlaştır, %100, −/+ daralt, çift tık, PNG kaydet. | Hepsi çalışır; PNG okunaklı. | |
| MON-08 | A | `ParcaB`'yi uygulamadan **Taşı** ile başka klasöre taşı. | B'de `TestAssy` açılırken parça otomatik bulunur; soru çıkmaz. | |
| MON-09 | A | Kasada `ParcaB` ile aynı adlı ikinci dosya oluşturup MON-08'i tekrarla. | Eklenti tahmin yürütmez; SOLIDWORKS dosyayı sorar (dokümante kısıt). | |
| MON-10 | A | Montaja yeni parça ekle ama check-in yapma; B "kullanılanlar"a baksın. | Yeni parça B'de görünmez (beklenen); check-in sonrası görünür. | |

## 11. Teknik resimler

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| RES-01 | A | `ParcaA.SLDDRW`'yi görev panelinden check-in. | `ParcaA` satırında Resim ✔; resim PDF'i oluşur. | |
| RES-02 | A | `ParcaA` modelini değiştirip check-in. | Resim sütunu ⚠; Detaylar → Teknik Resimler'de "güncel değil" şeridi. | |
| RES-03 | A | Resmi check-out → aç, kaydet → check-in. | ⚠ kalkar; sürüm etiketi ör. 3.1. | |
| RES-04 | A | Model aynıyken resmi tekrar düzelt + check-in. | Etiket 3.2. | |
| RES-05 | B | "Teknik resimleri göster" kutusunu kapat/aç, Agent'ı yeniden başlat. | Resimler gizlenir/gösterilir; tercih korunur. | |
| RES-06 | B | Resim sütununda çift tık. | Detaylar, Teknik Resimler sekmesinde açılır. | |
| RES-07 | B | Zaman çizelgesinde eski sürüme çift tık. | Salt okunur açılır. | |
| RES-08 | B | Montaj resmi olan montajın parçalarına bak. | Montaj resmi parçalar için "resmi var" sayılmaz. | |

## 12. Onay akışı (B: Suspension onaylayıcısı, A: yönetici)

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| ONY-01 | A | `ParcaC` (SU) → Durum / Onay → Kontrole Gönder (notlu). | Durum Kontrolde; B'ye "✉ Onay bekliyor" bildirimi; B'nin Bekleyen Onaylar düğmesinde sayı. | |
| ONY-02 | B | Bekleyen Onaylar'ı aç. | Satırda gönderen, tarih, not, bekleme süresi. | |
| ONY-03 | B | Reddet'i gerekçesiz dene. | Gerekçe zorunlu uyarısı. | |
| ONY-04 | B | Gerekçeyle Reddet. | A'da "↩ Reddedildi" bildirimi; satırda "⚠ Reddedildi (Çalışmada)", tooltip'te not; Notlar sekmesinde not (isimsiz). | |
| ONY-05 | A | Sağ tık → Red notunu gör / uyarıyı kaldır. | Not okunur; uyarı yalnızca A'da kalkar. | |
| ONY-06 | A | Düzelt, check-in, tekrar gönder; B onaylasın. | Rev 00 → 01; A'ya "✔ Onaylandı"; SOLIDWORKS özel özellikleri (Revizyon, Durum, Onaylayan, OnayTarihi) güncel. | |
| ONY-07 | B | B'nin kendi check-in yaptığı bir SU dosyasını kontrole gönderip **kendisi** onaylamayı dene. | Satır gri; onay reddedilir (kendi işini onaylayamama). | |
| ONY-08 | A | ONY-07'deki dosyayı yönetici olarak onayla. | Onaylanır. | |
| ONY-09 | B | Chassis'teki bir dosyayı görmeye çalış (B yalnız SU onaylayıcısı). | Bekleyen Onaylar'da görünmez; onaylayamaz. | |
| ONY-10 | A | `TestAssy`'yi kontrole gönder; "alt parçaları da gönder" işaretli. | Çalışmada olan alt dosyalar da Kontrolde; onaylılar tekrar gelmez. | |
| ONY-11 | B | Bekleyen Onaylar'da seviyelere bak. | Parçalar **birincil**, `TestSub` ikincil, `TestAssy` üçüncül; üst seviyelerde Onayla kapalı, "Onay durumu" ne beklediğini yazar. | |
| ONY-12 | B | Parçaları onayla. | `TestSub` birincile iner; sonra o da onaylanınca `TestAssy` iner. | |
| ONY-13 | B | Montajı tekrar gönderilmiş haliyle; parçalardan birini **reddet**. | Onu kullanan kontroldeki tüm montajlar otomatik reddedilir; notta hangi parça yüzünden olduğu yazar; montaj ⛔. | |
| ONY-14 | B | Onaylı bir parçada "Yeni Revizyon Başlat". | Durum Çalışmada; o parçayı kullanan kontroldeki montajlar otomatik reddedilir. | |
| ONY-15 | A | ONY-14'ten sonra parçayı **değiştirmeden** tekrar gönder, B onaylasın. | Revizyon **artmaz** (aynı rev yeniden onaylanır). | |
| ONY-16 | A, B | ⏱ İkisi de aynı Kontrolde dosyayı aynı anda onaylasın (biri Onayla, diğeri Reddet). | Tek işlem kazanır; diğerine "Başka bir kullanıcı aynı anda işlem yapıyor"; revizyon bir kez artar. | |
| ONY-17 | B | Tasarımcı rolündeyken (ROL-08 sonrası) Durum / Onay penceresini aç. | Yalnızca "Kontrole Gönder" görünür. | |
| ONY-18 | A | Çalışmada dosyada ⚠ Doğrudan Onayla. | Turuncu uyarı, gerekçe zorunlu, ikinci onay; geçmişte "⚠ Kural dışı geçiş". | |
| ONY-19 | A | Onaylanmamış parçası olan montajı ⚠ Doğrudan Onayla. | Reddedilir (montaj kuralı kural dışı geçişte de geçerli). | |
| ONY-20 | A | Check-out durumundaki dosyanın durumunu değiştirmeyi dene. | Reddedilir. | |
| ONY-21 | A | İptal Et → İptalden Geri Al. | Durumlar doğru; geçmişe yazılır; iptal edilen parçayı kullanan montaj ⛔. | |
| ONY-22 | B | Windows sağ tık → "Kontrole Gönder" ve "Onayla (Rev Artır)". | Kasa Gezgini ile aynı kurallar uygulanır. | |

## 13. Sürümler, geri dönme ve dallar

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| SUR-01 | A | Bir parçayı 4 sürüme çıkar; Detaylar → Sürümler. | Grafik, notlar, kişi, tarih, onay elmasları doğru. | |
| SUR-02 | B | Eski sürüme çift tık. | `ad_v2.SLDPRT` gibi salt okunur açılır; asıl dosyaya dokunmaz. | |
| SUR-03 | A | v2'den "↩ Bu sürümden devam et", dala ad ver. | v5 oluşur ("v2'den devam"); v3–v4 soluk yan dal; dosya A'da check-out kalır; montaj linkleri bozulmaz. | |
| SUR-04 | B | SUR-03 sonrası parçayı kullanan montajı aç. | Montaj v5 içeriğini gösterir; linkler sağlam. | |
| SUR-05 | A | Onaylı dosyada "devam et" dene. | İzin verilmez; Yeni Revizyon Başlat gerektiği yazar. | |
| SUR-06 | A | Montajda "parçalar güncel sürümlerinde devam etsin" **işaretsiz** geri dön. | Önizlemede hangi parçanın hangi sürüme döneceği, başka montajlarda kullananlar listelenir; onaylandıktan sonra hepsi yeni sürüm olur ve A'da check-out kalır. | |
| SUR-07 | B → A | B, SUR-06'daki parçalardan birini check-out etsin; A işlemi tekrar denesin. | Geri alınamayan parça gösterilir; **hiçbir şey değiştirilmez**. | |
| SUR-08 | A | "⑂ Bu sürümden yeni dosya oluştur" → `ParcaA_B`. | Yeni dosya kasada; kaynak değişmez; iki listede bağlantı. Mevcut adı vermeyi dene → reddedilir. | |
| SUR-09 | B | Geçmiş penceresi → "Montajı O Tarihteki Alt Parçalarıyla Klasöre İndir". | Klasöre iner; montaj açılınca o tarihteki parça sürümlerini gösterir. | |

## 14. Taşıma, yeniden adlandırma, açıklama, not

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| DUZ-01 | A | Parçayı 📁 Taşı ile başka klasöre taşı. | Geçmiş, sürüm, durum korunur; "Taşındı" kaydı; A'da hemen yeni yerde, eski kopya `.pdmtrash`'te. | |
| DUZ-02 | B | Bir sonraki eşitlemede bak. | B'de dosya yeni yerde, eski yerde yok. | |
| DUZ-03 | A | Check-out'taki dosyayı taşımayı dene. | Reddedilir. | |
| DUZ-04 | A | SOLIDWORKS'te açık dosyayı taşımayı dene. | Önce kapatılması istenir. | |
| DUZ-05 | A | Parçayı Chassis klasörüne taşı. | Onaylayıcılar değişir; ad kurala uymuyorsa uyarı. | |
| DUZ-06 | A | ✎ Yeniden adlandır (aynı alt takım, sadece açıklama). | Numara değişmez. | |
| DUZ-07 | A | Yeniden adlandırmada alt takımı SU → CH yap (sonra ayrı bir dosyada türü P → W yap). | Dosya doğru klasöre taşınır; aynı adlı resmi de birlikte adlandırmayı sorar. | |
| DUZ-08 | B | Yeniden adlandırılan parçayı kullanan montajı aç. | Eklenti yeni adı verir; soru çıkmaz. | |
| DUZ-09 | B | ✏ Açıklamayı düzenle. | A'da görünür; Dosya Ara açıklamada da bulur. | |
| DUZ-10 | B | Detaylar → Notlar → + Not ekle. | A'da notu, B'nin adı ve sürümüyle görür; not silinemez. | |
| DUZ-11 | B | Dosyayı **Windows Gezgini'nde** elle taşı / yeniden adlandır (yanlış kullanım). | Sistem bunu fark eder ve anlaşılır biçimde ele alır (yüklenmedi ↑ / çakışma); Drive'daki asıl dosya bozulmaz. **Sonucu not edin.** | |

## 15. Üretim paketi ve brief

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| PKT-01 | B | `ParcaA` → 📦 Üretim Paketi. | `ParcaA_Rev..._v...zip`: `Model/`, `Teknik_Resimler/` (.SLDDRW + .pdf), brief PDF. | |
| PKT-02 | B | `TestAssy` için paket. | Montaj + tüm alt parçalar; montajın ve tüm parçaların resimleri. | |
| PKT-03 | B | Brief'i aç. | Logo, başlık bloğu, önizleme, malzeme/kütle, toplam ihtiyaç, uyarılar, parça listesi, notlar, sürüm geçmişi; her resim A4 sayfada, vektör (yakınlaştırınca net). | |
| PKT-04 | B | Yatay A3 resimli parça için brief. | Resim 90° çevrilir; ÖLÇEK hücresinde "90° çevrik". | |
| PKT-05 | B | Hazır PDF'i olmayan (Kasa Gezgini'nden check-in yapılmış) resimle paket, SOLIDWORKS **kapalıyken**. | SOLIDWORKS arka planda açılıp kapanır (~20 sn); ikinci denemede hızlı. | |
| PKT-06 | B | PKT-05'i SOLIDWORKS **açıkken** tekrarla (yeni bir resimle). | Açık SOLIDWORKS kullanılır; resim bir anlığına açılıp kapanır; B'nin açık belgeleri etkilenmez. | |
| PKT-07 | B | 🖨 Yazdırılabilir Brief. | Paket brief'iyle aynı; "paket içeriği" tablosu yok. | |
| PKT-08 | B | Onaysız / resmi eski / malzemesiz dosya için brief. | Uyarılar bölümünde her biri yazar. | |
| PKT-09 | A | Kaydedilmemiş değişikliği olan dosyanın paketini al. | Paket kasadaki son sürümden; yerel değişiklik girmez. | |
| PKT-10 | B | Teknik resim seçiliyken paket. | Gösterdiği modelin paketi oluşur. | |

## 16. Bildirimler

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| BLD-01 | A → B | A check-out yapsın. | B'de "✎ Check-out" (A'nın adıyla). A'da kendi işlemi için bildirim **yok**. | |
| BLD-02 | B | Bildirime tıkla. | İlgili dosyaya gider. | |
| BLD-03 | B | 3+ bildirim biriktir → Tümünü kapat. | Hepsi kapanır. | |
| BLD-04 | B | Bildirimi kapatmadan Agent'ı yeniden başlat. | Bildirim kalır. | |
| BLD-05 | B | Agent kapalıyken A bir dosyasını onaylasın; B Agent'ı açsın. | Kaçırılan "✔ Onaylandı" bildirimi gelir. | |
| BLD-06 | — | ONY-01, ONY-04, ONY-06, YON-01, CAK-07, ROL-05'teki bildirimler. | Her biri doğru kişiye, doğru metinle geldi. | |

## 17. Yönetici işlemleri

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| YON-01 | B → A | B bir dosyayı check-out etsin; A Ayarlar → Aktif Kilitler → Zorla Aç. | Kilit kalkar; geçmişte ForceUnlock; B'ye "⚠ Check-out'unuz kaldırıldı". | |
| YON-02 | B | YON-01 sonrası dosyayı değiştirmiş olsun (kaydetti). | B'nin değişikliği kaybolmaz (`.conflict` / çakışma olarak korunur). **Sonucu not edin.** | |
| YON-03 | A | 🛠 Hata Düzeltme'yi aç. | Drive'da `.pdmbridge/debug-yedekleri/` altında yedek oluşur. | |
| YON-04 | A | Rev/Sürüm hücresine tıklayıp düzelt (gerekçeli). | Değer değişir; geçmişte ManualFix; B'de güncellenir. | |
| YON-05 | A | Check-out'taki dosyada düzeltme dene. | Reddedilir. | |
| YON-06 | A | Turuncu montajda "'Güncellenmeli' işaretini kaldır". | Turuncu her iki bilgisayarda kalkar; montaj dosyası değişmez. | |
| YON-07 | B | B Hata Düzeltme'yi kullanmayı denesin. | İzin verilmez. | |
| YON-08 | A | Sezon klasörünü `TEST28` yap → Önizle ve Oluştur (yedek + boş klasör silme işaretli). | Önce ZIP yedeği; dosyalar taşınır (geçmiş korunur); yalnızca boş eski klasörler silinir. | |
| YON-09 | A | YON-08'i B'de bir dosya check-out'tayken yap. | O dosya kırmızı, taşınmaz; eski klasörü silinmez; check-in sonrası tekrar çalıştırınca tamamlanır. | |
| YON-10 | B | YON-08 sonrası montajları aç. | Montajlar parçaları bulur ya da bulamazsa yeni yeri göstermek yeterlidir; check-out → kaydet → check-in ile kalıcı düzelir. | |
| YON-11 | A | 💾 Şimdi Tam Kasa Yedeği Al (_Versiyonlar dahil ve hariç). | Tarihli ZIP; içerik doğru; 11. yedekte en eski silinir. | |
| YON-12 | A | Yedekten bir dosyayı ZIP içinden açıp SOLIDWORKS'te aç. | Dosya sağlam. | |
| YON-13 | A | 📊 Depolama paneli. | Toplam/500 GB, alt takım dağılımı, en büyük 25 dosya doğru. | |
| YON-14 | A | vault.json'da `pollSeconds`'ı değiştir, kaydet. | B'de yeni aralık uygulanır; imza uyarısı çıkmaz. | |

## 18. Çevrimdışı çalışma ve dayanıklılık

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| DAY-01 | B | Dosyayı check-out et, interneti kes, SOLIDWORKS'te çalış, kaydet. | Kaydetme sorunsuz; tepside "Çevrimdışı"; Senk. ✎. | |
| DAY-02 | B | Çevrimdışıyken Check-in dene. | Anlaşılır hata; veri kaybı yok. | |
| DAY-03 | B | İnterneti aç → check-in. | Başarılı; A'ya iner. | |
| DAY-04 | B | Çevrimdışıyken Kasa Gezgini, Detaylar, kullanım listeleri. | Son bilinen bilgiler gösterilir; çökme yok. | |
| DAY-05 | A | Eşitleme sırasında (büyük dosya inerken) Agent'ı Görev Yöneticisi'nden öldür, tekrar aç. | Yarım dosya kalmaz; eşitleme kaldığı yerden tamamlanır. | |
| DAY-06 | B | SOLIDWORKS açıkken Agent'ı kapat, görev panelinden check-out dene. | Anlaşılır "Agent'a bağlanılamadı" mesajı; SOLIDWORKS donmaz. | |
| DAY-07 | A | Bilgisayarı uyku moduna al, 10 dk sonra uyandır. | Eşitleme kendiliğinden devam eder; B'nin bu süredeki değişiklikleri iner. | |
| DAY-08 | A | Google oturumunu iptal et (Google Hesabı → Güvenlik → üçüncü taraf erişimi kaldır). | Anlaşılır yeniden giriş istemi; tekrar girişte her şey normal. | |
| DAY-09 | A, B | Yarım saat boyunca ikisi de normal çalışsın (check-out/in, onay, paket), sonra iki kasa klasörünü karşılaştırın. | Dosya listeleri, Rev/Sürüm, durumlar her iki bilgisayarda **birebir aynı**. | |

## 19. Windows Gezgini menüsü, komut satırı, loglar

| ID | Kim | Adımlar | Beklenen sonuç | Sonuç |
|---|---|---|---|---|
| CLI-01 | B | Kasa dosyasına sağ tık → PDM Bridge → 7 komutun her biri. | Her biri Kasa Gezgini'ndekiyle aynı sonuç. | |
| CLI-02 | B | Kasa **dışındaki** bir dosyada aynı menü. | Anlaşılır "kasada değil" mesajı. | |
| CLI-03 | B | Birden fazla dosya seçip sağ tık → Check-out. | Hepsi işlenir (veya sınırlama anlaşılır şekilde bildirilir). | |
| CLI-04 | A | `PdmBridge.Agent.exe diag`. | `logs\diag-*.log` oluşur; kasada hiçbir şey değişmez. | |
| CLI-05 | A, B | Tepsi → Log Klasörünü Aç; günün `agent-*.log` ve `swaddin-*.log` dosyalarında ERROR satırlarını ara. | Beklenmeyen hata yok; varsa test ID'siyle kaydedin. | |

---

## Önerilen oturum sırası

Testler birbirinin verisini kullandığı için bu sırayla yürütün (toplam ~5–7 saat; oturumlar farklı günlere bölünebilir):

1. **Oturum 1 (kurulum ve temel):** 0 → 1 → 2 (ROL-01…ROL-04) → 3 → 4 → 5 → 6 → 7
2. **Oturum 2 (içerik):** 8 → 9 → 10 → 11
3. **Oturum 3 (iş akışı):** 12 → 13 → 14 → 15 → 16
4. **Oturum 4 (eşzamanlı testler):** Bölüm E, baştan sona sırayla. Test montajı kasada ve B onaylayıcıyken yapılmalıdır; bu yüzden ilk üç oturumdan sonra gelir. Seviye 1'de bir hata çıkarsa diğer seviyelere geçmeden kaydedin.
5. **Oturum 5 (yönetim ve dayanıklılık):** 17 → 18 → 19 → ROL-05…ROL-08 (güvenlik en sonda, çünkü ayarları bozar)

## Hata kaydı şablonu

```
Test ID      :
Kim / bilgisayar :
Tarih-saat   :
Adımlar      :
Beklenen     :
Gerçekleşen  :
Tekrarlanabilir mi : Evet / Hayır / Bazen
Ekler        : agent-*.log, swaddin-*.log, ekran görüntüsü / kayıt
Önem         : Engelleyici / Yüksek (veri kaybı riski) / Orta / Düşük (kozmetik)
```

> **Önceliklendirme:** Veri kaybı, iki kişide aynı anda kilit, yanlış revizyon/onay ve yetki aşımı hataları "Engelleyici" sayılmalıdır; bunlar giderilmeden gerçek kasaya geçilmemelidir.

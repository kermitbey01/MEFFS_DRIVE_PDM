# Google Cloud ve Shared Drive Kurulum Rehberi (Bir Kerelik — Ücretsiz)

Takımda hem üniversite (`@ogrenci.univ.edu.tr`) hem de kişisel (`@gmail.com`) hesaplar kullanıldığı için aşağıdaki adımlarla **ücretsiz** bir Google Cloud projesi açılır. Bu işlemi takımdan **yalnızca bir kişinin** bir kez yapması yeterlidir.

---

## 1. Google Shared Drive (Ortak Drive) Hazırlığı ve Silme Koruması
1. Google Drive web arayüzünde **Ortak Drive'lar (Shared Drives)** bölümünden takım kasası için bir Ortak Drive açın (siz **Yönetici / Manager** olursunuz).
2. Takım üyelerinin e-posta adreslerini (üniversite + kişisel Gmail) **"Katkıda Bulunan (Contributor)"** yetkisiyle ekleyin:
   - **Neden "Katkıda Bulunan (Contributor)"?** Google Shared Drive'da "Katkıda Bulunan" yetkisindeki üyeler yeni CAD dosyası yükleyebilir ve check-in yapabilir, **ancak Google Drive üzerinden hiçbir dosyayı veya klasörü silemez, çöp kutusuna atamaz ve klasör dışına taşıyamaz!** Uygulamamız bu yetki seviyesiyle %100 uyumlu çalışır.
3. Tarayıcı adres çubuğundaki klasör URL'sinden ID'yi kopyalayın:
   - Örnek URL: `https://drive.google.com/drive/folders/1AbCdEfGhIjKlMnOpQrStUvWxYz`
   - Kasa Kök Klasör ID'si: `1AbCdEfGhIjKlMnOpQrStUvWxYz`

---

## 2. Google Cloud Projesi ve Drive API Etkinleştirme
1. [Google Cloud Console](https://console.cloud.google.com/) adresine herhangi bir Google hesabıyla giriş yapın.
2. Üst menüden **New Project (Yeni Proje)** diyerek `FS-PDM-Bridge` adında bir proje oluşturun.
3. Sol menüden **APIs & Services → Library** sayfasına girin.
4. **Google Drive API**'yi aratıp **Enable (Etkinleştir)** düğmesine tıklayın.

---

## 3. OAuth Onay Ekranı (OAuth Consent Screen)
1. **APIs & Services → OAuth consent screen** menüsüne girin.
2. Kullanıcı tipi olarak **External (Harici)** seçin ve **Create** deyin.
3. Uygulama adına `PDM Drive Bridge`, destek e-postasına kendi adresinizi yazıp ilerleyin.
4. **Publishing status (Yayın durumu)** kısmında **Publish App (Uygulamayı Yayınla)** düğmesine tıklayarak durumu **"In production"** yapın:
   - *Neden?* "Testing" modunda bırakılırsa Google oturumları 7 günde bir sıfırlanır. "In production" modunda (Google doğrulamasına göndermeden) 100 kullanıcıya kadar süresiz çalışır; kullanıcılar yalnızca ilk girişte bir kez **"Gelişmiş → PDM Drive Bridge'e ilerle"** bağlantısına tıklar.

---

## 4. OAuth Masaüstü İstemci Kimliği (`client_secret.json`) Oluşturma
1. **APIs & Services → Credentials** sayfasına gidin.
2. **+ Create Credentials → OAuth client ID** seçin.
3. Application type olarak **Desktop app (Masaüstü uygulaması)** seçin.
4. Oluşturulan kimliğin sağındaki **Download JSON** simgesine tıklayarak dosyayı `client_secret.json` adıyla indirin.
5. Bu `client_secret.json` dosyasını takım üyeleriyle paylaşın; herkes uygulamada **1. Bağlantı ve Yerel Kasa** sekmesinde bu dosyayı seçip kendi Google hesabıyla giriş yapacaktır.

---

## 5. Yedek Yöntem: Servis Hesabı (Service Account)
Eğer kurumsal bir kısıtlama nedeniyle OAuth ekranı kullanılamazsa:
1. **Credentials → + Create Credentials → Service Account** seçin.
2. Oluşan servis hesabının `...@...iam.gserviceaccount.com` adresini Google Shared Drive'a **İçerik Yöneticisi** olarak ekleyin.
3. Servis hesabının **Keys → Add Key → Create new key (JSON)** menüsünden JSON anahtarını indirin ve uygulamada `"Yedek: Ortak Servis Hesabı"` seçeneğiyle kullanın.

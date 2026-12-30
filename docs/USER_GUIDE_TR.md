# Kullanım kılavuzu

[English](USER_GUIDE.md)

Kılavuz, programı kullanırken karşınıza çıkan sırayı izler. Düğme adları **kalın** yazılmıştır.

1. [Bilgisayar kurma](#bilgisayar-kurma)
2. [Kendi paketinizi hazırlama](#kendi-paketinizi-hazırlama)
3. [Yazılım ekleme](#yazılım-ekleme)
4. [Yazılımları güncel tutma](#yazılımları-güncel-tutma)
5. [Başkalarının yapabileceklerini sınırlama](#başkalarının-yapabileceklerini-sınırlama)
6. [Paketleri başka bilgisayara taşıma](#paketleri-başka-bilgisayara-taşıma)
7. [Bir şey ters giderse](#bir-şey-ters-giderse)

## Bilgisayar kurma

1. RolloutBay’i Başlat menüsünden açın. Henüz paket yoksa **Hazır ofis paketini kullan** düğmesine basın.
2. Uygun pakete tıklayın, örneğin *Ofis*. Listede her yazılımı ve zaten kurulu olup olmadığını görürsünüz.
3. Bu seferlik bir yazılımı çıkarmak için **Kurulum ayrıntıları** altındaki **Listeyi düzenle** seçeneğini kullanın.
4. **Kur** düğmesine basın. Yönetici yetkisi gerektiğinde Windows onay ister; **Evet** deyin. Bazı paketlerde birden çok kez sorar.
5. **Bilgisayar hazır** yazısını görene kadar bilgisayarı kapatmayın. Yeniden başlatmak gerekiyorsa program söyler.

**Durdur** ile kurulumu kesebilirsiniz. O sırada kurulan yazılım yarım kalabilir; yeniden kurmak bunu düzeltir.

## Kendi paketinizi hazırlama

**Yönetim** ve ardından **Paketler** sayfasını açın.

<p align="center"><img src="../assets/screenshots/sets-tr-light.png" alt="Paketler sayfası: solda paketler, sağda seçilen paketin yazılımları" width="760"></p>

- **Yeni paket** boş bir listeyle başlar. Ad verin ve yazılımları işaretleyin.
- **Başka yazılım bul**, eksik bir şey varsa kataloğu açar.
- **Grup, şifre ve açıklama**, paketin hangi başlık altında duracağını ve açılış ekranında görünecek metni belirler.
- **Çoğalt** paketi kopyalar; benzer bir departman için baştan başlamaktan hızlıdır.

Bitince **Kaydet** düğmesine basın.

## Yazılım ekleme

**Yönetim**, **Yazılımlar** ve ardından **Yazılım ekle** yolunu izleyin.

| Seçenek | Ne zaman |
| :--- | :--- |
| **Çevrimiçi katalogdan** | Yaygın yazılımlar için. Katalogda 356 kayıt var; WinGet ve Microsoft Store’da da arama yapılır |
| **Bu bilgisayardaki klasörden** | Elinizde MSI, EXE veya MSIX dosyaları varsa |
| **Ağ klasöründen** | Dosyalar NAS’ta veya paylaşılan klasördeyse. Parola kaydedilmez |
| **Elle** | Kurulum dosyasının bilgilerini biliyor ve kendiniz girmek istiyorsanız |

Kendi EXE dosyanızın soru sormadan kurulması için çoğu zaman `/S` gibi bir "sessiz" seçenek gerekir. Bunu genellikle yayıncının sitesinde
bulursunuz.

### İnternet olmadan

Kurulum dosyalarını bir klasöre veya ağ paylaşımına koyun ve oradan ekleyin. **Kurulum ayrıntıları** altında **Nereden kurulsun?**
seçeneğini **Yalnızca kurulum klasörü** yapın. RolloutBay bu durumda hiçbir şey indirmez.

## Yazılımları güncel tutma

**Yönetim** ve ardından **Güncellemeler** sayfasını açıp **Şimdi denetle** düğmesine basın.

<p align="center"><img src="../assets/screenshots/updates-tr-light.png" alt="Güncellemeler sayfası: yeni sürümü olan yazılımlar öneme göre gruplanmış" width="760"></p>

Liste önem sırasındadır:

| Grup | Anlamı |
| :--- | :--- |
| Acil | Şu anda saldırılarda kullanılan bir güvenlik açığını kapatır. Hemen güncelleyin |
| Kritik güvenlik | Çok tehlikeli bir açığı kapatır. Bugün güncelleyin |
| Güvenlik | Bilinen bir açığı kapatır veya yayıncı güvenlik düzeltmesinden söz eder. Bu hafta güncelleyin |
| Yenilikler ve hata düzeltmeleri | Yayıncının notlarında güvenlik düzeltmesine rastlanmadı |
| Bilgi yok | Yayıncı ne değiştiğini yazmamış. Yine de önemli olabilir |

Önce açık işlerinizi kaydedin; güncellenen yazılım kapanabilir. Güncellemek istemediğiniz yazılımı **Yok say** ile gizleyin.

**Kendiliğinden güncelleme** için üç seçenek vardır:

- **Kapalı**: RolloutBay yalnızca açıkken bakar.
- **Bana haber ver**: Windows bildirimi gelir, kararı siz verirsiniz.
- **Kendiliğinden kur**: Güncellemeler seçtiğiniz gün ve saatte kurulur. Bunu bir yöneticinin açması gerekir. Hatalı sürümler çoğu zaman
  birkaç gün içinde geri çekildiği için yeni sürüm varsayılan olarak üç gün bekletilir.

WinGet’in tanımadığı yazılımlar listede görünmez; onları kendiniz denetleyin.

## Başkalarının yapabileceklerini sınırlama

**Tek pakete şifre.** **Paketler** sayfasında **Grup, şifre ve açıklama** bölümünü açıp **Şifre koy** deyin. Paketi kurmak veya düzenlemek
için artık bu şifre gerekir. Şifreyi not edin; unutulursa geri getirilemez.

**Yönetici kilidi.** **Ayarlar** içinde **Yönetici Kilidi** sekmesini açın. Çalışanlar yalnızca açılış ekranını ve izin verdiğiniz paketleri
görür. Kurtarma anahtarı **bir kez** gösterilir; parola yöneticinizde saklayın.

İkisi de yanlışlığa ve meraka karşıdır. Dosyaları silme veya değiştirme yetkisi olan birini durdurmaz.

## Paketleri başka bilgisayara taşıma

1. **Ayarlar** içinde **Genel & Klasörler** sekmesini açıp **Yedekle / Dışa Aktar (.rbundle)** deyin.
2. Diğer bilgisayarda oradaki kayıtlar kalsın istiyorsanız **İçe Aktar (Birleştir)**, sıfırdan başlayacaksanız
   **İçe Aktar (Üzerine Yaz)** seçin.

Dosyada paketler, yazılım tanımları ve ayarlar bulunur. İçe aktarırken yalnızca paketler ve yazılımlar alınır; ayarları yeni bilgisayarda
kendiniz yapın. Kurulum dosyaları, raporlar, ağ parolaları ve yönetici kilidi bulunmaz. Şifreli
paket şifreli kalır.

## Bir şey ters giderse

| Ekranda yazan | Yapılacak |
| :--- | :--- |
| *"Uygulama Yükleyicisi" (WinGet) eksik veya çok eski* | Microsoft Store’da **Uygulama Yükleyicisi**’ni güncelleyip yeniden deneyin |
| *Windows onayı verilmedi* | **Eksikleri yeniden dene** düğmesine basın ve **Evet** deyin |
| *Bağlantı kesildi* | İnternet bağlantısını denetleyip yeniden deneyin |
| *Dosyanın güvenli olduğu doğrulanamadı* | Dosyayı elle çalıştırmayın. Yayıncıdan yeniden indirin veya bilgi işlem sorumlunuza danışın |
| *Kurulum çok uzun sürdü* | Arka planda sürüyor olabilir. Biraz bekleyip yeniden deneyin |
| *Yazılım açık* | Yazılımı kapatıp yeniden güncelleyin |

Çözülmediyse sonuç ekranında **Destek için kopyala** düğmesine basın ve [SUPPORT.md](../SUPPORT.md) sayfasına bakın.

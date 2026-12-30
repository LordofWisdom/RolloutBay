<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/brand/logo-dark.svg">
    <img src="assets/brand/logo-light.svg" alt="RolloutBay" width="340">
  </picture>
</p>

<p align="center">
  <strong>Yeni bilgisayar, işe hazır.</strong><br>
  Paketi seçin, tek düğmeye basın; RolloutBay bütün yazılımları kursun.<br>
  Sonra da güncel tutsun.
</p>

<p align="center">
  <a href="https://github.com/LordofWisdom/RolloutBay/releases"><strong>İndir</strong></a> &nbsp;&nbsp;&nbsp;
  <a href="docs/USER_GUIDE_TR.md">Kullanım kılavuzu</a> &nbsp;&nbsp;&nbsp;
  <a href="#sorular">Sorular</a> &nbsp;&nbsp;&nbsp;
  <a href="README.md">English</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/home-tr-dark.png">
    <img src="assets/screenshots/home-tr-light.png" alt="RolloutBay açılış ekranı: bu bilgisayar için yazılım paketi seçimi" width="860">
  </picture>
</p>

Yeni bir bilgisayarı hazırlamak çoğu zaman bir öğleden sonrayı alır: kurulum dosyalarını indir, *İleri* düğmesine bas, sıradakine
geç. RolloutBay bu işi bir listeye çevirir. Listeyi biri bir kez hazırlar; örneğin *Ofis*, *Resepsiyon* veya *Muhasebe*. Sonrasında
herkes o listeyle bilgisayar kurabilir. Betik ya da komut satırı gerekmez.

Ücretsizdir, açık kaynaklıdır, Türkçe ve İngilizce çalışır.

## Nasıl çalışır

1. **Paketi seçin.** İçindeki bütün yazılımları ve hangilerinin zaten kurulu olduğunu görürsünüz.
2. **Kur düğmesine basın.** Yazılımlar soru sormadan art arda kurulur. Yönetici yetkisi gerektiğinde Windows onayınızı ister; bazı
   paketlerde birden çok kez sorar.
3. **Sonuca bakın.** Bir yazılım kurulamazsa diğerleri devam eder. Nedenini görür, yalnızca eksik kalanları yeniden denersiniz.

<p align="center"><img src="assets/screenshots/setup-tr-light.png" alt="Ofis paketindeki yazılımlar; zaten kurulu olanlar işaretli" width="760"></p>

## Neler yapabilirsiniz

**Kendi paketlerinizi hazırlayın.** Denetlenmiş 356 kayıtlık katalogdan seçin, WinGet ve Microsoft Store’da arayın ya da kendi
kurulum dosyalarınızı (MSI, EXE, MSIX) bir klasörden veya ağ paylaşımından ekleyin.

**Yazılımları güncel tutun.** RolloutBay yeni sürümleri listeler ve neden önemli olduklarını yazar; örneğin bilinen bir güvenlik
açığını kapattığını. Karar sizin: yalnızca bakın, hatırlatma alın ya da seçtiğiniz saatte kendiliğinden kurulsun.

<p align="center"><img src="assets/screenshots/updates-tr-light.png" alt="Yeni sürümü olan yazılımlar, önem sırasına göre gruplanmış" width="760"></p>

**Her departmana kendi paketini verin.** Paketleri gruplayabilir, bir pakete şifre koyabilirsiniz. İsterseniz yönetici kilidini
açın; çalışanlar yalnızca kendileri için ayrılan paketleri görür.

**İnternetsiz kurun.** Kurulum dosyaları yerel klasörde veya ağ paylaşımındaysa paket internet olmadan da kurulabilir.

**Kayıt tutun.** Her kurulumdan sonra tarayıcıda açılan bir rapor kalır.

## Size uygun mu?

| Uygun | Başka bir araç daha iyi |
| :--- | :--- |
| Ofis, otel, okul veya atölye için ayda birkaç bilgisayar hazırlıyorsunuz | Yüzlerce bilgisayarı uzaktan yönetiyorsunuz: Intune, Configuration Manager veya benzeri bir platform kullanın |
| Bilişim eğitimi almamış çalışanlar da bilgisayar kurabilsin istiyorsunuz | Windows ayarlarını değiştirmeniz veya etki alanına katılmanız gerekiyor; RolloutBay yalnızca yazılımlarla ilgilenir |
| Her bilgisayarda aynı yazılımlar olsun istiyorsunuz | macOS veya Linux kullanıyorsunuz |

## İndirme ve kurulum

RolloutBay şu an **beta** sürümündedir. Güvenmeden önce bir deneme bilgisayarında çalıştırın ve [bilinen sınırları](#bilinen-sınırlar)
okuyun.

1. [Sürümler sayfasından](https://github.com/LordofWisdom/RolloutBay/releases) `RolloutBay-<sürüm>-win-x64.zip` dosyasını indirin.
2. Dosyaya sağ tıklayıp **Tümünü ayıkla** deyin ve yeni klasörü açın.
3. `Install.cmd` dosyasına çift tıklayın. RolloutBay, Başlat menüsüne eklenir.

64 bit Windows 11 veya Windows 10 (22H2) ve Microsoft’un **Uygulama Yükleyicisi** (WinGet) gerekir; güncel Windows sürümlerinde
hazır gelir. .NET paketin içindedir. RolloutBay’i kaldırmak için Windows ayarlarındaki *Yüklü uygulamalar* listesini kullanın.

Program henüz kod imzalı değildir; Windows bilinmeyen yayıncı uyarısı gösterebilir. İndirdiğiniz dosyanın eksiksiz ve değişmemiş
olduğunu görmek için aşağıdaki değeri sürümler sayfasındaki `.sha256` dosyasıyla karşılaştırın:

```powershell
Get-FileHash .\RolloutBay-0.9.5-beta-win-x64.zip -Algorithm SHA256
```

## Gizlilik ve güvenlik

- **Hesap yok, kullanım verisi toplanmaz, bize ait bir sunucu yok.** Ağ üzerinden neyin kime gittiği [PRIVACY.md](PRIVACY.md)
  belgesinde yazar (İngilizce).
- **Yazılımlar yayıncılarından gelir:** WinGet, Microsoft Store veya resmi indirme adresi. RolloutBay kurulum dosyası barındırmaz.
- **Dosyalar çalışmadan önce denetlenir.** Özet değeri veya dijital imzası tutmayan dosya reddedilir.
- **Pencerenin yönetici yetkisi yoktur.** Yetkiyi, bilinen Windows onayıyla açılan ayrı bir süreç alır; her isteği yeniden denetler ve
  işi bitince kapanır.

Tasarımı ve bilinen zayıf noktaları: [güvenlik politikası](SECURITY.md).

## Bilinen sınırlar

- Program dosyaları **kod imzalı değil**.
- **Windows hesabınızda zaten çalışan zararlı bir yazılım**, siz kurulumu onaylamadan önce yazılım listesini değiştirebilir.
  `Install.cmd` ile kurmak program dosyalarını korur, bu listeyi korumaz.
- RolloutBay kendini henüz güncelleyemez. Yeni sürümler sürümler sayfasındadır.
- Windows 11’de ve bir sanal makinede Windows 10 22H2’de denendi. **Denenmedi:** ARM64 ve şirket etki alanındaki bilgisayarlar.
- Bütün katalog kayıtları WinGet ile karşılaştırıldı; ancak 356 kaydın yaklaşık 285’i tek tek kurulmadı.

Neyin nasıl denendiği: [test raporu](docs/TEST_REPORT.md) (İngilizce).

## Sorular

**Şirketler için de ücretsiz mi?** Evet, ticari kullanım dahil. Kurduğunuz yazılımların kendi lisansları vardır.

**Windows onay penceresini atlatır mı?** Hayır. Yalnızca kendiliğinden güncelleme sormadan çalışır; onu da önce bir yöneticinin açması
gerekir.

**Paketlerimi başka bir bilgisayara taşıyabilir miyim?** Evet. Dosyaya aktarın, diğer bilgisayarda içe alın. Parolalar dışa
aktarılmaz.

**Aradığım yazılım katalogda yoksa?** Program içinden arayın veya kurulum dosyasını bir klasörden ekleyin.

**Betikle kullanılabilir mi?** Küçük bir komut satırı aracı kataloğu denetler ve bir paketin neleri kuracağını gösterir. Bilerek
kurulum yapamaz.

Yardım için: [SUPPORT.md](SUPPORT.md).

## Belgeler

| Kimin için | Belge |
| :--- | :--- |
| Herkes | [Kullanım kılavuzu](docs/USER_GUIDE_TR.md), [değişiklikler](CHANGELOG.md) ve [gizlilik](PRIVACY.md) (İngilizce) |
| Yöneticiler | [Dağıtım rehberi](docs/DEPLOYMENT_GUIDE.md), [yazılım güncellemeleri](docs/SOFTWARE_UPDATES.md), [test raporu](docs/TEST_REPORT.md) (İngilizce) |
| Geliştiriciler | [Katkı](CONTRIBUTING.md), [mimari](docs/ARCHITECTURE.md), [tehdit modeli](docs/THREAT_MODEL.md), [kararlar](project-management/DECISION_LOG.md) |

Kaynak koddan derlemek için Windows ve .NET 10 SDK yeterlidir:

```powershell
git clone https://github.com/LordofWisdom/RolloutBay.git
cd RolloutBay
./scripts/check.ps1
```

## Lisans ve emeği geçenler

[Mustafa Gültekin](https://github.com/LordofWisdom) ([LinkedIn](https://www.linkedin.com/in/mustafa1gultekin/)) hazırlar;
[Apache License 2.0](LICENSE) ile yayımlanır. Başkalarına ait simge ve veriler:
[üçüncü taraf bildirimleri](THIRD_PARTY_NOTICES.md). Geliştirmede yapay zekâ araçlarından yararlanıldı; hangileri ve nasıl:
[AI_DISCLOSURE.md](AI_DISCLOSURE.md).

RolloutBay’in Microsoft ile bağlantısı yoktur. Ürün adları sahiplerine aittir.

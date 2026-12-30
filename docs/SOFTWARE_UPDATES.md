# Yazılım güncellemeleri

RolloutBay kurulu bütün yazılımları WinGet'e sorar ve yeni sürümü olanları **Güncellemeler** ekranında listeler. Liste
bilgisayardan çıkmaz; soruyu WinGet, kendi paket kaynağına karşı bilgisayarda yanıtlar. Yayıncı notları ise yeni sürümü olan her yazılım için ayrı sorulur; Microsoft bu
yazılımların kimliklerini görebilir.

## Talimat

| Seçenek | Ne olur | Kim kurabilir |
| :--- | :--- | :--- |
| Kapalı | Yalnızca RolloutBay açıkken denetlenir | – |
| Bana haber ver | Seçilen gün ve saatte denetlenir, yeni sürüm varsa Windows bildirimi çıkar | Her kullanıcı, kendisi için |
| Kendiliğinden kur | Seçilen gün ve saatte sormadan kurulur; kalanlar için yarım saat sonra bildirim çıkar | Yönetici, bilgisayar için |

Yok sayılan yazılım ne listelenir ne de kendiliğinden güncellenir. Bilgisayar o saatte kapalıysa görev açılınca çalışır.

## Güncellemenin nedeni nereden bilinir

| Grup | Dayanak |
| :--- | :--- |
| Acil | CISA'nın "gerçek saldırılarda kullanılıyor" dediği bir açık, yeni sürümde kapatılmış |
| Kritik güvenlik | NVD'de CVSS puanı 9,0 ve üstü olan bir açık kapatılmış |
| Güvenlik | NVD'de daha düşük puanlı bir açık kapatılmış veya yayıncı notunda güvenlik düzeltmesi yazıyor |
| Yenilik ve düzeltme | Yayıncının notu var, içinde güvenlik düzeltmesine rastlanmadı |
| Bilgi yok | Yayıncı ne değiştiğini yazmamış |

NVD dosyaları `nvd.nist.gov` adresinden HTTPS ile bütün olarak indirilir; kurulu yazılımların listesi gönderilmez. Veri son iki
yılı kapsar ve yalnızca eşleştirilmiş yazılımlar için sorulabilir. "Kritik açık yok" bir güvence değildir.

Her taramadan ve güncellemeden önce WinGet kaynağının Microsoft'un resmi adresi olduğu denetlenir; değilse işlem durur.

## Yönetici yetkisiyle güncellemenin sınırları

Kendiliğinden güncelleme `SYSTEM` hesabıyla, kimse onaylamadan çalışır. Bu yüzden:

- Yalnızca **herkes için kurulu** yazılımlara bakar (`winget --scope machine`). Kullanıcının kendi kayıt defterine yazdığı sahte bir
  kayıt listeye giremez.
- Eski sürümün kaldırma programını standart kullanıcı değiştirebiliyorsa güncelleme **reddedilir**.
- Talimat ve son sonuç `C:\Program Files\RolloutBay Worker\Updates` içindedir; yalnızca yöneticiler yazabilir.
- Arayüzden gelen istek listesi değil, Worker'ın kendi taraması esas alınır.
- Kurulumdan sonra liste yeniden okunur. Yazılım hâlâ eski sürümdeyse "güncellendi" denmez ve aynı sürüm yeniden denenmez. Hata
  veren güncelleme ise sonraki çalışmada yeniden denenir.
- Aynı WinGet kimliğiyle birden çok kayıt varsa hepsi denetlenir; biri uygun değilse güncelleme reddedilir.
- `SYSTEM` için `PATH` yalnızca Windows ve WinGet'in korumalı klasörlerinden oluşur.

Kullanıcıya özel kurulan yazılımlar (ör. VS Code "User") yalnızca o kullanıcının yetkisiyle güncellenir: elle veya "Kendiliğinden
kur" açıkken yarım saat sonraki bildirim görevinde. Yayıncısı "yalnızca istenince güncelle" diyen yazılımlar (çoğu kendini
günceller) listede işaretsiz durur ve kendiliğinden güncellenmez.

## Pencere kapatılırsa

Güncelleme sürerken pencere kapanırsa RolloutBay gizlenir ve işi bitirir; başında ve sonunda Windows bildirimi çıkar. Bu yalnızca
güncellemeler içindir: kurulum ve kaldırma sırasında kapatmak önce sorar ve işlemi durdurur. Oturum kapanırsa güncelleme durur.

## Bilinmesi gerekenler

- Yeni sürüm, ilk görüldüğü günden sayılarak bekletilir: yeni açılan talimatta 3 gün, istenirse 0–30 gün. Güvenlik
  güncellemeleri de bekler; acil olanı Güncellemeler ekranından hemen kurabilirsiniz. Çok sık sürüm çıkaran yazılım en geç bu
  sürenin iki katında, haftalık talimatta en erken iki haftada güncellenir. Eski sürümle kaydedilmiş talimatlar, yeniden kaydedilene kadar bekletmeden çalışır.
- Güncellenen yazılım kapanabilir. Kimsenin çalışmadığı bir saat seçin.
- Yönetici Kilidi bildirimi kapatmaz: hatırlatma kullanıcının kendi görevidir, kilitli ekranda güncelleme başlatılamaz.
- Denemeler Windows Sandbox'ta, UAC kapalıyken yapıldı. UAC penceresiyle açma bir insan tarafından denenmelidir.
- Yayıncı notları anahtar sözcüklerle okunur; alışılmadık yazılmış bir güvenlik düzeltmesi gözden kaçabilir.
- WinGet'in tanımadığı yazılımlar listede görünmez. "Yeni sürüm yok", her şeyin güncel olduğunu kanıtlamaz.
- RolloutBay kaldırılınca bilgisayarın güncelleme görevi ve o kullanıcının bildirim görevi silinir.

## Sandbox'ta denenenler (2026-12-27)

| Deneme | Sonuç |
| :--- | :--- |
| `SYSTEM` görevi: 7-Zip 24.09 → 26.06 | Kuruldu (MSI, 2 dk 11 sn) |
| `SYSTEM` görevi: Git 2.44.0 → 2.56.1.2 | Kuruldu (66 sn) |
| Kullanıcı kaydına yazılmış sahte PuTTY | Görev görmedi, hiçbir şey indirmedi |
| Kaldırma programı herkesin yazabildiği klasörde | Reddedildi, Git 2.44.0 olarak kaldı |
| `SYSTEM` görevi, "winget" kaynağı silinmiş veya adı başka bir adrese verilmiş | Durdu, Git 2.44.0 olarak kaldı; resmi kaynak geri gelince güncelledi |
| Worker ile Notepad++ 8.9.8.1 → 8.9.9.1, kullanıcı yetkisiyle jq 1.7.1 → 1.8.2 | Kuruldu |
| Güncelleme sürerken pencereyi kapatma | İki bildirim de göründü; ikinci başlatma aynı pencereyi açtı; 4 yazılım güncellendi |

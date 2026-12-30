# Güvenlik Bulguları

Kapsam: kaynak kodu incelemesi, otomatik testler, bağımlılık ve gizli anahtar taraması. S1, S2 ve S3 Windows Sandbox içinde (Windows 11, UAC açık) saldırı denemesiyle de sınandı. Dereceler proje içi değerlendirmedir, CVSS puanı değildir.

| ID | Derece | Bulgu | Durum |
| :-: | :-: | :--- | :--- |
| S1 | Yüksek | Doğrulanmamış dosyanın yönetici yetkisiyle çalışması | Düzeltildi, testli (S9 sınırıyla) |
| S2 | Yüksek | Worker hazırlık klasörünün önceden ele geçirilebilmesi | Düzeltildi, Sandbox'ta denendi |
| S3 | Yüksek | Worker'ın `winget.exe` dosyasını adıyla araması | Düzeltildi, Sandbox'ta denendi |
| S4 | Orta | Aynı adlı kurulum dosyalarının karışması | Düzeltildi, testli |
| S5 | Orta | Yayıncı bilgisi olmayan yazılımlarda geçerli her imzanın kabulü | Katalogda düzeltildi, testli; kullanıcının eklediği yazılımlarda sürer |
| S6 | Düşük | İstemci bağlanmazsa Worker'ın süresiz açık kalması | Düzeltildi, süre sınırı testsiz |
| S7 | Düşük | WinGet kaynağının sabitlenmemesi | Düzeltildi, testli |
| S8 | Yüksek | Doğrulamanın yetkisiz taraftan kapatılabilmesi | Düzeltildi, testli |
| S9 | Yüksek | SHA-256 değerlerinin kullanıcının yazabildiği katalogdan gelmesi | **Açık**, tasarım kararı |
| S10 | Yüksek | Worker dosyalarının kullanıcının yazabildiği klasörden yükseltilmesi | `Install.cmd` ile kurulan kopyada kapandı; **taşınabilir kopyada açık** |
| S11 | Yüksek | `DOTNET_STARTUP_HOOKS` ile Worker'a kod yükleme | Düzeltildi, denendi |
| S12 | Yüksek | .NET ortam değişkenleriyle (profil oluşturucu, `DOTNET_GCPath`, `DOTNET_ROOT`) Worker'a kod yükleme | **Açık.** Aynı yönetici hesabıyla yükseltmede etkili; ayrı yönetici parolasında değişkenler geçmiyor (ölçüldü). Administrator protection ölçülemedi |
| S13 | Orta | Kullanıcı düzeyi hazırlık klasörüne başka kullanıcının müdahalesi | Düzeltildi, testli |
| S14 | Yüksek | MSI parametreleriyle dönüşüm veya yama yükleme | Düzeltildi, testli |
| S15 | Orta | Kullanıcı kaydındaki kaldırma komutunun yönetici yetkisiyle çalışması | Düzeltildi; arayüzdeki tek satırın ayrı testi yok |
| S16 | Düşük | Sertifika iptalinin denetlenmemesi | Düzeltildi, testli. Gerçekten iptal edilmiş bir dosyayla denenmedi; Windows iptal sunucusuna ulaşamazsa dosya kabul edilir (D47) |
| S17 | Düşük | İstemcinin pipe sahibini doğrulamaması (sahte sonuç; yetki kazandırmaz) | Düzeltildi, testli: anahtar gönderilmeden önce karşıdaki sürecin başlatılan Worker olduğu doğrulanır |
| S18 | Yüksek | Yönetici kurulumlarının kullanıcı ortamından kod yüklemesi (ör. sahte PowerShell modülü) | Düzeltildi, Sandbox'ta denendi |
| S19 | Yüksek | S18'in ilk düzeltmesinde TEMP olarak `C:\Windows\Temp` kullanılması | Düzeltildi, testli |
| S20 | Yüksek | Kaldırma yolundaki değişkenlerin kullanıcı ortamından okunması | Düzeltildi, testli |
| S21 | Orta | Değiştirilebilir kaldırma programının yönetici yetkisiyle çalışması | Düzeltildi, testli |
| S22 | Orta | Reddedilen DLL'in sonraki kurulum programının yanında kalması | Düzeltildi, testli |
| S23 | Orta | Yönetici olarak açılan arayüzde doğrulamanın ayardan kapatılabilmesi | Düzeltildi, testli |
| S24 | Düşük | Worker'ın kullanıcı klasöründen dosya silmesi | Düzeltildi (silme kaldırıldı), testsiz |
| S25 | Kanıtsız | Windows Installer'ın hatırladığı kaynak klasörün yeniden oluşturulması | Önlem alındı (klasör `Program Files` altında), saldırı denenmedi |
| S26 | Orta | İmza bloğunun sonuna eklenen verinin denetlenmemesi (`EnableCertPaddingCheck` varsayılan olarak kapalı) | Düzeltildi, testli (D46). İmzanın kendi içindeki korumasız alanlara bakılmaz |
| S27 | Orta | Kaldırılacak programın yetkisiz taraftan gelen ad kalıbıyla seçilmesi | **Kısmen düzeltildi**, testli: yalnızca onaylanan kayıt kaldırılır (D48). Worker'ın kendi onay penceresi yok; arayüzü ele geçiren bir program onayı da taklit edebilir |
| S28 | Kritik | Güncelleme görevinin, kullanıcının sahte "kurulu yazılım" kaydına inanması (yayımlanmadan bulundu) | Düzeltildi, Sandbox'ta denendi (`--scope machine`) |
| S29 | Yüksek | Güncellemenin eski sürümün değiştirilebilir kaldırma programını yönetici yetkisiyle çalıştırması (yayımlanmadan bulundu) | Düzeltildi, Sandbox'ta denendi |
| S34 | Yüksek | Kurulum ve kaldırma betiğinin yönetici yetkisiyle kullanıcının Belgeler klasöründen PowerShell modülü yüklemesi (yayımlanmadan bulundu) | Düzeltildi, Sandbox'ta denendi: eski betikte saldırı kodu çalıştı, yenisinde çalışmadı. Kullanıcının ortam değişkenleriyle kod yükleme S12 kapsamında açıktır |
| S35 | Orta | Aynı WinGet kimliğine sahip kayıtlardan yalnızca ilkinin denetlenmesi | Düzeltildi, testli |
| S30 | Orta | Yapılandırma paketini birleştirmenin mevcut yazılım ve paketleri sormadan değiştirmesi | Düzeltildi, testli |
| S31 | Orta | Yönetici Kilidi'nin eski dosyalarla geri alınması ve imzasız kuralların okunması | Düzeltildi, testli |
| S32 | Orta | Dosya algılama, MSI günlük parametresi ve taşıma haritası üzerinden istenmeyen yollar | Düzeltildi, testli |
| S33 | Düşük | İndirme boyutu, pano, günlük maskesi ve sabitlenmemiş CI eylemleri | Düzeltildi |
| S36 | Yüksek | Açık kataloğa yazılan sahte tanımın şifreli paketteki yazılımın yerine geçmesi (yayımlanmadan bulundu) | Düzeltildi, Sandbox'ta denendi; Enter da güvenli tanımı seçer |
| S37 | Orta | Paket şifresinin başka bir pencere veya bilgisayar tarafından eskisiyle ezilmesi (yayımlanmadan bulundu) | Düzeltildi, testli |
| S38 | Orta | Açık şifreli paket silinince yazılımlarının okunur katalogda kalması (yayımlanmadan bulundu) | Düzeltildi, Sandbox'ta denendi |
| S39 | Orta | Kullanımdaki paket dosyasının boş sayılıp üzerine yazılması | Düzeltildi, testli |
| S41 | Orta | Eklenen verinin ikinci bir imza kaydı gibi gösterilmesiyle S26 denetiminin aşılması (yayımlanmadan bulundu) | Düzeltildi, testli |
| S42 | Orta | Yeni kaldırma anahtarının Edge'i zorla kaldırabilmesi (yayımlanmadan bulundu) | Düzeltildi, testli: Edge ve WebView2 kaldırılmaz |
| S40 | Yüksek | Kapatma sorusu açıkken ikinci başlatmanın çalışan kurulumu düşürmesi (yayımlanmadan bulundu) | Düzeltildi, testli, Sandbox'ta denendi |

## S1 — Doğrulanmamış dosya
- **Etki ve senaryo:** SHA-256 ve yayıncı bilgisi olmayan bir paketin dosyası NAS'ta değiştirilirse yönetici yetkisiyle çalışırdı.
- **Çözüm:** Eşleşen SHA-256 veya geçerli Authenticode imzası zorunlu (`InstallerTrustPolicy`).
- **Test:** `InstallerTrustAndSourceIsolationTests`, `WorkerLoop_RejectsAnUntrustedFile_AndContinuesWithTheNextPackage`. Sandbox'ta imzasız bir EXE reddedildi.

## S2 — Hazırlık klasörü
- **Etki:** Standart kullanıcıdan yöneticiye yetki yükseltme.
- **Senaryo:** Klasör `ProgramData\RolloutBay\Staging\{oturum}` idi. Üst klasörü standart kullanıcı oluşturabiliyor, oturum kimliği de komut satırında görünüyordu. Kullanıcı klasöre önceden sahip olup dosyayı doğrulama ile çalıştırma arasında değiştirebilirdi.
- **Çözüm:** `Program Files\RolloutBay Worker` altında 128 bit rastgele ad; izinler ve Administrators sahipliği klasör oluşturulurken uygulanır.
- **Test:** Ad ve izin tanımı testli. Sandbox'ta kurulum sürerken klasörü listeleme, yazma, yeniden adlandırma ve silme denemeleri engellendi (hem ayrı bir standart kullanıcı hem de aynı kullanıcının yetkisiz süreci).

## S3 — WinGet yolu
- **Etki:** Kullanıcı düzeyindeki bir program yönetici yetkisi kazanabilirdi.
- **Senaryo:** PATH, kullanıcının yazabildiği klasörler içerir. Oraya konan sahte `winget.exe` Worker tarafından çalıştırılırdı.
- **Çözüm:** Yalnızca `Program Files\WindowsApps` içindeki App Installer kopyası (`WinGetLocator`); bulunamazsa kurulum reddedilir.
- **Test:** Yol kuralı testli. Sandbox'ta PATH'in başına sahte `winget.exe` konuldu; Worker onu çalıştırmadı, gerçek WinGet ile kurulumu tamamladı.

## S5 — Yayıncı sabitleme
- **Etki ve senaryo:** Saldırgan, başka bir şirkete ait geçerli sertifikayla imzalanmış bir dosyayı kaynak klasöre koyarsa kabul edilirdi. Klasöre yazma yetkisi gerekir.
- **Çözüm:** `expectedPublisher`, doğrudan indirilen 60 yazılımın 58'inde tanımlı ve imza sahibiyle tam eşleşmelidir. Adlar tahmin edilmedi; 2026-12-26 tarihinde resmi adreslerden indirilen dosyaların doğrulanmış imzalarından okundu.
- **Bilerek boş bırakılanlar:** 7-Zip ve ShareX dosyaları imzasız; WinGet üzerinden, WinGet'in kendi özet denetimiyle kurulurlar.
- **Ortak kuruluş adı:** Greenshot ve HandBrake sertifikalarındaki "Open Source Developer" birçok geliştiricide aynıdır; bu ikisinde kişiye özel tam ad kullanıldı.
- **Kalan sınır:** Adlar ilk indirmeye güvenilerek alındı. WinRAR, Thunderbird ve Firefox'un diğer dil dosyaları ayrıca indirilmedi. Kullanıcının eklediği yazılımlarda yayıncı tanımlı değilse geçerli her imza kabul edilir.
- **Test:** `EveryDirectDownload_HasAPublisher_UnlessItsVendorDoesNotSign`, `PublisherMustMatchTheWholeSignerName`.

## S8–S17 — Bağımsız inceleme (2026-12-26)
Bu bulgular ayrı bir inceleme ajanından ve Gemini'den geldi, kodda doğrulandı.

- **S9, S10, S12 ortak senaryosu:** Aynı kullanıcının yetkisiz çalışan zararlı yazılımı kataloğu, Worker dosyalarını veya ortam değişkenlerini değiştirir ve kullanıcının sonraki UAC onayını bekler. Microsoft, aynı kullanıcı için UAC'yi güvenlik sınırı saymaz; yine de yönetici yetkili bir araç için kapatılması önerilir.
- **S9 önerisi:** İmzalı katalog veya yalnızca yöneticilerin yazabildiği katalog konumu.
- **S10 önerisi:** `Program Files` altına kuran bir kurulum paketi ve Worker klasörü kullanıcı tarafından yazılabiliyorsa yükseltmeyi reddetmek.
- **S12 önerisi:** Worker'ı temiz ortamla başlatan küçük bir yerel başlatıcı.
- **S11 denemesi:** Deneme DLL'i korumasız kopyada yüklendi, düzeltilmiş Worker'da yüklenmedi.
- **S14:** İlk düzeltme tırnak kaçışıyla aşılabiliyordu (`A=1" /update …`); Gemini buldu, testle doğrulanıp kapatıldı.

## 10. adam süreci ve kararlar (2026-12-26)
Sıra: yazarın incelemesi, bağımsız inceleme, "güvenli" kararına zorunlu itiraz, gerekçeli karar. Bir tur yapıldı.

- **Sınır:** İncelemecilerin ikisi de Claude ajanıydı. 10. adam için denenen Gemini dört istekte yanıt vermedi; farklı bir modelin itirazı alınmış sayılmaz.
- **Yazarın kendi incelemesi:** Geçerli imzalı bir EXE'nin parametreleri doğrulanmaz; kataloğu değiştirebilen biri parametreleri de değiştirebilir. S9 ile birlikte çözülmelidir.
- **Kabul edilen itirazlar:** S18–S24. S19, yazarın düzeltmesinin açtığı yeni bir açıktı.
- **S25 kararı:** Saldırı kanıtlanmadı; çözümü ucuz olduğu için klasör yine de taşındı.
- **ODT itirazı:** Doğru, ancak güvenlik değil işlev sorunu.
- **Kapatılmayan bulgular (reddedilmedi):** S9, S10, S12. Dağıtım biçimi ve katalog kararı isterler. S16, 2026-12-28 tarihinde ölçülüp kapatıldı.

## Arka plan güncellemesi ve paket şifresi incelemesi (2026-12-27)
Yazarın denemeleri, bağımsız inceleme (12 bulgu) ve düzeltmelerden sonra zorunlu itiraz (8 bulgu) yapıldı; ikisi de Claude ajanıydı.
Ardından aynı üç bölümün kodunu Gemini (`gemini-4-hydrogen`) inceledi.

- **Gemini, kabul edilenler:** Kapatılmış anahtarla şifreleme artık hata verir (sıfırlanmış anahtar paketi hem kaybettirir hem herkese açardı; böyle bir çağrı bulunmadı). 256 karakterden uzun şifre reddedilir. Kayıtlar sıraya girer; üst üste binen iki kayıt eski şifreyi geri yazabilirdi. "Does not fix the vulnerability" güvenlik düzeltmesi sayılmaz, "Addresses a critical vulnerability" sayılır.
- **Yazarın eklediği:** Açılamayacak kadar büyük paket baştan reddedilir.
- **Gemini, reddedilen:** "3.5'e kadar etkilenir" kaydını sonraki sürümde düzelmiş saymak. Kaynak bunu söylemiyor (D39).
- **Gemini'nin sınırı:** Yalnızca verilen kod parçalarını gördü; arka plan bildirimi ve ekran kodu kısaltılarak gönderildi.

- **İtirazın sonucu:** "Hazır değil" itirazı kabul edildi. En ciddi iki hata (S40 ve içe aktarmadan sonra kayıtların durması) önceki düzeltmelerin açtığı hatalardı.
- **Bir düzeltmenin kendi hatası:** "Tek pencere" düzeltmesi birim testinden geçti, Sandbox'ta dört eşzamanlı başlatma üç pencere açtı. Test genişletildi, hata giderildi.
- **Bilerek bırakılanlar:** Kilitlemeden sonra etkinlik listesinde, herkesin zaten gördüğü yazılımların satırları kalır. Kalan sınırlar `THREAT_MODEL.md` TM-15 ve TM-16'da.

## İmza, kaldırma ve güncelleme incelemesi (2026-12-28)
S16, S17, S26 ve S27 düzeltmeleri Antigravity'ye, düzeltilmiş hâli zorunlu itiraz için ayrı bir Claude ajanına verildi. İkisi de yalnızca kaynak kodu gördü.

- **Antigravity (9 bulgu):** 8'i düzeltildi. En önemlileri S41 ve kullanıcının kayıt defterinin, herkes için kurulu yazılımın önüne geçebilmesi. Biri geçersizdi: andığı alan modelde yok.
- **İtiraz (7 bulgu):** 5'i düzeltildi (S42; sık sürüm çıkaran yazılımın hiç güncellenmemesi; kullanımdaki geçici dosyaların silinebilmesi; benzer adlı yazılımın seçilmesi; temizliğin bağlantıdan önce yapılması). Temizliğin otomatik testi yok; onun yerine Sandbox'ta yönetici yetkisiyle 8 durum denendi. Bildirimle ilgili olan önce reddedildi, ikinci itirazdan sonra düzeltildi.
- **Yanlış alarm ölçümü:** Geliştirme bilgisayarında kurulu 90 programda imzalı olan 84'ünün hiçbiri reddedilmedi. Ağ erişimi kapalıyken denetim en çok 1,3 saniye sürdü (Sandbox).
- **Alınamayan yanıtlar:** Son düzeltmelerin yeniden incelenmesi istendi; Antigravity iki kez boş yanıt verdi, bir kez zaman aşımına uğradı; Gemini hizmet dışıydı; OpenCode üç denemede zaman aşımına uğradı. Bu yüzden son düzeltmeler ikinci bir itiraz için ayrı bir Claude ajanına verildi.
- **İkinci itiraz (5 bulgu, "hazır değil"):** Hepsi doğrulandı ve düzeltildi, testli. (1) Katalogdaki "Git" adına sonradan `*` ekleniyordu; GitHub CLI'yi Git sanma hatası sürüyordu. Eski kalıpla kaydedilmiş yazılımlar da artık doğru adı kullanır. (2) Kurulum paketlerinin sessiz kaldırılması bilgisayarı sormadan yeniden başlatabilirdi. (3) Haftalık güncellemede veya başarısız denemelerden sonra yeni sürüm hiç bekletilmeden kurulabiliyordu. (4) Bekletilen sürüm aynı anda bildirimle öneriliyordu. (5) Katalog denetimi `|` işaretini uygulamadan farklı okuyordu.

- **Kaldırma komutunda `&` (D50):** Bu dar istisna ayrıca bir Claude ajanına itiraz için verildi (yalnızca kod okuma). Açık bulunmadı; yanıltıcı ad düzeltildi. Kullanıcı düzeyindeki `%LOCALAPPDATA%\Package Cache` kayıtlarında `&` hâlâ reddedilir.

## Geçerliliğini koruyan güçlü yönler
Kabuksuz süreç başlatma, zararlı argüman reddi, HTTPS alan adı izin listesi, pipe için PID ve tek kullanımlık anahtar denetimi, kaldırma komutlarında tehlikeli araçların engellenmesi.

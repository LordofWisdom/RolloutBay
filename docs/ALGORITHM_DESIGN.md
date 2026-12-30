# Algoritma Tasarımı (Algorithm Design)

## 1. DAG Bağımlılık Çözümleme (`DependencyResolver`)
Seçilen paket listesi, paketler arası `prerequisites` ilişkisine göre **Kahn Algoritması (Topolojik Sıralama)** ile deterministik bir sıraya sokulur:
- Öncelikle seçili paketlerin gerektirdiği ön koşullar (ör. `vc-redist-x64`) kuyruğa otomatik dahil edilir veya eksik ön koşul uyarısı üretilir.
- Döngüsel bağımlılık (`A -> B -> A`) tespit edilirse kurulum başlamadan `CircularDependencyException` ile engellenir.
- Çalışma sırasında bir ön koşul başarısız olursa, yalnızca o ön koşula geçişli (transitive) olarak bağlı alt paketler `DependencySkipped` olarak işaretlenir; bağımsız paketlerin kurulumu etkilenmez.

## 2. 14 Adımlı Deterministik Kurulum Boru Hattı
1. Kaynak dosya varlığı ve `PathGuard` yol doğrulaması
2. Korumalı staging dizinine atomik kopyalama
3. SHA-256 ve Authenticode (`WinVerifyTrust`) doğrulaması
4. İşletim sistemi build ve mimari (`x64` / `ARM64`) uyumluluk kontrolü
5. Mevcut kurulum tespiti (İdempotensi — hedef sürüm kuruluysa `AlreadyInstalled`)
6. Ön koşul başarı durumu kontrolü
7. Kapsam ve yetki eşleştirme (`PerMachine` -> Elevated Worker, `PerUser` -> Standart Kullanıcı)
8. Adaptör bazlı güvenli argüman listesi üretimi (`ArgumentList`)
9. Win32 Job Object gözetiminde süreç başlatma
10. Zaman aşımı (timeout) ile süreç bekleme; aşımda tüm süreç ağacını sonlandırma
11. Adaptör bazlı Exit Code sınıflandırma (`Success`, `SuccessRebootRequired`, `RetryableBusy`, `Failed`)
12. Kurulum sonrası doğrulama (Registry / MSI ProductCode / Appx / Dosya Sürümü)
13. Yapılandırılmış JSONL denetim kaydı ve canlı UI bildirimi
14. Hata izolasyonu ile sonraki uygun pakete geçiş

## 3. Atomik Dosya Senkronizasyon Algoritması
1. Kaynak ve hedef boş disk alanı kontrolü.
2. Hedef dosya zaten varsa SHA-256 karşılaştırması; eşleşiyorsa kopyalama atlanır (üzerine yazılmaz).
3. Eşleşmiyorsa akış bazlı olarak `<hedef>.part` dosyasına kopyalanır ve kopyalama sırasında artımlı (incremental) SHA-256 hesaplanır.
4. Aktarım kesilirse `.part` silinir; mevcut sağlam dosya korunur.
5. Hash doğrulaması başarılıysa `File.Move(partPath, targetPath, overwrite: true)` ile atomik geçiş yapılır.

## 4. Hedef Disk Güvenlik ve Risk Sınıflandırma Algoritması (`DiskSafetyAnalyzer`)
Her sürücü (`DriveInfo`) deterministik olarak 4 risk sınıfından birine atanır:
1. **Kesin Engel (`Blocked`):**
   - `DriveType != Fixed` (USB, Ağ, CD-ROM, RAM)
   - `DriveFormat` `NTFS` veya `ReFS` değilse (örn. `FAT32`, `exFAT`, `ext4`, `WinFsp`, `Dokan`)
   - `QueryDosDeviceW` çekirdek hedefi fiziksel `\Device\HarddiskVolume*` değilse (örn. Google Drive `\Device\Volume{...}`, `SUBST`, `LanmanRedirector`) veya hacim etiketi bilinen bulut sürücüsü içeriyorsa
   - Kök dizinde Linux dosya sistemi yapısı (`etc` + `usr`, `vmlinuz`, `initrd.img`) varsa veya boş alan `< 2 GB` ise
   - **Sonuç:** `PreFlightCheckService` FAIL döner, `Kurulumu Başlat` kilitlenir ve tek tıkla güvenli sistem diskine (`C:\`) dönüş önerilir.
2. **Yüksek Risk / Uyarı (`Caution`):**
   - Sistem diski olmayan küçük bölüm (`<= 80 GB`), düşük boş alan (`< 20 GB`) veya kök dizinde Linux/VM/ISO izi (`.iso`, `.vhdx`, `.vmdk`, `ubuntu`, `grub`, `wsl` vb.) içeren ikincil bölümler.
   - Tek neden düşük boş alansa ekran yalnızca bunu yazar ("UYARI · Boş Alan Az"); onay yine gerekir.
   - **Sonuç:** Varsayılan olarak engellenir; yalnızca operatör riski okuyup onay kutusunu işaretlerse izin verilir.
3. **Önerilen Sistem Diski (`SafeRecommended`)** ve **İkincil Yerel NTFS (`SecondaryAllowed`):** Güvenli hedef olarak işaretlenir.

## 5. Klasörden Otomatik Metadata Çıkarım ve Toplu İçe Aktarma (`LocalFolderImportService`)
1. Seçilen klasör (ve isteğe bağlı 3 derinliğe kadar alt klasörler) yalnızca izinli uzantılar (`.exe`, `.msi`, `.msix`, `.msixbundle`, `.ps1`) için taranır.
2. Her dosya için `FileVersionInfo` (`ProductName`, `CompanyName`, `ProductVersion`/`FileVersion`) okunur; eksik alanlar dosya adı sürüm/gürültü ayrıştırıcısıyla doldurulur, kategori ve sessiz kurulum argümanları otomatik tahmin edilir ve SHA-256 hesaplanır.
3. Operatör iki kaynak stratejisinden birini seçer:
   - `UseExistingLocation`: Dosya kopyalanmaz, `PackageSource.CustomSourceDirectory` üzerinden mevcut konumundan güvenli `PathGuard` kontrolüyle bağlanır.
   - `CopyToTargetFolder`: Dosya `.part` -> atomic `File.Move` ile seçilen hedef depo klasörüne kopyalanır.
4. Tüm yerel/klasörden eklenen paketler katı gizlilik gereği `AllowOnlineUpdateCheck = false` ile kaydedilir.

## 6. Varsayılan PII / Kurum / Cihaz Maskeleme Algoritması (`DiagnosticSanitizer`)
GitHub Issue raporu üretilirken şu 9 katmanlı düzenli ifade ve bağlam eşleştirme boru hattı çalışır:
1. `SecretRedactor` (parola, token, API key, Authorization header, URL kimlik bilgileri)
2. Windows kullanıcı profili yolları (`C:\Users\<Ad>` -> `C:\Users\<MASKELI_KULLANICI>`)
3. NAS / UNC ağ yolları (`\\sunucu\paylasim` -> `\\<MASKELI_SUNUCU>\<MASKELI_PAYLASIM>`)
4. E-posta adresleri, Windows SID (`S-1-5-21-...`), MAC ve IPv4 adresleri
5. Kurumsal iç FQDN'ler (`*.local`, `*.corp`, `*.internal`, `*.lan`)
6. Çalışma anı cihaz adı, kullanıcı adı, domain adı ve operatörün girdiği ek kurum terimleri
7. Kalan `DOMAIN\Kullanıcı` kalıpları
8. Maskelenen toplam öğe ve kategori özeti raporun üstünde canlı olarak gösterilir.

## 7. Opt-In Resmi Site Güncelleme Denetimi ve Uygulama İçi İndirme
1. `AllowOnlineUpdateCheck == false` olan paketler kesinlikle ağa çıkmadan atlanır.
2. İzinli paketlerde yalnızca domain allowlist ve TLS 1.2/1.3 doğrulamalı HTTP `HEAD` isteğiyle `ETag` / `Last-Modified` karşılaştırılır (yönlendirme hedefleri de allowlist'ten geçer).
3. Yeni sürüm tespit edildiğinde operatör politikasına (`Yeni Sürümde Onay Sor`, `Otomatik İndir`, `Yalnızca Manuel`) göre bildirim veya `SecureHttpDownloader` ile uygulama içi doğrulanmış indirme yapılır; başarılı indirmede yeni `SHA-256`, `LastKnownETag` ve `LastCheckedUtc` kataloğa atomik olarak kaydedilir.

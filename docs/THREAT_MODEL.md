# STRIDE Tehdit Modeli (Threat Model)

## Kapsam ve Güven Sınırları
1. **TB-1:** Harici Kaynaklar (İnternet HTTPS, NAS/UNC, Harici USB Disk) -> Uygulama
2. **TB-2:** Kullanıcı Girdisi / Yerel JSON Yapılandırması -> UI Süreci (Medium Integrity)
3. **TB-3:** UI Süreci (Medium Integrity) -> Named Pipe IPC -> `RolloutBay.Worker` (High Integrity)
4. **TB-4:** `RolloutBay.Worker` -> Korumalı Staging (`Program Files`) -> Üçüncü Parti Installer Süreçleri
5. **TB-5:** Çalışma Zamanı -> Denetim Logları (JSONL) ve Raporlar

## STRIDE Analiz Matrisi

| ID | STRIDE | Tehdit Senaryosu | Etki | Alınan / Planlanan Önlem | Durum |
| :-: | :--- | :--- | :---: | :--- | :---: |
| **TM-01** | Spoofing | Sahte indirme sunucusu veya değiştirilmiş NAS dosyasından zararlı kurulum ikilisi sunulması | Kritik | HTTPS TLS 1.2+ domain allowlist, SHA-256 doğrulama, `WinVerifyTrust` Authenticode + Publisher kontrolü | Phase 3 (SHA-256) / Phase 4 (WinVerifyTrust & HTTPS) |
| **TM-02** | Spoofing / EoP | Yerel bir zararlı yazılımın UI sürecini taklit ederek `RolloutBay.Worker` Named Pipe'ına bağlanması | Kritik | SDDL ACL korumalı Named Pipe, `GetNamedPipeClientProcessId` kontrolü, bellekte tek kullanımlık kriptografik oturum anahtarı | Phase 4 |
| **TM-03** | Tampering / EoP | **TOCTOU:** Dosya doğrulandıktan sonra standart kullanıcı tarafından masaüstünde zararlı dosya ile değiştirilmesi | Kritik | Worker dosyayı `Admins/SYSTEM` ACL'li `Program Files` staging klasörüne kopyalar; doğrulamayı bu korumalı kopya üzerinde yapar | Phase 4 |
| **TM-04** | Tampering | Katalog veya yapılandırma yolu üzerinden Path Traversal (`..\..\Windows\...`) | Yüksek | `PathGuard.ResolveSafePath` ile kanonik kök sınır doğrulaması ve yasaklı segment/UNC kontrolü | **Phase 3 (Uygulandı & Test Edildi)** |
| **TM-05** | Tampering / EoP | Kurulum parametreleriyle Command Injection (`& calc.exe` vb.) | Kritik | `UseShellExecute = false`, `ArgumentList` kullanımı, kabuk (`cmd.exe`) yasağı ve manifest argüman doğrulaması | Phase 4 |
| **TM-06** | EoP | Kurulum veya uygulama klasörüne sahte DLL bırakarak DLL Hijacking | Yüksek | `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` başlangıç sertleştirmesi | **Phase 3 (Worker Başlangıcında Uygulandı)** |
| **TM-07** | Repudiation | Kurulum işlemlerinin kim/ne zaman/nasıl yapıldığının inkâr edilmesi | Orta | `SessionId`, kullanıcı, makine adı, UTC zaman damgası, dosya hash'i ve exit code içeren yapılandırılmış JSONL loglama | **Phase 3 (Logger Altyapısı Uygulandı)** |
| **TM-08** | Info Disclosure | Parola, token, bağlantı dizesi veya UNC kimlik bilgilerinin log/raporlara sızması | Yüksek | `SecretRedactor` düzenli ifade tabanlı otomatik maskeleme + sıfır parola saklama politikası | **Phase 3 (Uygulandı & Test Edildi)** |
| **TM-09** | DoS | Askıda kalan/pencere açan installer nedeniyle sistemin veya kuyruğun sonsuza kadar kilitlenmesi | Orta | Paket bazlı timeout ve Win32 Job Object (`KILL_ON_JOB_CLOSE`) ile alt süreç ağacı sonlandırma | Phase 4 |
| **TM-10** | DoS | Aşırı büyük dosya indirme/kopyalama ile diskin doldurulması veya yarım dosya ile mevcut dosyanın bozulması | Orta | Ön disk alanı kontrolü, atomik `.part` yazma + hash onayı sonrası yeniden adlandırma | Phase 4 |
| **TM-11** | EoP | Kullanıcının kendi kayıt defterine sahte "kurulu yazılım" yazarak `SYSTEM` görevine istediği paketi kurdurması | Kritik | Görev ve Worker yalnızca `winget --scope machine` listesini kullanır; arayüzün listesine güvenmez | **Uygulandı, Sandbox'ta denendi** |
| **TM-12** | EoP | Güncelleme sırasında eski sürümün değiştirilebilir kaldırma programının yönetici yetkisiyle çalışması | Yüksek | `MachineUpdatePolicy`: böyle bir program varsa güncelleme reddedilir | **Uygulandı, Sandbox'ta denendi** |
| **TM-13** | Tampering | Güncelleme talimatının veya zamanlanmış görevin yetkisiz değiştirilmesi | Yüksek | Talimat `Program Files` altında, yalnızca yöneticiler yazabilir; `SYSTEM` görevini yalnızca yönetici oluşturur | **Uygulandı** |
| **TM-14** | Tampering | Ele geçirilmiş bir yayıncının veya WinGet kaydının kendiliğinden kurulması | Yüksek | Özellik varsayılan olarak kapalıdır; WinGet özet denetimi yapar. Yeni sürüm varsayılan olarak 3 gün bekletilir. **Kalan:** daha geç fark edilen bir saldırı; güvenlik güncellemesi de bekler | **Uygulandı, test edildi** |
| **TM-15** | Info Disclosure | Şifreli paketin içeriğinin dosyadan, günlükten veya komut satırından okunması | Orta | İçerik AES-256-GCM ile şifreli; kilitlenince ekrandan ve etkinlik listesinden silinir; 5 yanlış denemeden sonra bekleme. **Kalan:** ad, grup, simge ve açıklama açıktır; kurulan yazılımlar geçmişte görünür; bekleme yeniden başlatınca sıfırlanır, bu yüzden uzun şifre gerekir | **Uygulandı, Sandbox'ta denendi** |
| **TM-16** | Tampering | Açık kataloğa, şifreli paketteki yazılımın kimliğiyle başka bir tanım yazılması | Yüksek | Paket açılırken fark gösterilir; Enter şifreli tanımı seçer. **Kalan:** klasöre yazabilen biri paketi silebilir veya değiştirebilir; bunu yalnızca Yönetici Kilidi fark eder | **Uygulandı, Sandbox'ta denendi** |
| **TM-17** | DoS | Başka bir programın "tek pencere" adını önceden alması veya bozuk paket dosyası | Düşük | En çok 10 saniye beklenir, sonra pencere yine açılır; bozuk kayıtlar atlanır, dosyanın kopyası saklanır | **Uygulandı, test edildi** |

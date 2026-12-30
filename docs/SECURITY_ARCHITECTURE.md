# Güvenlik Mimarisi (Security Architecture)

## Temel Güvenlik İlkeleri (SSDLC)
1. **En Az Ayrıcalık (Least Privilege):** Ana masaüstü uygulaması standart kullanıcı haklarıyla (`Medium Integrity`) çalışır. Yönetici yetkisi yalnızca kurulum/kaldırma anında kısa ömürlü `RolloutBay.Worker` sürecine UAC onayıyla verilir; bazı paketler birden çok onay ister. Tek istisna, yöneticinin önceden açtığı kendiliğinden güncellemedir.
2. **Sıfır UAC Bypass ve Sıfır Parola Saklama:** UAC Secure Desktop hiçbir şekilde atlatılmaz; yönetici veya NAS parolaları bellekte kalıcı olarak, diskte, yapılandırma dosyasında veya loglarda tutulmaz.
3. **Güvenilmeyen Girdi Varsayımı:** Tüm kurulum dosyaları, UNC/NAS kaynakları, indirme URL'leri, `.rbundle.json` paketleri ve JSON yapılandırma girdileri güvenilmez kabul edilir.

## Katmanlı Güvenlik Kontrolleri

### 1. İsteğe Bağlı Yönetici Kilidi & Şifreli Kasa (`AdminLockService` + `DpapiHelper`)
- Yönetici Kilidi yanlışlıkla yapılan değişiklikleri önler; programın veri dosyalarını silebilen veya değiştirebilen bir kullanıcıyı durdurmaz.
- Varsayılan olarak **kapalıdır** (`Disabled`). Etkinleştirildiğinde:
  - **Anahtar Türetme:** PBKDF2-HMAC-SHA256 (`600.000` iterasyon, OWASP 2024+) + 32 bayt rastgele tuz + HKDF-SHA256 alan ayrımı (key-wrapping).
  - **Şifreli Kasa (`config/rolloutbay.vault.enc`):** AES-256-GCM (AEAD) ile 96-bit rastgele nonce, 128-bit doğrulama etiketi ve `PolicyId` + `PublicKeySha256` + amaç + `KdfIterations` AAD bağlaması; düz metin katalog/profil dosyaları otomatik temizlenir.
  - **İmzalı Kilitli Kiosk Paketi (`config/rolloutbay.kiosk.signed.json`):** ECDSA P-256 (SHA-256) ile imzalanır; kilitli modda parola istemeden yalnızca yönetici onaylı görünür profilleri açar, 1 bitlik müdahalede fail-closed kilitlenir.
  - **Eski Dosya, Anahtar Değişimi & Deneme Sınırı:** Politika, kasa ve kiosk dosyaları imzalı veya şifreli bir sürüm numarası taşır. `%LOCALAPPDATA%\RolloutBay\anchors\` altındaki, Windows DPAPI ile mühürlü yerel çapa bilinen son numaraları tutar; daha eski bir dosya `TamperDetected` olarak bildirilir. Daha yeni dosyalar kabul edilir (başka bir Windows hesabı veya bilgisayar kaydetmiş olabilir). Önceki sürümün dosyaları ilk yönetici girişinde yükseltilir; o girişe kadar eski kopyalar ayırt edilemez. Çapa silinirse veya klasör başka bir bilgisayara taşınırsa bu denetim ilk girişte yeniden başlar. Yönetici kendi eski yedeğini geri yüklerse de aynı uyarı çıkar; en yeni dosyalar geri konmalı ya da çapa dosyası bilerek silinmelidir.
  - **Kurallar:** Erişim kuralları yalnızca imzalı politika veya kiosk dosyasından okunur.
  - **Deneme Sınırı:** `PolicyId` bazlı kalıcı üstel gecikmeli kilit (5 hatada 30s → 60s → 120s → 300s → 900s) + boşta otomatik kilitleme (`CryptographicOperations.ZeroMemory`).
  - **128-bit Acil Kurtarma Anahtarı (`RBK-...`):** Yalnızca bir kez gösterilir, arka kapı içermez, kullanımda otomatik döndürülür ve `SecretRedactor` tarafından maskelenir.

### 2. Dosya Bütünlüğü, İmza & Taşınabilir Paket Doğrulaması
- Her kurulum dosyası sabit zamanlı (`CryptographicOperations.FixedTimeEquals`) **SHA-256** ile doğrulanır.
- `.rbundle.json` içindeki SHA-256 aynı dosyada durduğu için yalnızca kopyalama hatalarını bulur; dosyayı kimin hazırladığını kanıtlamaz. Birleştirme bu yüzden mevcut yazılım tanımlarını korur ve farklı olanları adlarıyla sorar.
- Dosya sürümüyle algılama yalnızca yerel sürücülere ve bilinen Windows klasörlerine bakar; ağ yolları ve başka değişkenler reddedilir.
- MSI parametrelerinde günlük anahtarları ve yönetici yetkili kurulumda `Program Files` dışındaki klasörler reddedilir.
- Yürütülebilir paketlerde (`EXE`, `MSI`, `MSIX`) Windows `WinVerifyTrust` API + katı X.509 RDN (`CN=` / `O=`) yayıncı doğrulaması ve reparse-point engeli uygulanır.

### 3. TOCTOU, Path Traversal, Symlink & Enjeksiyon Korumaları
- **TOCTOU (`StagingManager`):** `RolloutBay.Worker`, dosyaları yalnızca `SYSTEM` + `Administrators` yazma yetkili `%ProgramFiles%\RolloutBay Worker\RolloutBay-Worker-<rastgele>\` klasörüne, her dosyayı ayrı alt klasöre kopyalayıp orada doğrular.
- **Temiz ortam (`ElevatedProcessEnvironment`):** Yönetici yetkili alt süreçlerin ortamı yalnızca makine ayarlarından kurulur; `TEMP`, `%ProgramFiles%\RolloutBay Worker\Temp` klasörüdür.
- **Kaldırma (`ProtectedFolders`):** Yönetici olmayanların değiştirebildiği kaldırma programı yönetici yetkisiyle çalıştırılmaz.
- **Güncelleme (`MachineUpdatePolicy`):** Yönetici yetkili güncelleme yalnızca `--scope machine` listesine bakar; eski kaldırma programı değiştirilebiliyorsa reddedilir. Talimat ve sonuç yalnızca yöneticilerin yazabildiği klasördedir ([ayrıntılar](SOFTWARE_UPDATES.md)).
- **Path Traversal & Symlink (`PathGuard` + `LocalFolderImportService`):** Göreli yol kanonikleştirme, DOS ayrılmış aygıt adları (`CON`, `NUL`, `COM1–9`), Unicode BiDi spoofing engeli ve dizin/dosya `ReparsePoint` reddi.
- **Command Injection & LOLBin Koruması:** Sıfır `cmd.exe /c` / `UseShellExecute = true`; tüm süreçler `ArgumentList` ile başlatılır. MSIX için sıfır-interpolasyonlu `$env:RB_MSIX_PATH`, kaldırma motoru için katı `.exe` kontrolü ve genişletilmiş LOLBin engeli (`UninstallCommandBuilder`) uygulanır.
- **DLL Hijacking Koruması (`DllHardening`):** `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` başlangıçta zorlanır.

### 4. Güvenli Ağ, IPC & Disk Koruması
- **Named Pipe IPC (`NamedPipeIpcServer`):** `PipeOptions.FirstPipeInstance`, kernel SID doğrulamalı (`ProcessIdentityInspector`) en az yetkili `ReadWrite` ACL (Azure Entra ID / AD Over-the-Shoulder UAC uyumlu), geniş grup SID reddi, `GetNamedPipeClientProcessId`, tek kullanımlık 256-bit nonce ve `16 KB` / `4 MB` sınırlı satır okuyucu.
- **Ağ & İkon SSRF Koruması (`SecureHttpDownloader`, `UpdateCheckService`, `AppIconService`):** TLS 1.2/1.3, `AllowAutoRedirect = false` ile per-hop domain allowlist kontrolü, güvenli üstel retry (yalnızca geçici `408/429/5xx`, asla güvenlik ihlalleri değil).
- **Hedef Disk Güvenliği (`DiskSafetyAnalyzer`):** Bulut sürücüleri (`Google Drive`, `OneDrive`), `FAT32`, Linux bölümleri ve çıkarılabilir medyalar kesin engellenir; riskli sistem-dışı bölümlerde açık operatör onayı istenir.

### 5. Gizlilik Korumalı Loglama, Raporlama & Çökme Kalkanı
- `SecretRedactor` + `DiagnosticSanitizer`: Kullanıcı adı, cihaz adı, domain, UNC, IPv4/IPv6, MAC, SID, JWT, SAS/query token ve kurtarma anahtarlarını varsayılan olarak maskeler.
- HTML oturum raporları katı `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline';` ve tam HTML kaçışı ile üretilir; `App.xaml.cs` beklenmeyen hataları `%LOCALAPPDATA%\RolloutBay\crash-logs\` altına maskeli kaydeder.

## İlgili Belgeler
- [STRIDE Tehdit Modeli](THREAT_MODEL.md)
- [Güvenlik Akış Diyagramları](../diagrams/SECURITY_FLOW.md)

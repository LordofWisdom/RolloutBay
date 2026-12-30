# Sistem Mimarisi (System Architecture)

## Mimari Yaklaşım
RolloutBay, aşırı soyutlamadan kaçınan **4 Katmanlı Modüler Mimari** ile **Çift Süreçli Güvenlik Modeli (Split-Process: Unelevated UI + On-Demand Elevated Worker)** üzerine kuruludur. Tüm bağımlılıklar dıştan içe (`Desktop/Worker → Application → Domain ← Infrastructure`) doğru akar.

## Katmanlar ve Sorumlulukları

### 1. `RolloutBay.Domain`
- Sıfır harici kütüphane ve Windows API bağımlılığı.
- Temel modeller: `PackageDefinition` (`CustomSourceDirectory`, `AllowOnlineUpdateCheck`, `UpdatePolicy` dahil), `DepartmentProfile` (`VisibleInLockedMode` dahil), `AdminLockContracts`, `DriveSafetyAssessment`, `InstallOutcome`, `InstallSessionSummary`.
- Saf algoritmalar: `DependencyResolver` (Kahn DAG topolojik sıralama + döngü tespiti), `ExitCodeClassifier` (MSI/Inno/NSIS/Burn/Custom exit code sınıflandırması), `ErrorCategory` taksonomisi.
- Soyut sözleşmeler (`IPrivilegeExecutor`, `IInstallerAdapter`, `ISourceSyncService`, `ISecureHttpDownloader`, `IIntegrityVerifier`, `IAuthenticodeVerifier`, `IDriveSafetyAnalyzer`, `IInstalledSoftwareDetector`, `IStructuredLogger`).

### 2. `RolloutBay.Application`
- Kullanım senaryoları ve orkestrasyon:
  - `ConfigurationService` (`AppSettings` okuma, `4 MB`/`MaxDepth=32` korumalı kendini onarma, atomik yazma).
  - `ConfigurationBundleService` (taşınabilir `.rbundle.json` dışa aktarım, birleştirme ve üzerine yazma).
  - `CatalogService` (`16 MB`/`MaxDepth=32` korumalı JSON katalog ve departman profili doğrulama).
  - `LocalizationService` (iki dilin anahtar eşitliği testle denetlenen `tr-TR` / `en-US` yerelleştirme).
  - `PreFlightCheckService` (bağımlılık grafiği, hedef disk güvenliği, `RolloutBay.Worker.exe` varlık kontrolü, yerel önbellek & kaynak erişilebilirlik doğrulaması).
  - `DeploymentOrchestrator` (PerMachine tek-UAC toplu yürütme + canlı ilerleme akışı, PerUser izole kurulum, önbellek/yerel SHA-256 doğrulama).
  - `SessionReportBuilder` (otomatik JSON/MD/HTML oturum raporlama, katı CSP korumalı KPI'lı HTML şablonu ve geçmiş oturum okuyucu).

### 3. `RolloutBay.Infrastructure`
- Windows işletim sistemi, güvenlik ve kaynak uygulamaları:
  - **Yönetici Kilidi & Kripto Kasa:** `AdminLockService` + `DpapiHelper` (PBKDF2-HMAC-SHA256 600K + HKDF-SHA256 + AES-256-GCM kasa + ECDSA P-256 imzalı kiosk paketi + eski dosyaları ve anahtar değişimini bildiren DPAPI çapası + 128-bit Acil Kurtarma Anahtarı).
  - **Güvenlik & Doğrulama:** `PathGuard`, `Sha256IntegrityVerifier`, `AuthenticodeVerifier` (X.509 RDN `CN`/`O`), `StagingManager` (`%ProgramFiles%\RolloutBay Worker` ACL + reparse engeli), `DllHardening`, `SecretRedactor`, `DiagnosticSanitizer`.
  - **Ortam & Kaynaklar:** `SystemEnvironmentDetector`, `DiskSafetyAnalyzer` (`QueryDosDeviceW` + bulut/FAT32/Linux koruma), `SourceSyncService`, `LocalFolderImportService`, `NasConnectionService`, `WinGetCatalogSearchService` (356 yazılımlı doğrulanmış DB + 10.000+ canlı WinGet/Store arama), `SecureHttpDownloader` (per-hop redirect allowlist + HTTP 408/429/5xx üstel yeniden deneme), `UpdateCheckService`.
  - **Yürütme & Kaldırma:** `ProcessJobRunner` (Win32 Job Object + `512 KB` sınırlı boru okuyucu), 6 kurulum adaptörü (`MSI`, `EXE`, `MSIX`, `ODT`, `PowerShell`, `WinGet`), `InstalledSoftwareDetector`, `UninstallCommandBuilder`, `SoftwareUninstallService`, `NamedPipeIpcServer` / `ElevatedWorkerPrivilegeExecutor`.

  - **Yazılım güncellemeleri (`Updates/`):** `UpdateScanner` WinGet listesini okur, `WinGetUpdater` kurar, `UpdateTasks` Görev Zamanlayıcı kayıtlarını yazar, `AutomaticUpdateService` `SYSTEM` görevini yürütür, `MachineUpdatePolicy` değiştirilebilir kaldırma programını reddeder. Ayrıntı: [SOFTWARE_UPDATES.md](SOFTWARE_UPDATES.md).
  - **Program ve veri klasörleri:** `AppFolders` kurulu ve taşınabilir kopyayı ayırır; `PortableDataImport` eski taşınabilir verileri kurulu sürüme kopyalar.

| Kopya | Program ve yerleşik katalog | Kullanıcı verileri |
| :--- | :--- | :--- |
| Kurulu: `C:\Program Files\RolloutBay` | Kendi klasörü, salt okunur | `%LOCALAPPDATA%\RolloutBay` |
| Taşınabilir: diğer tüm klasörler | Kendi klasörü | Kendi klasörü |

### 4. `RolloutBay.Desktop` (WPF — Medium Integrity)
- Standart kullanıcı bağlamında çalışır; kullanıcının eşlenmiş ağ sürücülerini, yerel kurulum klasörlerini ve profilini doğrudan görür.
- **9 parçalı `MainViewModel*.cs`**, re-entrancy korumalı `AsyncRelayCommand<T>`, canlı `{Binding L[...]}` `LocalizationProxy`, ekran başına bir `Views/*.xaml` dosyası, renkleri `RolloutBay.Application.Appearance.ThemePalette` içinden alan ve Windows'un açık, koyu ve yüksek karşıtlık temalarını izleyen `ThemeManager`, önbellekli gerçek uygulama logoları (`AppIconService`) ve maskeli global WPF çökme yakalayıcısı (`App.xaml.cs`).

- Kurulum ekranının durumunu `SetupScreen`, metinlerini `SetupTexts` belirler (`RolloutBay.Application/Setup`); ikisi de arayüzden bağımsız test edilir. Ekran listesi: [UI_UX_DESIGN.md](UI_UX_DESIGN.md).

### 5. `RolloutBay.Worker` (Elevated Worker — High Integrity)
- Yalnızca yönetici kurulumu veya kaldırma başlatıldığında Windows UAC (`runas`) onayıyla çalışır. Kurulum sırası gerektirirse bir oturumda birden çok kez açılabilir (D11).
- Çalışan yazılımı `StartedEvent` ile bildirir. Bildirim yalnızca gösterim içindir; sonuçlar yalnızca `InstallOutcome` ile gelir.
- Açılışta `DllHardening.Apply()` uygular, atomik ACL'li tek kullanımlık 256-bit nonce ve kernel SID doğrulamalı Named Pipe üzerinden oturum planını alır, paketleri korumalı `%ProgramFiles%\RolloutBay Worker` staging dizininde doğrulayıp paket bazlı hata izolasyonuyla yürütür ve işlem sonunda derhal kapanır.
- `--scheduled-update` ile Görev Zamanlayıcı tarafından `SYSTEM` olarak da açılır; bu durumda pipe yoktur, istek kabul etmez, yalnızca kayıtlı talimatı uygular.

### 6. `RolloutBay.Cli`
- Betikler, CI ve yapay zekâ ajanları için salt okunur komut satırı (`validate`, `sets`, `plan`, `search`). Kurulum, indirme veya yazma yapmaz (D30).

## İlgili Diyagramlar
- [Sistem Mimarisi Diyagramı](../diagrams/SYSTEM_ARCHITECTURE.md)
- [Güvenlik Akış Diyagramları](../diagrams/SECURITY_FLOW.md)
- [Veri Akışı Diyagramı](../diagrams/DATA_FLOW.md)

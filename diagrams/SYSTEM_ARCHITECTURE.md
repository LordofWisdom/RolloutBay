# Sistem ve Bileşen Mimarisi Diyagramları

## 1. High-Level System Architecture

```mermaid
flowchart TB
    subgraph UserSpace["Standart Kullanıcı Oturumu (Medium Integrity - Unelevated)"]
        UI["RolloutBay.Desktop (Türkçe ve İngilizce, koyu ve açık)"]
        AdminVault["AdminLockService (İsteğe Bağlı AES-256-GCM + ECDSA P-256 + DPAPI)"]
        AppCore["Application Orchestrator (Pre-Flight, Profiller, .rbundle)"]
        SrcClient["Source & Catalog Engine (200 App DB, WinGet/Store, NAS, Klasör, HTTPS Retry)"]
        LogViewer["Log, Maskeli Teşhis & Oturum Geçmişi (JSON/MD/HTML)"]
    end

    subgraph IPCBoundary["Güvenli IPC Sınırı (Authenticated Named Pipe + SDDL ACL)"]
        Pipe["Named Pipe Kanalı (FirstPipeInstance + 256-bit Nonce + Kernel SID/PID)"]
    end

    subgraph AdminSpace["Yönetici Oturumu (High Integrity - Tek Seferlik UAC)"]
        Worker["RolloutBay.Worker (Kısa Ömürlü Süreç + Hata İzolasyonu)"]
        Validator["Package Validator (SHA-256 + WinVerifyTrust RDN)"]
        Stage["Korumalı Staging Dizini (Program Files - Admins/SYSTEM ACL)"]
        Engine["Installation & Uninstall Engine (DAG + 6 Adaptör + Kaldırıcı)"]
        JobObj["Win32 Job Object (Süreç Ağacı, Timeout & 512KB Boru Sınırı)"]
    end

    subgraph External["Dış ve Yerel Kaynaklar"]
        NAS["NAS / UNC Paylaşımı / USB / Yerel Klasör"]
        VendorHTTPS["Resmi Üretici HTTPS & Microsoft WinGet/Store"]
        Catalog["Katalog, Profiller, .rbundle & Şifreli Kasa"]
        OS["Windows OS (MSI, EXE, MSIX, ODT, Registry, JSONL Log)"]
    end

    UI --> AdminVault
    UI --> AppCore
    AppCore --> SrcClient
    AppCore --> LogViewer
    SrcClient --> NAS
    SrcClient --> VendorHTTPS
    AdminVault --> Catalog
    AppCore --> Catalog

    AppCore <--> Pipe
    Pipe <--> Worker

    Worker --> Validator
    Validator --> Stage
    Worker --> Engine
    Engine --> JobObj
    JobObj --> OS
    Worker --> OS
```

### Açıklama
Uygulama iki ayrı bütünlük seviyesine bölünmüştür: UI, kaynak hazırlığı ve isteğe bağlı şifreli yapılandırma kasası standart kullanıcı haklarıyla (`Medium Integrity`) çalışarak kullanıcının eşlenmiş ağ sürücülerini görür ve saldırı yüzeyini küçültür. Yönetici yetkisi gerektiren kurulumlar ve kaldırmalar ise tek bir UAC onayıyla açılan `RolloutBay.Worker` sürecinde, korumalı `Program Files` staging dizini, paket bazlı hata izolasyonu ve Win32 Job Object gözetiminde yürütülür.

---

## 2. Application Component Diagram

```mermaid
flowchart LR
    subgraph Presentation["Presentation Layer (RolloutBay.Desktop)"]
        Views["MainWindow & ThemeManager (Donmuş Fırçalar)"]
        VM["7 Modüler MainViewModel.*.cs + LocalizationProxy"]
        Icons["AppIconService (SSRF Korumalı İkon Önbelleği)"]
    end

    subgraph Application["Application Layer (RolloutBay.Application)"]
        Preflight["PreFlightCheckService (Disk + Worker + Cache)"]
        Orchestrator["DeploymentOrchestrator"]
        BundleSvc["ConfigurationBundleService (.rbundle.json)"]
        ProfileSvc["CatalogService & LocalizationService"]
        ConfigSvc["ConfigurationService (Self-Healing)"]
        ReportSvc["SessionReportBuilder (Geçmiş + CSP HTML)"]
    end

    subgraph Domain["Domain Layer (RolloutBay.Domain)"]
        PkgModel["PackageDefinition, DepartmentProfile & AdminLockContracts"]
        DepGraph["DependencyResolver (DAG)"]
        ExitMap["ExitCodeClassifier"]
        Errors["ErrorCategory & InstallOutcome"]
    end

    subgraph Infrastructure["Infrastructure Layer (RolloutBay.Infrastructure)"]
        AdminSec["AdminLockService & DpapiHelper"]
        SrcRepo["SourceSyncService & LocalFolderImportService"]
        NasWinGet["NasConnectionService & WinGetCatalogSearchService"]
        Downloader["SecureHttpDownloader (Retry) & UpdateCheckService"]
        DiskSec["DiskSafetyAnalyzer (QueryDosDeviceW + NTFS/Cloud/Linux)"]
        Crypto["Sha256 & AuthenticodeVerifier (X.509 RDN)"]
        PathSec["PathGuard & StagingManager"]
        Detect["InstalledSoftwareDetector & SoftwareUninstallService"]
        PrivMgr["NamedPipeIpcServer & ElevatedWorkerPrivilegeExecutor"]
        Adapters["6 Installer Adapters + ProcessJobRunner"]
        Logger["JsonlStructuredLogger + SecretRedactor + DiagnosticSanitizer"]
    end

    Views --> VM
    VM --> Icons
    VM --> AdminSec
    VM --> Preflight
    VM --> Orchestrator
    VM --> BundleSvc
    VM --> ProfileSvc
    VM --> ConfigSvc
    VM --> ReportSvc

    Preflight --> Detect
    Preflight --> DiskSec
    Preflight --> SrcRepo
    Preflight --> Crypto
    Orchestrator --> DepGraph
    Orchestrator --> PrivMgr
    Orchestrator --> Logger
    BundleSvc --> DepGraph

    PrivMgr --> Adapters
    Adapters --> ExitMap
    SrcRepo --> PathSec
    SrcRepo --> Downloader
    VM --> NasWinGet
    VM --> Logger
    Orchestrator --> PkgModel
    Adapters --> Errors
```

### Açıklama
Bağımlılıklar dıştan içe (`Desktop/Worker → Application → Domain ← Infrastructure`) yönlüdür. `RolloutBay.Domain` hiçbir işletim sistemi veya üçüncü taraf kütüphaneye bağımlı olmadığından saf birim testlerle tamamen izole biçimde doğrulanır.

# Kurulum, Offline/Online, Hata Yönetimi ve Seçim Diyagramları

## 3. Installation Workflow

```mermaid
flowchart TD
    Start["Kurulum Kuyruğu Başlar (Session ID)"] --> DAG["DAG Bağımlılık Sıralaması"]
    DAG --> NextPkg{"Sıradaki Paket Var mı?"}
    NextPkg -- "Hayır" --> Summary["Oturum Raporu Oluştur"] --> End["Worker Sonlanır"]

    NextPkg -- "Evet" --> DepCheck{"Ön Koşullar Başarılı mı?"}
    DepCheck -- "Hayır" --> SkipDep["Atla (DependencyFailed)"] --> LogStep

    DepCheck -- "Evet" --> OSCheck{"OS ve Mimari Uyumlu mu?"}
    OSCheck -- "Hayır" --> SkipOS["Atla (IncompatibleEnvironment)"] --> LogStep

    OSCheck -- "Evet" --> InstalledCheck{"Zaten Kurulu mu?"}
    InstalledCheck -- "Evet" --> SkipInst["Atla (AlreadyInstalled)"] --> LogStep

    InstalledCheck -- "Hayır" --> StageCopy["Korumalı Staging Alanına Kopyala"]
    StageCopy --> Integrity{"SHA-256 ve İmza Geçerli mi?"}
    Integrity -- "Hayır" --> FailInt["Engelle (IntegrityVerificationFailed)"] --> LogStep

    Integrity -- "Evet" --> BuildArgs["Adapter ile Güvenli ArgumentList Hazırla"]
    BuildArgs --> Exec["Process Başlat (Job Object + Timeout)"]
    Exec --> Wait{"Timeout İçinde Bitti mi?"}
    Wait -- "Hayır" --> KillTree["Süreç Ağacını Sonlandır (Timeout)"] --> LogStep

    Wait -- "Evet" --> ExitEval["ExitCodeClassifier Değerlendirmesi"]
    ExitEval --> ExitOK{"Başarılı veya Reboot Required mı?"}
    ExitOK -- "Hayır" --> FailExit["Başarısız (InstallerError)"] --> LogStep

    ExitOK -- "Evet" --> PostVerify{"Kurulum Sonrası Doğrulama Geçti mi?"}
    PostVerify -- "Hayır" --> FailVerify["Başarısız (PostVerificationFailed)"] --> LogStep

    PostVerify -- "Evet" --> MarkOK["Başarılı / RebootPending"] --> LogStep
    LogStep["JSONL Log Yaz ve UI Güncelle"] --> NextPkg
```

### Açıklama
Her paket bağımsız bir işlem birimi olarak DAG sırasıyla işlenir. Korumalı staging doğrulaması, Job Object timeout gözetimi ve kurulum sonrası doğrulama ile her adım deterministik biçimde kayıt altına alınır.

---

## 5. Offline / Online Installation Flow

```mermaid
flowchart TD
    Start["Kaynak Çözümleme"] --> Mode{"Kurulum Modu"}

    Mode -- "Offline" --> CheckLocal{"Yerel Kaynak Mevcut mu?"}
    CheckLocal -- "Evet" --> VerifyLocal["Varlık + SHA-256 + İmza Kontrolü"]
    CheckLocal -- "Hayır" --> CheckRemote{"NAS / UNC / USB Tanımlı mı?"}
    CheckRemote -- "Hayır" --> ErrNoSource["Hata: Kaynak Bulunamadı"]
    CheckRemote -- "Evet" --> AtomicSync["Atomik .part Kopyalama"]
    AtomicSync --> NetOK{"Kesintisiz Bitti mi?"}
    NetOK -- "Hayır" --> CleanupTmp[".part Temizle ve Hata Raporla"]
    NetOK -- "Evet" --> AtomicRename["Atomik Yeniden Adlandır"] --> VerifyLocal

    VerifyLocal --> LocalValid{"Tüm Paketler Geçerli mi?"}
    LocalValid -- "Evet" --> ReadyInstall["Kurulum Motoruna Aktar"]
    LocalValid -- "Hayır" --> Fallback{"Online Fallback Açık mı?"}
    Fallback -- "Hayır" --> ReportInvalid["Eksik/Bozuk Paket Bildir"]
    Fallback -- "Evet" --> OnlineFlow

    Mode -- "Online" --> OnlineFlow["Resmi Üretici Manifesti (HTTPS Allowlist)"]
    OnlineFlow --> CheckURL{"Resmi Domain + TLS 1.2+ mı?"}
    CheckURL -- "Hayır" --> RejectURL["Engelle: Güvenilmeyen URL"]
    CheckURL -- "Evet" --> Download["HTTPS Akış İndirme (.part)"]
    Download --> VerifyOnline["SHA-256 + Authenticode Doğrula"]
    VerifyOnline --> OnlineValid{"Geçerli mi?"}
    OnlineValid -- "Hayır" --> Quarantine["Bozuk Dosyayı Sil"]
    OnlineValid -- "Evet" --> CacheSave["Yerel Önbelleğe Kaydet"] --> ReadyInstall
```

### Açıklama
Hem internetsiz ortamlarda atomik yerel/NAS senkronizasyonunu hem de internetli ortamlarda yalnızca resmi üretici HTTPS kaynaklarından doğrulanmış indirmeyi tek bir tutarlı kaynak katmanında yönetir.

---

## 6. Error Handling Flow

```mermaid
flowchart TD
    Err["Hata / İstisna Oluşur"] --> Classify["ErrorClassifier"]
    Classify --> CatAuth["ElevationDenied"]
    Classify --> CatSec["Integrity / Security Violation"]
    Classify --> CatSource["Source / Network"]
    Classify --> CatRun["Timeout / ExitError / MSI-1618"]
    Classify --> CatReboot["RebootRequired (3010 / 1641)"]

    CatAuth --> AbortSession["Yönetici Kuyruğunu Durdur ve Bildir"]
    CatSec --> BlockPkg["Paketi Engelle (Retry Yok)"] --> DepImpact
    CatSource --> RetryNet{"Geçici Ağ Hatası mı?"}
    RetryNet -- "Evet" --> Backoff["Üstel Bekleme ile Tekrar Dene"]
    RetryNet -- "Hayır" --> FailPkg["Başarısız İşaretle"] --> DepImpact
    CatRun --> Is1618{"MSI 1618 Meşgul mü?"}
    Is1618 -- "Evet" --> WaitMSI["Bekle + Tekrar Dene (Max 3)"]
    Is1618 -- "Hayır" --> KillCleanup["Süreç Ağacını Temizle"] --> DepImpact
    CatReboot --> MarkReboot["Başarılı + RebootRequired"] --> Next["Sonraki Pakete Geç"]
    DepImpact{"Bağımlı Paket Var mı?"}
    DepImpact -- "Evet" --> CascadeSkip["Bağımlıları Atla"] --> Next
    DepImpact -- "Hayır" --> Next
```

### Açıklama
Hatalar kategorize edilerek kurtarılabilir durumlar (MSI `1618`, geçici ağ hatası) ile güvenlik ihlalleri (asla tekrar denenmez) birbirinden kesin biçimde ayrılır; paket hataları bağımsız diğer yazılımların kurulumunu engellemez.

---

## 9. Software Selection Workflow

```mermaid
stateDiagram-v2
    [*] --> AppLaunch: Uygulama Başlar
    AppLaunch --> LoadCatalog: Katalog ve Ayarlar
    LoadCatalog --> SourceCheck: Kaynak Kontrolü
    SourceCheck --> Dashboard: Hazır

    Dashboard --> ProfileSelect: Departman Profili Seç
    Dashboard --> CustomSelect: Tekil / Tümünü Seç
    ProfileSelect --> CustomizeQueue: Özelleştir
    CustomSelect --> CustomizeQueue

    CustomizeQueue --> PreFlight: Ön Kontrol (Pre-Flight)
    PreFlight --> ReviewSummary: Özet ve Yetki Analizi
    ReviewSummary --> CustomizeQueue: Düzenle
    ReviewSummary --> SourceSync: Eksikleri Senkronize Et
    SourceSync --> ReviewSummary: Doğrulandı

    ReviewSummary --> ElevationGate: Kurulumu Başlat (Tek UAC)
    ElevationGate --> ReviewSummary: UAC İptal
    ElevationGate --> Installing: Canlı Kurulum
    Installing --> Completed: Tamamlandı
    Completed --> ReportView: Özet Rapor ve Log
    ReportView --> Dashboard: Yeni Oturum
    ReportView --> [*]: Çıkış
```

### Açıklama
Kullanıcı departman profili veya tekil seçim yaptıktan sonra kurulum başlamadan önce tüm eksikleri, kurulu durumlarını ve yetki ihtiyacını Pre-Flight ekranında net olarak görür ve geri dönebilir.

# Güvenlik, Yetki Yükseltme, Şifreli Kasa ve Tehdit Modeli Diyagramları

## 1. Privilege Elevation Workflow (Single UAC + Over-the-Shoulder Entra ID / AD)

```mermaid
sequenceDiagram
    autonumber
    actor User as Standart Kullanıcı / IT Uzmanı
    participant UI as RolloutBay.Desktop (Unelevated)
    participant UAC as Windows UAC (Consent UI)
    participant Worker as RolloutBay.Worker (High Integrity)
    participant Stage as Korumalı Staging (Program Files)
    participant OS as Windows OS / Installer

    User->>UI: Departman profilini seçer ve Kurulumu Başlat der
    UI->>UI: Pre-Flight (Disk, Worker, Cache) + Atomik ACL'li 256-bit Nonce üretir
    UI->>UAC: ShellExecuteExW("runas") ile RolloutBay.Worker başlatır
    UAC->>User: Tek seferlik UAC onay ekranı gösterir
    User->>UAC: Yönetici kimliği ile tek kez onaylar
    UAC->>Worker: Worker High Integrity bağlamında başlar (DllHardening)

    Worker->>Worker: Nonce dosyasını (reparse/boyut/64-hex kontrolüyle) okuyup siler
    Worker->>UI: Kernel SID + PID doğrulamalı Named Pipe üzerinden el sıkışır
    UI->>Worker: Kurulum/kaldırma planını ve kaynak yollarını iletir

    loop Her Yönetici Paketi İçin (Paket Bazlı Hata İzolasyonu)
        Worker->>Stage: Paketi korumalı staging dizinine kopyalar
        Worker->>Worker: Staging kopyası üzerinde SHA-256 ve WinVerifyTrust (RDN) doğrular
        Worker->>OS: ArgumentList + Job Object ile sessiz kurulum yürütür
        OS-->>Worker: Exit Code + Post-Install appwiz.cpl doğrulaması
        Worker-->>UI: Gerçek zamanlı ilerleme olayı gönderir
    end

    opt Standart Kullanıcı Kapsamlı Paketler (Per-User MSIX)
        UI->>OS: Standart kullanıcı bağlamında Add-AppxPackage çalıştırır
    end

    Worker->>Stage: Geçici staging dosyalarını temizler
    Worker-->>UI: Oturum özetini iletir ve kapanır
```

---

## 2. Opt-In Admin Lock & Cryptographic Vault Architecture

```mermaid
flowchart TB
    Pass["Yönetici Parolası veya 128-bit Kurtarma Anahtarı (RBK-...)"] --> KDF["PBKDF2-HMAC-SHA256 (600.000 Tur) + 32B Tuz"]
    KDF --> HKDF["HKDF-SHA256 Alan Ayrımı (Key Wrapping)"]
    HKDF --> Vault["config/rolloutbay.vault.enc (AES-256-GCM + AAD)"]
    HKDF --> SignKey["ECDSA P-256 Özel Anahtar (Kasa İçinde Şifreli)"]
    SignKey --> Kiosk["config/rolloutbay.kiosk.signed.json (ECDSA P-256 İmzalı)"]
    Policy["config/security.policy.json"] --> Anchor["DPAPI Yerel Çapa (%LOCALAPPDATA%/RolloutBay/anchors)"]
    Anchor --> AntiTamper["Anti-Rollback + Key-Swap + Kalıcı Brute-Force Kilidi"]
    Kiosk --> EndUser["Kilitli Mod: Yalnızca Onaylı Görünür Departmanlar"]
    Vault --> AdminUI["Açık Oturum: Tam Katalog, Gizli Profiller, NAS, Ayarlar"]
```

---

## 3. Security Threat Model (STRIDE)

```mermaid
flowchart LR
    subgraph TB1["TB-1: Harici Kaynaklar (Güvenilmez)"]
        ExtNet["HTTPS / WinGet / NAS / USB / .rbundle"]
        UserIn["Kullanıcı Girdisi ve JSON"]
    end

    subgraph TB2["TB-2: Standart Kullanıcı Süreci & Kasa"]
        UIProc["RolloutBay.Desktop (Medium Integrity)"]
        VaultGate["AdminLockService (AES-GCM + ECDSA + DPAPI)"]
    end

    subgraph TB3["TB-3: IPC Sınırı"]
        IPCGate["SDDL ACL Named Pipe + FirstPipeInstance + Nonce"]
    end

    subgraph TB4["TB-4: Yönetici Süreci (Yüksek Riskli Bölge)"]
        ElevProc["RolloutBay.Worker (High Integrity)"]
        ChildProc["Kurulum / Kaldırma Süreçleri (Job Object)"]
    end

    subgraph TB5["TB-5: Denetim & Teşhis Paylaşımı"]
        AuditLog["JSONL Loglar (SecretRedactor)"]
        IssueMask["GitHub Issue Maskeleme (DiagnosticSanitizer)"]
    end

    subgraph TB6["TB-6: Hedef Disk Güvenliği"]
        DiskGuard["DiskSafetyAnalyzer (NTFS / Bulut / Linux Koruması)"]
    end

    ExtNet -- "T1: Spoofing / Tampering (Sahte Paket / .rbundle)" --> UIProc
    UserIn -- "T2: Tampering (Path Traversal / Symlink / Injection)" --> UIProc
    UserIn -- "T10: Yetkisiz Katalog/Profil Değişimi veya Rollback" --> VaultGate
    UIProc -- "T3: EoP / Spoofing (Yetkisiz IPC)" --> IPCGate
    IPCGate -- "T4: EoP (TOCTOU Dosya Değişimi)" --> ElevProc
    ElevProc -- "T5: EoP (DLL Hijacking / MSIX Breakout / LOLBin)" --> ChildProc
    ElevProc -- "T6: DoS (Sonsuz Bekleyen Installer / 512KB+ Çıktı)" --> ChildProc
    ElevProc -- "T7: Repudiation / Info Disclosure" --> AuditLog
    AuditLog -- "T8: PII / Kurum / Cihaz / Kurtarma Anahtarı Sızıntısı" --> IssueMask
    UIProc -- "T9: Bulut (Google Drive) / FAT32 / Linux Diskine Kurulum" --> DiskGuard
```

### Açıklama
Sistemdeki 6 güven sınırı ve 10 ana STRIDE tehdit vektörü (`T1–T10`) çok katmanlı olarak kapatılmıştır:
- **T8 (`DiagnosticSanitizer` + `SecretRedactor`):** Kullanıcı adı, cihaz adı, şirket/domain, UNC/NAS yolları, IPv4/IPv6/MAC/SID, e-posta, JWT, SAS/query secret ve kurtarma anahtarları varsayılan olarak maskelenir.
- **T9 (`DiskSafetyAnalyzer`):** Bulut sürücüleri (`Google Drive`, `OneDrive`), `FAT32`, Linux kök bölümleri ve çıkarılabilir medyalar kesin engellenir; riskli sistem-dışı bölümler (`Caution`) açık operatör onayı gerektirir.
- **T10 (`AdminLockService`):** Kilitli modda şifreli kasa/imzalı kiosk paketi tahrif edilirse veya politika dosyası silinirse sistem fail-closed kilitlenir.
- Ayrıntılı kontroller `docs/THREAT_MODEL.md` belgesinde izlenmektedir.

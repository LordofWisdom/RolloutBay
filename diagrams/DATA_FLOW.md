# Veri Akışı Diyagramı (Data Flow Diagram — Level 1)

## 8. Data Flow Diagram

```mermaid
flowchart LR
    User(["Kullanıcı / IT Uzmanı"])
    CatalogStore[("Katalog ve Profil JSON")]
    ConfigStore[("Uygulama Ayarları (config.json)")]
    PkgRepo[("Paket Kaynağı (NAS / USB / Yerel / HTTPS)")]
    StagingStore[("Korumalı Staging (Program Files)")]
    LogStore[("JSONL Loglar ve Özet Raporlar")]

    P1(("1.0 Yapılandırma ve Katalog Yükleme"))
    P2(("2.0 Seçim ve Ön Kontrol"))
    P3(("3.0 Kaynak Senkronizasyon ve Doğrulama"))
    P4(("4.0 Kurulum Orkestrasyonu"))
    P5(("5.0 Denetim Loglama ve Raporlama"))

    CatalogStore -- "Paket tanımları, profiller, hashler" --> P1
    ConfigStore -- "Kaynak yolları, timeout, mod" --> P1
    P1 -- "Doğrulanmış katalog modeli" --> P2
    User -- "Departman / tekil seçim" --> P2
    P2 -- "Kurulum planı + kurulu analizi" --> P3
    PkgRepo -- "Kurulum ikilileri" --> P3
    P3 -- "Bütünlüğü onaylı dosyalar" --> StagingStore
    StagingStore -- "Doğrulanmış ikililer" --> P4
    P2 -- "DAG kurulum kuyruğu" --> P4
    P4 -- "Exit code, doğrulama, süre" --> P5
    P5 -- "Maskelenmiş JSONL ve rapor" --> LogStore
    P5 -- "Canlı ilerleme ve sonuç" --> User
```

### Açıklama
Veri depoları sorumluluklarına göre kesin biçimde ayrılmıştır: sürüm kontrollü paket tanımları (`catalog/`), ortam yapılandırması (`config.json`), geçici ve korumalı kurulum staging alanı (`Program Files`) ve `SessionId` bazlı denetim kayıtları. Sistem boyunca hiçbir veri akışında düz metin yönetici parolası taşınmaz.

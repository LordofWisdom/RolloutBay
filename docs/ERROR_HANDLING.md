# Hata Yönetimi ve Exit Code Politikası (Error Handling)

## Standart Hata Kategorileri (`ErrorCategory`)
1. `SourceNotFound` — Kurulum dosyası veya kaynak dizin erişilemiyor.
2. `AccessDenied` — Dosya sistemi veya ağ paylaşımı yetki reddi.
3. `ElevationDenied` — UAC iptal edildi veya yönetici kimlik doğrulaması başarısız.
4. `NetworkInterrupted` — NAS/UNC veya HTTPS aktarımı kesildi.
5. `IntegrityVerificationFailed` — SHA-256 uyuşmazlığı veya geçersiz/eksik dijital imza.
6. `SecurityPolicyViolation` — Path Traversal, yetkisiz URL veya izin dışı argüman girişimi.
7. `IncompatibleEnvironment` — Uyumsuz OS sürümü veya mimari (`x64`/`ARM64`).
8. `AlreadyInstalled` — Hedef veya daha yeni sürüm zaten kurulu (hata değil, atlama).
9. `DependencyFailed` — Ön koşul paket başarısız olduğu için bağımlı paket atlandı.
10. `Timeout` — Süre sınırı içinde tamamlanmadı; Job Object ile sonlandırıldı. Sınır, paketteki değerdir ama en az 30 dakikadır; WinGet kurulumlarında, indirme de sayıldığı için, en az 2 saattir (D51). Windows Installer veya Office gibi kendi hizmetiyle çalışan kurucular bundan sonra da arka planda sürebilir.
11. `InstallerError` — Installer başarısız çıkış kodu döndü.
12. `PostVerificationFailed` — Exit code başarılı olsa da kurulum sonrası doğrulama başarısız.

## Exit Code Sınıflandırma Kuralları (`ExitCodeClassifier`)
- **MSI:** `0` -> Başarılı; `3010`, `1641` -> Başarılı (Yeniden Başlatma Gerekli); `1618` -> Geçici Meşgul (Sınırlı Retry); `1638` -> Başka Sürüm Kurulu; `1602` -> İptal; `1603` -> Kritik Hata.
- **Inno Setup:** `0` -> Başarılı; `3010` -> Reboot Gerekli; `1`–`8` -> Kurulum Hatası.
- **NSIS:** `0` -> Başarılı; `1` -> İptal; `2` -> Hata.
- **WiX Burn / VC++:** `0` -> Başarılı; `3010` -> Reboot Gerekli; `1638` -> Daha Yeni Sürüm Kurulu.
- **Özel Paketler:** Manifestteki `successExitCodes` ve `rebootRequiredExitCodes` listeleri öncelikli olarak değerlendirilir.

## Hata İzolasyonu
Güvenlik veya yetki iptali (`ElevationDenied`) dışındaki paket hataları oturumu durdurmaz; hata ayrıntılı kaydedilir, yalnızca başarısız pakete bağımlı alt paketler atlanır ve kuyruktaki bağımsız paketler çalıştırılmaya devam edilir.

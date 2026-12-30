# Kurulum Motoru (Installation Engine)

## Modüler Adaptör Yapısı (`IInstallerAdapter`)
Her kurulum türü kendi sessiz parametre, süreç yürütme ve çıkış kodu mantığını içeren bağımsız bir adaptör ile yönetilir. Tüm kurulum dosyalarına aynı parametrenin uygulanması kesinlikle yasaktır.

| Adaptör | Hedef Türler | Yürütme Biçimi | Notlar |
| :--- | :--- | :--- | :--- |
| `MsiInstallerAdapter` | `.msi` | `msiexec.exe` (`/i`, `/qn`, `/norestart`) | `3010`/`1641` reboot, `1618` busy retry destekli |
| `ExeInstallerAdapter` | `.exe` (Inno, NSIS, WiX Burn, InstallShield, Custom) | Doğrudan `CreateProcessW` + `ArgumentList` | Alt tür bazlı güvenli sessiz parametre profilleri |
| `MsixInstallerAdapter` | `.msix`, `.appx`, `.msixbundle` | Provisioned (Per-Machine) veya Per-User | Yönetici oturumunda yanlış profile kurulma tuzağını önler |
| `OdtInstallerAdapter` | Office Deployment Tool (`setup.exe` + XML) | `setup.exe /configure "<tam-yol>"` | XML doğrulaması ve çevrim dışı `SourcePath` kontrolü |
| `PowerShellInstallerAdapter` | `.ps1` *(Kısıtlı)* | `-NoProfile -NonInteractive -File` | Yalnızca hash/imza doğrulanmış güvenilir betikler |
| `WinGetInstallerAdapter` | Opsiyonel Online Paketler | `winget install --exact --silent` | Online modda alternatif üretici kaynağı |

## Kurulum Kapsamı Ayrımı (`InstallScope`)
- **`PerMachine`:** `RolloutBay.Worker` (High Integrity) üzerinden kurulur (`Program Files`, `HKLM`, Provisioned Appx).
- **`PerUser`:** Standart kullanıcının kendi oturumunda (`AppData`, `HKCU`, `Add-AppxPackage`) çalıştırılır.

## Kurulum Sonrası Doğrulama (`PostInstallVerification`)
Her paket için aşağıdaki mekanizmalardan biri veya birkaçı ile başarı teyit edilir:
- Registry Uninstall anahtarları (`HKLM` / `HKCU` / `WOW6432Node`) + sürüm karşılaştırması
- MSI ProductCode sorgusu
- Appx PackageFamilyName sorgusu
- Hedef yürütülebilir dosya varlığı ve `FileVersionInfo` kontrolü

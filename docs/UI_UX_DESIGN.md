# Arayüz Tasarımı (UI/UX Design)

Kararların gerekçesi: [karar günlüğü](../project-management/DECISION_LOG.md), D23.

## İlkeler

- **Ekran başına tek karar.** Asıl kullanıcı IT dışı personeldir; Kurulum ekranında teknik terim ve kullanamayacağı seçenek bulunmaz.
- **Sonuç olduğundan iyi gösterilmez.** Durdurulan, atlanan veya durumu bilinmeyen yazılım başarılı sayılmaz.
- **Hata, ne yapılacağını söyler.** Teknik ayrıntı kapalı bölümde durur.
- **Windows 11'e yakın, sade görünüm.** Tema Windows'u izler; yüksek karşıtlıkta sistem renkleri kullanılır.
- **Düşük bellek:** Uzun tablolar sanallaştırılır; bulanıklık ve sürekli animasyon yoktur (yalnızca çalışan işlem için dönen simge).

## Ekranlar

| Ekran | Kim için | İçerik | Dosya |
| :--- | :--- | :--- | :--- |
| Kurulum | Herkes | Paket seçimi, plan, ilerleme, sonuç | `SetupView` |
| Yazılımlar | IT | Tablo; çevrimiçi katalogdan, klasörden, ağdan veya elle ekleme | `CatalogView` |
| Paketler | IT | Paket listesi; seçilen paketin adı, simgesi ve yazılımları | `ProfilesView` |
| Güncellemeler | IT | Yeni sürümü olan yazılımlar, güncelleme talimatı | `UpdatesView` |
| Geçmiş | IT | Kurulumlar ve kayıtlar | `HistoryView` (`SummaryView`, `LogsView`) |
| Ayarlar | IT | Genel, Güvenlik, Yönetici Kilidi, Hakkında | `SettingsView` |

"..." menüsünde tema, dil, geçmiş kurulumlar ve hakkında bulunur.

## Kod yapısı

- Hangi durumun gösterileceğine `SetupScreen`, metinlere `SetupTexts` karar verir (`RolloutBay.Application/Setup`). İkisi de penceresiz test edilir.
- Paket ekranında kaydedilmemiş değişikliği `SetDraft` izler; simgeler `SetIcons` içindedir.
- Renkler `ThemePalette`, ortak denetim stilleri `App.xaml` içindedir.
- `DesktopXamlTests` eksik stil, kaynak ve ekran okuyucu adlarını yakalar.

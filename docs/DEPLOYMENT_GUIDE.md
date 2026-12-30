# Dağıtım ve Derleme Rehberi (Deployment & Build Guide)

## Ön Koşullar (Geliştirme)
- Windows 10 (21H2+) veya Windows 11 (`win-x64` / `win-arm64`)
- `.NET 10 (LTS)` veya uyumlu daha yeni .NET SDK
- Git 2.40+

## Ön Koşullar (Hedef Bilgisayar)
- Windows 10 (22H2) veya Windows 11
- WinGet: Microsoft'un **Uygulama Yükleyicisi** (App Installer) ile gelir. Yeni kurulmuş Windows 10'daki eski sürümde WinGet yoktur; RolloutBay bunu ekranda söyler. Microsoft Store'dan Uygulama Yükleyicisi'ni güncelleyin.

## Yerel Derleme ve Test Komutları
Proje klasöründe:

```powershell
# Derleme, bütün testler ve katalog denetimi:
.\scripts\check.ps1
```

## Dağıtım Paketleme & Bütünlük Doğrulama
1. **Framework-Dependent Hafif Paket** (`.NET 10 Desktop Runtime` kurulu filolar için hızlı ve küçük paket):
   ```powershell
   .\scripts\publish.ps1 -Profile FrameworkDependent -Runtime win-x64 -Configuration Release
   ```
2. **Self-Contained Taşınabilir Paket** (hedef PC'de .NET kurulu olmasa bile USB veya NAS'tan doğrudan çalışır):
   ```powershell
   .\scripts\publish.ps1 -Profile SelfContained -Runtime win-x64 -Configuration Release
   ```
3. **Dağıtım Paketi SHA-256 Bütünlük Doğrulaması (USB / NAS Öncesi):**
   ```powershell
   .\scripts\verify-checksums.ps1 -PackageDirectory .\dist\RolloutBay-win-x64-FrameworkDependent
   ```
   Listede olmayan dosyalar da hata sayılır; `config`, `logs`, `reports`, `installers` klasörleri ve kendi katalog dosyalarınız atlanır.
4. **Başkalarına Verilecek Paket:** Boş bir klasörde yalnızca program dosyalarından `dist\release\RolloutBay-<sürüm>-win-x64.zip` ve `.sha256` dosyasını üretir. `dist` içindeki kullanılan kopyayı dağıtmayın; sizin verilerinizi içerir.
   ```powershell
   .\scripts\publish.ps1 -Release
   ```

## Hedef Bilgisayara Kurma
ZIP dosyasını açıp `Install.cmd` çalıştırın. Betik dosyaların SHA-256 değerlerini denetler, programı `C:\Program Files\RolloutBay` klasörüne kurar, Başlat menüsüne ve "Yüklü uygulamalar" listesine ekler. Yeni sürüm aynı yoldan eskisinin üzerine kurulur; ayarlar kullanıcının `%LOCALAPPDATA%\RolloutBay` klasöründe kalır.

Program henüz imzalı olmadığı için Windows, `Install.cmd` başlatılırken "Yayımcı doğrulanamadı" uyarısı verebilir. Kurulan program bu uyarıyı vermez. ZIP'ten kurmadan çalıştırılan kopyada uyarı her açılışta çıkabilir.

```powershell
# Sessiz kurulum ve kaldırma (yönetici PowerShell'i)
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-RolloutBay.ps1 -Quiet
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\RolloutBay\Install-RolloutBay.ps1" -Uninstall -Quiet
```

SHA-256 listesi kopyalama hatalarını ve eksik dosyaları bulur; ZIP'i kimin hazırladığını kanıtlamaz. Dosyayı yalnızca projenin Releases bölümünden alın.

## Şubeler Arası Yapılandırma Aktarımı (`.rbundle.json`)
- **Ayarlar → Genel & Klasörler → Taşınabilir Yapılandırma Paketi (`.rbundle`)** üzerinden kataloğunuzu, departman profillerinizi ve ayarlarınızı tek bir dosyaya aktarın. Dosyadaki SHA-256 kopyalama hatalarını bulur, dosyayı kimin hazırladığını kanıtlamaz.
- Taşınabilir klasörü başka bir bilgisayara götürüp orada RolloutBay'i `Program Files` altına kurarsanız eski klasör sorulmaz; verileri `.rbundle` ile taşıyın. Bu dosya kurulum dosyalarını, günlükleri ve raporları içermez.
- Diğer şubede/cihazda **İçe Aktar (Birleştir)** veya **İçe Aktar (Üzerine Yaz)** ile yükleyin; birleştirme mevcut yazılım tanımlarını korur ve farklı olanları sorar (parolalar ve kasa anahtarları asla dışa aktarılmaz).

## Gruplar ve Paket Şifresi
**Yönetim → Paketler → Grup, şifre, açıklama** bölümünde:
- **Grup** paketi ana sayfada bir başlığın altına koyar (ör. "Herkes için", "Bilgi işlem"). Şifresiz paketleri herkes kullanır.
- **Şifre** paketi kurmadan veya düzenlemeden önce sorulur; aynı yerden değiştirilir veya kaldırılır. Bir süre kullanılmayan açık paket kendiliğinden kilitlenir.

Bilinmesi gerekenler:
- **Unutulan şifre geri getirilemez.** Şifreyi bir parola yöneticisinde saklayın ve kısa şifre kullanmayın: dosyayı kopyalayan biri sınırsız deneme yapabilir.
- Paketin içeriği ve yalnızca onda bulunan yazılımlar şifrelidir. Adı, grubu, simgesi ve açıklaması görünür; kurulan yazılımlar geçmişte ve raporlarda da görünür.
- Şifresiz bir pakette de bulunan veya açık şifreli paketten çıkarılan yazılım herkesin gördüğü katalogda kalır.
- Klasöre yazabilen biri paketi silebilir. Bunu önlemek için Yönetici Kilidi'ni kullanın.
- Klasörü eski bir RolloutBay sürümüyle açmayın: şifreli paketi boş görür ve kaydederse içeriği kaybolur.
- `.damaged` ile biten kopyalar şifre konmadan önceki içeriği taşıyabilir; sorun çözülünce silin.

## Kurulum Dosyaları Politikası
- `installers/` ve `dist/` klasörleri `.gitignore` ile korunur; üçüncü taraf kurulum ikilileri depoya asla eklenmez.
- Çevrim dışı kurulum için kurum içi `.exe`/`.msi`/`.msix` dosyalarınızı `installers/` veya NAS paylaşımınıza yerleştirip uygulama içindeki **Klasörden Getir** veya **NAS / SMB** sekmesiyle SHA-256 doğrulamalı olarak kataloğa ekleyebilirsiniz.

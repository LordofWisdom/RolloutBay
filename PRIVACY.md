# Privacy

*Türkçe özet [aşağıda](#türkçe-özet).*

RolloutBay has no account, no telemetry and no server of its own. The developer receives nothing from your computer unless you send
it yourself, for example in a bug report.

This page describes what the program does. It is not a statement that your organisation complies with a law such as the GDPR or the
KVKK; that depends on how you use the program.

## What goes over the network

| When | Where to | What the other side can see |
| :--- | :--- | :--- |
| You install or update an app | The publisher, WinGet or the Microsoft Store | Which file is downloaded |
| You search for an app online | WinGet and the Microsoft Store | The words you search for |
| RolloutBay looks for newer versions | WinGet compares the list on your computer with its catalog. The list is not sent | That the catalog was downloaded |
| RolloutBay reads what a publisher wrote about a new version | WinGet, one question for each app that has an update | The IDs of those apps |
| You open an entry of the online catalog | WinGet; if the logo is missing, also the icon services below | The ID of that app, or the web address of its publisher |
| You check the catalog versions, for apps where you allowed it | The publisher | Which file is asked about |
| Windows checks the signature of an installer | The company that issued the certificate | Which certificate is checked |
| RolloutBay explains why an update matters | `nvd.nist.gov` | That the public list of vulnerabilities was downloaded as a whole. It does not name your apps |
| App logos are shown for the first time | The icon services of Google and DuckDuckGo | The web addresses of the publishers in the whole catalog, not which apps you have. Websites of apps you add yourself can be among them |
| You connect to a network share | Your own server | The user name and password you enter |

As with every connection, the other side also sees your public IP address. WinGet and the Microsoft Store are Microsoft products with
their own privacy settings.

## What is stored on your computer

An installed copy keeps its data in `%LOCALAPPDATA%\RolloutBay`. A portable copy keeps most of it in its own folder.

| Data | Contents |
| :--- | :--- |
| Settings, app list and sets | What you entered |
| Reports | Computer name, times, apps and results of each session |
| Logs | What the program did; names, addresses and passwords are masked where the program recognises them |
| Logos and vulnerability list | Downloaded copies, so that they are not loaded each time |
| Installers | Files you added or downloaded |

Removing RolloutBay leaves this data in place. Delete the folder yourself if you no longer need it. The instruction for automatic
updates is stored in `C:\Program Files\RolloutBay Worker` and can be changed only by administrators.

## Passwords

- The password of a network share is never written to disk.
- The passwords of sets and of the administrator lock are not stored. A forgotten set password cannot be recovered.
- A set with a password keeps its list of apps encrypted. Its name, group, icon and description stay readable.

## Before you share something

Reports contain the name of the computer. Logs are masked, but no program recognises every personal detail. Read a file once before you
send it to somebody or attach it to a public issue.

## Türkçe özet

- Hesap ve kullanım verisi toplama yoktur. Geliştiriciye yalnızca sizin gönderdiğiniz bilgi ulaşır.
- Ağa yalnızca yazılım indirmek, aramak, yeni sürümleri ve güvenlik açıklarını denetlemek ve logoları göstermek için çıkılır. Kurulu
  yazılımlarınızın tam listesi gönderilmez; ancak yeni sürümü olan yazılımların notları WinGet’ten tek tek sorulur, bu yüzden Microsoft
  bu yazılımların kimliklerini görebilir.
- Logolar ilk gösterildiğinde Google ve DuckDuckGo’nun simge hizmetleri bütün katalogdaki yayıncıların adreslerini görür; hangilerinin
  sizde kurulu olduğunu görmez.
- Veriler bilgisayarınızda, `%LOCALAPPDATA%\RolloutBay` klasöründe kalır. Program kaldırılınca silinmez; gerekmiyorsa klasörü siz silin.
- Ağ parolası diske yazılmaz. Paket şifresi saklanmaz ve unutulursa geri getirilemez.
- Raporlarda bilgisayar adı bulunur. Paylaşmadan önce dosyayı bir kez okuyun.

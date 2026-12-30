# Security

*Türkçe özet [aşağıda](#türkçe-özet).*

## Report a vulnerability

Please **do not open a public issue**. Use
[Report a vulnerability](https://github.com/LordofWisdom/RolloutBay/security/advisories/new); only the maintainer can read it.

Helpful details: what an attacker can achieve, the steps to repeat it, the version of RolloutBay and of Windows. A small example is
better than a long description. This is a volunteer project, so there is no guaranteed response time and no reward.

Only the newest version receives fixes.

## How RolloutBay protects the computer

- **Normal rights by default.** The window runs without administrator rights. A separate process gets them through the Windows prompt,
  treats every request as hostile and closes when it is done.
- **Checked files only.** An installer runs only when its SHA-256 value or its digital signature matches. With administrator rights the
  check happens on a copy in a folder that normal users cannot change.
- **Careful automatic updates.** They are off until an administrator switches them on, look only at apps that are installed for everyone,
  and by default wait three days before they install a new version.
- **No command shell.** Programs are started directly, without `cmd` and without building command lines from text.

## Known weaknesses

These are not fixed yet. They matter if harmful software is already running under your Windows account:

| | What can happen | What helps |
| :--- | :--- | :--- |
| Unsigned program | Windows cannot show who made the program, so a fake copy is hard to recognise | Download only from the releases page and compare the checksum |
| Changed app list | The list of apps can be changed before you approve an installation | Read the list before you approve; keep the computer clean |
| Manipulated environment | Settings of your Windows account can influence the process with administrator rights | Approve with a separate administrator account |
| Portable copy | Its program files can be replaced | Install with `Install.cmd` |

The administrator lock prevents accidental changes. It does not stop somebody who can delete or replace the data files.

Technical details, in Turkish: [security architecture](docs/SECURITY_ARCHITECTURE.md), [threat model](docs/THREAT_MODEL.md),
[all findings](project-management/SECURITY_FINDINGS.md).

## Türkçe özet

Güvenlik açığını herkese açık bir bildirimle değil, yukarıdaki **Report a vulnerability** bağlantısıyla bildirin; yalnızca proje sorumlusu
görür. Yalnızca en yeni sürüme düzeltme verilir.

Bilinen zayıf noktalar: program henüz imzalı değildir; Windows hesabınızda zaten çalışan zararlı bir yazılım, siz onaylamadan önce yazılım
listesini değiştirebilir veya yönetici yetkili süreci hesabınızın ayarları üzerinden etkileyebilir; taşınabilir kopyanın dosyaları
değiştirilebilir. Programı yalnızca sürümler sayfasından indirin, `Install.cmd` ile kurun ve onaylamadan önce listeyi okuyun.

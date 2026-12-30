<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/brand/logo-dark.svg">
    <img src="assets/brand/logo-light.svg" alt="RolloutBay" width="340">
  </picture>
</p>

<p align="center">
  <strong>A new Windows PC, ready for work.</strong><br>
  Pick a set of apps, press one button, and RolloutBay installs them all.<br>
  Afterwards it keeps them up to date.
</p>

<p align="center">
  <a href="https://github.com/LordofWisdom/RolloutBay/releases"><strong>Download</strong></a> &nbsp;&nbsp;&nbsp;
  <a href="docs/USER_GUIDE.md">User guide</a> &nbsp;&nbsp;&nbsp;
  <a href="#questions">Questions</a> &nbsp;&nbsp;&nbsp;
  <a href="README_TR.md">Türkçe</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/home-en-dark.png">
    <img src="assets/screenshots/home-en-light.png" alt="RolloutBay start screen: choose the set of apps for this computer" width="860">
  </picture>
</p>

Setting up a computer usually means an afternoon of downloading installers and clicking *Next*. RolloutBay turns that into a
list. Someone prepares the list once, for example *Office*, *Reception* or *Accounting*. After that, anyone can set up a PC with
it, without a script and without the command line.

It is free, open source, and speaks English and Turkish.

## How it works

1. **Choose a set.** You see every app in it, and which ones are already on the computer.
2. **Press Install.** The apps are installed one after another without questions. Windows asks for your approval when an app needs
   administrator rights; some sets ask more than once.
3. **Read the result.** If an app fails, the others still continue. You see the reason and can repeat only the missing ones.

<p align="center"><img src="assets/screenshots/setup-en-light.png" alt="The apps of the office set, with the ones that are already installed marked" width="760"></p>

## What you can do with it

**Make your own sets.** Choose from a catalog of 356 checked entries, search WinGet and the Microsoft Store, or add your own
installers (MSI, EXE, MSIX) from a folder or a network share.

**Keep apps up to date.** RolloutBay lists newer versions and tells you why they matter, for example that a new version closes a
known security hole. You decide: only look, get a reminder, or let it install updates at a time you choose.

<p align="center"><img src="assets/screenshots/updates-en-light.png" alt="List of apps with newer versions, grouped by importance" width="760"></p>

**Give each department its own set.** Sets can be grouped, and a set can have its own password. An optional administrator lock
shows staff only the sets that are meant for them.

**Work without internet.** With installers in a local folder or on a network share, a set can be installed offline.

**Keep a record.** Every session leaves a report you can open in a browser.

## Is it right for you?

| Good fit | Better use something else |
| :--- | :--- |
| You prepare a few computers a month for an office, hotel, school or workshop | You manage hundreds of computers remotely: use Intune, Configuration Manager or a similar platform |
| Colleagues without IT training should be able to set up a PC | You need to change Windows settings or join a domain; RolloutBay only handles apps |
| You want the same apps on every computer | You use macOS or Linux |

## Download and install

RolloutBay is a **beta**. Try it on a test computer before you rely on it, and read the [known limits](#known-limits).

1. Download `RolloutBay-<version>-win-x64.zip` from the [releases page](https://github.com/LordofWisdom/RolloutBay/releases).
2. Right-click the file, choose **Extract All**, and open the new folder.
3. Double-click `Install.cmd`. RolloutBay appears in the Start menu.

You need Windows 11 or Windows 10 (22H2), 64-bit, and Microsoft's **App Installer** (WinGet), which comes with current Windows
versions. .NET is included. To remove RolloutBay, use *Installed apps* in the Windows settings.

The program is not code-signed yet, so Windows may warn about an unknown publisher. To make sure that the download is complete and
unchanged, compare this value with the `.sha256` file on the releases page:

```powershell
Get-FileHash .\RolloutBay-0.9.5-beta-win-x64.zip -Algorithm SHA256
```

## Privacy and security

- **No account, no telemetry, no server of ours.** What goes over the network, and to whom, is listed in [PRIVACY.md](PRIVACY.md).
- **Apps come from their publishers**, through WinGet, the Microsoft Store or the official download address. RolloutBay hosts no
  installers.
- **Files are checked before they run.** The checksum or the digital signature must match; otherwise the file is refused.
- **The window has no administrator rights.** A separate process gets them through the normal Windows prompt, checks every request
  again and closes when it is done.

How this is built, and which weaknesses are known: [security policy](SECURITY.md).

## Known limits

- The program files are **not code-signed**.
- **Malware that already runs under your Windows account** could change the list of apps before you approve an installation.
  Installing with `Install.cmd` protects the program files, but not this list.
- RolloutBay does not update itself yet. New versions are on the releases page.
- Tested on Windows 11 and, in one virtual machine, on Windows 10 22H2. **Not tested:** ARM64 and computers in a company domain.
- All catalog entries were compared with WinGet, but about 285 of the 356 were not installed one by one.

What was tried, and how: [test report](docs/TEST_REPORT.md).

## Questions

**Is it free for companies?** Yes, also for commercial use. The apps you install have their own licences.

**Does it get around the Windows approval prompt?** No. Only automatic updates run without a prompt, and only after an
administrator has switched them on.

**Can I take my sets to another computer?** Yes. Export them to a file and import it there. Passwords are never exported.

**What if an app is not in the catalog?** Search for it in the program, or add its installer from a folder.

**Can a script use it?** A small command line tool can check the catalog and show what a set would install. It cannot install
anything, on purpose.

More help: [SUPPORT.md](SUPPORT.md).

## Documentation

| For | Read |
| :--- | :--- |
| Everyone | [User guide](docs/USER_GUIDE.md), [changelog](CHANGELOG.md), [privacy](PRIVACY.md) |
| Administrators | [Deployment guide](docs/DEPLOYMENT_GUIDE.md) and [software updates](docs/SOFTWARE_UPDATES.md) (Turkish), [test report](docs/TEST_REPORT.md) |
| Developers | [Contributing](CONTRIBUTING.md), [versions and releases](docs/VERSIONING.md), [architecture](docs/ARCHITECTURE.md) and [threat model](docs/THREAT_MODEL.md) (Turkish), [AGENTS.md](AGENTS.md) |

To build it from source you need Windows and the .NET 10 SDK:

```powershell
git clone https://github.com/LordofWisdom/RolloutBay.git
cd RolloutBay
./scripts/check.ps1
```

## Licence and credits

Made by [Mustafa Gültekin](https://github.com/LordofWisdom) ([LinkedIn](https://www.linkedin.com/in/mustafa1gultekin/)) and
published under the [Apache License 2.0](LICENSE). Icons and data of others: [third-party notices](THIRD_PARTY_NOTICES.md). AI tools
helped with the development; [AI_DISCLOSURE.md](AI_DISCLOSURE.md) says which and how.

RolloutBay is not affiliated with Microsoft. Product names belong to their owners.

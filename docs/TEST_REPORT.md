# Test report

What was tried with version 0.9.5-beta, how, and what was not. Last change: 30 December 2026.

*Türkçe: Bu sayfa neyin gerçekten denendiğini ve neyin denenmediğini listeler. Kısa özet [README_TR](../README_TR.md#bilinen-sınırlar) içindedir.*

## Not tested

Read this part first.

- ARM64 computers
- Computers in an Active Directory or Entra ID domain
- A real NAS device, and a network that fails in the middle of an installation
- One set with a password used by two physical computers through a shared folder
- About 285 of the 356 catalog apps were not installed one by one. Their IDs were compared with WinGet
- The installer `Install.cmd` of the current version together with a real Windows approval prompt
- Changing the administrator password and signing in with the recovery key by hand

There was no audit by an independent security company.

## Automatic checks

These run with `./scripts/check.ps1`, on GitHub too.

| Check | Result |
| :--- | :--- |
| Build, with warnings treated as errors | No warnings |
| Automatic tests | 1038 of 1038 passed |
| Catalog compared with WinGet | 354 IDs found; 2 apps are offered only through the publisher's address |

## Tried with real software

Most tests ran in Windows Sandbox with Windows 11, where the approval prompt is switched off. The attack tests for
the process with administrator rights, one automatic update and the refused prompt were repeated with the prompt switched on.

| What | Result |
| :--- | :--- |
| Installing and removing 58 catalog apps | 53 were installed, recognised and removed without questions. Two were already installed. Three failed: WinZip and Freeplane because of errors in their WinGet entries, MySQL because the Sandbox lacks a Windows component |
| The office set on Windows 10 Home 22H2 (virtual machine, approval prompt on) | Installed with the buttons on the screen. WinGet had to be installed first |
| Microsoft 365 on the same machine | Installed in 34 minutes and removed in 18, through a test program instead of the screen |
| Unsigned or changed files | Refused |
| Stopping an installation, and a crash of the window | The running installer ended; nothing else started |
| No network | Reported as a network problem |
| Installing from a shared folder | Worked. A file that was changed on the share was refused |
| Automatic update with administrator rights | 7-Zip and Git were updated. Refused when a normal user could change the old uninstaller |
| A false WinGet source under the same name | The update stopped and changed nothing |
| Refusing the approval prompt | Nothing was changed, and the screen named the reason |
| Set password | Setting, opening, changing and removing worked; five wrong attempts caused a waiting time |
| Installing RolloutBay from the downloaded ZIP | Installed, started without a publisher warning, and removed cleanly |
| Light, dark and high-contrast appearance, keyboard use | Checked on the screen in both languages |

## Signatures

60 installers that RolloutBay downloads directly from publishers were checked: 58 had a valid signature. The two others, 7-Zip and ShareX,
are not signed by their publishers.

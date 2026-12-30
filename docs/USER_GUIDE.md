# User guide

[Türkçe](USER_GUIDE_TR.md)

This guide follows the program in the order you meet it. Names of buttons are in **bold**.

1. [Set up a computer](#set-up-a-computer)
2. [Prepare your own sets](#prepare-your-own-sets)
3. [Add apps](#add-apps)
4. [Keep apps up to date](#keep-apps-up-to-date)
5. [Limit what others can do](#limit-what-others-can-do)
6. [Move your sets to another computer](#move-your-sets-to-another-computer)
7. [When something goes wrong](#when-something-goes-wrong)

## Set up a computer

1. Open RolloutBay from the Start menu. If there is no set yet, choose **Use the ready office set**.
2. Click the set that fits, for example *Office*. The list shows each app and whether it is already installed.
3. To leave something out this time, open **Edit list** under **Setup options**.
4. Click **Install**. Windows asks for approval when an app needs administrator rights. Choose **Yes**. Some sets ask more than once.
5. Leave the computer on until you read **This computer is ready**. If a restart is needed, the program tells you.

You can stop with **Stop**. The app that is being installed at that moment may be left incomplete; installing it again repairs it.

## Prepare your own sets

Open **Manage**, then **Sets**.

<p align="center"><img src="../assets/screenshots/sets-en-light.png" alt="The Sets page: list of sets on the left, apps of the chosen set on the right" width="760"></p>

- **New set** starts with an empty list. Give it a name and tick the apps.
- **Find more apps** opens the catalog if something is missing.
- **Group, password, description** decides under which heading the set appears and which text people see on the start screen.
- **Duplicate** copies a set, which is quicker than starting again for a similar department.

Click **Save** when you are done.

## Add apps

Open **Manage**, then **Software**, then **Add software**.

| Choice | When to use it |
| :--- | :--- |
| **From the online catalog** | For common apps. The catalog has 356 entries, and you can also search WinGet and the Microsoft Store |
| **From a folder on this computer** | You already have MSI, EXE or MSIX files |
| **From a network folder** | The files are on a NAS or a shared folder. The password is not saved |
| **Manually** | You know the details of the installer and want to enter them yourself |

An EXE file of your own usually needs a "silent" option, such as `/S`, to install without questions. The publisher's website normally
names it.

### Without internet

Put the installers in a folder, or on a network share, and add them from there. In **Setup options**, set **Install from** to
**Installer folder only**. RolloutBay then downloads nothing.

## Keep apps up to date

Open **Manage**, then **Updates**, and click **Check now**.

<p align="center"><img src="../assets/screenshots/updates-en-light.png" alt="The Updates page: apps with newer versions grouped by importance" width="760"></p>

The list is sorted by importance:

| Group | Meaning |
| :--- | :--- |
| Urgent | Closes a security hole that is already used in attacks. Update now |
| Critical security | Closes a very dangerous security hole. Update today |
| Security | Closes a known security hole, or the publisher mentions a security fix. Update this week |
| New features and bug fixes | No security fix was found in the publisher's notes |
| No information | The publisher does not say what changed. It can still be important |

Save your work first: an app may close while it is updated. **Ignore** hides an app that you do not want to update.

**Automatic updates** offers three choices:

- **Off**: RolloutBay looks only while it is open.
- **Notify me**: Windows shows a notification, and you decide.
- **Install automatically**: updates are installed at the day and time you choose. An administrator has to switch this on. New versions
  wait three days by default, because faulty versions are often withdrawn within days.

Apps that WinGet does not know do not appear in the list. Check those yourself.

## Limit what others can do

**A password for one set.** In **Sets**, open **Group, password, description** and choose **Set a password**. The set then asks for it
before it can be installed or edited. Write the password down: it cannot be restored.

**Administrator lock.** In **Settings**, open **Admin Lock**. Staff then see only the start screen and the sets you allow. You receive a
recovery key **once**. Keep it in a password manager.

Both protect against mistakes and curiosity. They do not stop somebody who may delete or replace the files.

## Move your sets to another computer

1. In **Settings**, open **General & Folders** and choose **Export Backup (.rbundle)**.
2. On the other computer, choose **Import (Merge)** to keep what is there, or **Import (Replace)** to start fresh.

The file contains sets, apps and settings. The settings are only a backup copy: an import takes over sets and apps, so set up the rest on
the new computer yourself. The file does not contain installers, reports, network passwords or the administrator lock. A set
with its own password stays encrypted.

## When something goes wrong

| What you see | What to do |
| :--- | :--- |
| *"App Installer" (WinGet) is missing or too old* | Open the Microsoft Store, update **App Installer** and try again |
| *Windows approval was not given* | Click **Try the missing ones again** and choose **Yes** |
| *The connection was lost* | Check the internet connection and try again |
| *The file could not be verified as safe* | Do not run the file by hand. Download it again from the publisher or ask your IT contact |
| *The installer took too long* | It may still be working. Wait a while, then try again |
| *The app is open* | Close the app and update it again |

Still stuck? Click **Copy for support** on the result screen and see [SUPPORT.md](../SUPPORT.md).

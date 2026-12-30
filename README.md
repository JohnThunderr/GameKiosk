# GameKiosk

[![Download for game stations](https://img.shields.io/badge/Download-Game%20station%20installer-2ea44f?style=for-the-badge)](https://github.com/JohnThunderr/GameKiosk/releases/latest/download/GameKiosk-Station.zip)

**Staff:** click the button, then follow `INSTALL.txt` in the downloaded zip. A station needs this only once; afterwards it updates itself.

Turns a Windows 10/11 PC into a locked game station: one website runs full screen in Edge or Chrome kiosk mode, players cannot leave it, and staff unlock it with a key combination and password. Stations update themselves from this repository using signed releases.

## Components

| Program | Used by | Purpose |
| --- | --- | --- |
| `KioskUser.exe` | Customer, on each station | Setup window (install, update, uninstall) and the kiosk itself |
| `KioskAdmin.exe` | Supplier, in the office | Window with four tabs: station overview, approve a password reset, publish a version / website / master password, settings. Signs and uploads to GitHub itself |

## Features

| Area | Behaviour |
| --- | --- |
| Lock | Low-level keyboard hook blocks the Windows key, Alt+Tab, Alt+F4, Ctrl+Esc, browser shortcuts, DevTools and F11; taskbar hidden; browser kept in front and full screen, also after a Windows lock/unlock |
| Watchdog | Browser reopened within about 2 s if closed or crashed |
| Ctrl+Alt+Del | Task Manager, Lock, Sign out, Change password and (with admin rights) Switch user hidden while locked |
| Unlock | Ctrl+Shift+F12 and password (salted SHA-256); 5 s delay after a wrong attempt |
| Updates | Checked at start and every 6 h; downloaded in the background; installed at next start or 05:00; automatic rollback if the new version does not start within 90 s |
| Remote website change | Through a signed release, without a new program version |
| Password recovery | "Forgot password?" shows a Station ID; a signed approval for that station unlocks it once, before it expires |
| Master password | Unlocks any station without internet; set and changed remotely through a signed release; stored as a PBKDF2 hash |
| Station reporting | Each station reports version, pending download, last contact and website to an Azure Table (write-only SAS); KioskAdmin lists them and flags outdated or offline stations |
| Controllers | Xbox and PlayStation controllers work through the browser Gamepad API; no extra software |
| Install | Single exe, no installer framework; current user only; uninstall restores every setting |

## Update security

| Threat | Protection |
| --- | --- |
| Tampered or forged release | Manifest signed with RSA-2048 / SHA-256; the public key is installed on each station, the private key never leaves the supplier's office |
| Swapped program file | Program SHA-256 is part of the signed manifest |
| Replay of an older release | Every manifest carries a serial; stations never accept a lower one |
| Reused or misdirected unlock approval | Bound to one Station ID, single-use nonce, expiry |
| Compromised GitHub account | Can stop updates, cannot install software on stations |

## Repository layout

| Path | Content |
| --- | --- |
| `src/` | C# 5 source (`KioskUser.cs`, `KioskAdmin.cs`, shared `Signing.cs`) |
| `update-key.pub` | Supplier public key (also built into `KioskUser.exe`) |
| `build.cmd` | Builds both programs with the compiler included in Windows (.NET Framework 4.x) |
| `docs/SUPPLIER-GUIDE.txt` | Key setup, publishing, website change, password recovery |
| `stable/` | Current signed release read by the stations |
| `unlock/` | Temporary password-recovery approvals |

## Build

```
build.cmd
```

Output: `bin\KioskUser.exe`, `bin\KioskAdmin.exe`. No NuGet packages or SDK needed.

## Publish a release

KioskAdmin -> **Publish** -> select the new `KioskUser.exe` -> **Publish new version**. KioskAdmin signs the release and commits it to `stable/` through the GitHub API in one commit. Setup and daily use: [docs/SUPPLIER-GUIDE.txt](docs/SUPPLIER-GUIDE.txt).

## License

MIT, see [LICENSE](LICENSE).

## Limits

The Ctrl+Alt+Del screen itself and the power button cannot be blocked by any program. The kiosk deters casual users at a public station; it is not a replacement for Windows Assigned Access on managed devices.

# stable

Current signed release, read by every installed station:

| File | Content |
| --- | --- |
| `KioskUser.exe` | Program |
| `manifest.txt` | Version, serial, SHA-256 of the program, website |
| `manifest.sig` | RSA signature of `manifest.txt` |

Created with `KioskAdmin.exe release` and uploaded here. Stations ignore anything not signed with the supplier key.

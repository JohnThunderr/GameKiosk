# stable

Current signed release, read by every installed station:

| File | Content |
| --- | --- |
| `KioskUser.exe` | Program |
| `manifest.txt` | Version, serial, SHA-256 of the program, website |
| `manifest.sig` | RSA signature of `manifest.txt` |

Published by KioskAdmin (Publish tab). Stations ignore anything not signed with the supplier key.

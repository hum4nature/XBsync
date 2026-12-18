# Third-party source in XBsync v1C.2

XBsync is distributed under GPL-3.0; see LICENSE.

The native Xbox app broker scripts in XBsync/Assets/Xbox are adapted from
NotHGM/save-garage, engine/xbox_cloud/windows (Copyright (C) 2026 LotteWS,
GPL-3.0), reviewed at commit 81bd97797038f153862b645191b6e7fe57ac8841:
https://github.com/NotHGM/save-garage/tree/81bd97797038f153862b645191b6e7fe57ac8841/engine/xbox_cloud/windows

The C# launch/IPC implementation in XboxAppWriteSession.cs is adapted from
lukemarshburn/xbox-save-sync, src/SaveSync/Core/XboxBroker.cs (GPL-3.0-only),
blob 158dc6d2c20bd639a1d4bb9b90a1b7080a4c7b73. Storage calls were compared
with XboxStorage.cs (blob c07c18c19e31db602d00727ec18e6f8effbf41c2),
and Save Garage's storage.py and uploads.py:
https://github.com/lukemarshburn/xbox-save-sync
https://github.com/NotHGM/save-garage

XBsync adaptations replace the fixed GTA VI scope with one selected game/account,
add asynchronous cancellation, bound IPC responses, check account/SCID at both
ends, and integrate with XBsync backups, conditional commits and hash readback.
No upstream artwork, game save payloads or Xbox app binaries are distributed.

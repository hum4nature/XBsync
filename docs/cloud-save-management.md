# Experimental cloud save management

The toolbar adds **Replace Selected**, **Backup All**, and **Restore Backup**.
It operates on the signed-in account and selected game; another XUID is read-only.
Backup All uses XBsync authorization. Replace Selected and Restore Backup use
the native Windows Xbox app sign-in after confirmation. Xbox may still reject
a session or title; successful reads do not prove write compatibility.

- Backup All stores byte-exact files (including zero-byte files) plus a JSON manifest
  under `%LOCALAPPDATA%\XBsync\Backups`. Keep the whole directory together.
- Replace Selected selects one existing file, prepares a backup of its container,
  verifies the chosen local bytes, and opens a preview. No write is made unless
  both confirmation checkboxes are selected and Apply to Xbox is clicked.
- Restore Backup opens a backup.json manifest, validates account/title, filenames,
  lengths and SHA-256, and makes a new backup before applying. It will not create
  containers or delete files. Multiple containers are committed separately.
- The experimental write path uses fresh atoms, conditional manifest updates,
  normal locks (never force-break), and hash readback including unrelated files.
  If authorization fails, stop. If a commit fails or cancellation occurs, refresh
  the cloud listing before trying again. No automatic rollback is attempted.
- The source payload must already be in the game's native Xbox format; this is
  not a save editor or PC/Xbox format converter. Files above 2 GB are not supported.
- The automated management checks use an in-memory fake HTTP service; they are
  not evidence of live Xbox write compatibility.

Protocol references: [Save Garage](https://github.com/NotHGM/save-garage) and
[Xbox Save Sync](https://github.com/lukemarshburn/xbox-save-sync), GPL-3.0.

Run offline checks with `dotnet run --project tests/ManagementChecks`.

## 1C.1 diagnostic build

The desktop picker uses the Windows App SDK desktop API. If the native picker
throws an error, a local path input is offered; Cancel does not start a transfer.
The Open Backups Folder and Open Logs Folder commands are available in Settings.
Logs are stored at `%LOCALAPPDATA%\XBsync\Logs\xbsync.log` and contain fixed
operation stages, HTTP status, error types and HRESULTs, not tokens or save bytes.
Read requests preserve the server-provided atom reference and listing ETag;
write operations use a separate HTTP transport and the manifest version tag.
A denied lock stops the operation before uploading anything. This release does
not obtain or impersonate another app's credentials to overcome a denied write.
The Xbox app's own sign-in does not grant XBsync third-party write authorization.


## v1C.2 native Xbox app replacement

Replace Selected and Restore Backup now open the same kind of own-account native
Xbox app broker used by Save Garage and Xbox Save Sync. Its verified Xbox account
must match XBsync. Each operation is restricted to the selected account and exact
SCID; the GTA VI-only restriction in the upstream scripts is replaced with this
per-operation scope. Game discovery and ordinary downloads keep the v1C.1 path.

Install the official Xbox app and Gaming Services and sign into the same account
in the Xbox app and XBsync. The Xbox app window does not need to stay open, but
open it to check the account if native sign-in fails. No administrator elevation
is requested. Windows on Intel/AMD x64 is supported; ARM64 is refused in this build.
PowerShell must be permitted by the PC's policy. Scripts are embedded in the EXE,
extracted into a temporary XBsync session directory, and removed on cleanup.
No password, native token or native signature is returned to XBsync or stored.

The native connection starts only after Apply to Xbox. XBsync compares the native
cloud snapshot and payload hashes to the verified backup before acquiring a lock,
then checks them again under its own lock. It stages fresh atoms and conditionally
updates the existing manifest, reads every file back, and releases its lock.
An ambiguous lock response is cleaned up using only that operation's own lock ID.
A lost connection never triggers an automatic retry of an upload or manifest commit.

Because the broker buffers save data over IPC, replacement/restore is limited to
64 MiB per file in this build; larger files are rejected before any cloud write.
Multi-container restore is not atomic. Cloud readback proves byte equality only;
loading the game on the console is a separate, still-required test.

Build checks: run tests/ManagementChecks and tests/BrokerChecks.ps1. These check
protocol behavior, scope and failures using a simulated cloud. They cannot prove
that the installed Xbox app's private sign-in API works on a particular PC or
that Xbox will accept a live cloud replacement.

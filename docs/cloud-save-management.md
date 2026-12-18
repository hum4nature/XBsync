# Experimental cloud save management

The toolbar adds **Replace Selected**, **Backup All**, and **Restore Backup**.
It operates on the signed-in account and selected game; another XUID is read-only.
These controls use the existing XBsync authorization. Xbox may reject writes for
this session or title; do not assume that a successful download grants write access.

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

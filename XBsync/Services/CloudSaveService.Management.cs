using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using XBsync.Models;

namespace XBsync.Services;

public sealed partial class CloudSaveService
{
    // Wire format cross-checked against GPL-3.0 Save Garage (NotHGM/save-garage)
    // and Xbox Save Sync (lukemarshburn/xbox-save-sync). Confirmed writes use
    // the selected account's native Xbox app session; no tokens enter XBsync.
    private readonly HttpClient _uploadClient = uploadClient ?? new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, Credentials = null
    }) { Timeout = TimeSpan.FromMinutes(2) };

    private sealed record StagedFile(string ContainerId, string Name, string Path, long Size, string Hash);
    private sealed record ManagementPlan(IReadOnlyList<ContainerSnapshot> Snapshots, IReadOnlyList<StagedFile> Files, SaveBackup Backup);

    private CloudTarget OwnTarget(string xuid, GameTitle game, CancellationToken token)
    {
        var target = GetSession(xuid, game, token);
        if (target.Session.Profile.Xuid != target.Xuid)
            throw new XboxServiceException("Backup and replacement are available only for your signed-in Xbox account.");
        return target with { Management = true };
    }

    public async Task<SaveBackup> BackupAllAsync(string xuid, GameTitle game, CancellationToken token)
    {
        var target = OwnTarget(xuid, game, token);
        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var snapshots = await ReadSnapshotsAsync(target, game, null, token).ConfigureAwait(false);
            var backup = await BackupSnapshotsAsync(target, game, snapshots, token).ConfigureAwait(false);
            // A newly created or removed container would make this whole-title backup incomplete.
            var latest = await GetMetadataAsync(target, game, token).ConfigureAwait(false);
            if (!latest.Select(x => x.Path).ToHashSet(StringComparer.Ordinal).SetEquals(snapshots.Select(x => x.Metadata.Path)))
                throw new XboxServiceException($"The container list changed during backup. Repeat Backup All. Backup kept: {backup.ManifestPath}");
            return backup;
        }
        finally { _writeGate.Release(); }
    }

    public async Task<SaveManagementResult> ReplaceSelectedAsync(string xuid, GameTitle game, CloudSaveFile file,
        string sourcePath, Func<string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var target = OwnTarget(xuid, game, token);
        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        string? staging = null;
        try
        {
            var snapshots = await ReadSnapshotsAsync(target, game, [file.ContainerId], token).ConfigureAwait(false);
            var snapshot = snapshots.Single();
            var originalAtom = RequireCurrentFile(snapshot, file);
            var current = await GetAtomMetadataAsync(target, game, originalAtom, token).ConfigureAwait(false);
            if (file.ETag is not null && current.ETag != file.ETag) throw Changed();
            CheckWritableSnapshots(snapshots);
            staging = CreateStaging();
            var staged = await StageLocalAsync(file.ContainerId, file.Id, sourcePath, Path.Combine(staging, "import.data"), token).ConfigureAwait(false);
            var backup = await BackupSnapshotsAsync(target, game, snapshots, token).ConfigureAwait(false);
            var plan = new ManagementPlan(snapshots, [staged], backup);
            return await ConfirmAndApplyAsync(target, game, plan, confirm,
                $"Replace {file.Name} in {snapshot.Metadata.DisplayName ?? snapshot.Metadata.Path}\n" +
                $"Local file: {Path.GetFileName(sourcePath)} ({staged.Size:N0} bytes)\nSHA-256: {staged.Hash}", token).ConfigureAwait(false);
        }
        finally { DeleteStaging(staging); _writeGate.Release(); }
    }

    public async Task<SaveManagementResult> RestoreBackupAsync(string xuid, GameTitle game, string manifestPath,
        Func<string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var target = OwnTarget(xuid, game, token);
        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        string? staging = null;
        try
        {
            var input = await SaveBackupStore.ReadAsync(manifestPath, token).ConfigureAwait(false);
            if (input.Xuid != target.Xuid || input.TitleId != game.TitleId ||
                !string.Equals(input.Scid, game.ServiceConfigurationId, StringComparison.OrdinalIgnoreCase))
                throw new XboxServiceException("This backup belongs to a different Xbox account or game.");
            var snapshots = await ReadSnapshotsAsync(target, game, input.Entries.Select(e => e.ContainerId).Distinct().ToArray(), token).ConfigureAwait(false);
            CheckWritableSnapshots(snapshots);
            // Do not create containers, delete new files, or guess at renamed files.
            foreach (var snapshot in snapshots)
                if (!snapshot.Atoms.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(input.Entries
                    .Where(e => e.ContainerId == snapshot.Metadata.Path).Select(e => e.Name)))
                    throw new XboxServiceException("The backup's file names no longer match the cloud container. Restore was stopped without writing.");
            staging = CreateStaging();
            var staged = new List<StagedFile>();
            foreach (var entry in input.Entries)
            {
                var path = SaveBackupStore.PayloadPath(staging, entry.Index);
                if (entry.Size > int.MaxValue) throw new XboxServiceException("Files larger than 2 GB cannot be uploaded.");
                await SaveBackupStore.CopyVerifiedAsync(SaveBackupStore.PayloadPath(Path.GetDirectoryName(input.ManifestPath)!, entry.Index),
                    path, entry.Size, entry.Sha256, token).ConfigureAwait(false);
                staged.Add(new(entry.ContainerId, entry.Name, path, entry.Size, entry.Sha256.ToUpperInvariant()));
            }
            var backup = await BackupSnapshotsAsync(target, game, snapshots, token).ConfigureAwait(false);
            return await ConfirmAndApplyAsync(target, game, new(snapshots, staged, backup), confirm,
                $"Restore {staged.Count} file(s) in {snapshots.Count} existing container(s) from {input.CreatedUtc.ToLocalTime():g}.", token).ConfigureAwait(false);
        }
        finally { DeleteStaging(staging); _writeGate.Release(); }
    }

    private async Task<IReadOnlyList<ContainerSnapshot>> ReadSnapshotsAsync(CloudTarget target, GameTitle game,
        IReadOnlyCollection<string>? ids, CancellationToken token)
    {
        var metadata = await GetMetadataAsync(target, game, token).ConfigureAwait(false);
        var selected = metadata.Where(m => ids is null || ids.Contains(m.Path)).ToArray();
        if (selected.Length == 0 || (ids is not null && selected.Length != ids.Count)) throw Changed();
        var snapshots = new List<ContainerSnapshot>();
        foreach (var item in selected)
            snapshots.Add(await GetSnapshotAsync(target, game, item, token).ConfigureAwait(false));
        return snapshots;
    }

    private async Task<SaveBackup> BackupSnapshotsAsync(CloudTarget target, GameTitle game,
        IReadOnlyList<ContainerSnapshot> snapshots, CancellationToken token)
    {
        var directory = SaveBackupStore.NewDirectory();
        Directory.CreateDirectory(directory);
        var entries = new List<SaveBackupEntry>();
        try
        {
            foreach (var snapshot in snapshots)
            {
                foreach (var pair in snapshot.Atoms)
                {
                    var metadata = await GetAtomMetadataAsync(target, game, pair.Value, token).ConfigureAwait(false);
                    var path = SaveBackupStore.PayloadPath(directory, entries.Count);
                    byte[] digest;
                    long length;
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        digest = await CopyAtomAsync(target, game, pair.Value, output, metadata.ETag, null, token).ConfigureAwait(false);
                        await output.FlushAsync(token).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                        length = output.Length;
                    }
                    if (metadata.Size >= 0 && length != metadata.Size) throw Changed();
                    await using var read = File.OpenRead(path);
                    var hash = await SaveBackupStore.HashAsync(read, token).ConfigureAwait(false);
                    if (hash != Convert.ToHexString(digest)) throw new IOException("Backup failed its disk SHA-256 verification.");
                    entries.Add(new(snapshot.Metadata.Path, snapshot.Metadata.DisplayName ?? snapshot.Metadata.Path,
                        snapshot.Metadata.ETag, pair.Key, pair.Value, metadata.ETag, length, hash, entries.Count));
                }
            }
            if (entries.Count == 0) throw new XboxServiceException("No files were found to back up.");
            await CheckSnapshotsAndBytesAsync(target, game, snapshots, entries, token).ConfigureAwait(false);
            return await SaveBackupStore.PublishAsync(directory, new(SaveBackupStore.FormatVersion, target.Xuid,
                game.TitleId, game.ServiceConfigurationId!, DateTimeOffset.UtcNow, entries), token).ConfigureAwait(false);
        }
        catch
        {
            // Do not leave an incomplete directory looking like a restorable backup.
            DeleteStaging(directory);
            throw;
        }
    }

    private async Task CheckSnapshotsAndBytesAsync(CloudTarget target, GameTitle game, IReadOnlyList<ContainerSnapshot> snapshots,
        IReadOnlyList<SaveBackupEntry> entries, CancellationToken token)
    {
        foreach (var snapshot in snapshots)
        {
            RequireUnchangedSnapshot(snapshot, await GetSnapshotAsync(target, game, snapshot.Metadata.Path, token).ConfigureAwait(false));
            foreach (var entry in entries.Where(e => e.ContainerId == snapshot.Metadata.Path))
            {
                var hash = await CopyAtomAsync(target, game, entry.AtomReference, Stream.Null, entry.AtomETag, null, token).ConfigureAwait(false);
                if (Convert.ToHexString(hash) != entry.Sha256) throw Changed();
            }
            RequireUnchangedSnapshot(snapshot, await GetSnapshotAsync(target, game, snapshot.Metadata.Path, token).ConfigureAwait(false));
        }
    }

    private static void CheckWritableSnapshots(IReadOnlyList<ContainerSnapshot> snapshots)
    {
        foreach (var snapshot in snapshots)
        {
            if (!snapshot.Metadata.Path.EndsWith(",savedGame", StringComparison.OrdinalIgnoreCase) ||
                !EntityTagHeaderValue.TryParse(snapshot.Metadata.ETag, out var tag) || tag.IsWeak || tag.Tag == "*")
                throw new XboxServiceException("This container has no strong savedGame version tag. It can be downloaded but cannot be safely replaced.");
            foreach (var atom in snapshot.Atoms.Values)
                if (atom.Contains(',') && !atom.EndsWith(",binary", StringComparison.OrdinalIgnoreCase))
                    throw new XboxServiceException("An unsupported atom type was found; no replacement is safe.");
        }
    }

    private async Task<SaveManagementResult> ConfirmAndApplyAsync(CloudTarget target, GameTitle game, ManagementPlan plan,
        Func<string, CancellationToken, Task<bool>> confirm, string description, CancellationToken token)
    {
        var summary = $"{game.Name}\nXbox account: {target.Session.Profile.Gamertag}\n{description}\n\n" +
            $"Verified original backup: {plan.Backup.ManifestPath}\n\n" +
            "Replacement uses the Xbox app for Windows. It must be installed and signed into the same account as XBsync. " +
            "Preview only unless you explicitly confirm. Xbox cloud writes are experimental and may be refused by the service. " +
            "Close the game on every device. A restore covering several containers is not atomic across containers.";
        if (!await confirm(summary, token).ConfigureAwait(false))
        {
            DiagnosticLog.Write("write.preview.cancel");
            return new(false, plan.Backup.ManifestPath, plan.Files.Count);
        }
        DiagnosticLog.Write("write.preview.confirmed");
        if (plan.Files.Any(f => f.Size > XboxAppWriteSession.MaximumPayloadBytes) ||
            plan.Backup.Entries.Any(e => e.Size > XboxAppWriteSession.MaximumPayloadBytes))
            throw new XboxServiceException($"Native Xbox replacement currently supports files up to 64 MiB. No cloud write was sent. Original backup: {plan.Backup.ManifestPath}");
        token.ThrowIfCancellationRequested();
        // Native credentials are requested only after the user confirms. The broker
        // is scoped to this exact account/game and disposed after this operation.
        try
        {
            await using var native = await _writeSessionFactory.OpenAsync(target.Xuid, game, token).ConfigureAwait(false);
            if (native.Xuid != target.Xuid || !string.Equals(native.Scid, game.ServiceConfigurationId, StringComparison.OrdinalIgnoreCase))
                throw new XboxServiceException("The Xbox app is connected to a different account or game. No write was sent.");
            target = target with { WriteSession = native };
            await ApplyPlanAsync(target, game, plan, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is XboxServiceException && !ex.Message.Contains(plan.Backup.ManifestPath, StringComparison.Ordinal))
        { throw new XboxServiceException(ex.Message + $" Original backup: {plan.Backup.ManifestPath}",
            ((XboxServiceException)ex).IsPermissionDenied, ((XboxServiceException)ex).StatusCode); }
        return new(true, plan.Backup.ManifestPath, plan.Files.Count);
    }

    private async Task ApplyPlanAsync(CloudTarget target, GameTitle game, ManagementPlan plan, CancellationToken token)
    {
        // Never break another client's lock. If this session lacks write access, the
        // lock request is rejected and the operation stops; no fallback credentials.
        var lockId = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        bool lockAttempted = false, locked = false, commitAttempted = false;
        Exception? failure = null;
        try
        {
            CheckSession(target.Session, token);
            DiagnosticLog.Write("native.preflight");
            await CheckSnapshotsAndBytesAsync(target, game, plan.Snapshots, plan.Backup.Entries, token).ConfigureAwait(false);
            lockAttempted = true;
            using (var response = await ManagementRequestAsync(target, game, HttpMethod.Put,
                "lock?friendlyName=XBsync", null, null, lockId, token, acquire: true).ConfigureAwait(false)) { }
            locked = true;
            DiagnosticLog.Write("write.lock.acquired");
            target = target with { LockId = lockId };
            await CheckSnapshotsAndBytesAsync(target, game, plan.Snapshots, plan.Backup.Entries, token).ConfigureAwait(false);
            var uploaded = new Dictionary<(string, string), string>();
            // Stage every replacement in a fresh atom. Never overwrite a referenced atom.
            foreach (var file in plan.Files)
            {
                var atom = Guid.NewGuid().ToString("D");
                await UploadNewAtomAsync(target, game, lockId, atom, file, token).ConfigureAwait(false);
                uploaded.Add((file.ContainerId, file.Name), atom);
            }
            foreach (var snapshot in plan.Snapshots)
            {
                var latest = await GetSnapshotAsync(target, game, snapshot.Metadata.Path, token).ConfigureAwait(false);
                RequireUnchangedSnapshot(snapshot, latest);
                var expected = new Dictionary<string, string>(snapshot.Atoms, StringComparer.Ordinal);
                foreach (var name in snapshot.Atoms.Keys)
                    if (uploaded.TryGetValue((snapshot.Metadata.Path, name), out var atom)) expected[name] = atom + ",binary";
                var body = JsonSerializer.Serialize(new { atoms = expected.Select(p => new { name = p.Key, atom = AtomId(p.Value) }).ToArray() });
                var baseName = snapshot.Metadata.Path[..^",savedGame".Length];
                var suffix = "savedgames/" + Uri.EscapeDataString(baseName) + "?clientFileTime=" +
                    Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)) +
                    "&displayName=" + Uri.EscapeDataString(snapshot.Metadata.DisplayName ?? baseName);
                commitAttempted = true;
                using (var response = await ManagementRequestAsync(target, game, HttpMethod.Put, suffix, body,
                    snapshot.Metadata.ETag, lockId, token).ConfigureAwait(false)) { }
                var after = await GetSnapshotAsync(target, game, snapshot.Metadata.Path, token).ConfigureAwait(false);
                if (expected.Count != after.Atoms.Count || expected.Any(p => !after.Atoms.TryGetValue(p.Key, out var value) ||
                    AtomId(p.Value) != AtomId(value)))
                    throw new XboxServiceException("The committed container's file mappings did not match the plan.");
                foreach (var pair in after.Atoms)
                {
                    var wanted = plan.Files.FirstOrDefault(f => f.ContainerId == snapshot.Metadata.Path && f.Name == pair.Key)?.Hash ??
                        plan.Backup.Entries.Single(e => e.ContainerId == snapshot.Metadata.Path && e.Name == pair.Key).Sha256;
                    var actual = Convert.ToHexString(await CopyAtomAsync(target, game, pair.Value, Stream.Null, null, null, token).ConfigureAwait(false));
                    if (actual != wanted) throw new XboxServiceException("Readback SHA-256 mismatch. The cloud update could not be verified.");
                }
                RequireUnchangedSnapshot(after, await GetSnapshotAsync(target, game, snapshot.Metadata.Path, token).ConfigureAwait(false));
                DiagnosticLog.Write("write.container.verified");
            }
        }
        catch (Exception ex) { DiagnosticLog.Write("write.failed", ex, ex is XboxServiceException service && service.StatusCode is { } status ? (int)status : null); failure = ex; }
        finally
        {
            // A timed-out lock request may have reached Xbox. Release only the exact
            // ID generated for this operation; never take over another client's lock.
            var uncertainLock = lockAttempted && !locked && failure is not null &&
                (failure as XboxServiceException)?.StatusCode is null;
            if (locked || uncertainLock)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    try
                    {
                        using var response = await ManagementRequestAsync(target, game, HttpMethod.Delete,
                            "lock?newSavesUploaded=" + (commitAttempted ? "true" : "false"), null, null, lockId, cleanup.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is XboxServiceException service && service.StatusCode is null)
                    {
                        // A broken pipe cannot be reused. One fresh native connection
                        // may release our own known lock; no upload/commit is retried.
                        await using var recovery = await _writeSessionFactory.OpenAsync(target.Xuid, game, cleanup.Token).ConfigureAwait(false);
                        if (recovery.Xuid != target.Xuid || !string.Equals(recovery.Scid, game.ServiceConfigurationId, StringComparison.OrdinalIgnoreCase)) throw;
                        using var response = await ManagementRequestAsync(target with { WriteSession = recovery }, game, HttpMethod.Delete,
                            "lock?newSavesUploaded=" + (commitAttempted ? "true" : "false"), null, null, lockId, cleanup.Token).ConfigureAwait(false);
                    }
                    DiagnosticLog.Write("write.lock.released");
                }
                catch (Exception ex) { DiagnosticLog.Write("write.lock.cleanup.failed", ex); failure = new XboxServiceException((failure?.Message ?? "Cloud update completed") +
                    " The Xbox lock could not be released; wait for the service lock to expire before retrying."); }
            }
        }
        if (failure is not null)
            throw new XboxServiceException((failure is OperationCanceledException ? "Operation cancelled." :
                failure is XboxServiceException ? failure.Message : "The cloud update could not complete.") +
                (commitAttempted ? " A container update may have reached Xbox. Refresh and inspect before retrying." :
                 locked ? " No container update was requested; staged atoms may remain unreferenced." :
                 lockAttempted ? " No upload was started. If lock cleanup failed, wait for the service lock to expire." : " No cloud write was started.") +
                $" Original backup: {plan.Backup.ManifestPath}",
                failure is XboxServiceException denied && denied.IsPermissionDenied,
                (failure as XboxServiceException)?.StatusCode);
    }

    private async Task<HttpResponseMessage> ManagementRequestAsync(CloudTarget target, GameTitle game, HttpMethod method,
        string suffix, string? body, string? etag, string lockId, CancellationToken token, bool acquire = false)
    {
        if (target.Xuid != target.Session.Profile.Xuid) throw new XboxServiceException("Account mismatch.");
        using var request = CreateRequest(target, game, suffix, method, body, etag);
        if (target.LockId is null) request.Headers.Add("x-xbl-lock-ext", lockId);
        if (acquire) request.Headers.Add("x-xbl-lock-ver", "1");
        return await SendAsync(request, target.Session, token).ConfigureAwait(false);
    }

    private async Task UploadNewAtomAsync(CloudTarget target, GameTitle game, string lockId, string atom, StagedFile file, CancellationToken token)
    {
        await using var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (source.Length != file.Size || await SaveBackupStore.HashAsync(source, token).ConfigureAwait(false) != file.Hash)
            throw new XboxServiceException("The staged local file changed before upload.");
        source.Position = 0;
        using var response = await ManagementRequestAsync(target, game, HttpMethod.Post, "atoms/" + atom,
            JsonSerializer.Serialize(new { size = file.Size }), null, lockId, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is > MaximumJsonBytes) throw InvalidResponse();
        // The response is small JSON; use the existing bounded HTTP content read.
        await response.Content.LoadIntoBufferAsync(MaximumJsonBytes, token).ConfigureAwait(false);
        using var allocation = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var uri = ValidateUploadUri(RequireString(allocation.RootElement, "blobUri"));
        var ids = new List<string>();
        var buffer = new byte[BlockSize];
        long remaining = file.Size;
        do
        {
            CheckSession(target.Session, token);
            var count = (int)Math.Min(buffer.Length, remaining);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, ids.Count);
            var blockId = Convert.ToBase64String(bytes);
            var url = new Uri(uri.AbsoluteUri + "&comp=block&blockid=" + Uri.EscapeDataString(blockId));
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(buffer, 0, count) };
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var uploaded = await _uploadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!uploaded.IsSuccessStatusCode) throw new XboxServiceException($"Xbox upload block refused (HTTP {(int)uploaded.StatusCode}).");
            ids.Add(blockId);
            remaining -= count;
        } while (remaining > 0);
        using (var commit = await ManagementRequestAsync(target, game, HttpMethod.Post, "atoms/" + atom + "?commit=true",
            JsonSerializer.Serialize(new { blockIds = ids, size = file.Size }), null, lockId, token).ConfigureAwait(false)) { }
        var actual = Convert.ToHexString(await CopyAtomAsync(target, game, atom + ",binary", Stream.Null, null, null, token).ConfigureAwait(false));
        if (actual != file.Hash) throw new XboxServiceException("Staged atom failed SHA-256 readback; no container update was requested.");
    }

    private static string CreateStaging()
    {
        var path = Path.Combine(Path.GetTempPath(), "XBsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static void DeleteStaging(string? path)
    {
        if (path is null) return;
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static async Task<StagedFile> StageLocalAsync(string container, string name, string input, string output, CancellationToken token)
    {
        await using (var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
        await using (var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        {
            if (source.Length > int.MaxValue) throw new XboxServiceException("Files larger than 2 GB cannot be uploaded.");
            await source.CopyToAsync(destination, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false);
        }
        await using var check = File.OpenRead(output);
        if (check.Length > int.MaxValue) throw new XboxServiceException("Files larger than 2 GB cannot be uploaded.");
        return new(container, name, output, check.Length, await SaveBackupStore.HashAsync(check, token).ConfigureAwait(false));
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using XBsync.Models;

namespace XBsync.Services;

internal static class SaveBackupStore
{
    internal const int FormatVersion = 1;
    internal const string ManifestName = "backup.json";
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XBsync", "Backups");
    internal static string PayloadPath(string directory, int index) => Path.Combine(directory, $"{index:D8}.data");
    internal static string NewDirectory() => Path.Combine(Root, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
    internal static async Task<string> HashAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));

    internal static async Task<SaveBackup> ReadAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("Backup manifest is too large.");
        var backup = await JsonSerializer.DeserializeAsync<SaveBackup>(stream, cancellationToken: token).ConfigureAwait(false);
        if (backup is null || backup.Version != FormatVersion || backup.Entries is null ||
            backup.Entries.Count == 0 || backup.Entries.Count > 100000)
            throw new InvalidDataException("Unsupported or empty backup manifest.");
        var keys = new HashSet<(string, string)>();
        var indices = new HashSet<int>();
        foreach (var entry in backup.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.ContainerId) || string.IsNullOrWhiteSpace(entry.Name) ||
                entry.Size < 0 || entry.Index < 0 || entry.Index >= backup.Entries.Count ||
                entry.Sha256 is null || entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit) ||
                !keys.Add((entry.ContainerId, entry.Name)) || !indices.Add(entry.Index))
                throw new InvalidDataException("Backup manifest contains invalid or duplicate entries.");
        }
        return backup with { ManifestPath = Path.GetFullPath(path) };
    }

    internal static async Task CopyVerifiedAsync(string input, string output, long size, string hash, CancellationToken token)
    {
        await using (var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
        await using (var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        {
            if (source.Length != size) throw new InvalidDataException("Backup payload size does not match its manifest.");
            await source.CopyToAsync(destination, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false);
        }
        await using var check = File.OpenRead(output);
        if (check.Length != size || !string.Equals(await HashAsync(check, token).ConfigureAwait(false), hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup payload SHA-256 does not match its manifest.");
    }

    internal static async Task<SaveBackup> PublishAsync(string directory, SaveBackup backup, CancellationToken token)
    {
        var temporary = Path.Combine(directory, ManifestName + ".partial");
        var path = Path.Combine(directory, ManifestName);
        await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        {
            await JsonSerializer.SerializeAsync(stream, backup, new JsonSerializerOptions { WriteIndented = true }, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        token.ThrowIfCancellationRequested();
        File.Move(temporary, path);
        return backup with { ManifestPath = path };
    }
}

namespace XBsync.Models;

// A backup is a directory containing a manifest and numbered, unmodified payload files.
public sealed record SaveBackupEntry(string ContainerId, string ContainerName, string? ContainerETag,
    string Name, string AtomReference, string? AtomETag, long Size, string Sha256, int Index);
public sealed record SaveBackup(int Version, string Xuid, string TitleId, string Scid,
    DateTimeOffset CreatedUtc, IReadOnlyList<SaveBackupEntry> Entries)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string ManifestPath { get; init; } = "";
}
public sealed record SaveManagementResult(bool Applied, string BackupPath, int FileCount);

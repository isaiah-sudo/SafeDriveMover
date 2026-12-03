namespace SafeDriveMover.Core.Models;

public sealed class MoveRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
    public ItemKind ItemKind { get; init; }
    public LinkKind LinkKind { get; init; }
    public long SizeBytes { get; init; }
    public DateTime MovedAtUtc { get; init; } = DateTime.UtcNow;
    public string? OriginalAclSddl { get; init; }
    public string? PendingBackupPath { get; set; }
    public HealthStatus LastHealthStatus { get; set; } = HealthStatus.Healthy;
    public string LastHealthDetail { get; set; } = "Verified";

    public bool HasPendingBackup => !string.IsNullOrWhiteSpace(PendingBackupPath);
    public string SizeFormatted => ScanItem.FormatBytes(SizeBytes);
    public string MovedAtLocalFormatted => MovedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

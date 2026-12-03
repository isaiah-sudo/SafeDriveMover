namespace SafeDriveMover.Core.Models;

public sealed class MoveTransaction
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public TransactionState State { get; set; } = TransactionState.Pending;
    public TransactionDirection Direction { get; init; } = TransactionDirection.MoveOffC;
    public ItemKind ItemKind { get; init; }
    public string Name { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
    public string? BackupPath { get; set; }
    public string? StagingPath { get; set; }
    public long SizeBytes { get; init; }
    public List<string> StoppedServices { get; init; } = [];
    public List<string> ClosedProcessExes { get; init; } = [];
    public string? OriginalAclSddl { get; init; }
    public string? ErrorMessage { get; set; }
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class MoveOptions
{
    public string TargetDriveRoot { get; init; } = string.Empty;
    public string TargetBaseFolderName { get; init; } = "SafeDriveMover";
    public bool VerifySha256 { get; init; } = true;
    public bool AutoCloseLockingApps { get; init; } = true;
    public bool ForceCloseUnresponsiveApps { get; init; } = false;
    public bool AutoManageServices { get; init; } = true;
    public bool AutoRelaunchClosedApps { get; init; } = true;
    public bool DelayDeleteBackup { get; init; } = false;

    /// <summary>
    /// Internal test-only flag allowing same-volume temp-to-temp testing without touching other drives.
    /// Never exposed in UI.
    /// </summary>
    public bool AllowSameVolumeForTesting { get; init; } = false;
    public string? ExplicitTargetPathForTesting { get; init; } = null;
}

public sealed class MoveProgress
{
    public string ItemName { get; init; } = string.Empty;
    public string Stage { get; init; } = string.Empty;
    public double OverallPercent { get; init; }
    public double StagePercent { get; init; }
    public string CurrentFile { get; init; } = string.Empty;
    public long BytesProcessed { get; init; }
    public long TotalBytes { get; init; }
    public int FilesProcessed { get; init; }
    public int TotalFiles { get; init; }
    public double SpeedBytesPerSecond { get; init; }
    public string Message { get; init; } = string.Empty;
}

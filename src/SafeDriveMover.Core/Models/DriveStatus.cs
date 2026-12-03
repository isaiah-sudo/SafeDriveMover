namespace SafeDriveMover.Core.Models;

public sealed class DriveStatus
{
    public string DriveLetter { get; init; } = string.Empty;
    public string VolumeLabel { get; init; } = string.Empty;
    public string FileSystem { get; init; } = string.Empty;
    public DriveType DriveType { get; init; }
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedPercent => TotalBytes > 0 ? (double)UsedBytes / TotalBytes * 100.0 : 0;
    public bool IsValidTarget { get; init; }
    public string? InvalidReason { get; init; }

    public string DisplayName => string.IsNullOrWhiteSpace(VolumeLabel)
        ? $"{DriveLetter.TrimEnd('\\')} ({ScanItem.FormatBytes(FreeBytes)} free)"
        : $"{DriveLetter.TrimEnd('\\')} [{VolumeLabel}] ({ScanItem.FormatBytes(FreeBytes)} free)";
}

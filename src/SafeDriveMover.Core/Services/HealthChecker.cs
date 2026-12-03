using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;

namespace SafeDriveMover.Core.Services;

public sealed class HealthChecker
{
    private readonly TransactionStore _store;

    public HealthChecker(TransactionStore store)
    {
        _store = store;
    }

    public List<MoveRecord> CheckAll()
    {
        var items = _store.LoadMovedItems();
        foreach (var item in items)
        {
            CheckOne(item);
        }
        _store.SaveMovedItems(items);
        return items;
    }

    public HealthStatus CheckOne(MoveRecord record)
    {
        bool isDir = record.LinkKind == LinkKind.DirectoryJunction;
        string expectedTarget = ReparsePointHelper.NormalizeTargetPath(record.TargetPath);

        string? targetRoot = Path.GetPathRoot(expectedTarget);
        if (!string.IsNullOrEmpty(targetRoot))
        {
            try
            {
                var di = new DriveInfo(targetRoot);
                if (!di.IsReady)
                {
                    record.LastHealthStatus = HealthStatus.TargetDriveUnmounted;
                    record.LastHealthDetail = $"Target drive {targetRoot} is not mounted or ready.";
                    return record.LastHealthStatus;
                }
            }
            catch
            {
                record.LastHealthStatus = HealthStatus.TargetDriveUnmounted;
                record.LastHealthDetail = $"Target drive {targetRoot} is unavailable.";
                return record.LastHealthStatus;
            }
        }

        bool targetExists = isDir ? Directory.Exists(expectedTarget) : File.Exists(expectedTarget);
        if (!targetExists)
        {
            record.LastHealthStatus = HealthStatus.TargetMissing;
            record.LastHealthDetail = $"Target missing at {expectedTarget}.";
            return record.LastHealthStatus;
        }

        bool sourceExists = isDir ? Directory.Exists(record.SourcePath) : File.Exists(record.SourcePath);
        if (!sourceExists)
        {
            record.LastHealthStatus = HealthStatus.LinkMissing;
            record.LastHealthDetail = "NTFS link on C: is missing (target intact — click Auto-Repair Link).";
            return record.LastHealthStatus;
        }

        if (!ReparsePointHelper.IsReparsePoint(record.SourcePath))
        {
            record.LastHealthStatus = HealthStatus.NotALink;
            record.LastHealthDetail = "Path on C: was replaced by a real folder/file (not a link).";
            return record.LastHealthStatus;
        }

        string? actualTarget = ReparsePointHelper.GetReparseTarget(record.SourcePath);
        if (string.IsNullOrEmpty(actualTarget) || !actualTarget.Equals(expectedTarget, StringComparison.OrdinalIgnoreCase))
        {
            record.LastHealthStatus = HealthStatus.Error;
            record.LastHealthDetail = $"Link points to '{actualTarget}' instead of '{expectedTarget}'.";
            return record.LastHealthStatus;
        }

        record.LastHealthStatus = HealthStatus.Healthy;
        record.LastHealthDetail = record.HasPendingBackup
            ? "Healthy (Verify-First backup still on C:)"
            : "Healthy";
        return HealthStatus.Healthy;
    }

    public bool AutoRepair(MoveRecord record)
    {
        CheckOne(record);
        if (record.LastHealthStatus == HealthStatus.Healthy)
            return true;

        if (record.LastHealthStatus != HealthStatus.LinkMissing)
            return false;

        bool isDir = record.LinkKind == LinkKind.DirectoryJunction;
        string? parent = Path.GetDirectoryName(record.SourcePath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (isDir)
            ReparsePointHelper.CreateJunction(record.SourcePath, record.TargetPath);
        else
            ReparsePointHelper.CreateFileSymlink(record.SourcePath, record.TargetPath);

        if (!string.IsNullOrEmpty(record.OriginalAclSddl))
            AclHelper.TryApplyDaclSddl(record.SourcePath, record.OriginalAclSddl);

        CheckOne(record);
        _store.UpsertMovedItem(record);
        _store.Log($"Auto-repaired NTFS link for '{record.Name}': {record.LastHealthStatus}");
        return record.LastHealthStatus == HealthStatus.Healthy;
    }
}

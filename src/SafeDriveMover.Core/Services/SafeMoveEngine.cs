using System.Buffers;
using System.Diagnostics;
using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;

namespace SafeDriveMover.Core.Services;

public sealed class SafeMoveEngine
{
    private const long SafetyBufferBytes = 512L * 1024 * 1024; // 512 MB

    private readonly TransactionStore _store;
    private readonly SafetyAnalyzer _analyzer = new();

    public SafeMoveEngine(TransactionStore store)
    {
        _store = store;
    }

    public async Task<MoveRecord> MoveAsync(
        ScanItem item,
        MoveOptions options,
        IProgress<MoveProgress>? progress,
        CancellationToken ct)
    {
        string sourcePath = ReparsePointHelper.NormalizeTargetPath(item.Path);
        bool isDir = item.IsDirectory;

        Report(progress, item.Name, "Pre-Flight", 2, 0, "Running pre-flight safety & space checks...");
        _store.Log($"Starting move: '{sourcePath}' -> drive {options.TargetDriveRoot}");

        // 1. Re-verify safety
        var fresh = _analyzer.AnalyzePath(sourcePath, item.ItemKind);
        if (fresh.SafetyLevel == SafetyLevel.Blocked)
            throw new InvalidOperationException($"Move blocked by safety rules: {fresh.SafetySummary}");

        // 2. Validate target drive & build target path
        string targetPath = BuildAndValidateTargetPath(sourcePath, fresh.SizeBytes, options);
        string? targetDirParent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDirParent))
            Directory.CreateDirectory(targetDirParent);

        if (!options.AllowSameVolumeForTesting)
        {
            string targetRootFolder = Path.Combine(Path.GetPathRoot(targetPath)!, options.TargetBaseFolderName);
            AclHelper.EnsureTargetRootAccessible(targetRootFolder);
        }

        string? originalSddl = AclHelper.TryGetDaclSddl(sourcePath);

        var tx = new MoveTransaction
        {
            State = TransactionState.Pending,
            Direction = TransactionDirection.MoveOffC,
            ItemKind = fresh.ItemKind,
            Name = fresh.Name,
            SourcePath = sourcePath,
            TargetPath = targetPath,
            SizeBytes = fresh.SizeBytes,
            OriginalAclSddl = originalSddl
        };
        _store.UpsertTransaction(tx);

        var stoppedServices = new List<string>();
        var closedAppExes = new List<string>();

        try
        {
            // 3. Auto-fix: Stop related non-critical services & close locking user apps
            Report(progress, fresh.Name, "Auto-Fix Apps & Services", 5, 0, "Checking running apps and services...");

            if (fresh.RelatedServices.Count > 0)
            {
                if (fresh.RelatedServices.Any(s => s.IsCritical))
                    throw new InvalidOperationException("Cannot move: critical Windows service detected.");

                if (!options.AutoManageServices)
                    throw new InvalidOperationException("Folder has active Windows services and Auto-Manage Services is disabled.");

                foreach (var svc in fresh.RelatedServices.Where(s => s.IsRunning))
                {
                    ct.ThrowIfCancellationRequested();
                    _store.Log($"Stopping service '{svc.ServiceName}'...");
                    bool stopped = await ServiceControlHelper.StopServiceAsync(svc.ServiceName, TimeSpan.FromSeconds(20), ct);
                    if (!stopped)
                        throw new InvalidOperationException($"Could not stop service '{svc.DisplayName}' ({svc.ServiceName}).");
                    stoppedServices.Add(svc.ServiceName);
                    tx.StoppedServices.Add(svc.ServiceName);
                    _store.UpsertTransaction(tx);
                }
            }

            if (fresh.LockingProcesses.Count > 0)
            {
                if (fresh.LockingProcesses.Any(p => p.IsCriticalSystemProcess))
                    throw new InvalidOperationException("Cannot move: locked by a critical Windows process.");

                if (!options.AutoCloseLockingApps)
                {
                    var names = string.Join(", ", fresh.LockingProcesses.Select(p => p.ProcessName).Distinct());
                    throw new InvalidOperationException($"Folder is currently locked by: {names}");
                }

                _store.Log($"Closing locking apps for '{fresh.Name}'...");
                var closed = await RestartManagerHelper.CloseProcessesSafelyAsync(
                    fresh.LockingProcesses, options.ForceCloseUnresponsiveApps, ct);
                closedAppExes.AddRange(closed);
                tx.ClosedProcessExes.AddRange(closed);
                _store.UpsertTransaction(tx);

                // Re-check if any non-critical locks remain
                var remaining = RestartManagerHelper.FindLockingProcesses(sourcePath, 100);
                if (remaining.Count > 0)
                {
                    var names = string.Join(", ", remaining.Select(p => p.ProcessName).Distinct());
                    throw new InvalidOperationException($"Could not release file locks held by: {names}. Please close them and retry.");
                }
            }

            // 4. Copy to target
            tx.State = TransactionState.Copying;
            _store.UpsertTransaction(tx);

            if (isDir)
            {
                await CopyDirectoryWithProgressAsync(sourcePath, targetPath, fresh.Name, fresh.SizeBytes, fresh.FileCount, progress, 10, 35, ct);
            }
            else
            {
                await CopySingleFileWithProgressAsync(sourcePath, targetPath, fresh.Name, fresh.SizeBytes, progress, 10, 35, ct);
            }

            // 5. Verify 100% integrity
            tx.State = TransactionState.Verifying;
            _store.UpsertTransaction(tx);
            Report(progress, fresh.Name, options.VerifySha256 ? "Verifying SHA-256" : "Verifying Files", 45, 0, "Verifying copied data integrity...");

            VerificationResult verifyResult = isDir
                ? await IntegrityVerifier.VerifyDirectoryAsync(sourcePath, targetPath, options.VerifySha256, fresh.Name, progress, ct)
                : await IntegrityVerifier.VerifyFileAsync(sourcePath, targetPath, options.VerifySha256, ct);

            if (!verifyResult.Success)
                throw new InvalidOperationException($"Integrity verification failed: {verifyResult.FailureReason}");

            _store.Log($"Verified {verifyResult.FilesChecked} file(s) ({ScanItem.FormatBytes(verifyResult.BytesChecked)}) for '{fresh.Name}'.");

            // 6. Atomic Swap & Self-Test
            string backupPath = $"{sourcePath}.__safemover_backup_{tx.Id[..8]}";
            tx.BackupPath = backupPath;
            tx.State = TransactionState.Swapping;
            _store.UpsertTransaction(tx);

            Report(progress, fresh.Name, "Atomic Swap & Link", 85, 50, "Swapping original to backup and creating NTFS link...");

            bool movedToBackup = false;
            bool linkCreated = false;
            try
            {
                if (isDir)
                {
                    Directory.Move(sourcePath, backupPath);
                    movedToBackup = true;
                    ReparsePointHelper.CreateJunction(sourcePath, targetPath);
                    linkCreated = true;
                }
                else
                {
                    File.Move(sourcePath, backupPath);
                    movedToBackup = true;
                    ReparsePointHelper.CreateFileSymlink(sourcePath, targetPath);
                    linkCreated = true;
                }

                if (!string.IsNullOrEmpty(originalSddl))
                    AclHelper.TryApplyDaclSddl(sourcePath, originalSddl);

                // Self-test link resolution & readability
                Report(progress, fresh.Name, "Self-Test", 92, 80, "Testing NTFS link resolution and file readability...");
                SelfTestLink(sourcePath, targetPath, isDir);
            }
            catch
            {
                // Instant rollback of swap
                try
                {
                    if (linkCreated)
                    {
                        if (isDir) ReparsePointHelper.DeleteJunctionSafe(sourcePath);
                        else ReparsePointHelper.DeleteFileSymlinkSafe(sourcePath);
                    }
                }
                catch { }

                try
                {
                    if (movedToBackup && !Directory.Exists(sourcePath) && !File.Exists(sourcePath))
                    {
                        if (isDir) Directory.Move(backupPath, sourcePath);
                        else File.Move(backupPath, sourcePath);
                    }
                }
                catch { }

                throw;
            }

            // 7. Restart services, persist MoveRecord, cleanup backup
            await RestartStoppedServicesAsync(stoppedServices, ct);

            var record = new MoveRecord
            {
                Id = tx.Id,
                Name = fresh.Name,
                SourcePath = sourcePath,
                TargetPath = targetPath,
                ItemKind = fresh.ItemKind,
                LinkKind = isDir ? LinkKind.DirectoryJunction : LinkKind.FileSymlink,
                SizeBytes = verifyResult.BytesChecked > 0 ? verifyResult.BytesChecked : fresh.SizeBytes,
                MovedAtUtc = DateTime.UtcNow,
                OriginalAclSddl = originalSddl,
                PendingBackupPath = options.DelayDeleteBackup ? backupPath : null,
                LastHealthStatus = HealthStatus.Healthy,
                LastHealthDetail = options.DelayDeleteBackup
                    ? "Active (Verify-First backup kept on C: until confirmed)"
                    : "Verified & Healthy"
            };
            _store.UpsertMovedItem(record);

            if (!options.DelayDeleteBackup)
            {
                tx.State = TransactionState.CleaningBackup;
                _store.UpsertTransaction(tx);
                Report(progress, fresh.Name, "Freeing C: Space", 96, 90, "Cleaning up verified C: backup...");

                if (isDir)
                    SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(backupPath);
                else if (File.Exists(backupPath))
                    File.Delete(backupPath);
            }

            tx.State = TransactionState.Completed;
            _store.UpsertTransaction(tx);
            _store.Log($"Move completed successfully: '{sourcePath}' <-> '{targetPath}'.");

            if (options.AutoRelaunchClosedApps && closedAppExes.Count > 0)
                RelaunchApplications(closedAppExes);

            Report(progress, fresh.Name, "Completed", 100, 100, "Move complete and verified.");
            return record;
        }
        catch (Exception ex)
        {
            _store.Log($"Move failed for '{sourcePath}': {ex.Message}. Rolling back...");

            // Clean up destination copy if swap never completed
            try
            {
                if (isDir && Directory.Exists(targetPath))
                    SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(targetPath);
                else if (!isDir && File.Exists(targetPath))
                    File.Delete(targetPath);
            }
            catch { }

            await RestartStoppedServicesAsync(stoppedServices, CancellationToken.None);

            tx.State = TransactionState.RolledBack;
            tx.ErrorMessage = ex.Message;
            _store.UpsertTransaction(tx);
            throw;
        }
    }

    public Task FinalizeDeferredBackupAsync(MoveRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.PendingBackupPath))
            return Task.CompletedTask;

        string backup = record.PendingBackupPath;
        if (Directory.Exists(backup))
            SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(backup);
        else if (File.Exists(backup))
            File.Delete(backup);

        record.PendingBackupPath = null;
        record.LastHealthDetail = "Verified & Healthy";
        _store.UpsertMovedItem(record);
        _store.Log($"Finalized deferred backup & freed C: space for '{record.Name}'.");
        return Task.CompletedTask;
    }

    public Task InstantUndoDeferredMoveAsync(MoveRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.PendingBackupPath))
            throw new InvalidOperationException("No deferred backup exists for this item; use Restore to C: instead.");

        string backup = record.PendingBackupPath;
        bool isDir = record.LinkKind == LinkKind.DirectoryJunction;

        if ((isDir && !Directory.Exists(backup)) || (!isDir && !File.Exists(backup)))
            throw new DirectoryNotFoundException($"Deferred backup no longer exists at: {backup}");

        if (isDir)
        {
            if (ReparsePointHelper.IsReparsePoint(record.SourcePath))
                ReparsePointHelper.DeleteJunctionSafe(record.SourcePath);
            Directory.Move(backup, record.SourcePath);
            if (Directory.Exists(record.TargetPath))
                SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(record.TargetPath);
        }
        else
        {
            if (ReparsePointHelper.IsReparsePoint(record.SourcePath))
                ReparsePointHelper.DeleteFileSymlinkSafe(record.SourcePath);
            File.Move(backup, record.SourcePath);
            if (File.Exists(record.TargetPath))
                File.Delete(record.TargetPath);
        }

        _store.RemoveMovedItem(record.Id);
        _store.Log($"Instant undo completed for '{record.Name}'.");
        return Task.CompletedTask;
    }

    public async Task RestoreAsync(
        MoveRecord record,
        MoveOptions options,
        IProgress<MoveProgress>? progress,
        CancellationToken ct)
    {
        if (record.HasPendingBackup)
        {
            await InstantUndoDeferredMoveAsync(record);
            return;
        }

        bool isDir = record.LinkKind == LinkKind.DirectoryJunction;
        string sourcePath = ReparsePointHelper.NormalizeTargetPath(record.SourcePath);
        string targetPath = ReparsePointHelper.NormalizeTargetPath(record.TargetPath);

        Report(progress, record.Name, "Pre-Flight", 5, 0, "Checking target and C: drive free space...");
        _store.Log($"Starting restore to C: for '{record.Name}': '{targetPath}' -> '{sourcePath}'");

        if (isDir && !Directory.Exists(targetPath))
            throw new DirectoryNotFoundException($"Target folder not found: {targetPath}");
        if (!isDir && !File.Exists(targetPath))
            throw new FileNotFoundException($"Target file not found: {targetPath}");

        long neededBytes = record.SizeBytes;
        int fileCount = 1;
        if (isDir)
        {
            var metrics = SafetyAnalyzer.ScanDirectoryMetrics(targetPath);
            neededBytes = metrics.SizeBytes;
            fileCount = metrics.FileCount;
        }

        string cRoot = Path.GetPathRoot(sourcePath)!;
        var cDrive = new DriveInfo(cRoot);
        if (cDrive.AvailableFreeSpace < neededBytes + SafetyBufferBytes)
        {
            throw new InvalidOperationException(
                $"Not enough free space on {cRoot}. Need {ScanItem.FormatBytes(neededBytes + SafetyBufferBytes)}, available {ScanItem.FormatBytes(cDrive.AvailableFreeSpace)}.");
        }

        var stoppedServices = new List<string>();
        var closedExes = new List<string>();
        string stagingPath = $"{sourcePath}.__safemover_restore_{Guid.NewGuid().ToString("N")[..8]}";

        var tx = new MoveTransaction
        {
            State = TransactionState.Copying,
            Direction = TransactionDirection.RestoreToC,
            ItemKind = record.ItemKind,
            Name = record.Name,
            SourcePath = sourcePath,
            TargetPath = targetPath,
            StagingPath = stagingPath,
            SizeBytes = neededBytes,
            OriginalAclSddl = record.OriginalAclSddl
        };
        _store.UpsertTransaction(tx);

        try
        {
            // Stop services & close locking apps using SourcePath
            if (isDir && options.AutoManageServices)
            {
                var svcs = ServiceControlHelper.FindServicesUnderPath(sourcePath);
                foreach (var svc in svcs.Where(s => s.IsRunning && !s.IsCritical))
                {
                    if (await ServiceControlHelper.StopServiceAsync(svc.ServiceName, TimeSpan.FromSeconds(20), ct))
                    {
                        stoppedServices.Add(svc.ServiceName);
                        tx.StoppedServices.Add(svc.ServiceName);
                    }
                }
            }

            if (options.AutoCloseLockingApps)
            {
                var procs = RestartManagerHelper.FindLockingProcesses(sourcePath, 100);
                var closed = await RestartManagerHelper.CloseProcessesSafelyAsync(procs, options.ForceCloseUnresponsiveApps, ct);
                closedExes.AddRange(closed);
            }

            // Copy Target -> Staging on C:
            if (isDir)
                await CopyDirectoryWithProgressAsync(targetPath, stagingPath, record.Name, neededBytes, fileCount, progress, 10, 40, ct);
            else
                await CopySingleFileWithProgressAsync(targetPath, stagingPath, record.Name, neededBytes, progress, 10, 40, ct);

            // Verify Staging
            tx.State = TransactionState.Verifying;
            _store.UpsertTransaction(tx);
            Report(progress, record.Name, "Verifying SHA-256", 55, 0, "Verifying restored files...");

            var vr = isDir
                ? await IntegrityVerifier.VerifyDirectoryAsync(targetPath, stagingPath, options.VerifySha256, record.Name, progress, ct)
                : await IntegrityVerifier.VerifyFileAsync(targetPath, stagingPath, options.VerifySha256, ct);

            if (!vr.Success)
                throw new InvalidOperationException($"Restore verification failed: {vr.FailureReason}");

            // Swap: remove link, rename staging -> sourcePath
            tx.State = TransactionState.Swapping;
            _store.UpsertTransaction(tx);
            Report(progress, record.Name, "Restoring Link", 88, 70, "Replacing NTFS link with restored real folder...");

            bool linkRemoved = false;
            try
            {
                if (ReparsePointHelper.IsReparsePoint(sourcePath))
                {
                    if (isDir) ReparsePointHelper.DeleteJunctionSafe(sourcePath);
                    else ReparsePointHelper.DeleteFileSymlinkSafe(sourcePath);
                    linkRemoved = true;
                }

                if (isDir) Directory.Move(stagingPath, sourcePath);
                else File.Move(stagingPath, sourcePath);

                if (!string.IsNullOrEmpty(record.OriginalAclSddl))
                    AclHelper.TryApplyDaclSddl(sourcePath, record.OriginalAclSddl);
            }
            catch
            {
                // Recreate link if we removed it before rename succeeded
                if (linkRemoved && !Directory.Exists(sourcePath) && !File.Exists(sourcePath))
                {
                    try
                    {
                        if (isDir) ReparsePointHelper.CreateJunction(sourcePath, targetPath);
                        else ReparsePointHelper.CreateFileSymlink(sourcePath, targetPath);
                    }
                    catch { }
                }
                throw;
            }

            await RestartStoppedServicesAsync(stoppedServices, ct);

            // Delete target copy on secondary drive
            tx.State = TransactionState.CleaningBackup;
            _store.UpsertTransaction(tx);
            Report(progress, record.Name, "Cleaning Target", 95, 90, "Cleaning up copy on secondary drive...");

            if (isDir) SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(targetPath);
            else if (File.Exists(targetPath)) File.Delete(targetPath);

            _store.RemoveMovedItem(record.Id);
            tx.State = TransactionState.Completed;
            _store.UpsertTransaction(tx);
            _store.Log($"Restore completed successfully for '{record.Name}'.");

            if (options.AutoRelaunchClosedApps && closedExes.Count > 0)
                RelaunchApplications(closedExes);

            Report(progress, record.Name, "Completed", 100, 100, "Restored to C: and verified.");
        }
        catch (Exception ex)
        {
            _store.Log($"Restore failed for '{record.Name}': {ex.Message}");
            try
            {
                if (isDir && Directory.Exists(stagingPath))
                    SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(stagingPath);
                else if (!isDir && File.Exists(stagingPath))
                    File.Delete(stagingPath);
            }
            catch { }

            await RestartStoppedServicesAsync(stoppedServices, CancellationToken.None);
            tx.State = TransactionState.RolledBack;
            tx.ErrorMessage = ex.Message;
            _store.UpsertTransaction(tx);
            throw;
        }
    }

    public List<MoveTransaction> GetIncompleteTransactions()
    {
        return _store.LoadJournal()
            .Where(t => t.State is TransactionState.Copying or TransactionState.Verifying
                or TransactionState.Swapping or TransactionState.CleaningBackup)
            .ToList();
    }

    public async Task<int> RecoverIncompleteTransactionsAsync(CancellationToken ct = default)
    {
        var incomplete = GetIncompleteTransactions();
        int recovered = 0;

        foreach (var tx in incomplete)
        {
            ct.ThrowIfCancellationRequested();
            bool isDir = tx.ItemKind != ItemKind.LargeFile;
            _store.Log($"Recovering incomplete transaction {tx.Id} (State={tx.State}, Dir={tx.Direction}, Name={tx.Name})");

            try
            {
                if (tx.Direction == TransactionDirection.MoveOffC)
                {
                    if (tx.State is TransactionState.Copying or TransactionState.Verifying)
                    {
                        if (isDir && Directory.Exists(tx.TargetPath))
                            SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(tx.TargetPath);
                        else if (!isDir && File.Exists(tx.TargetPath))
                            File.Delete(tx.TargetPath);

                        tx.State = TransactionState.RolledBack;
                        tx.ErrorMessage = "Recovered after interruption during copy/verify; C: original untouched.";
                    }
                    else if (tx.State == TransactionState.Swapping)
                    {
                        bool sourceIsValidLink = ReparsePointHelper.IsReparsePoint(tx.SourcePath) &&
                            string.Equals(ReparsePointHelper.GetReparseTarget(tx.SourcePath),
                                ReparsePointHelper.NormalizeTargetPath(tx.TargetPath), StringComparison.OrdinalIgnoreCase);

                        if (sourceIsValidLink && ((isDir && Directory.Exists(tx.TargetPath)) || (!isDir && File.Exists(tx.TargetPath))))
                        {
                            if (!string.IsNullOrEmpty(tx.BackupPath))
                            {
                                if (isDir && Directory.Exists(tx.BackupPath))
                                    SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(tx.BackupPath);
                                else if (!isDir && File.Exists(tx.BackupPath))
                                    File.Delete(tx.BackupPath);
                            }

                            _store.UpsertMovedItem(new MoveRecord
                            {
                                Id = tx.Id,
                                Name = tx.Name,
                                SourcePath = tx.SourcePath,
                                TargetPath = tx.TargetPath,
                                ItemKind = tx.ItemKind,
                                LinkKind = isDir ? LinkKind.DirectoryJunction : LinkKind.FileSymlink,
                                SizeBytes = tx.SizeBytes,
                                OriginalAclSddl = tx.OriginalAclSddl,
                                LastHealthStatus = HealthStatus.Healthy,
                                LastHealthDetail = "Recovered after swap"
                            });
                            tx.State = TransactionState.Completed;
                        }
                        else if (!string.IsNullOrEmpty(tx.BackupPath) &&
                                 ((isDir && Directory.Exists(tx.BackupPath)) || (!isDir && File.Exists(tx.BackupPath))))
                        {
                            if (ReparsePointHelper.IsReparsePoint(tx.SourcePath))
                            {
                                if (isDir) ReparsePointHelper.DeleteJunctionSafe(tx.SourcePath);
                                else ReparsePointHelper.DeleteFileSymlinkSafe(tx.SourcePath);
                            }
                            if (!Directory.Exists(tx.SourcePath) && !File.Exists(tx.SourcePath))
                            {
                                if (isDir) Directory.Move(tx.BackupPath, tx.SourcePath);
                                else File.Move(tx.BackupPath, tx.SourcePath);
                            }
                            if (isDir && Directory.Exists(tx.TargetPath))
                                SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(tx.TargetPath);
                            else if (!isDir && File.Exists(tx.TargetPath))
                                File.Delete(tx.TargetPath);

                            tx.State = TransactionState.RolledBack;
                            tx.ErrorMessage = "Recovered by restoring C: backup after swap interruption.";
                        }
                    }
                    else if (tx.State == TransactionState.CleaningBackup)
                    {
                        if (!string.IsNullOrEmpty(tx.BackupPath))
                        {
                            if (isDir && Directory.Exists(tx.BackupPath))
                                SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(tx.BackupPath);
                            else if (!isDir && File.Exists(tx.BackupPath))
                                File.Delete(tx.BackupPath);
                        }
                        tx.State = TransactionState.Completed;
                    }
                }
                else // RestoreToC
                {
                    if (!string.IsNullOrEmpty(tx.StagingPath))
                    {
                        if (isDir && Directory.Exists(tx.StagingPath))
                            SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(tx.StagingPath);
                        else if (!isDir && File.Exists(tx.StagingPath))
                            File.Delete(tx.StagingPath);
                    }
                    tx.State = TransactionState.RolledBack;
                    tx.ErrorMessage = "Cleaned up interrupted restore staging files.";
                }

                await RestartStoppedServicesAsync(tx.StoppedServices, ct);
                _store.UpsertTransaction(tx);
                recovered++;
            }
            catch (Exception ex)
            {
                _store.Log($"Recovery failed for transaction {tx.Id}: {ex.Message}");
            }
        }

        return recovered;
    }

    private string BuildAndValidateTargetPath(string sourcePath, long requiredBytes, MoveOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ExplicitTargetPathForTesting) && options.AllowSameVolumeForTesting)
        {
            return ReparsePointHelper.NormalizeTargetPath(options.ExplicitTargetPathForTesting);
        }

        if (string.IsNullOrWhiteSpace(options.TargetDriveRoot))
            throw new InvalidOperationException("No target drive selected.");

        string targetRoot = Path.GetPathRoot(options.TargetDriveRoot)!;
        string sourceRoot = Path.GetPathRoot(sourcePath)!;

        if (!options.AllowSameVolumeForTesting && targetRoot.Equals(sourceRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Target drive must be different from source drive.");

        var di = new DriveInfo(targetRoot);
        if (!di.IsReady)
            throw new InvalidOperationException($"Target drive {targetRoot} is not ready.");
        if (di.DriveType != DriveType.Fixed)
            throw new InvalidOperationException($"Target drive {targetRoot} must be a fixed local drive.");
        if (!di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Target drive {targetRoot} must be formatted as NTFS.");
        if (di.AvailableFreeSpace < requiredBytes + SafetyBufferBytes)
        {
            throw new InvalidOperationException(
                $"Insufficient free space on {targetRoot}. Need {ScanItem.FormatBytes(requiredBytes + SafetyBufferBytes)}, available {ScanItem.FormatBytes(di.AvailableFreeSpace)}.");
        }

        string relativeFromSourceRoot = sourcePath[sourceRoot.Length..].TrimStart('\\');
        string candidate = Path.Combine(targetRoot, options.TargetBaseFolderName, relativeFromSourceRoot);
        if (Directory.Exists(candidate) || File.Exists(candidate))
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            candidate = $"{candidate}_{stamp}";
        }

        return ReparsePointHelper.NormalizeTargetPath(candidate);
    }

    private static void SelfTestLink(string sourcePath, string targetPath, bool isDir)
    {
        if (!ReparsePointHelper.IsReparsePoint(sourcePath))
            throw new InvalidOperationException($"Self-test failed: '{sourcePath}' is not a reparse point.");

        string? resolved = ReparsePointHelper.GetReparseTarget(sourcePath);
        string expected = ReparsePointHelper.NormalizeTargetPath(targetPath);
        if (string.IsNullOrEmpty(resolved) || !resolved.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Self-test failed: link points to '{resolved}' instead of '{expected}'.");

        if (isDir)
        {
            if (!Directory.Exists(sourcePath))
                throw new InvalidOperationException($"Self-test failed: junction directory not accessible at '{sourcePath}'.");

            int sampled = 0;
            Span<byte> b = stackalloc byte[1];
            foreach (var file in Directory.EnumerateFiles(sourcePath, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length > 0)
                {
                    _ = fs.Read(b);
                }
                sampled++;
                if (sampled >= 5) break;
            }
        }
        else
        {
            if (!File.Exists(sourcePath))
                throw new InvalidOperationException($"Self-test failed: file symlink not accessible at '{sourcePath}'.");
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > 0)
            {
                Span<byte> b = stackalloc byte[1];
                _ = fs.Read(b);
            }
        }
    }

    private static async Task CopyDirectoryWithProgressAsync(
        string sourceDir,
        string targetDir,
        string itemName,
        long totalBytes,
        int totalFiles,
        IProgress<MoveProgress>? progress,
        double baseOverallPct,
        double weightOverallPct,
        CancellationToken ct)
    {
        Directory.CreateDirectory(targetDir);
        AclHelper.TryCopyDacl(sourceDir, targetDir);

        long copiedBytes = 0;
        int copiedFiles = 0;
        var sw = Stopwatch.StartNew();

        var stack = new Stack<(string Src, string Dst)>();
        stack.Push((sourceDir, targetDir));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (curSrc, curDst) = stack.Pop();
            Directory.CreateDirectory(curDst);

            var srcInfo = new DirectoryInfo(curSrc);
            foreach (var sub in srcInfo.EnumerateDirectories())
            {
                ct.ThrowIfCancellationRequested();
                string dstSub = Path.Combine(curDst, sub.Name);

                if (ReparsePointHelper.IsReparsePoint(sub.FullName))
                {
                    string? innerTarget = ReparsePointHelper.GetReparseTarget(sub.FullName);
                    if (!string.IsNullOrEmpty(innerTarget) && Directory.Exists(innerTarget))
                        ReparsePointHelper.CreateJunction(dstSub, innerTarget);
                    continue;
                }

                Directory.CreateDirectory(dstSub);
                AclHelper.TryCopyDacl(sub.FullName, dstSub);
                try
                {
                    Directory.SetCreationTimeUtc(dstSub, sub.CreationTimeUtc);
                    Directory.SetLastWriteTimeUtc(dstSub, sub.LastWriteTimeUtc);
                }
                catch { }
                stack.Push((sub.FullName, dstSub));
            }

            foreach (var fi in srcInfo.EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                string dstFile = Path.Combine(curDst, fi.Name);

                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    string? innerTarget = ReparsePointHelper.GetReparseTarget(fi.FullName);
                    if (!string.IsNullOrEmpty(innerTarget) && File.Exists(innerTarget))
                        ReparsePointHelper.CreateFileSymlink(dstFile, innerTarget);
                    continue;
                }

                await StreamCopyFileAsync(fi.FullName, dstFile, ct);
                AclHelper.TryCopyDacl(fi.FullName, dstFile);
                try
                {
                    File.SetCreationTimeUtc(dstFile, fi.CreationTimeUtc);
                    File.SetLastWriteTimeUtc(dstFile, fi.LastWriteTimeUtc);
                    File.SetAttributes(dstFile, fi.Attributes & ~FileAttributes.ReparsePoint);
                }
                catch { }

                copiedFiles++;
                copiedBytes += fi.Length;

                if (progress is not null && (copiedFiles % 8 == 0 || copiedFiles == totalFiles || fi.Length > 8 * 1024 * 1024))
                {
                    double stagePct = totalBytes > 0 ? Math.Min(100.0, (double)copiedBytes / totalBytes * 100.0) : 100.0;
                    double speed = sw.Elapsed.TotalSeconds > 0.1 ? copiedBytes / sw.Elapsed.TotalSeconds : 0;
                    progress.Report(new MoveProgress
                    {
                        ItemName = itemName,
                        Stage = "Copying Files",
                        StagePercent = stagePct,
                        OverallPercent = baseOverallPct + (stagePct / 100.0 * weightOverallPct),
                        CurrentFile = Path.GetRelativePath(sourceDir, fi.FullName),
                        BytesProcessed = copiedBytes,
                        TotalBytes = totalBytes,
                        FilesProcessed = copiedFiles,
                        TotalFiles = Math.Max(totalFiles, copiedFiles),
                        SpeedBytesPerSecond = speed,
                        Message = $"Copied {ScanItem.FormatBytes(copiedBytes)} / {ScanItem.FormatBytes(totalBytes)}"
                    });
                }
            }
        }
    }

    private static async Task CopySingleFileWithProgressAsync(
        string sourceFile,
        string targetFile,
        string itemName,
        long totalBytes,
        IProgress<MoveProgress>? progress,
        double baseOverallPct,
        double weightOverallPct,
        CancellationToken ct)
    {
        var fi = new FileInfo(sourceFile);
        const int bufferSize = 1024 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long copied = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            await using var src = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
            await using var dst = new FileStream(targetFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, bufferSize), ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;
                if (progress is not null)
                {
                    double stagePct = totalBytes > 0 ? Math.Min(100.0, (double)copied / totalBytes * 100.0) : 100.0;
                    double speed = sw.Elapsed.TotalSeconds > 0.1 ? copied / sw.Elapsed.TotalSeconds : 0;
                    progress.Report(new MoveProgress
                    {
                        ItemName = itemName,
                        Stage = "Copying File",
                        StagePercent = stagePct,
                        OverallPercent = baseOverallPct + (stagePct / 100.0 * weightOverallPct),
                        CurrentFile = fi.Name,
                        BytesProcessed = copied,
                        TotalBytes = totalBytes,
                        FilesProcessed = copied >= totalBytes ? 1 : 0,
                        TotalFiles = 1,
                        SpeedBytesPerSecond = speed,
                        Message = $"Copied {ScanItem.FormatBytes(copied)} / {ScanItem.FormatBytes(totalBytes)}"
                    });
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        AclHelper.TryCopyDacl(sourceFile, targetFile);
        try
        {
            File.SetCreationTimeUtc(targetFile, fi.CreationTimeUtc);
            File.SetLastWriteTimeUtc(targetFile, fi.LastWriteTimeUtc);
            File.SetAttributes(targetFile, fi.Attributes & ~FileAttributes.ReparsePoint);
        }
        catch { }
    }

    private static async Task StreamCopyFileAsync(string srcPath, string dstPath, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            await using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
            await using var dst = new FileStream(dstPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, bufferSize), ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task RestartStoppedServicesAsync(List<string> serviceNames, CancellationToken ct)
    {
        foreach (var svc in serviceNames)
        {
            try
            {
                _store.Log($"Restarting service '{svc}'...");
                await ServiceControlHelper.StartServiceAsync(svc, TimeSpan.FromSeconds(20), ct);
            }
            catch (Exception ex)
            {
                _store.Log($"Warning: could not restart service '{svc}': {ex.Message}");
            }
        }
    }

    private void RelaunchApplications(List<string> exePaths)
    {
        foreach (var exe in exePaths)
        {
            try
            {
                if (File.Exists(exe))
                {
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                    _store.Log($"Relaunched app: {exe}");
                }
            }
            catch (Exception ex)
            {
                _store.Log($"Warning: could not relaunch '{exe}': {ex.Message}");
            }
        }
    }

    private static void Report(IProgress<MoveProgress>? progress, string name, string stage, double overall, double stagePct, string msg)
    {
        progress?.Report(new MoveProgress
        {
            ItemName = name,
            Stage = stage,
            OverallPercent = overall,
            StagePercent = stagePct,
            Message = msg
        });
    }
}

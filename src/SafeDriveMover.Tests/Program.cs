using System.Security.Cryptography;
using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;
using SafeDriveMover.Core.Services;

namespace SafeDriveMover.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--smoke-scan", StringComparer.OrdinalIgnoreCase))
        {
            return await RunSmokeScanAsync();
        }

        string testRoot = Path.Combine(Path.GetTempPath(), "SafeDriveMoverTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(testRoot);
        Console.WriteLine($"SafeDriveMover Test Suite — Workspace: {testRoot}");
        Console.WriteLine(new string('=', 65));

        try
        {
            await RunTestAsync("1. NTFS Junction Lifecycle", () => TestJunctionLifecycle(testRoot));
            await RunTestAsync("2. SafetyAnalyzer Rules (Blocked/Caution/Safe)", () => TestSafetyAnalyzer(testRoot));
            await RunTestAsync("3. End-to-End SafeMove + SHA-256 + Health + 1-Click Restore", () => TestEndToEndMoveAndRestoreAsync(testRoot));
            await RunTestAsync("4. Verify-First Mode (Instant Undo & Confirm-Free)", () => TestVerifyFirstModeAsync(testRoot));
            await RunTestAsync("5. Locked-File Atomic Rollback", () => TestLockedFileRollbackAsync(testRoot));
            await RunTestAsync("6. Crash Recovery (Interrupted Swap & Copy)", () => TestCrashRecoveryAsync(testRoot));
            await RunTestAsync("7. HealthChecker Auto-Repair Missing Link", () => TestHealthAutoRepairAsync(testRoot));
        }
        finally
        {
            try
            {
                SafeFileSystem.DeleteDirectoryWithoutFollowingReparsePoints(testRoot);
            }
            catch { }
        }

        Console.WriteLine(new string('=', 65));
        Console.WriteLine($"Results: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task<int> RunSmokeScanAsync()
    {
        Console.WriteLine("Running read-only C: drive smoke scan...");
        var drives = DriveScanner.GetDrives(@"C:\");
        foreach (var d in drives)
        {
            Console.WriteLine($"  Drive {d.DriveLetter,-4} {d.FileSystem,-6} ValidTarget={d.IsValidTarget,-5} Free={ScanItem.FormatBytes(d.FreeBytes),10} {(d.InvalidReason ?? "")}");
        }

        var scanner = new DriveScanner();
        var items = await scanner.ScanDriveAsync(@"C:\", 250L * 1024 * 1024, null, CancellationToken.None);
        Console.WriteLine($"Found {items.Count} items >= 250 MB on C:");
        Console.WriteLine($"  Safe: {items.Count(i => i.SafetyLevel == SafetyLevel.Safe)}, Caution: {items.Count(i => i.SafetyLevel == SafetyLevel.Caution)}, Blocked: {items.Count(i => i.SafetyLevel == SafetyLevel.Blocked)}");
        foreach (var item in items.Take(10))
        {
            Console.WriteLine($"  [{item.SafetyLevel,-7}] {item.SizeFormatted,10} | {item.DisplayCategory,-12} | {item.Path}");
        }
        return 0;
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static Task RunTestAsync(string name, Action test)
        => RunTestAsync(name, () => { test(); return Task.CompletedTask; });

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void TestJunctionLifecycle(string root)
    {
        string target = Path.Combine(root, "JuncTarget");
        string link = Path.Combine(root, "JuncLink");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "hello.txt"), "SafeDriveMover-Data");

        ReparsePointHelper.CreateJunction(link, target);
        Assert(ReparsePointHelper.IsReparsePoint(link), "Link should be a reparse point.");
        string? resolved = ReparsePointHelper.GetReparseTarget(link);
        Assert(string.Equals(resolved, ReparsePointHelper.NormalizeTargetPath(target), StringComparison.OrdinalIgnoreCase),
            $"Resolved target '{resolved}' did not match '{target}'.");

        string content = File.ReadAllText(Path.Combine(link, "hello.txt"));
        Assert(content == "SafeDriveMover-Data", "Reading through junction failed.");

        ReparsePointHelper.DeleteJunctionSafe(link);
        Assert(!Directory.Exists(link), "Junction should be removed.");
        Assert(File.Exists(Path.Combine(target, "hello.txt")), "Target file must remain untouched after deleting junction!");
    }

    private static void TestSafetyAnalyzer(string root)
    {
        var analyzer = new SafetyAnalyzer();

        Assert(analyzer.AnalyzePath(@"C:\Windows").SafetyLevel == SafetyLevel.Blocked, "C:\\Windows must be Blocked");
        Assert(analyzer.AnalyzePath(@"C:\Program Files").SafetyLevel == SafetyLevel.Blocked, "C:\\Program Files container must be Blocked");
        Assert(analyzer.AnalyzePath(@"C:\Program Files\WindowsApps").SafetyLevel == SafetyLevel.Blocked, "WindowsApps must be Blocked");
        Assert(analyzer.AnalyzePath(@"C:\Program Files\Windows Defender").SafetyLevel == SafetyLevel.Blocked, "Windows Defender must be Blocked");
        Assert(analyzer.AnalyzePath(@"C:\Users").SafetyLevel == SafetyLevel.Blocked, "C:\\Users must be Blocked");
        Assert(analyzer.AnalyzePath(@"C:\ProgramData\Microsoft").SafetyLevel == SafetyLevel.Blocked, "ProgramData\\Microsoft must be Blocked");
        Assert(analyzer.AnalyzePath(AppContext.BaseDirectory).SafetyLevel == SafetyLevel.Blocked, "Own app dir must be Blocked");

        // Safe standalone folder
        string safeApp = Path.Combine(root, "MockSafeApp");
        Directory.CreateDirectory(safeApp);
        File.WriteAllBytes(Path.Combine(safeApp, "app.exe"), new byte[1024]);
        var safeRes = analyzer.AnalyzePath(safeApp, ItemKind.Program);
        Assert(safeRes.SafetyLevel == SafetyLevel.Safe, $"Expected Safe, got {safeRes.SafetyLevel}: {safeRes.SafetySummary}");

        // Caution folder with .sys driver
        string drvApp = Path.Combine(root, "MockDriverApp");
        Directory.CreateDirectory(drvApp);
        File.WriteAllBytes(Path.Combine(drvApp, "driver.sys"), new byte[512]);
        var drvRes = analyzer.AnalyzePath(drvApp, ItemKind.Program);
        Assert(drvRes.SafetyLevel == SafetyLevel.Caution, $"Expected Caution for .sys driver, got {drvRes.SafetyLevel}");

        // Blocked junction
        string jTarget = Path.Combine(root, "AlreadyTarget");
        string jLink = Path.Combine(root, "AlreadyLink");
        Directory.CreateDirectory(jTarget);
        ReparsePointHelper.CreateJunction(jLink, jTarget);
        var jRes = analyzer.AnalyzePath(jLink);
        Assert(jRes.SafetyLevel == SafetyLevel.Blocked && jRes.IsAlreadyMoved, "Existing junction must be Blocked & IsAlreadyMoved=true");
    }

    private static async Task TestEndToEndMoveAndRestoreAsync(string root)
    {
        string storeDir = Path.Combine(root, "StoreE2E");
        var store = new TransactionStore(storeDir);
        var engine = new SafeMoveEngine(store);
        var health = new HealthChecker(store);
        var analyzer = new SafetyAnalyzer();

        string src = Path.Combine(root, "MockGame");
        string dst = Path.Combine(root, "TargetDrive", "MockGame");
        string innerTarget = Path.Combine(root, "InnerTarget");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        Directory.CreateDirectory(innerTarget);
        File.WriteAllText(Path.Combine(innerTarget, "inner.txt"), "inner-content");

        byte[] payload = RandomNumberGenerator.GetBytes(256 * 1024);
        string binPath = Path.Combine(src, "sub", "data_üñîçødé.bin");
        await File.WriteAllBytesAsync(binPath, payload);
        File.SetAttributes(binPath, FileAttributes.ReadOnly);
        ReparsePointHelper.CreateJunction(Path.Combine(src, "linked_assets"), innerTarget);

        var scanItem = analyzer.AnalyzePath(src, ItemKind.Game);
        var opts = new MoveOptions
        {
            VerifySha256 = true,
            AllowSameVolumeForTesting = true,
            ExplicitTargetPathForTesting = dst
        };

        var record = await engine.MoveAsync(scanItem, opts, null, CancellationToken.None);
        Assert(ReparsePointHelper.IsReparsePoint(src), "Source must now be an NTFS Junction.");
        Assert(File.Exists(binPath), "File must be accessible through original path.");
        byte[] readBack = await File.ReadAllBytesAsync(binPath);
        Assert(readBack.AsSpan().SequenceEqual(payload), "Payload read through junction must match bit-for-bit.");
        Assert(health.CheckOne(record) == HealthStatus.Healthy, "HealthCheck must report Healthy.");

        // 1-Click Restore
        await engine.RestoreAsync(record, opts, null, CancellationToken.None);
        Assert(!ReparsePointHelper.IsReparsePoint(src), "Restored path must be a real directory, not a junction.");
        Assert(!Directory.Exists(dst), "Target copy must be cleaned up after restore.");
        byte[] restoredBytes = await File.ReadAllBytesAsync(binPath);
        Assert(restoredBytes.AsSpan().SequenceEqual(payload), "Restored bytes must match original bit-for-bit.");
        Assert(store.LoadMovedItems().Count == 0, "Moved items list should be empty after restore.");
    }

    private static async Task TestVerifyFirstModeAsync(string root)
    {
        var store = new TransactionStore(Path.Combine(root, "StoreVF"));
        var engine = new SafeMoveEngine(store);
        var analyzer = new SafetyAnalyzer();

        // Case A: Instant Undo
        string srcA = Path.Combine(root, "VF_Undo");
        string dstA = Path.Combine(root, "TargetVF", "VF_Undo");
        Directory.CreateDirectory(srcA);
        await File.WriteAllTextAsync(Path.Combine(srcA, "a.txt"), "alpha");

        var optsA = new MoveOptions
        {
            DelayDeleteBackup = true,
            AllowSameVolumeForTesting = true,
            ExplicitTargetPathForTesting = dstA
        };

        var recA = await engine.MoveAsync(analyzer.AnalyzePath(srcA, ItemKind.Program), optsA, null, CancellationToken.None);
        Assert(recA.HasPendingBackup && Directory.Exists(recA.PendingBackupPath!), "Verify-First backup must exist.");
        await engine.InstantUndoDeferredMoveAsync(recA);
        Assert(!ReparsePointHelper.IsReparsePoint(srcA) && File.ReadAllText(Path.Combine(srcA, "a.txt")) == "alpha",
            "Instant Undo must restore original folder.");
        Assert(!Directory.Exists(dstA), "Target must be removed after Instant Undo.");

        // Case B: Finalize Free Space
        string srcB = Path.Combine(root, "VF_Free");
        string dstB = Path.Combine(root, "TargetVF", "VF_Free");
        Directory.CreateDirectory(srcB);
        await File.WriteAllTextAsync(Path.Combine(srcB, "b.txt"), "beta");

        var optsB = new MoveOptions
        {
            DelayDeleteBackup = true,
            AllowSameVolumeForTesting = true,
            ExplicitTargetPathForTesting = dstB
        };
        var recB = await engine.MoveAsync(analyzer.AnalyzePath(srcB, ItemKind.Program), optsB, null, CancellationToken.None);
        string backupB = recB.PendingBackupPath!;
        await engine.FinalizeDeferredBackupAsync(recB);
        Assert(!Directory.Exists(backupB), "Backup must be deleted after FinalizeDeferredBackupAsync.");
        Assert(!recB.HasPendingBackup, "PendingBackupPath must be cleared.");
    }

    private static async Task TestLockedFileRollbackAsync(string root)
    {
        var store = new TransactionStore(Path.Combine(root, "StoreLock"));
        var engine = new SafeMoveEngine(store);
        var analyzer = new SafetyAnalyzer();

        string src = Path.Combine(root, "LockedApp");
        string dst = Path.Combine(root, "TargetLock", "LockedApp");
        Directory.CreateDirectory(src);
        string lockFile = Path.Combine(src, "locked.dat");
        await File.WriteAllTextAsync(lockFile, "locked-content");

        var scanItem = analyzer.AnalyzePath(src, ItemKind.Program);
        var opts = new MoveOptions
        {
            AutoCloseLockingApps = false,
            AllowSameVolumeForTesting = true,
            ExplicitTargetPathForTesting = dst
        };

        bool threw = false;
        using (var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                await engine.MoveAsync(scanItem, opts, null, CancellationToken.None);
            }
            catch
            {
                threw = true;
            }
        }

        Assert(threw, "Move must abort when a file is exclusively locked.");
        Assert(!ReparsePointHelper.IsReparsePoint(src) && File.Exists(lockFile), "Original folder must remain 100% intact.");
        Assert(!Directory.Exists(dst), "Partial target copy must be cleaned up on rollback.");
        var j = store.LoadJournal();
        Assert(j.Any(t => t.State == TransactionState.RolledBack), "Journal must record RolledBack.");
    }

    private static async Task TestCrashRecoveryAsync(string root)
    {
        var store = new TransactionStore(Path.Combine(root, "StoreCrash"));
        var engine = new SafeMoveEngine(store);

        string src = Path.Combine(root, "CrashApp");
        string backup = $"{src}.__safemover_backup_12345678";
        string dst = Path.Combine(root, "TargetCrash", "CrashApp");
        Directory.CreateDirectory(backup);
        Directory.CreateDirectory(dst);
        await File.WriteAllTextAsync(Path.Combine(backup, "important.cfg"), "keep-me");
        await File.WriteAllTextAsync(Path.Combine(dst, "important.cfg"), "partial");

        store.UpsertTransaction(new MoveTransaction
        {
            State = TransactionState.Swapping,
            Direction = TransactionDirection.MoveOffC,
            ItemKind = ItemKind.Program,
            Name = "CrashApp",
            SourcePath = src,
            TargetPath = dst,
            BackupPath = backup
        });

        int recovered = await engine.RecoverIncompleteTransactionsAsync();
        Assert(recovered == 1, "Expected 1 recovered transaction.");
        Assert(Directory.Exists(src) && !ReparsePointHelper.IsReparsePoint(src), "Original folder must be restored from backup.");
        Assert(File.ReadAllText(Path.Combine(src, "important.cfg")) == "keep-me", "Original file content must be intact.");
        Assert(!Directory.Exists(dst), "Target copy must be cleaned up after swap rollback.");
    }

    private static async Task TestHealthAutoRepairAsync(string root)
    {
        var store = new TransactionStore(Path.Combine(root, "StoreRepair"));
        var engine = new SafeMoveEngine(store);
        var health = new HealthChecker(store);
        var analyzer = new SafetyAnalyzer();

        string src = Path.Combine(root, "RepairApp");
        string dst = Path.Combine(root, "TargetRepair", "RepairApp");
        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(Path.Combine(src, "app.dat"), "ok");

        var opts = new MoveOptions
        {
            AllowSameVolumeForTesting = true,
            ExplicitTargetPathForTesting = dst
        };
        var record = await engine.MoveAsync(analyzer.AnalyzePath(src, ItemKind.Program), opts, null, CancellationToken.None);

        // Simulate missing junction
        ReparsePointHelper.DeleteJunctionSafe(src);
        Assert(health.CheckOne(record) == HealthStatus.LinkMissing, "HealthChecker must detect LinkMissing.");

        bool repaired = health.AutoRepair(record);
        Assert(repaired, "AutoRepair must succeed when target is intact.");
        Assert(health.CheckOne(record) == HealthStatus.Healthy, "Health must be Healthy after AutoRepair.");
        Assert(File.ReadAllText(Path.Combine(src, "app.dat")) == "ok", "Data must be readable again through repaired junction.");
    }
}

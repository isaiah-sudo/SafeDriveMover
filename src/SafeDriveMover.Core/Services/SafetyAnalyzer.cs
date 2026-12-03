using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;

namespace SafeDriveMover.Core.Services;

public sealed class SafetyAnalyzer
{
    private static readonly string[] HardBlockedExactOrDescendant =
    [
        @"C:\Windows",
        @"C:\Boot",
        @"C:\Recovery",
        @"C:\System Volume Information",
        @"C:\$Recycle.Bin",
        @"C:\PerfLogs",
        @"C:\Program Files\WindowsApps",
        @"C:\Program Files\Windows Defender",
        @"C:\Program Files\Windows Defender Advanced Threat Protection",
        @"C:\Program Files\Windows NT",
        @"C:\Program Files\Windows Mail",
        @"C:\Program Files\Windows Media Player",
        @"C:\Program Files\Windows Photo Viewer",
        @"C:\Program Files\Windows Security",
        @"C:\Program Files\Common Files\Microsoft Shared",
        @"C:\Program Files\Common Files\System",
        @"C:\Program Files (x86)\Windows Defender",
        @"C:\Program Files (x86)\Windows NT",
        @"C:\Program Files (x86)\Common Files\Microsoft Shared",
        @"C:\ProgramData\Microsoft",
        @"C:\ProgramData\Package Cache",
        @"C:\ProgramData\Packages"
    ];

    private static readonly string[] SecurityAndAntiCheatKeywords =
    [
        "Windows Defender", "CrowdStrike", "Bitdefender", "Kaspersky", "Malwarebytes",
        "Norton", "McAfee", "ESET", "Avast", "AVG", "Sophos", "SentinelOne",
        "Riot Vanguard", "EasyAntiCheat", "BattlEye", "FACEIT AC", "nProtect", "GameGuard"
    ];

    private static readonly string[] SystemFileNames =
    [
        "hiberfil.sys", "pagefile.sys", "swapfile.sys", "DumpStack.log.tmp",
        "NTUSER.DAT", "UsrClass.dat", "bootmgr", "BOOTNXT"
    ];

    private static readonly string[] CloudRootNames =
    [
        "OneDrive", "OneDrive - Personal", "Dropbox", "Google Drive", "iCloudDrive", "Box"
    ];

    private static readonly HashSet<string> VmDiskExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vhdx", ".vhd", ".vdi", ".vmdk", ".qcow2"
    };

    private static readonly HashSet<string> KnownSafeMediaOrDataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".iso", ".img", ".zip", ".7z", ".rar",
        ".tar", ".gz", ".gguf", ".safetensors", ".bin", ".onnx", ".pt", ".pth", ".ckpt",
        ".bak", ".wav", ".flac", ".psd", ".aep", ".prproj", ".blend"
    };

    public ScanItem AnalyzePath(
        string path,
        ItemKind? hintKind = null,
        long? precomputedSize = null,
        int? precomputedFileCount = null,
        bool? precomputedCloudPlaceholders = null,
        int? precomputedInternalReparseCount = null,
        bool? precomputedHasDrivers = null)
    {
        string fullPath = ReparsePointHelper.NormalizeTargetPath(path);
        bool existsAsDir = Directory.Exists(fullPath);
        bool existsAsFile = !existsAsDir && File.Exists(fullPath);
        string name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name)) name = fullPath;

        var reasons = new List<string>();
        var autoFixes = new List<string>();

        if (!existsAsDir && !existsAsFile)
        {
            reasons.Add("Path does not exist on disk.");
            return BuildResult(fullPath, name, hintKind ?? ItemKind.CustomFolder, "Unavailable", 0, 0,
                SafetyLevel.Blocked, "Path not found.", reasons, autoFixes, [], [], false, false, 0, false);
        }

        ItemKind kind = hintKind ?? InferItemKind(fullPath, existsAsFile);
        string category = FormatCategory(kind);

        // Check root / NTFS
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || fullPath.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            fullPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("Cannot move an entire drive root.");
            return BuildResult(fullPath, name, kind, category, 0, 0,
                SafetyLevel.Blocked, "Drive roots cannot be moved.", reasons, autoFixes, [], [], false, false, 0, false);
        }

        try
        {
            var di = new DriveInfo(root);
            if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add($"Source drive {root} uses {di.DriveFormat}, not NTFS.");
                return BuildResult(fullPath, name, kind, category, 0, 0,
                    SafetyLevel.Blocked, "Only NTFS source drives are supported.", reasons, autoFixes, [], [], false, false, 0, false);
            }
        }
        catch { }

        // Already a reparse point / junction / symlink
        if (ReparsePointHelper.IsReparsePoint(fullPath))
        {
            string? target = ReparsePointHelper.GetReparseTarget(fullPath);
            reasons.Add(target is not null
                ? $"Already relocated via NTFS link to: {target}"
                : "Already an NTFS junction or symbolic link.");
            return BuildResult(fullPath, name, kind, category, precomputedSize ?? 0, precomputedFileCount ?? 0,
                SafetyLevel.Blocked, "Already moved / linked.", reasons, autoFixes, [], [], true, false, 0, false);
        }

        // Own app / data directories
        string appDir = ReparsePointHelper.NormalizeTargetPath(AppContext.BaseDirectory);
        string progDataApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SafeDriveMover");
        if (IsSameOrDescendant(fullPath, appDir) || IsSameOrDescendant(fullPath, progDataApp))
        {
            reasons.Add("SafeDriveMover's own program or recovery metadata directory cannot be moved.");
            return BuildResult(fullPath, name, kind, category, precomputedSize ?? 0, precomputedFileCount ?? 0,
                SafetyLevel.Blocked, "Protected SafeDriveMover directory.", reasons, autoFixes, [], [], false, false, 0, false);
        }

        long sizeBytes = precomputedSize ?? 0;
        int fileCount = precomputedFileCount ?? (existsAsFile ? 1 : 0);
        bool hasCloud = precomputedCloudPlaceholders ?? false;
        int internalReparse = precomputedInternalReparseCount ?? 0;
        bool hasDrivers = precomputedHasDrivers ?? false;

        // Check hard blocked OS paths BEFORE scanning directory contents
        if (IsHardBlockedPath(fullPath))
        {
            reasons.Add("Critical Windows operating system or system-managed path.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, "Protected Windows system path — blocked for safety.", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
        }

        // System swap / hive files
        if (existsAsFile && SystemFileNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            reasons.Add("Windows system memory/registry file must remain on C:.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, "Critical Windows system file.", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
        }

        // Security / Anti-cheat
        foreach (var kw in SecurityAndAntiCheatKeywords)
        {
            if (fullPath.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add($"Contains security, antivirus, or kernel anti-cheat software ({kw}) that must stay on C:.");
                return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                    SafetyLevel.Blocked, $"Protected security / anti-cheat software ({kw}).", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var cloudName in CloudRootNames)
        {
            string cloudRoot = Path.Combine(userProfile, cloudName);
            if (IsSameOrDescendant(fullPath, cloudRoot))
            {
                reasons.Add($"Located inside cloud sync folder ({cloudName}). Moving synced cloud roots can cause duplicate uploads or sync conflicts.");
                return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                    SafetyLevel.Blocked, $"Inside {cloudName} sync root.", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
            }
        }

        // WSL / Docker virtual disks
        if (fullPath.Contains(@"\AppData\Local\Docker", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\AppData\Local\Packages\", StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("Windows Store / WSL / Docker container store is tightly managed by Windows.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, "Windows Store / WSL / Docker managed store.", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
        }

        // Compute stats if not precomputed
        if (precomputedSize is null)
        {
            if (existsAsFile)
            {
                var fi = new FileInfo(fullPath);
                sizeBytes = fi.Length;
                fileCount = 1;
                hasCloud = ReparsePointHelper.IsCloudPlaceholder(fi.Attributes);
                hasDrivers = fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                (sizeBytes, fileCount, hasCloud, internalReparse, hasDrivers) = ScanDirectoryMetrics(fullPath);
            }
        }

        // Cloud placeholders
        if (hasCloud)
        {
            reasons.Add("Contains cloud-only (OneDrive/Files On-Demand) placeholder files that are not stored locally.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, "Contains cloud-only placeholders — make files 'Always keep on this device' first.", reasons, autoFixes, [], [], false, hasCloud, internalReparse, hasDrivers);
        }

        // Inspect locking processes and related Windows services
        var lockingProcs = RestartManagerHelper.FindLockingProcesses(fullPath, maxFilesToProbe: 150);
        var relatedServices = existsAsDir ? ServiceControlHelper.FindServicesUnderPath(fullPath) : [];

        if (lockingProcs.Any(p => p.IsCriticalSystemProcess))
        {
            var crit = string.Join(", ", lockingProcs.Where(p => p.IsCriticalSystemProcess).Select(p => p.ProcessName));
            reasons.Add($"Locked by critical Windows system process ({crit}) which cannot be closed.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, $"Locked by critical OS process ({crit}).", reasons, autoFixes, lockingProcs, relatedServices, false, hasCloud, internalReparse, hasDrivers);
        }

        if (relatedServices.Any(s => s.IsCritical))
        {
            var critSvc = string.Join(", ", relatedServices.Where(s => s.IsCritical).Select(s => s.ServiceName));
            reasons.Add($"Hosts a boot/kernel/critical Windows service ({critSvc}) that must remain on C:.");
            return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
                SafetyLevel.Blocked, $"Critical Windows service ({critSvc}).", reasons, autoFixes, lockingProcs, relatedServices, false, hasCloud, internalReparse, hasDrivers);
        }

        // Caution checks (movable with auto-fix or minor caveats)
        bool isCaution = false;

        if (lockingProcs.Count > 0)
        {
            isCaution = true;
            var names = string.Join(", ", lockingProcs.Select(p => p.ProcessName).Distinct().Take(4));
            reasons.Add($"Currently in use by {lockingProcs.Count} running app(s): {names}.");
            autoFixes.Add($"Auto-Fix: Safely close & relaunch {lockingProcs.Count} running app(s) during swap");
        }

        if (relatedServices.Count > 0)
        {
            isCaution = true;
            var svcNames = string.Join(", ", relatedServices.Select(s => s.DisplayName).Take(3));
            reasons.Add($"Runs {relatedServices.Count} background service(s): {svcNames}.");
            autoFixes.Add($"Auto-Fix: Temporarily stop & restart {relatedServices.Count} service(s) automatically");
        }

        if (hasDrivers)
        {
            isCaution = true;
            reasons.Add("Contains kernel driver (.sys) files; works via junction in most cases, but early-boot drivers should stay on C:.");
        }

        if (internalReparse > 0)
        {
            isCaution = true;
            reasons.Add($"Contains {internalReparse} internal junction/symlink(s) which will be preserved during copy.");
            autoFixes.Add($"Auto-Fix: Recreate {internalReparse} internal link(s) cleanly at destination");
        }

        if (existsAsFile && VmDiskExtensions.Contains(Path.GetExtension(fullPath)))
        {
            isCaution = true;
            reasons.Add("Virtual machine disk image — safe to move via file symlink while VM is powered off.");
        }

        if (IsUserKnownFolderRoot(fullPath))
        {
            isCaution = true;
            reasons.Add("Windows Known Folder root. Safe to move via NTFS Junction, or move large subfolders inside it.");
        }
        else if (fullPath.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) &&
                 !fullPath.Contains(@"\AppData\Local\Programs\", StringComparison.OrdinalIgnoreCase) &&
                 !fullPath.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase) &&
                 kind != ItemKind.DevCache)
        {
            isCaution = true;
            reasons.Add("Located inside AppData. Moving works transparently via NTFS Junction when the app is closed.");
        }

        // Standard guaranteed auto-fixes
        autoFixes.Add(existsAsFile
            ? "Creates transparent NTFS File Symbolic Link at original path"
            : "Creates transparent NTFS Directory Junction so all shortcuts, registry & updaters keep working");
        autoFixes.Add("Verifies 100% of files with SHA-256 before freeing space on C:");

        SafetyLevel level = isCaution ? SafetyLevel.Caution : SafetyLevel.Safe;
        string summary;
        if (level == SafetyLevel.Safe)
        {
            summary = kind switch
            {
                ItemKind.Game => "Safe to move — standalone game folder; Steam/launchers & saves keep working seamlessly.",
                ItemKind.DevCache => "Safe to move — developer cache/SDK works transparently via NTFS Junction.",
                ItemKind.LargeFile => KnownSafeMediaOrDataExtensions.Contains(Path.GetExtension(fullPath))
                    ? "Safe to move — standalone large media/archive/model file."
                    : "Safe to move — standalone file linked transparently via NTFS Symlink.",
                _ => "Safe to move — no system locks, drivers, or cloud placeholders detected."
            };
            reasons.Insert(0, summary);
        }
        else
        {
            summary = reasons.FirstOrDefault() ?? "Movable with automatic safety handling.";
        }

        return BuildResult(fullPath, name, kind, category, sizeBytes, fileCount,
            level, summary, reasons, autoFixes, lockingProcs, relatedServices, false, hasCloud, internalReparse, hasDrivers);
    }

    public static (long SizeBytes, int FileCount, bool HasCloud, int InternalReparse, bool HasDrivers) ScanDirectoryMetrics(string rootPath)
    {
        long totalBytes = 0;
        int fileCount = 0;
        bool hasCloud = false;
        int internalReparse = 0;
        bool hasDrivers = false;

        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                var dirInfo = new DirectoryInfo(current);
                foreach (var fi in dirInfo.EnumerateFiles())
                {
                    fileCount++;
                    totalBytes += fi.Length;
                    if (!hasCloud && ReparsePointHelper.IsCloudPlaceholder(fi.Attributes))
                        hasCloud = true;
                    if (!hasDrivers && fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase))
                        hasDrivers = true;
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                        internalReparse++;
                }

                foreach (var sub in dirInfo.EnumerateDirectories())
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        internalReparse++;
                        // Never recurse into internal reparse points!
                        continue;
                    }
                    stack.Push(sub.FullName);
                }
            }
            catch
            {
                // Ignore inaccessible subfolders
            }
        }

        return (totalBytes, fileCount, hasCloud, internalReparse, hasDrivers);
    }

    private static bool IsHardBlockedPath(string fullPath)
    {
        foreach (var blocked in HardBlockedExactOrDescendant)
        {
            if (IsSameOrDescendant(fullPath, blocked))
                return true;
        }

        string userProfile = ReparsePointHelper.NormalizeTargetPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string localAppData = ReparsePointHelper.NormalizeTargetPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        string appData = ReparsePointHelper.NormalizeTargetPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

        if (IsSameOrDescendant(fullPath, Path.Combine(localAppData, "Microsoft", "Windows")) ||
            IsSameOrDescendant(fullPath, Path.Combine(localAppData, "Packages")))
            return true;

        // Exact container roots (children are allowed, container itself is blocked)
        string[] exactContainerRoots =
        [
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\ProgramData",
            @"C:\Users",
            userProfile,
            Path.Combine(userProfile, "AppData"),
            localAppData,
            appData,
            Path.Combine(userProfile, "AppData", "LocalLow"),
            Path.Combine(localAppData, "Programs")
        ];

        foreach (var container in exactContainerRoots)
        {
            if (fullPath.Equals(ReparsePointHelper.NormalizeTargetPath(container), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsUserKnownFolderRoot(string fullPath)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] known = ["Downloads", "Documents", "Pictures", "Videos", "Desktop", "Music"];
        return known.Any(k => fullPath.Equals(Path.Combine(userProfile, k), StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSameOrDescendant(string candidate, string parent)
    {
        string c = ReparsePointHelper.NormalizeTargetPath(candidate);
        string p = ReparsePointHelper.NormalizeTargetPath(parent);
        return c.Equals(p, StringComparison.OrdinalIgnoreCase) ||
               c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static ItemKind InferItemKind(string fullPath, bool isFile)
    {
        if (isFile) return ItemKind.LargeFile;
        if (fullPath.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Epic Games\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\GOG Galaxy\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\EA Games\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Origin Games\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Ubisoft Game Launcher\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Riot Games\", StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(@"C:\Games\", StringComparison.OrdinalIgnoreCase))
            return ItemKind.Game;

        if (fullPath.Contains(@"\.nuget", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\.gradle", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\.m2", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\.ollama", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\Android\Sdk", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\npm-cache", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\.cache", StringComparison.OrdinalIgnoreCase))
            return ItemKind.DevCache;

        if (fullPath.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(@"\AppData\Local\Programs\", StringComparison.OrdinalIgnoreCase))
            return ItemKind.Program;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (fullPath.StartsWith(userProfile + "\\", StringComparison.OrdinalIgnoreCase))
            return ItemKind.UserFolder;

        return ItemKind.CustomFolder;
    }

    private static string FormatCategory(ItemKind kind) => kind switch
    {
        ItemKind.Program => "Program",
        ItemKind.Game => "Game",
        ItemKind.DevCache => "Dev / AI Cache",
        ItemKind.UserFolder => "User Folder",
        ItemKind.LargeFile => "Large File",
        _ => "Folder"
    };

    private static ScanItem BuildResult(
        string fullPath, string name, ItemKind kind, string category,
        long sizeBytes, int fileCount, SafetyLevel level, string summary,
        List<string> reasons, List<string> autoFixes,
        List<ProcessLockInfo> locks, List<ServiceInfo> services,
        bool isAlreadyMoved, bool hasCloud, int internalReparse, bool hasDrivers) => new()
        {
            Path = fullPath,
            Name = name,
            ItemKind = kind,
            DisplayCategory = category,
            SizeBytes = sizeBytes,
            FileCount = fileCount,
            SafetyLevel = level,
            SafetySummary = summary,
            SafetyReasons = reasons,
            AutoFixActions = autoFixes,
            LockingProcesses = locks,
            RelatedServices = services,
            IsAlreadyMoved = isAlreadyMoved,
            HasCloudPlaceholders = hasCloud,
            InternalReparsePointCount = internalReparse,
            HasKernelDrivers = hasDrivers
        };
}

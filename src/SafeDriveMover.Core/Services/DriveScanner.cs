using System.Collections.Concurrent;
using Microsoft.Win32;
using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;

namespace SafeDriveMover.Core.Services;

public sealed class DriveScanner
{
    private readonly SafetyAnalyzer _analyzer = new();

    public static List<DriveStatus> GetDrives(string sourceDriveRoot = @"C:\")
    {
        var list = new List<DriveStatus>();
        string normSource = Path.GetPathRoot(sourceDriveRoot) ?? @"C:\";

        foreach (var di in DriveInfo.GetDrives())
        {
            try
            {
                if (!di.IsReady)
                {
                    list.Add(new DriveStatus
                    {
                        DriveLetter = di.Name,
                        DriveType = di.DriveType,
                        IsValidTarget = false,
                        InvalidReason = "Drive is not ready."
                    });
                    continue;
                }

                bool isSource = di.Name.Equals(normSource, StringComparison.OrdinalIgnoreCase);
                bool isFixed = di.DriveType == DriveType.Fixed;
                bool isNtfs = di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

                string? invalidReason = null;
                if (isSource) invalidReason = "Source drive (C:)";
                else if (!isFixed) invalidReason = $"Drive type is {di.DriveType} (must be Fixed local drive)";
                else if (!isNtfs) invalidReason = $"Formatted as {di.DriveFormat} (NTFS required for junctions & permissions)";

                list.Add(new DriveStatus
                {
                    DriveLetter = di.Name,
                    VolumeLabel = di.VolumeLabel,
                    FileSystem = di.DriveFormat,
                    DriveType = di.DriveType,
                    TotalBytes = di.TotalSize,
                    FreeBytes = di.AvailableFreeSpace,
                    IsValidTarget = invalidReason is null,
                    InvalidReason = invalidReason
                });
            }
            catch
            {
                // Skip unreadable drive
            }
        }

        return list;
    }

    public async Task<List<ScanItem>> ScanDriveAsync(
        string sourceDriveRoot,
        long minSizeBytes,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        string driveRoot = Path.GetPathRoot(sourceDriveRoot) ?? @"C:\";
        var candidates = new Dictionary<string, ItemKind>(StringComparer.OrdinalIgnoreCase);

        statusProgress?.Report("Discovering installed programs, games, caches, and large files...");

        await Task.Run(() =>
        {
            DiscoverRegistryPrograms(driveRoot, candidates);
            DiscoverProgramDirectories(driveRoot, candidates);
            DiscoverGameLibraries(driveRoot, candidates);
            DiscoverDevCaches(driveRoot, candidates);
            DiscoverUserFoldersAndLargeFiles(driveRoot, minSizeBytes, candidates);
            DiscoverCustomTopLevelFolders(driveRoot, candidates);
        }, ct);

        // Deduplicate nested paths (prefer parent folder if both parent and child are listed)
        var deduped = RemoveNestedDuplicates(candidates);
        statusProgress?.Report($"Measuring sizes & running safety analysis on {deduped.Count} candidate(s)...");

        var results = new ConcurrentBag<ScanItem>();
        int processed = 0;
        int total = deduped.Count;

        await Parallel.ForEachAsync(
            deduped,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2), CancellationToken = ct },
            (kvp, token) =>
            {
                token.ThrowIfCancellationRequested();
                string path = kvp.Key;
                ItemKind kind = kvp.Value;

                try
                {
                    if (File.Exists(path))
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length >= minSizeBytes)
                        {
                            var item = _analyzer.AnalyzePath(path, kind, fi.Length, 1,
                                ReparsePointHelper.IsCloudPlaceholder(fi.Attributes), 0,
                                fi.Extension.Equals(".sys", StringComparison.OrdinalIgnoreCase));
                            results.Add(item);
                        }
                    }
                    else if (Directory.Exists(path))
                    {
                        if (ReparsePointHelper.IsReparsePoint(path))
                        {
                            // Include already-moved items only if user might want to see status? No, keep scan focused on movable items
                            // unless we want to show them; skip to keep list clean.
                        }
                        else
                        {
                            var (size, count, hasCloud, internalReparse, hasDrivers) = SafetyAnalyzer.ScanDirectoryMetrics(path);
                            if (size >= minSizeBytes)
                            {
                                var item = _analyzer.AnalyzePath(path, kind, size, count, hasCloud, internalReparse, hasDrivers);
                                results.Add(item);
                            }
                        }
                    }
                }
                catch { }

                int done = Interlocked.Increment(ref processed);
                if (done % 10 == 0 || done == total)
                    statusProgress?.Report($"Analyzed {done}/{total} candidates...");

                return ValueTask.CompletedTask;
            });

        return results
            .OrderBy(i => i.SafetyLevel)
            .ThenByDescending(i => i.SizeBytes)
            .ToList();
    }

    private static void AddCandidate(Dictionary<string, ItemKind> map, string? path, ItemKind kind)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string norm = ReparsePointHelper.NormalizeTargetPath(path);
            if (!Directory.Exists(norm) && !File.Exists(norm)) return;
            map.TryAdd(norm, kind);
        }
        catch { }
    }

    private static void DiscoverRegistryPrograms(string driveRoot, Dictionary<string, ItemKind> map)
    {
        (RegistryKey Hive, string SubKey)[] keys =
        [
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        ];

        foreach (var (hive, subKeyPath) in keys)
        {
            try
            {
                using var baseKey = hive.OpenSubKey(subKeyPath);
                if (baseKey is null) continue;
                foreach (var subName in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = baseKey.OpenSubKey(subName);
                        string? loc = appKey?.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(loc)) continue;
                        loc = loc.Trim().Trim('"');
                        if (!loc.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Directory.Exists(loc))
                            AddCandidate(map, loc, ItemKind.Program);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void DiscoverProgramDirectories(string driveRoot, Dictionary<string, ItemKind> map)
    {
        string[] roots =
        [
            Path.Combine(driveRoot, "Program Files"),
            Path.Combine(driveRoot, "Program Files (x86)"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        ];

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                    AddCandidate(map, dir, ItemKind.Program);
            }
            catch { }
        }
    }

    private static void DiscoverGameLibraries(string driveRoot, Dictionary<string, ItemKind> map)
    {
        string[] steamCandidates =
        [
            Path.Combine(driveRoot, @"Program Files (x86)\Steam\steamapps\common"),
            Path.Combine(driveRoot, @"Program Files\Steam\steamapps\common"),
            Path.Combine(driveRoot, @"SteamLibrary\steamapps\common")
        ];

        foreach (var steamCommon in steamCandidates)
        {
            if (!Directory.Exists(steamCommon)) continue;
            try
            {
                foreach (var gameDir in Directory.EnumerateDirectories(steamCommon))
                    AddCandidate(map, gameDir, ItemKind.Game);
            }
            catch { }
        }

        string[] otherGameRoots =
        [
            Path.Combine(driveRoot, @"Program Files\Epic Games"),
            Path.Combine(driveRoot, @"Program Files (x86)\GOG Galaxy\Games"),
            Path.Combine(driveRoot, @"GOG Games"),
            Path.Combine(driveRoot, @"Program Files\EA Games"),
            Path.Combine(driveRoot, @"Program Files (x86)\Origin Games"),
            Path.Combine(driveRoot, @"Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games"),
            Path.Combine(driveRoot, @"Riot Games"),
            Path.Combine(driveRoot, @"Games")
        ];

        foreach (var root in otherGameRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var gameDir in Directory.EnumerateDirectories(root))
                    AddCandidate(map, gameDir, ItemKind.Game);
            }
            catch { }
        }
    }

    private static void DiscoverDevCaches(string driveRoot, Dictionary<string, ItemKind> map)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        string[] devPaths =
        [
            Path.Combine(localAppData, @"Android\Sdk"),
            Path.Combine(userProfile, @".gradle"),
            Path.Combine(userProfile, @".nuget\packages"),
            Path.Combine(userProfile, @".m2"),
            Path.Combine(userProfile, @".cargo"),
            Path.Combine(userProfile, @".ollama"),
            Path.Combine(userProfile, @".cache"),
            Path.Combine(localAppData, "pip"),
            Path.Combine(appData, "npm-cache"),
            Path.Combine(localAppData, "huggingface")
        ];

        foreach (var p in devPaths)
        {
            if (p.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(p))
                AddCandidate(map, p, ItemKind.DevCache);
        }
    }

    private static void DiscoverUserFoldersAndLargeFiles(string driveRoot, long minSizeBytes, Dictionary<string, ItemKind> map)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!userProfile.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase))
            return;

        string[] userRoots = ["Downloads", "Videos", "Documents", "Desktop", "Pictures", "Music"];
        foreach (var name in userRoots)
        {
            string folder = Path.Combine(userProfile, name);
            if (!Directory.Exists(folder) || ReparsePointHelper.IsReparsePoint(folder)) continue;

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(folder))
                    AddCandidate(map, sub, ItemKind.UserFolder);

                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.Length >= minSizeBytes)
                            AddCandidate(map, file, ItemKind.LargeFile);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void DiscoverCustomTopLevelFolders(string driveRoot, Dictionary<string, ItemKind> map)
    {
        var ignoredTop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users",
            "Boot", "Recovery", "System Volume Information", "$Recycle.Bin", "PerfLogs",
            "OneDriveTemp", "MSOCache", "SafeDriveMover"
        };

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(driveRoot))
            {
                string name = Path.GetFileName(dir);
                if (ignoredTop.Contains(name)) continue;
                AddCandidate(map, dir, ItemKind.CustomFolder);
            }

            foreach (var file in Directory.EnumerateFiles(driveRoot))
                AddCandidate(map, file, ItemKind.LargeFile);
        }
        catch { }
    }

    private static Dictionary<string, ItemKind> RemoveNestedDuplicates(Dictionary<string, ItemKind> candidates)
    {
        var sorted = candidates.Keys.OrderBy(p => p.Length).ToList();
        var kept = new Dictionary<string, ItemKind>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in sorted)
        {
            bool hasParent = false;
            foreach (var existing in kept.Keys)
            {
                if (path.StartsWith(existing + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    hasParent = true;
                    break;
                }
            }
            if (!hasParent)
                kept[path] = candidates[path];
        }

        return kept;
    }
}

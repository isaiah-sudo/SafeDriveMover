using System.Diagnostics;
using System.Runtime.InteropServices;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.Core.Native;

public static class RestartManagerHelper
{
    private const int RmRebootReasonNone = 0;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;
    private const int ERROR_MORE_DATA = 234;

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "explorer", "Registry", "Memory Compression", "MsMpEng",
        "NisSrv", "SecurityHealthService", "fontdrvhost", "sihost", "ctfmon",
        "RuntimeBroker", "StartMenuExperienceHost", "ShellExperienceHost",
        "SafeDriveMover", "SafeDriveMover-Setup"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFileNames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    public static bool IsCriticalProcessName(string? name)
        => !string.IsNullOrWhiteSpace(name) && CriticalProcessNames.Contains(name.Trim());

    public static List<ProcessLockInfo> FindLockingProcesses(string path, int maxFilesToProbe = 250)
    {
        var result = new Dictionary<int, ProcessLockInfo>();
        string normalizedPath = Path.GetFullPath(path).TrimEnd('\\');
        string pathPrefix = normalizedPath + "\\";

        // 1. Scan running processes whose executable lives inside the target folder
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4) continue;
                string? exe = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exe) &&
                    (exe.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase) ||
                     exe.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    result[proc.Id] = new ProcessLockInfo
                    {
                        Pid = proc.Id,
                        ProcessName = proc.ProcessName,
                        ExecutablePath = exe,
                        MainWindowTitle = proc.MainWindowTitle,
                        IsCriticalSystemProcess = IsCriticalProcessName(proc.ProcessName)
                    };
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        // 2. Use Windows Restart Manager on sample files (especially .exe, .dll, .db, .lock, or single file)
        var filesToProbe = new List<string>();
        if (File.Exists(normalizedPath))
        {
            filesToProbe.Add(normalizedPath);
        }
        else if (Directory.Exists(normalizedPath))
        {
            try
            {
                var enumOpts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var file in Directory.EnumerateFiles(normalizedPath, "*", enumOpts))
                {
                    filesToProbe.Add(file);
                    if (filesToProbe.Count >= maxFilesToProbe)
                        break;
                }
            }
            catch { }
        }

        if (filesToProbe.Count > 0)
        {
            ProbeWithRestartManager(filesToProbe.ToArray(), result);
        }

        return result.Values.OrderBy(p => p.IsCriticalSystemProcess ? 0 : 1).ThenBy(p => p.ProcessName).ToList();
    }

    private static void ProbeWithRestartManager(string[] files, Dictionary<int, ProcessLockInfo> result)
    {
        uint handle = 0;
        try
        {
            string key = Guid.NewGuid().ToString("N");
            if (RmStartSession(out handle, 0, key) != 0)
                return;

            if (RmRegisterResources(handle, (uint)files.Length, files, 0, null, 0, null) != 0)
                return;

            uint needed = 0;
            uint count = 0;
            uint reasons = RmRebootReasonNone;
            int res = RmGetList(handle, out needed, ref count, null, ref reasons);
            if (res == ERROR_MORE_DATA && needed > 0)
            {
                var infos = new RM_PROCESS_INFO[needed];
                count = needed;
                res = RmGetList(handle, out needed, ref count, infos, ref reasons);
                if (res == 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int pid = infos[i].Process.dwProcessId;
                        if (pid <= 4 || result.ContainsKey(pid)) continue;

                        string procName = infos[i].strAppName;
                        string? exePath = null;
                        string? title = null;
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            procName = p.ProcessName;
                            title = p.MainWindowTitle;
                            exePath = p.MainModule?.FileName;
                        }
                        catch { }

                        result[pid] = new ProcessLockInfo
                        {
                            Pid = pid,
                            ProcessName = procName,
                            ExecutablePath = exePath,
                            MainWindowTitle = title,
                            IsCriticalSystemProcess = IsCriticalProcessName(procName)
                        };
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (handle != 0)
                try { RmEndSession(handle); } catch { }
        }
    }

    public static async Task<List<string>> CloseProcessesSafelyAsync(
        IEnumerable<ProcessLockInfo> processes,
        bool allowForceKill,
        CancellationToken ct)
    {
        var closedExes = new List<string>();
        foreach (var info in processes)
        {
            if (info.IsCriticalSystemProcess)
                continue;

            try
            {
                using var proc = Process.GetProcessById(info.Pid);
                if (proc.HasExited) continue;

                string? exe = info.ExecutablePath;
                if (string.IsNullOrEmpty(exe))
                {
                    try { exe = proc.MainModule?.FileName; } catch { }
                }

                bool exited = false;
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                    for (int i = 0; i < 20; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (proc.WaitForExit(250))
                        {
                            exited = true;
                            break;
                        }
                    }
                }

                if (!exited && allowForceKill)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    exited = proc.HasExited;
                }

                if (exited && !string.IsNullOrWhiteSpace(exe) && !closedExes.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    closedExes.Add(exe);
                }
            }
            catch (ArgumentException)
            {
                // Already exited
            }
            await Task.Delay(50, ct);
        }

        return closedExes;
    }
}

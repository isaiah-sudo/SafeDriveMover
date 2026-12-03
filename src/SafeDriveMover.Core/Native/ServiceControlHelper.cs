using System.Runtime.InteropServices;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.Core.Native;

public static class ServiceControlHelper
{
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;

    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_DRIVER = 0x0000000B;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const uint SC_ENUM_PROCESS_INFO = 0;

    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_RUNNING = 4;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;

    private static readonly HashSet<string> CriticalServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "Sense", "WdNisSvc", "SecurityHealthService", "mpssvc",
        "vgc", "vgk", "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEDaisy",
        "EventLog", "RpcSs", "DcomLaunch", "PlugPlay", "Power", "ProfSvc", "SamSs", "wuauserv"
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIG
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager,
        uint infoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService,
        IntPtr lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService,
        int infoLevel,
        out SERVICE_STATUS_PROCESS lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(
        IntPtr hService,
        uint dwControl,
        out SERVICE_STATUS_PROCESS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(
        IntPtr hService,
        uint dwNumServiceArgs,
        IntPtr lpServiceArgVectors);

    public static List<ServiceInfo> FindServicesUnderPath(string folderPath)
    {
        var results = new List<ServiceInfo>();
        string normalized = Path.GetFullPath(folderPath).TrimEnd('\\');
        string prefix = normalized + "\\";

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero)
            return results;

        try
        {
            uint resume = 0;
            EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_STATE_ALL,
                IntPtr.Zero, 0, out uint bytesNeeded, out _, ref resume, null);

            if (bytesNeeded == 0)
                return results;

            IntPtr buf = Marshal.AllocHGlobal((int)bytesNeeded);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_STATE_ALL,
                    buf, bytesNeeded, out _, out uint count, ref resume, null))
                    return results;

                int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(buf, i * structSize);
                    var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(itemPtr);
                    string svcName = Marshal.PtrToStringUni(entry.lpServiceName) ?? string.Empty;
                    string dispName = Marshal.PtrToStringUni(entry.lpDisplayName) ?? svcName;

                    if (string.IsNullOrEmpty(svcName))
                        continue;

                    IntPtr svcHandle = OpenServiceW(scm, svcName, SERVICE_QUERY_CONFIG);
                    if (svcHandle == IntPtr.Zero)
                        continue;

                    try
                    {
                        QueryServiceConfigW(svcHandle, IntPtr.Zero, 0, out uint cfgNeeded);
                        if (cfgNeeded == 0) continue;

                        IntPtr cfgBuf = Marshal.AllocHGlobal((int)cfgNeeded);
                        try
                        {
                            if (!QueryServiceConfigW(svcHandle, cfgBuf, cfgNeeded, out _))
                                continue;

                            var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(cfgBuf);
                            string rawBin = Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? string.Empty;
                            string exePath = ExtractExecutablePath(rawBin);

                            if (!string.IsNullOrEmpty(exePath) &&
                                (exePath.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                                 exePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                            {
                                bool isDriver = (cfg.dwServiceType & SERVICE_DRIVER) != 0;
                                bool isBootOrSystem = cfg.dwStartType == 0 || cfg.dwStartType == 1;
                                bool isCritical = isDriver || isBootOrSystem || CriticalServiceNames.Contains(svcName);

                                results.Add(new ServiceInfo
                                {
                                    ServiceName = svcName,
                                    DisplayName = dispName,
                                    BinaryPath = exePath,
                                    CurrentState = entry.ServiceStatusProcess.dwCurrentState,
                                    StartType = cfg.dwStartType,
                                    IsCritical = isCritical
                                });
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(cfgBuf);
                        }
                    }
                    finally
                    {
                        CloseServiceHandle(svcHandle);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        return results;
    }

    public static async Task<bool> StopServiceAsync(string serviceName, TimeSpan timeout, CancellationToken ct)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (!QueryServiceStatusEx(svc, 0, out var status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return false;

                if (status.dwCurrentState == SERVICE_STOPPED)
                    return true;

                ControlService(svc, SERVICE_CONTROL_STOP, out _);

                var deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(250, ct);
                    if (QueryServiceStatusEx(svc, 0, out status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _) &&
                        status.dwCurrentState == SERVICE_STOPPED)
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static async Task<bool> StartServiceAsync(string serviceName, TimeSpan timeout, CancellationToken ct)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_START | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (!QueryServiceStatusEx(svc, 0, out var status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return false;

                if (status.dwCurrentState == SERVICE_RUNNING)
                    return true;

                StartServiceW(svc, 0, IntPtr.Zero);

                var deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(250, ct);
                    if (QueryServiceStatusEx(svc, 0, out status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _) &&
                        status.dwCurrentState == SERVICE_RUNNING)
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static string ExtractExecutablePath(string rawCommandLine)
    {
        if (string.IsNullOrWhiteSpace(rawCommandLine))
            return string.Empty;

        string trimmed = rawCommandLine.Trim();
        if (trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
            trimmed = trimmed[4..];

        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
                return Environment.ExpandEnvironmentVariables(trimmed[1..endQuote]);
        }

        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return Environment.ExpandEnvironmentVariables(trimmed[..(exeIdx + 4)]);

        int spaceIdx = trimmed.IndexOf(' ');
        return Environment.ExpandEnvironmentVariables(spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed);
    }
}

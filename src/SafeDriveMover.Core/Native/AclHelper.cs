using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SafeDriveMover.Core.Native;

public static class AclHelper
{
    private const int SE_FILE_OBJECT = 1;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SDDL_REVISION_1 = 1;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor,
        uint requestedStringSDRevision,
        uint securityInformation,
        out IntPtr stringSecurityDescriptor,
        out uint stringSecurityDescriptorLen);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        out bool lpbDaclPresent,
        out IntPtr pDacl,
        out bool lpbDaclDefaulted);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string? TryGetDaclSddl(string path)
    {
        IntPtr pSd = IntPtr.Zero;
        IntPtr pStr = IntPtr.Zero;
        try
        {
            uint err = GetNamedSecurityInfoW(
                path,
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                out _,
                out _,
                out _,
                out _,
                out pSd);

            if (err != 0 || pSd == IntPtr.Zero)
                return null;

            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(
                pSd, SDDL_REVISION_1, DACL_SECURITY_INFORMATION, out pStr, out _))
                return null;

            return Marshal.PtrToStringUni(pStr);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pStr != IntPtr.Zero) LocalFree(pStr);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    public static bool TryApplyDaclSddl(string path, string? sddl)
    {
        if (string.IsNullOrWhiteSpace(sddl))
            return false;

        IntPtr pSd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out pSd, out _))
                return false;

            if (!GetSecurityDescriptorDacl(pSd, out bool daclPresent, out IntPtr pDacl, out _) || !daclPresent)
                return false;

            uint err = SetNamedSecurityInfoW(
                path,
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                IntPtr.Zero,
                IntPtr.Zero,
                pDacl,
                IntPtr.Zero);

            return err == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    public static void TryCopyDacl(string sourcePath, string destPath)
    {
        var sddl = TryGetDaclSddl(sourcePath);
        if (!string.IsNullOrEmpty(sddl))
            TryApplyDaclSddl(destPath, sddl);
    }

    /// <summary>
    /// Ensures the SafeDriveMover root folder on the target drive allows traversal & read/execute
    /// by standard users (BU), SYSTEM (SY), and Administrators (BA) so moved programs & services
    /// never encounter Access Denied traversing the target root.
    /// </summary>
    public static void EnsureTargetRootAccessible(string targetRootPath)
    {
        Directory.CreateDirectory(targetRootPath);
        if (!IsRunningAsAdministrator())
            return;

        // Inherited/explicit DACL granting SYSTEM Full, Administrators Full, Users Read+Execute
        const string rootSddl = "D:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";
        var current = TryGetDaclSddl(targetRootPath);
        if (current is null || !current.Contains(";;;BU)", StringComparison.OrdinalIgnoreCase))
        {
            TryApplyDaclSddl(targetRootPath, rootSddl);
        }
    }
}

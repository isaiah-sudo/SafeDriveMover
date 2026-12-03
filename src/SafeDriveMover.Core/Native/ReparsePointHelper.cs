using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SafeDriveMover.Core.Native;

public static class ReparsePointHelper
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;

    private const uint SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE = 0x2;

    // Cloud / OneDrive placeholder attributes
    private const FileAttributes AttrOffline = FileAttributes.Offline; // 0x1000
    private const FileAttributes AttrRecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes AttrRecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes AttrPinned = (FileAttributes)0x00080000;
    private const FileAttributes AttrUnpinned = (FileAttributes)0x00100000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateSymbolicLinkW(
        string lpSymlinkFileName,
        string lpTargetFileName,
        uint dwFlags);

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path))
                return false;
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsCloudPlaceholder(FileAttributes attrs)
    {
        return (attrs & (AttrRecallOnDataAccess | AttrRecallOnOpen | AttrOffline | AttrUnpinned)) != 0
               && (attrs & AttrPinned) == 0;
    }

    public static bool IsCloudPlaceholder(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return IsCloudPlaceholder(attrs);
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizeTargetPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length > 3 && full.EndsWith('\\'))
            full = full.TrimEnd('\\');
        return full;
    }

    public static void CreateJunction(string junctionPath, string targetPath)
    {
        var normalizedTarget = NormalizeTargetPath(targetPath);
        if (!Directory.Exists(normalizedTarget))
            throw new DirectoryNotFoundException($"Junction target directory does not exist: {normalizedTarget}");

        var normalizedJunction = NormalizeTargetPath(junctionPath);
        bool createdDir = false;

        if (Directory.Exists(normalizedJunction))
        {
            if (IsReparsePoint(normalizedJunction))
                throw new IOException($"Path is already a reparse point: {normalizedJunction}");
            if (Directory.EnumerateFileSystemEntries(normalizedJunction).Any())
                throw new IOException($"Junction directory already exists and is not empty: {normalizedJunction}");
        }
        else
        {
            Directory.CreateDirectory(normalizedJunction);
            createdDir = true;
        }

        try
        {
            string substituteName = @"\??\" + normalizedTarget;
            string printName = normalizedTarget;

            byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
            byte[] printBytes = Encoding.Unicode.GetBytes(printName);

            // REPARSE_DATA_BUFFER for IO_REPARSE_TAG_MOUNT_POINT:
            // [0..3]  ReparseTag (4)
            // [4..5]  ReparseDataLength (2)
            // [6..7]  Reserved (2)
            // [8..9]  SubstituteNameOffset (2) = 0
            // [10..11] SubstituteNameLength (2) = subBytes.Length
            // [12..13] PrintNameOffset (2) = subBytes.Length + 2
            // [14..15] PrintNameLength (2) = printBytes.Length
            // [16..]  PathBuffer: subBytes + 2 zero bytes + printBytes + 2 zero bytes
            int pathBufferLen = subBytes.Length + 2 + printBytes.Length + 2;
            ushort reparseDataLength = (ushort)(8 + pathBufferLen);
            byte[] buffer = new byte[8 + reparseDataLength];

            BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buffer, 0);
            BitConverter.GetBytes(reparseDataLength).CopyTo(buffer, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 6);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);
            BitConverter.GetBytes((ushort)subBytes.Length).CopyTo(buffer, 10);
            BitConverter.GetBytes((ushort)(subBytes.Length + 2)).CopyTo(buffer, 12);
            BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14);

            Buffer.BlockCopy(subBytes, 0, buffer, 16, subBytes.Length);
            Buffer.BlockCopy(printBytes, 0, buffer, 16 + subBytes.Length + 2, printBytes.Length);

            using SafeFileHandle handle = CreateFileW(
                normalizedJunction,
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open junction directory handle: {normalizedJunction}");

            if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, buffer.Length, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"FSCTL_SET_REPARSE_POINT failed for {normalizedJunction} -> {normalizedTarget}");
        }
        catch
        {
            if (createdDir)
            {
                try { RemoveDirectoryW(normalizedJunction); } catch { }
            }
            throw;
        }
    }

    public static string? GetReparseTarget(string path)
    {
        if (!IsReparsePoint(path))
            return null;

        using SafeFileHandle handle = CreateFileW(
            path,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            byte[] outBuf = new byte[16384];
            if (DeviceIoControl(handle, FSCTL_GET_REPARSE_POINT, null, 0, outBuf, outBuf.Length, out int returned, IntPtr.Zero) && returned >= 16)
            {
                uint tag = BitConverter.ToUInt32(outBuf, 0);
                if (tag == IO_REPARSE_TAG_MOUNT_POINT)
                {
                    ushort subOff = BitConverter.ToUInt16(outBuf, 8);
                    ushort subLen = BitConverter.ToUInt16(outBuf, 10);
                    int start = 16 + subOff;
                    if (start + subLen <= returned)
                    {
                        string raw = Encoding.Unicode.GetString(outBuf, start, subLen);
                        return StripDevicePrefix(raw);
                    }
                }
                else if (tag == IO_REPARSE_TAG_SYMLINK && returned >= 20)
                {
                    ushort subOff = BitConverter.ToUInt16(outBuf, 8);
                    ushort subLen = BitConverter.ToUInt16(outBuf, 10);
                    int start = 20 + subOff;
                    if (start + subLen <= returned)
                    {
                        string raw = Encoding.Unicode.GetString(outBuf, start, subLen);
                        return StripDevicePrefix(raw);
                    }
                }
            }
        }

        // Fallback via .NET LinkTarget
        try
        {
            var info = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is { } lt ? StripDevicePrefix(lt) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void DeleteJunctionSafe(string junctionPath)
    {
        if (!Directory.Exists(junctionPath))
            return;

        if (!IsReparsePoint(junctionPath))
            throw new InvalidOperationException($"Refusing to delete non-junction directory via DeleteJunctionSafe: {junctionPath}");

        try
        {
            var attrs = File.GetAttributes(junctionPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(junctionPath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }

        if (!RemoveDirectoryW(junctionPath))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"Failed to remove junction '{junctionPath}'");
        }
    }

    public static void CreateFileSymlink(string linkPath, string targetPath)
    {
        var normalizedTarget = Path.GetFullPath(targetPath);
        if (!File.Exists(normalizedTarget))
            throw new FileNotFoundException($"Symbolic link target file does not exist: {normalizedTarget}");

        if (!CreateSymbolicLinkW(linkPath, normalizedTarget, SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE))
        {
            int err = Marshal.GetLastWin32Error();
            if (!CreateSymbolicLinkW(linkPath, normalizedTarget, 0))
            {
                int err2 = Marshal.GetLastWin32Error();
                throw new Win32Exception(err2 != 0 ? err2 : err,
                    $"Failed to create file symbolic link '{linkPath}' -> '{normalizedTarget}'. Enable Windows Developer Mode or run as Administrator.");
            }
        }
    }

    public static void DeleteFileSymlinkSafe(string linkPath)
    {
        if (!File.Exists(linkPath))
            return;

        if (!IsReparsePoint(linkPath))
            throw new InvalidOperationException($"Refusing to delete non-symlink file via DeleteFileSymlinkSafe: {linkPath}");

        try
        {
            var attrs = File.GetAttributes(linkPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(linkPath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }

        if (!DeleteFileW(linkPath))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to delete file symlink '{linkPath}'");
        }
    }

    private static string StripDevicePrefix(string raw)
    {
        if (raw.StartsWith(@"\??\", StringComparison.Ordinal))
            raw = raw[4..];
        return NormalizeTargetPath(raw);
    }
}

public static class SafeFileSystem
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    /// <summary>
    /// Deletes a real directory tree without EVER following internal junctions or symbolic links.
    /// Internal reparse points are unlinked safely without touching their targets.
    /// </summary>
    public static void DeleteDirectoryWithoutFollowingReparsePoints(string rootPath)
    {
        if (!Directory.Exists(rootPath))
            return;

        if (ReparsePointHelper.IsReparsePoint(rootPath))
        {
            ReparsePointHelper.DeleteJunctionSafe(rootPath);
            return;
        }

        var stack = new Stack<string>();
        var dirsBottomUp = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            dirsBottomUp.Push(current);

            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    try
                    {
                        var attrs = File.GetAttributes(file);
                        if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                            File.SetAttributes(file, attrs & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
                        File.Delete(file);
                    }
                    catch { }
                }

                foreach (string subDir in Directory.EnumerateDirectories(current))
                {
                    if (ReparsePointHelper.IsReparsePoint(subDir))
                    {
                        ReparsePointHelper.DeleteJunctionSafe(subDir);
                    }
                    else
                    {
                        stack.Push(subDir);
                    }
                }
            }
            catch { }
        }

        while (dirsBottomUp.Count > 0)
        {
            string dir = dirsBottomUp.Pop();
            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    File.SetAttributes(dir, attrs & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
            }
            catch { }

            if (!RemoveDirectoryW(dir))
            {
                try { Directory.Delete(dir, recursive: false); } catch { }
            }
        }
    }
}

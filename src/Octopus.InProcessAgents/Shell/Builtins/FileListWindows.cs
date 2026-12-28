using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Octopus.FreeHand.Shell;

internal static partial class FileCommands
{
    private static readonly Lazy<string?> GitBashAccount = new(ReadAccount);

    [SupportedOSPlatformGuard("windows")]
    private static bool HasWindowsMetadata => ShellContext.IsGitBash;

    // Git for Windows mounts drives with noacl. MSYS reports the process account and its primary group for every entry.
    private static string? ReadAccount()
    {
        const int domainJoined = 3;
        const int tokenPrimaryGroup = 5;
        if (!HasWindowsMetadata) return null;
        if (NetGetJoinInformation(0, out var domain, out var status) != 0) return null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var local = Environment.UserDomainName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
            var userDomain = Environment.UserDomainName;
            if (!local && (status != domainJoined || !userDomain.Equals(Marshal.PtrToStringUni(domain), StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            // TokenPrimaryGroup stores a pointer followed by a SID (at most SECURITY_MAX_SID_SIZE bytes).
            const int size = 80;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(identity.AccessToken, tokenPrimaryGroup, buffer, size, out _)) return null;
                var group = new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
                if (identity.User is not { } user || !user.IsEqualDomainSid(group)) return null;
                var sid = group.Value;
                if (!uint.TryParse(sid.AsSpan(sid.LastIndexOf('-') + 1), out var rid)) return null;
                var owner = local && status == domainJoined ? Environment.MachineName + "+" + Environment.UserName : Environment.UserName;
                // Cygwin assigns different UID/GID ranges to the machine SAM and the primary AD domain.
                return FormattableString.Invariant($"{owner} {(local ? 0x30000 : 0x100000) + rid}");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = NetApiBufferFree(domain);
        }
    }

    private static ListingEntry ReadEntry(FileSystemInfo info, string name)
    {
        const uint readAttributes = 0x80;
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        const uint openExisting = 3;
        const int fileStandardInfo = 1;
        var directory = info is DirectoryInfo;
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        var link = (info.Attributes & FileAttributes.ReparsePoint) == 0 ? null : info.LinkTarget;
        using var file = directory || link is not null
            ? CreateFile(info.FullName, readAttributes, share, 0, openExisting, backupSemantics | openReparsePoint, 0)
            : File.OpenHandle(info.FullName, FileMode.Open, FileAccess.Read, share);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, fileStandardInfo, out var data, (uint)Unsafe.SizeOf<StandardInfo>()))
        {
            throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        }
        // MSYS rounds the allocated bytes up to whole 1 KiB blocks, including resident NTFS data.
        var allocation = ((data.Allocation + 1023) / 1024) * 1024;
        if (link is not null)
        {
            var target = FreeHandShell.BashPath(link.Replace('\\', '/'));
            return new($"{name} -> {target}", info.LastWriteTime, "lrwxrwxrwx", Encoding.UTF8.GetByteCount(target), allocation, data.Links);
        }
        var writable = (info.Attributes & FileAttributes.ReadOnly) == 0;
        var executable = directory || info.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || IsExecutable(file, data.Length);
        var mode = directory ? "drwxr-xr-x" : executable ? "-rwxr-xr-x" : "-rw-r--r--";
        if (!writable && !directory) mode = mode.Replace('w', '-');
        return new(name, info.LastWriteTime, mode, directory ? 0 : data.Length, allocation, data.Links);
    }

    private static bool IsExecutable(SafeFileHandle file, long length)
    {
        if (length < 2) return false;
        Span<byte> header = stackalloc byte[2];
        return RandomAccess.Read(file, header, 0) == 2 && (header.SequenceEqual("#!"u8) || header.SequenceEqual("MZ"u8));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long Allocation;
        public long Length;
        public uint Links;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out StandardInfo info, uint length);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint buffer, int length, out int size);

    [DllImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetGetJoinInformation(nint server, out nint domain, out int status);

    [DllImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetApiBufferFree(nint buffer);
}

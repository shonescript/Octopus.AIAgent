using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Octopus.Platform;

/// <summary>Returns a local file identity and change stamp without reading its contents.</summary>
public static partial class WindowsFileVersion
{
    private const int BasicInfoClass = 0;
    private const int IdInfoClass = 18;

    public static string? Read(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows() || handle.IsClosed || handle.IsInvalid) return null;
        if (!GetBasicInfo(handle, BasicInfoClass, out var basic, (uint)Unsafe.SizeOf<FileBasicInfo>())
            || ((FileAttributes)basic.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0
            || basic.ChangeTime == 0 || !GetIdInfo(handle, IdInfoClass, out var id, (uint)Unsafe.SizeOf<FileIdInfo>())
            || (id.Low | id.High) == 0)
        {
            return null;
        }

        // ChangeTime also advances on a write followed by an explicit restoration of LastWriteTime.
        return FormattableString.Invariant($"{id.Volume}/{id.Low}/{id.High}/{basic.LastWriteTime}/{basic.ChangeTime}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetBasicInfo(SafeFileHandle file, int infoClass, out FileBasicInfo info, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetIdInfo(SafeFileHandle file, int infoClass, out FileIdInfo info, uint length);
}

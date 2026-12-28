using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinPic.Core.Services;

/// <summary>
/// Inspects Windows storage characteristics (SSD vs HDD vs Network Share) and NTFS File IDs
/// to adapt I/O concurrency and track moved/renamed files without losing catalog metadata.
/// </summary>
public static partial class StorageHardwareDetector
{
    private const uint DRIVE_REMOTE = 4;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveType(string lpRootPathName);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref STORAGE_PROPERTY_QUERY lpInBuffer,
        uint nInBufferSize,
        out DEVICE_SEEK_PENALTY_DESCRIPTOR lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    public static bool IsFastRandomAccessStorage(string folderPath)
    {
        if (!OperatingSystem.IsWindows()) return true;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folderPath));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false; // UNC network path
            }

            if (GetDriveType(root) == DRIVE_REMOTE)
            {
                return false;
            }

            var volumePath = $@"\\.\{root.TrimEnd('\\')}";
            using var handle = CreateFile(volumePath, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return true; // Assume modern SSD when query isn't permitted
            }

            var query = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = 7, // StorageDeviceSeekPenaltyProperty
                QueryType = 0   // PropertyStandardQuery
            };

            if (DeviceIoControl(
                handle,
                IOCTL_STORAGE_QUERY_PROPERTY,
                ref query,
                (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                out var descriptor,
                (uint)Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
                out _,
                IntPtr.Zero))
            {
                return descriptor.IncursSeekPenalty == 0;
            }
        }
        catch
        {
            // Default to fast SSD assumption on permission issues
        }

        return true;
    }

    public static int GetOptimalIoConcurrency(string folderPath)
    {
        // Leave at least half of CPU cores free so background indexing never starves the UI thread
        return IsFastRandomAccessStorage(folderPath)
            ? Math.Clamp(Environment.ProcessorCount / 2, 2, 4)
            : 2;
    }

    public static long TryGetNtfsFileId(string filePath)
    {
        if (!OperatingSystem.IsWindows()) return 0;

        try
        {
            using var handle = CreateFile(filePath, 0, 7, IntPtr.Zero, 3, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (handle.IsInvalid) return 0;

            if (GetFileInformationByHandle(handle, out var info))
            {
                return ((long)info.FileIndexHigh << 32) | info.FileIndexLow;
            }
        }
        catch
        {
            // Non-critical optimization
        }

        return 0;
    }
}

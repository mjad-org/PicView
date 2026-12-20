using System.Runtime.InteropServices;
using PicView.Core.DebugTools;
using PicView.Core.MacOS.AppleScripts;

namespace PicView.Core.MacOS.FileFunctions;

public static partial class OsxFileHelper
{
    private const int MaxFileSystemTypeNameLength = 16;
    private const int MaxPathLength = 1024;

    /// <summary>
    ///     File system types whose volumes have no trash, so files on them can only be deleted outright. macOS
    ///     mounts SMB/CIFS shares as <c>smbfs</c>.
    /// </summary>
    private static readonly string[] FileSystemsWithoutTrash =
        ["smbfs", "nfs", "afpfs", "webdav", "ftp"];

    /// <summary>
    ///     <c>struct statfs</c> as macOS lays it out. The whole 2168 bytes have to be here: <c>statfs</c> writes all
    ///     of them, and a shorter struct overruns the stack.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FileSystemStats
    {
        public uint BlockSize;
        public int IoSize;
        public ulong Blocks;
        public ulong BlocksFree;
        public ulong BlocksAvailable;
        public ulong Files;
        public ulong FilesFree;
        public ulong FileSystemId;
        public uint Owner;
        public uint FileSystemType;
        public uint Flags;
        public uint FileSystemSubType;
        public fixed byte FileSystemTypeName[MaxFileSystemTypeNameLength];
        public fixed byte MountPointName[MaxPathLength];
        public fixed byte MountedFromName[MaxPathLength];
        public uint FlagsExtended;
        public fixed uint Reserved[7];
    }

    /// <summary>
    ///     The file system a volume is on, as <c>statfs</c> reports it.
    /// </summary>
    internal readonly record struct VolumeFileSystem(string TypeName, uint MountFlags)
    {
        /// <summary>
        ///     The <c>MNT_LOCAL</c> mount flag: set for a volume stored on a local disk, absent on network volumes.
        /// </summary>
        public const uint LocalMountFlag = 0x00001000;

        /// <summary>Whether the volume is stored locally rather than mounted over the network.</summary>
        public bool IsLocal => (MountFlags & LocalMountFlag) != 0;
    }

    [LibraryImport("libSystem.B.dylib", EntryPoint = "statfs", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatFs(string path, out FileSystemStats buffer);

    public static async Task<bool> MoveFileToRecycleBinAsync(string filePath)
    {
        // AppleScript string literals escape backslashes and quotes
        var escapedPath = filePath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var appleScript = "tell application \"Finder\" to delete POSIX file \"" + escapedPath + "\"";

        return await AppleScriptManager.ExecuteAppleScriptAsync(appleScript).ConfigureAwait(false);
    }

    /// <summary>
    ///     Whether the file's volume has a trash Finder can move it to. Network volumes have none: Finder deletes
    ///     files on them outright after warning, and the AppleScript that moves a file to the trash fails.
    /// </summary>
    public static bool CanMoveToRecycleBin(string filePath) =>
        GetVolumeFileSystem(filePath) is not { } volume || VolumeSupportsTrash(volume);

    /// <summary>
    ///     Whether a volume can hold a trash: it has to be a local one, and not a file system type that never has
    ///     one.
    /// </summary>
    internal static bool VolumeSupportsTrash(VolumeFileSystem volume) =>
        volume.IsLocal && !FileSystemsWithoutTrash.Contains(volume.TypeName, StringComparer.Ordinal);

    /// <summary>
    ///     Gets the file system the volume the path is on, e.g. <c>apfs</c>, located or mounted over the network.
    /// </summary>
    /// <returns>The volume's file system, or <c>null</c> when the path cannot be looked up.</returns>
    internal static VolumeFileSystem? GetVolumeFileSystem(string filePath)
    {
        try
        {
            if (StatFs(filePath, out var buffer) != 0)
            {
                return null;
            }

            return new VolumeFileSystem(ReadFileSystemTypeName(ref buffer), buffer.Flags);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(OsxFileHelper), nameof(GetVolumeFileSystem), e);
            return null;
        }
    }

    private static unsafe string ReadFileSystemTypeName(ref FileSystemStats buffer)
    {
        fixed (byte* name = buffer.FileSystemTypeName)
        {
            return Marshal.PtrToStringUTF8((IntPtr)name) ?? string.Empty;
        }
    }
}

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
    ///     Whether the file's volume has a trash Finder can move it to. Network volumes usually have none: Finder
    ///     deletes files on them outright after warning, and the AppleScript that moves a file to the trash fails.
    /// </summary>
    public static bool CanMoveToRecycleBin(string filePath) =>
        GetFileSystemTypeName(filePath) is not { } fileSystemType ||
        FileSystemSupportsTrash(fileSystemType);

    /// <summary>
    ///     Whether a volume of the given file system type can hold a trash.
    /// </summary>
    internal static bool FileSystemSupportsTrash(string fileSystemType) =>
        !FileSystemsWithoutTrash.Contains(fileSystemType, StringComparer.Ordinal);

    /// <summary>
    ///     Gets the file system type name of the volume the path is on, as <c>statfs</c> reports it, e.g. <c>apfs</c>.
    /// </summary>
    /// <returns>The type name, or <c>null</c> when the path cannot be looked up.</returns>
    internal static string? GetFileSystemTypeName(string filePath)
    {
        try
        {
            if (StatFs(filePath, out var buffer) != 0)
            {
                return null;
            }

            return ReadFileSystemTypeName(ref buffer);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(OsxFileHelper), nameof(GetFileSystemTypeName), e);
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

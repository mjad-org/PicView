#if MACOS
using System.Runtime.InteropServices;
using PicView.Core.MacOS.FileFunctions;
using Xunit;

namespace PicView.Tests.FileTests;

/// <summary>
/// macOS deletes a file to the trash by asking Finder, and Finder has no trash on network volumes: the delete
/// fails there. Files on such volumes have to be reported as going to permanent deletion, as on Windows network
/// shares.
/// </summary>
public class OsxFileHelperTests
{
    private static OsxFileHelper.VolumeFileSystem Local(string typeName) =>
        new(typeName, OsxFileHelper.VolumeFileSystem.LocalMountFlag);

    private static OsxFileHelper.VolumeFileSystem NotLocal(string typeName) => new(typeName, 0);

    [Theory]
    [InlineData("smbfs")]
    [InlineData("nfs")]
    [InlineData("afpfs")]
    [InlineData("webdav")]
    [InlineData("ftp")]
    public void VolumeSupportsTrash_NetworkVolumes_HaveNoTrash(string fileSystemType)
    {
        Assert.False(OsxFileHelper.VolumeSupportsTrash(NotLocal(fileSystemType)));
    }

    [Fact]
    public void VolumeSupportsTrash_VolumeWithoutTheLocalMountFlag_HasNoTrash()
    {
        Assert.False(OsxFileHelper.VolumeSupportsTrash(NotLocal("apfs")));
    }

    [Theory]
    [InlineData("apfs")]
    [InlineData("hfs")]
    [InlineData("exfat")]
    [InlineData("msdos")]
    public void VolumeSupportsTrash_LocalVolumes_HaveATrash(string fileSystemType)
    {
        Assert.True(OsxFileHelper.VolumeSupportsTrash(Local(fileSystemType)));
    }

    [Fact]
    public void FileSystemStats_MatchesTheSizeOfTheMacOsStruct()
    {
        // statfs writes the whole struct: a shorter one overruns the stack and crashes the process
        Assert.Equal(2168, Marshal.SizeOf<OsxFileHelper.FileSystemStats>());
    }

    [Fact]
    public void GetVolumeFileSystem_TempFile_ReadsTheLocalVolumesType()
    {
        var file = Path.Combine(Path.GetTempPath(), $"picview-fs-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, string.Empty);
        try
        {
            var volume = OsxFileHelper.GetVolumeFileSystem(file);

            Assert.NotNull(volume);
            Assert.False(string.IsNullOrEmpty(volume.Value.TypeName));
            Assert.True(volume.Value.IsLocal);
            Assert.True(OsxFileHelper.CanMoveToRecycleBin(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void CanMoveToRecycleBin_PathThatCannotBeLookedUp_KeepsTheTrashAttempt()
    {
        // No volume to ask about: let the delete try the trash rather than delete the file outright
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing", "file.txt");

        Assert.True(OsxFileHelper.CanMoveToRecycleBin(path));
    }
}
#endif

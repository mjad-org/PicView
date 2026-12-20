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
    [Theory]
    [InlineData("smbfs")]
    [InlineData("nfs")]
    [InlineData("afpfs")]
    [InlineData("webdav")]
    [InlineData("ftp")]
    public void FileSystemSupportsTrash_NetworkVolumes_HaveNoTrash(string fileSystemType)
    {
        Assert.False(OsxFileHelper.FileSystemSupportsTrash(fileSystemType));
    }

    [Theory]
    [InlineData("apfs")]
    [InlineData("hfs")]
    [InlineData("exfat")]
    [InlineData("msdos")]
    public void FileSystemSupportsTrash_LocalVolumes_HaveATrash(string fileSystemType)
    {
        Assert.True(OsxFileHelper.FileSystemSupportsTrash(fileSystemType));
    }

    [Fact]
    public void FileSystemStats_MatchesTheSizeOfTheMacOsStruct()
    {
        // statfs writes the whole struct: a shorter one overruns the stack and crashes the process
        Assert.Equal(2168, Marshal.SizeOf<OsxFileHelper.FileSystemStats>());
    }

    [Fact]
    public void GetFileSystemTypeName_TempFile_ReadsTheVolumesType()
    {
        var file = Path.Combine(Path.GetTempPath(), $"picview-fs-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, string.Empty);
        try
        {
            var fileSystemType = OsxFileHelper.GetFileSystemTypeName(file);

            Assert.False(string.IsNullOrEmpty(fileSystemType));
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

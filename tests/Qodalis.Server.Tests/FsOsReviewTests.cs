using System.Runtime.InteropServices;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>The OS storage items of the dotnet port review: <c>mkdir</c> over a file (L7) and a write that never goes through a link or a half-written file (L6).</summary>
public sealed class FsOsReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qd-os-review-" + Guid.NewGuid().ToString("N"));
    private readonly OsFileStorageProvider _os;

    public FsOsReviewTests()
    {
        Directory.CreateDirectory(_root);
        _os = new OsFileStorageProvider(new OsProviderOptions { AllowedPaths = [_root] });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string existing, string created);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MkdirOverAFile_IsExists_NotAnIoError(bool recursive)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "f.txt"), "x");
        await Assert.ThrowsAsync<FileStorageExistsError>(() => _os.MkdirAsync(Path.Combine(_root, "f.txt"), recursive));
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(_root, "f.txt")));
    }

    [Fact]
    public async Task MkdirOverAFile_IsA409OverAFolderA200_OnTheHttpApi()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("f.txt", "x");
        await h.MkdirAsync("d");
        var file = await h.PostAsync("/api/qd/fs/mkdir", new { path = h.P("f.txt") });
        Assert.Equal(409, file.Code);
        Assert.Equal("exists", file.ErrorCode);
        Assert.Equal(200, (await h.PostAsync("/api/qd/fs/mkdir", new { path = h.P("d") })).Code);
    }

    [Fact]
    public async Task AWriteLeavesNoTemporaryFile_AndKeepsTheModeOfTheFile()
    {
        var file = Path.Combine(_root, "a.txt");
        await File.WriteAllTextAsync(file, "old");
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        await _os.WriteFileAsync(file, "new");
        await _os.WriteFileAsync(file, [110, 101, 119, 50]);
        Assert.Equal("new2", await File.ReadAllTextAsync(file));
        Assert.Empty(Directory.GetFiles(_root, "*.qdtmp"));
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task AWriteIsAReplacement_NotAnInPlaceWrite()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        // a hard link (another name of the same inode) is not written through: the write makes a new file and renames it over the name, as the streamed write does,
        // so a link that appears at the path after the check is replaced, never followed
        var file = Path.Combine(_root, "a.txt");
        var alias = Path.Combine(_root, "alias.txt");
        await File.WriteAllTextAsync(file, "old");
        Assert.Equal(0, link(file, alias));
        await _os.WriteFileAsync(file, "new");
        Assert.Equal("new", await File.ReadAllTextAsync(file));
        Assert.Equal("old", await File.ReadAllTextAsync(alias));
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The libc <c>stat</c> helper reads fields at per-platform offsets, so a wrong offset or a libc without the symbol would silently
/// turn the safe read's identity check and the ownership check into their fallbacks. These tests prove the offsets on every Unix
/// platform where the helper answers; on Linux x86-64 (the CI platform) an answer of null is a failure, elsewhere the tests do nothing.
/// </summary>
public sealed class DockerUnixStatTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"qd-stat-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static bool MustWork => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    private static bool Unix => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private string File(string name, string content = "x")
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    /// <summary>The answer for a path; null (and no assertion) where the helper may not answer, a failure where it must.</summary>
    private static DockerUnixStat.Info? Stat(string path)
    {
        if (!Unix) return null;
        var info = DockerUnixStat.Stat(path);
        if (MustWork) Assert.True(info != null, "DockerUnixStat.Stat answered null on Linux x86-64: broken offsets or a libc without stat (glibc before 2.33)");
        return info;
    }

    [Fact]
    public void StatAndFstat_OfTheSameFile_GiveTheSameDeviceAndInode()
    {
        var path = File("a.txt");
        if (Stat(path) is not { } byPath) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var byHandle = DockerUnixStat.Fstat((int)stream.SafeFileHandle.DangerousGetHandle());
        Assert.True(byHandle != null, "fstat answered null where stat answered");
        Assert.Equal(byPath.Device, byHandle!.Value.Device);
        Assert.Equal(byPath.Inode, byHandle.Value.Inode);
        Assert.NotEqual(0UL, byPath.Inode);
    }

    [Fact]
    public void TwoDifferentFiles_HaveDifferentInodes()
    {
        var a = File("a.txt");
        var b = File("b.txt");
        if (Stat(a) is not { } first) return;
        var second = Stat(b)!.Value;
        Assert.NotEqual(first.Inode, second.Inode);
        Assert.Equal(first.Device, second.Device);
    }

    [Fact]
    public void AHardLink_HasTheInodeOfItsTarget()
    {
        var target = File("target.txt");
        if (Stat(target) is not { } first) return;
        var link = Path.Combine(_dir, "link.txt");
        // .NET has no hard link API: link(2) through ln
        using (var ln = Process.Start(new ProcessStartInfo("ln", [target, link]) { RedirectStandardError = true }))
        {
            ln!.WaitForExit();
            Assert.Equal(0, ln.ExitCode);
        }
        var second = Stat(link)!.Value;
        Assert.Equal(first.Inode, second.Inode);
        Assert.Equal(first.Device, second.Device);
    }

    [Fact]
    public void TheUid_IsTheOwnerOfAFreshFile_AndTheUserOfIdMinusU()
    {
        var path = File("owned.txt");
        if (Stat(path) is not { } info) return;
        var current = DockerUnixStat.CurrentUid();
        Assert.True(current != null, "CurrentUid answered null where stat answered");
        Assert.Equal(current!.Value, info.Uid);
        using var id = Process.Start(new ProcessStartInfo("id", ["-u"]) { RedirectStandardOutput = true })!;
        var output = id.StandardOutput.ReadToEnd().Trim();
        id.WaitForExit();
        Assert.Equal(uint.Parse(output), info.Uid);
    }

    [Fact]
    public void TheDecodedType_SaysDirectoryForAFolderAndRegularForAFile()
    {
        var file = File("plain.txt");
        if (Stat(file) is not { } asFile) return;
        Assert.True(asFile.IsRegular);
        Assert.False(asFile.IsDirectory);
        var asFolder = Stat(_dir)!.Value;
        Assert.True(asFolder.IsDirectory);
        Assert.False(asFolder.IsRegular);
    }
}

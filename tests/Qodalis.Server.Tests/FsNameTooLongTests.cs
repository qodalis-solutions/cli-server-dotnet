using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>
/// A name within the contract (255 code points) that the OS file system refuses (Linux and macOS keep 255 bytes per name): the Files API answers 400
/// <c>invalid_name</c>, never a 500, and a failed move or copy leaves the source untouched. 255 four-byte characters are 1020 bytes, too long on both.
/// </summary>
public sealed class FsNameTooLongTests
{
    private const string Fs = "/api/qd/fs";
    private static readonly string TooLong = string.Concat(Enumerable.Repeat("\U0001F600", 255));

    private static void AssertTooLong(FsResponse r)
    {
        Assert.Equal(400, r.Code);
        // a batch (upload) answers with the error of its first failed item
        var code = r.ErrorCode ?? r.Json.GetProperty("results")[0].GetProperty("code").GetString();
        Assert.Equal("invalid_name", code);
        Assert.Contains("does not take a name this long", r.Text);
    }

    [Fact]
    public async Task Rename_ToATooLongName_Is400_AndKeepsTheSource()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("a.txt", "a");
        AssertTooLong(await h.PostAsync($"{Fs}/rename", new { path = h.P("a.txt"), name = TooLong }));
        Assert.True(await h.Provider.ExistsAsync(h.P("a.txt")));
    }

    [Fact]
    public async Task Mkdir_WithATooLongName_Is400()
    {
        await using var h = await FsHarness.StartAsync("os");
        AssertTooLong(await h.PostAsync($"{Fs}/mkdir", new { path = h.P(TooLong) }));
        AssertTooLong(await h.PostAsync($"{Fs}/mkdir", new { path = h.P($"ok/{TooLong}") }));
    }

    [Fact]
    public async Task Write_WithATooLongName_Is400_JsonAndRaw()
    {
        await using var h = await FsHarness.StartAsync("os");
        AssertTooLong(await h.WriteJsonAsync(TooLong, "x", ("If-None-Match", "*")));
        AssertTooLong(await h.WriteRawAsync(TooLong, "x"u8.ToArray(), ("If-None-Match", "*")));
        Assert.Empty(Directory.GetFileSystemEntries(h.Base));
    }

    [Fact]
    public async Task Upload_WithATooLongName_Is400_AlsoInMissingFolders()
    {
        await using var h = await FsHarness.StartAsync("os");
        // the form of before: path is the file's own path
        AssertTooLong(await h.UploadAsync([("path", h.P(TooLong))], [("f.txt", "x"u8.ToArray())]));
        AssertTooLong(await h.UploadAsync([("path", h.P()), ("conflict", "fail")], [(TooLong, "x"u8.ToArray())]));
        AssertTooLong(await h.UploadAsync([("path", h.P()), ("conflict", "fail"), ("relativePath", $"{TooLong}/f.txt")], [("f.txt", "x"u8.ToArray())]));
        AssertTooLong(await h.UploadAsync([("path", h.P()), ("conflict", "fail"), ("relativePath", $"ok/{TooLong}")], [("f.txt", "x"u8.ToArray())]));
        Assert.Empty(Directory.EnumerateFiles(h.Base, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Provider_MoveAndCopy_ToATooLongName_ThrowAndKeepTheSource()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("f.txt", "f");
        await h.PutAsync("dir/inner.txt", "i");
        foreach (var src in new[] { "f.txt", "dir" })
        {
            await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.MoveAsync(h.P(src), h.P(TooLong)));
            await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.CopyAsync(h.P(src), h.P(TooLong)));
        }
        Assert.True(await h.Provider.ExistsAsync(h.P("f.txt")));
        Assert.True(await h.Provider.ExistsAsync(h.P("dir/inner.txt")));
        Assert.Equal(2, Directory.GetFileSystemEntries(h.Base).Length);
    }

    [Fact]
    public async Task Provider_Writes_ToATooLongName_Throw()
    {
        await using var h = await FsHarness.StartAsync("os");
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.MkdirAsync(h.P(TooLong), true));
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.MkdirAsync(h.P(TooLong), false));
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.WriteFileAsync(h.P(TooLong), "x"));
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.WriteFileAsync(h.P(TooLong), [1]));
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.UploadFileAsync(h.P(TooLong), [1]));
        await Assert.ThrowsAsync<FileStorageNameTooLongError>(() => h.Provider.WriteStreamAsync(h.P(TooLong), new MemoryStream([1]), 1));
        Assert.Empty(Directory.GetFileSystemEntries(h.Base));
    }

    [Theory, MemberData(nameof(FsHarness.Kinds), MemberType = typeof(FsHarness))]
    public async Task A255AsciiName_WorksOnEveryStorage_WriteRenameAndMkdir(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var name = new string('a', 255);
        Assert.Equal(200, (await h.WriteJsonAsync(name, "x", ("If-None-Match", "*"))).Code);
        var etag = (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P(name))}")).Json.GetProperty("etag").GetString()!;
        Assert.Equal(200, (await h.WriteJsonAsync(name, "y", ("If-Match", etag))).Code);
        await h.PutAsync("b.txt", "b");
        Assert.Equal(200, (await h.PostAsync($"{Fs}/rename", new { path = h.P("b.txt"), name = new string('b', 255) })).Code);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/mkdir", new { path = h.P(new string('d', 255)) })).Code);
    }

    [Theory, MemberData(nameof(FsHarness.Kinds), MemberType = typeof(FsHarness))]
    public async Task A100EmojiName_IsAccepted_OrOnTheOsStorageA400(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 100));
        await h.PutAsync("a.txt", "a");
        var r = await h.PostAsync($"{Fs}/rename", new { path = h.P("a.txt"), name });
        if (kind == "os" && r.Code == 400)
        {
            AssertTooLong(r);
            Assert.True(await h.Provider.ExistsAsync(h.P("a.txt")));
        }
        else
        {
            Assert.Equal(200, r.Code);
            Assert.True(await h.Provider.ExistsAsync(h.P(name)));
        }
    }
}

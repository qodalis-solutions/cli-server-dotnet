using System.Text;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>The routes of before the contract, through the HTTP host (the answers are the contract's: <c>{ error, code }</c>, <c>{ path }</c> for mkdir, <c>{ deleted }</c> for rm).</summary>
public class FileSystemControllerTests
{
    private const string Fs = "/api/qd/fs";

    private static Task<FsHarness> Start() => FsHarness.StartAsync("in-memory");

    [Fact]
    public async Task ListDirectory_ReturnsEntries()
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("root");
        await h.Provider.WriteFileAsync("root/file.txt", "hello");
        await h.Provider.MkdirAsync("root/sub");
        var r = await h.GetAsync($"{Fs}/ls?path=root");
        Assert.Equal(200, r.Code);
        Assert.Contains("file.txt", r.Text);
        Assert.Contains("sub", r.Text);
    }

    [Fact]
    public async Task ListDirectory_Returns404_WhenNotFound()
    {
        await using var h = await Start();
        Assert.Equal(404, (await h.GetAsync($"{Fs}/ls?path=nonexistent")).Code);
    }

    [Fact]
    public async Task ReadFile_ReturnsContent_AndRefusesAFolder()
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("docs");
        await h.Provider.WriteFileAsync("docs/test.txt", "file content");
        var r = await h.GetAsync($"{Fs}/cat?path=docs/test.txt");
        Assert.Equal("file content", r.Json.GetProperty("content").GetString());
        Assert.Equal(400, (await h.GetAsync($"{Fs}/cat?path=docs")).Code);
        Assert.Equal(404, (await h.GetAsync($"{Fs}/cat?path=nope.txt")).Code);
    }

    [Fact]
    public async Task Upload_WritesTheFileAtItsFullPath()
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("reports");
        var r = await h.UploadAsync([("path", "/reports/rates.csv")], [("rates.csv", Encoding.UTF8.GetBytes("EUR,1"))]);
        Assert.Equal(200, r.Code);
        Assert.Equal("EUR,1", await h.Provider.ReadFileAsync("/reports/rates.csv"));
    }

    [Theory]
    [InlineData("/reports")]
    [InlineData("/")]
    public async Task Upload_Returns400_WithAHint_WhenThePathIsAFolder(string path)
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("reports");
        var r = await h.UploadAsync([("path", path)], [("rates.csv", Encoding.UTF8.GetBytes("EUR,1"))]);
        Assert.Equal(400, r.Code);
        Assert.Equal("is_a_directory", r.ErrorCode);
        Assert.Contains("is a folder", r.Text);
        Assert.Contains("full path", r.Text);
    }

    [Fact]
    public async Task Stat_ReturnsFileInfo_Or404()
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("dir");
        await h.Provider.WriteFileAsync("dir/file.txt", "data");
        var r = await h.GetAsync($"{Fs}/stat?path=dir/file.txt");
        Assert.Equal("file", r.Json.GetProperty("type").GetString());
        Assert.Equal("file.txt", r.Json.GetProperty("name").GetString());
        Assert.Equal(404, (await h.GetAsync($"{Fs}/stat?path=nope")).Code);
    }

    [Fact]
    public async Task Mkdir_CreatesDirectory_AlsoWhenItExists()
    {
        await using var h = await Start();
        Assert.Equal(200, (await h.PostAsync($"{Fs}/mkdir", new { path = "newdir" })).Code);
        Assert.True(await h.Provider.ExistsAsync("newdir"));
        Assert.Equal(200, (await h.PostAsync($"{Fs}/mkdir", new { path = "newdir" })).Code);
        Assert.Equal(400, (await h.PostAsync($"{Fs}/mkdir", new { path = "" })).Code);
    }

    [Fact]
    public async Task Delete_DeletesFileAndDirectory_Or404()
    {
        await using var h = await Start();
        await h.Provider.MkdirAsync("dir/sub", recursive: true);
        await h.Provider.WriteFileAsync("dir/sub/file.txt", "content");
        await h.Provider.WriteFileAsync("dir/file.txt", "content");
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path=dir/file.txt")).Code);
        Assert.False(await h.Provider.ExistsAsync("dir/file.txt"));
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path=dir")).Code);
        Assert.False(await h.Provider.ExistsAsync("dir"));
        Assert.Equal(404, (await h.DeleteAsync($"{Fs}/rm?path=nonexistent")).Code);
    }
}

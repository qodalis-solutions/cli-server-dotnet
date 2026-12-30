using System.IO.Compression;
using System.Reflection;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>A storage with only the original members of <see cref="IFileStorageProvider"/>: the rest comes from the interface's defaults. Entries and stats carry no etag or media type either.</summary>
internal sealed class MinimalProvider(IFileStorageProvider inner, int delayMs = 0) : IFileStorageProvider
{
    public string Name => "minimal";

    public async Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default)
    {
        if (delayMs > 0) await Task.Delay(delayMs, ct);
        return [.. (await inner.ListAsync(path, ct)).Select(e => new FileEntry { Name = e.Name, Type = e.Type, Size = e.Size, Modified = e.Modified, Permissions = e.Permissions })];
    }

    public Task<string> ReadFileAsync(string path, CancellationToken ct = default) => inner.ReadFileAsync(path, ct);
    public Task WriteFileAsync(string path, string content, CancellationToken ct = default) => inner.WriteFileAsync(path, content, ct);
    public Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default) => inner.WriteFileAsync(path, content, ct);

    public async Task<FileStat> StatAsync(string path, CancellationToken ct = default)
    {
        var s = await inner.StatAsync(path, ct);
        return new FileStat { Name = s.Name, Type = s.Type, Size = s.Size, Created = s.Created, Modified = s.Modified, Permissions = s.Permissions };
    }

    public Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.MkdirAsync(path, recursive, ct);
    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.RemoveAsync(path, recursive, ct);
    public Task CopyAsync(string src, string dest, CancellationToken ct = default) => inner.CopyAsync(src, dest, ct);
    public Task MoveAsync(string src, string dest, CancellationToken ct = default) => inner.MoveAsync(src, dest, ct);
    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => inner.ExistsAsync(path, ct);
    public Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default) => inner.GetDownloadStreamAsync(path, ct);
    public Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default) => inner.UploadFileAsync(path, content, ct);
}

/// <summary>Cases min-1 to min-8 of the Node CONTRACT.md: the interface's defaults give such a storage the whole API.</summary>
public class FsMinimalProviderTests
{
    private const string Fs = "/api/qd/fs";

    private static async Task<FsHarness> StartAsync(Action<FileSystemOptions>? limits = null, int delayMs = 0)
    {
        var h = await FsHarness.StartAsync("in-memory", limits, wrap: p => new MinimalProvider(p, delayMs));
        await h.Provider.MkdirAsync("/data/sub", true);
        await h.Provider.WriteFileAsync("/data/a.txt", "0123456789");
        await h.Provider.WriteFileAsync("/data/sub/Report.md", "r");
        return h;
    }

    private static string Url(string path = "/data/a.txt") => $"{Fs}/download?path={FsHarness.Q(path)}";

    [Fact]
    public void Min1_TheProviderReallyLacksTheNewMembers()
    {
        var declared = typeof(MinimalProvider).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Select(m => m.Name).ToList();
        foreach (var member in new[] { "RootsAsync", "EtagAsync", "ReadRangeAsync", "ReadBytesAsync", "WriteFileIfAsync", "WriteStreamAsync", "SearchAsync", "IdentityOfAsync" })
            Assert.DoesNotContain(member, declared);
    }

    [Fact]
    public async Task Min2_RootsDefaultToOneWritableRoot_TheEtagIsTheDefaultRule()
    {
        await using var h = await StartAsync();
        var roots = (await h.GetAsync($"{Fs}/roots")).Json.GetProperty("items");
        Assert.Equal(1, roots.GetArrayLength());
        Assert.Equal("/", roots[0].GetProperty("path").GetString());
        Assert.Equal("/", roots[0].GetProperty("name").GetString());
        Assert.True(roots[0].GetProperty("writable").GetBoolean());
        var stat = await h.Provider.StatAsync("/data/a.txt");
        var expected = FileStorageDefaults.DefaultEtag(stat.Size, stat.Modified);
        Assert.Matches("^[0-9a-f]{32}$", expected);
        var res = await h.GetAsync($"{Fs}/stat?path=/data/a.txt");
        Assert.Equal(expected, res.Json.GetProperty("etag").GetString());
        Assert.Equal($"\"{expected}\"", res.Header("ETag"));
        var listed = (await h.GetAsync($"{Fs}/ls?path=/data")).Json.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("name").GetString() == "a.txt");
        Assert.Equal(expected, listed.GetProperty("etag").GetString());
    }

    [Fact]
    public async Task Min3_RangesNotModifiedAndCat_WorkFromTheDefaults()
    {
        await using var h = await StartAsync();
        Assert.Equal("234", (await h.GetAsync(Url(), ("Range", "bytes=2-4"))).Text);
        var tail = await h.GetAsync(Url(), ("Range", "bytes=-3"));
        Assert.Equal(206, tail.Code);
        Assert.Equal("789", tail.Text);
        var etag = (await h.GetAsync(Url())).Header("ETag")!;
        Assert.Equal(304, (await h.GetAsync(Url(), ("If-None-Match", etag))).Code);
        Assert.Equal("0123456789", (await h.GetAsync($"{Fs}/cat?path=/data/a.txt")).Json.GetProperty("content").GetString());
        await using var small = await StartAsync(o => o.MaxTextBytes = 5);
        Assert.Equal(413, (await small.GetAsync($"{Fs}/cat?path=/data/a.txt")).Code);
    }

    [Fact]
    public async Task Min4_TheConditionalWrite_ComparesTheEtagThenWrites()
    {
        await using var h = await StartAsync();
        var etag = (await h.GetAsync($"{Fs}/stat?path=/data/a.txt")).Json.GetProperty("etag").GetString();
        Assert.Equal(412, (await h.WriteJsonAsync("data/a.txt", "x", ("If-Match", "\"stale\""))).Code);
        var ok = await h.WriteJsonAsync("data/a.txt", "changed-content", ("If-Match", $"\"{etag}\""));
        Assert.Equal(200, ok.Code);
        Assert.NotEqual(etag, ok.Json.GetProperty("etag").GetString());
        Assert.Equal("changed-content", await h.Provider.ReadFileAsync("/data/a.txt"));
        Assert.Equal(409, (await h.WriteJsonAsync("data/a.txt", "x", ("If-None-Match", "*"))).Code);
        Assert.Equal(200, (await h.WriteJsonAsync("data/new.txt", "new", ("If-None-Match", "*"))).Code);
    }

    [Fact]
    public async Task Min5_ConcurrentWritesWithOneIfMatch_AreSerialisedByTheDefaultLock()
    {
        await using var h = await StartAsync();
        var etag = (await h.GetAsync($"{Fs}/stat?path=/data/a.txt")).Json.GetProperty("etag").GetString();
        var results = await Task.WhenAll(new[] { "first-writer", "second-writer-longer", "third" }.Select(body => h.WriteJsonAsync("data/a.txt", body, ("If-Match", $"\"{etag}\""))));
        Assert.Equal([200, 412, 412], results.Select(r => r.Code).Order());
    }

    [Fact]
    public async Task Min6_SearchIsABoundedWalk_MaxVisitedTruncatesIt()
    {
        await using var h = await StartAsync();
        var found = await h.GetAsync($"{Fs}/search?path=/&q=report");
        Assert.Equal(["/data/sub/Report.md"], found.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
        await using var cut = await StartAsync(o => o.MaxVisited = 2);
        Assert.True((await cut.GetAsync($"{Fs}/search?path=/&q=report")).Json.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Min7_ASearchPastTheTimeout_StopsAndSaysTruncated()
    {
        await using var h = await StartAsync(o => o.SearchTimeoutMs = 40, delayMs: 25);
        Assert.True((await h.GetAsync($"{Fs}/search?path=/&q=nothing-matches")).Json.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Min8_ZipMoveCopyRenameUploadAndRm_GoThroughThePlainMembers()
    {
        await using var h = await StartAsync();
        var zip = await h.PostAsync($"{Fs}/zip", new { paths = new[] { "/data" } });
        Assert.Equal(200, zip.Code);
        using (var archive = new ZipArchive(new MemoryStream(zip.Bytes)))
            Assert.Equal(["data/", "data/a.txt", "data/sub/", "data/sub/Report.md"], archive.Entries.Select(e => e.FullName).Order());
        Assert.Equal(200, (await h.PostAsync($"{Fs}/rename", new { path = "/data/a.txt", name = "b.txt" })).Code);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/copy", new { from = new[] { "/data/b.txt" }, to = "/data/sub" })).Code);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/move", new { from = new[] { "/data/sub/b.txt" }, to = "/" })).Code);
        Assert.Equal(200, (await h.UploadAsync([("path", "/data"), ("conflict", "rename")], [("b.txt", "u"u8.ToArray())])).Code);
        Assert.True(await h.Provider.ExistsAsync("/data/b (2).txt"));
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path=/data")).Code);
        Assert.False(await h.Provider.ExistsAsync("/data"));
    }
}

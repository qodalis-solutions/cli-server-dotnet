using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.S3;
using Moq;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Security;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.S3;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>A storage whose <c>ListAsync</c> fails with a message full of internals (SQL, paths).</summary>
internal sealed class FailingListProvider(IFileStorageProvider inner) : IFileStorageProvider
{
    public string Name => inner.Name;
    public Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default) => throw new InvalidOperationException("SQLITE_ERROR: no such table: Qd_files at /srv/secret/db.sqlite");
    public Task<string> ReadFileAsync(string path, CancellationToken ct = default) => inner.ReadFileAsync(path, ct);
    public Task WriteFileAsync(string path, string content, CancellationToken ct = default) => inner.WriteFileAsync(path, content, ct);
    public Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default) => inner.WriteFileAsync(path, content, ct);
    public Task<FileStat> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
    public Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.MkdirAsync(path, recursive, ct);
    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.RemoveAsync(path, recursive, ct);
    public Task CopyAsync(string src, string dest, CancellationToken ct = default) => inner.CopyAsync(src, dest, ct);
    public Task MoveAsync(string src, string dest, CancellationToken ct = default) => inner.MoveAsync(src, dest, ct);
    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => inner.ExistsAsync(path, ct);
    public Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default) => inner.GetDownloadStreamAsync(path, ct);
    public Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default) => inner.UploadFileAsync(path, content, ct);
}

/// <summary>The review of 2026-12-30 (files-node-review): the bugs the Node reference had, which the port must not have. Cases: fs-review-*.test.ts of the Node server.</summary>
public class FsReviewTests
{
    private const string Fs = "/api/qd/fs";

    public static IEnumerable<object[]> Kinds() => FsHarness.Kinds();
    public static IEnumerable<object[]> Stores() => new[] { "in-memory", "json", "sqlite", "efcore" }.Select(k => new object[] { k });
    public static IEnumerable<object[]> SqlKinds() => new[] { "sqlite", "efcore" }.Select(k => new object[] { k });

    private static JsonNode Item(FsResponse r, int i = 0) => JsonNode.Parse(r.Text)!["results"]![i]!;

    // ----- H1: subtrees of the SQL storages are exact, case-sensitive and literal

    private static async Task<List<string>> Names(FsHarness h)
    {
        var all = new List<string>();
        async Task Walk(string dir)
        {
            foreach (var e in await h.Provider.ListAsync(dir))
            {
                var p = dir == "/" ? $"/{e.Name}" : $"{dir}/{e.Name}";
                all.Add(p);
                if (e.Type == "directory") await Walk(p);
            }
        }
        await Walk("/");
        return [.. all.OrderBy(n => n, StringComparer.Ordinal)];
    }

    private static async Task SeedSubtrees(FsHarness h)
    {
        foreach (var p in new[] { "a_b/x.txt", "acb/y.txt", "Docs/d.txt", "docs/e.txt", "%/p.txt", "zz/q.txt", "zz/r/s.txt" }) await h.PutAsync(p, p);
    }

    [Theory, MemberData(nameof(SqlKinds))]
    public async Task H1_Remove_TakesOnlyItsOwnChildren(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedSubtrees(h);
        await h.Provider.RemoveAsync("/a_b", true);
        Assert.Contains("/acb/y.txt", await Names(h));
        await h.Provider.RemoveAsync("/Docs", true);
        Assert.Contains("/docs/e.txt", await Names(h));
        await h.Provider.RemoveAsync("/%", true);
        var rest = await Names(h);
        Assert.Contains("/zz/r/s.txt", rest);
        Assert.Contains("/acb/y.txt", rest);
        Assert.DoesNotContain("/%/p.txt", rest);
    }

    [Theory, MemberData(nameof(SqlKinds))]
    public async Task H1_Move_TakesOnlyItsOwnChildren(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedSubtrees(h);
        await h.Provider.MkdirAsync("/t", true);
        await h.Provider.MoveAsync("/a_b", "/t/a_b");
        await h.Provider.MoveAsync("/Docs", "/t/Docs");
        var all = await Names(h);
        Assert.Contains("/t/a_b/x.txt", all);
        Assert.Contains("/t/Docs/d.txt", all);
        Assert.Contains("/acb/y.txt", all);
        Assert.Contains("/docs/e.txt", all);
        Assert.DoesNotContain("/t/Docs/e.txt", all);
    }

    [Theory, MemberData(nameof(SqlKinds))]
    public async Task H1_Copy_CopiesOnlyItsOwnChildren(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedSubtrees(h);
        await h.Provider.MkdirAsync("/t", true);
        await h.Provider.CopyAsync("/a_b", "/t/a_b");
        await h.Provider.CopyAsync("/Docs", "/t/Docs");
        await h.Provider.CopyAsync("/%", "/t/pct");
        var all = await Names(h);
        Assert.Equal(["/t/Docs", "/t/Docs/d.txt", "/t/a_b", "/t/a_b/x.txt", "/t/pct", "/t/pct/p.txt"], all.Where(p => p.StartsWith("/t/", StringComparison.Ordinal)));
    }

    [Theory, MemberData(nameof(SqlKinds))]
    public async Task H1_ReplacingADestinationFolder_KeepsItsCaseVariant(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("Docs/d.txt", "d");
        await h.PutAsync("t/docs/keep.txt", "k");
        await h.Provider.MkdirAsync("/t/Docs", true);
        var moved = await h.PostAsync($"{Fs}/copy", new { from = new[] { "/Docs" }, to = "/t", overwrite = true });
        Assert.Equal(200, moved.Code);
        Assert.True(await h.Provider.ExistsAsync("/t/docs/keep.txt"));
        Assert.True(await h.Provider.ExistsAsync("/t/Docs/d.txt"));
    }

    // ----- H2: canonical paths and overwrite never deleting the source

    private static async Task SeedPaths(FsHarness h)
    {
        await h.PutAsync("r/d/e/d/f.txt", "deep");
        await h.PutAsync("a/x.txt", "x");
        await h.PutAsync("b/keep.txt", "k");
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task H2a_OverwriteOntoAnAncestorOfTheSource_IsRefusedAndKeepsTheSource(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedPaths(h);
        foreach (var op in new[] { "copy", "move" })
        {
            var r = await h.PostAsync($"{Fs}/{op}", new { from = new[] { h.P("r/d/e/d") }, to = h.P("r"), overwrite = true });
            Assert.Equal(400, r.Code);
            Assert.Equal("invalid_target", Item(r)["code"]!.GetValue<string>());
            Assert.True(await h.Provider.ExistsAsync(h.P("r/d/e/d/f.txt")), op);
        }
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task H2b_DotSegments_AreRefusedOnEveryRoute(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedPaths(h);
        foreach (var p in new[] { h.P("a/./x.txt"), h.P("a/../a/x.txt"), $"{h.P("a")}/.." })
        {
            Assert.Equal("forbidden", (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(p)}")).ErrorCode);
            Assert.Equal("forbidden", (await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(p)}")).ErrorCode);
            Assert.Contains((await h.PostAsync($"{Fs}/mkdir", new { path = p })).ErrorCode, new[] { "forbidden", "invalid_name" });
            Assert.Equal("forbidden", (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(p)}")).ErrorCode);
            Assert.Equal("forbidden", (await h.GetAsync($"{Fs}/download?path={FsHarness.Q(p)}")).ErrorCode);
            Assert.Equal("forbidden", (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(p)}")).ErrorCode);
        }
        var mv = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("a/x.txt") }, to = h.P("a/."), overwrite = true });
        Assert.Equal(403, mv.Code);
        Assert.Equal("forbidden", mv.ErrorCode);
        Assert.True(await h.Provider.ExistsAsync(h.P("a/x.txt")));
        var into = await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P("r") }, to = h.P("r/x/../d/e") });
        Assert.Equal(403, into.Code);
        Assert.True(await h.Provider.ExistsAsync(h.P("r/d/e/d/f.txt")));
        // a source with a dot segment is an item error
        var src = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("a/../a") } });
        Assert.Equal(403, src.Code);
        Assert.True(await h.Provider.ExistsAsync(h.P("a/x.txt")));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task H2c_DuplicateSlashes_AreCollapsed(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await SeedPaths(h);
        Assert.Equal(200, (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("a") + "//x.txt")}")).Code);
        Assert.Equal(200, (await h.GetAsync($"{Fs}/download?path={FsHarness.Q(h.P("a") + "//x.txt")}")).Code);
    }

    [SkippableOnWindowsFact]
    public async Task H2_OsAlias_MovingOntoASymlinkAliasOfTheSourceFolder_KeepsTheSource()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("f/a/x.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(h.Base, "f", "alias"), Path.Combine(h.Base, "f", "a"));
        var r = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("f/a/x.txt") }, to = h.P("f/alias"), overwrite = true });
        Assert.Equal(400, r.Code);
        Assert.True(File.Exists(Path.Combine(h.Base, "f", "a", "x.txt")));
    }

    [SkippableOnWindowsFact]
    public async Task H2_OsAlias_CopyingAFolderIntoItselfThroughAnAlias_IsInvalidTarget()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("f/a/x.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(h.Base, "f", "alias"), Path.Combine(h.Base, "f", "a"));
        var r = await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P("f/a") }, to = h.P("f/alias") });
        Assert.Equal(400, r.Code);
        Assert.Equal("invalid_target", Item(r)["code"]!.GetValue<string>());
    }

    // ----- M1: no write through a symbolic link that leaves the root, dangling or not

    private sealed class DanglingLinks : IAsyncDisposable
    {
        public FsHarness H = null!;
        public string Outside = "";

        public static async Task<DanglingLinks> StartAsync()
        {
            var d = new DanglingLinks { H = await FsHarness.StartAsync("os") };
            d.Outside = Directory.CreateTempSubdirectory("qd-outside-").FullName;
            File.CreateSymbolicLink(Path.Combine(d.H.Base, "dangling"), Path.Combine(d.Outside, "created.txt"));
            Directory.CreateSymbolicLink(Path.Combine(d.H.Base, "danglingdir"), Path.Combine(d.Outside, "newdir"));
            // a dangling link whose target is inside the root is refused as well: it cannot be checked
            File.CreateSymbolicLink(Path.Combine(d.H.Base, "danglingin"), Path.Combine(d.H.Base, "nothing.txt"));
            return d;
        }

        public async ValueTask DisposeAsync()
        {
            await H.DisposeAsync();
            Directory.Delete(Outside, true);
        }
    }

    [SkippableOnWindowsFact]
    public async Task M1_PutWrite_ThroughADanglingLink_IsRefusedAndCreatesNothingOutside()
    {
        await using var d = await DanglingLinks.StartAsync();
        var r = await d.H.WriteJsonAsync("dangling", "pwned", ("If-None-Match", "*"));
        Assert.Equal(403, r.Code);
        Assert.False(File.Exists(Path.Combine(d.Outside, "created.txt")));
        var raw = await d.H.WriteRawAsync("dangling", [1, 2], ("If-None-Match", "*"));
        Assert.Equal(403, raw.Code);
        Assert.Empty(Directory.GetFileSystemEntries(d.Outside));
        Assert.Equal(403, (await d.H.WriteJsonAsync("danglingin", "x", ("If-None-Match", "*"))).Code);
        Assert.False(File.Exists(Path.Combine(d.H.Base, "nothing.txt")));
    }

    [SkippableOnWindowsFact]
    public async Task M1_Provider_WriteUploadStreamAndMkdir_RefuseADanglingLink()
    {
        await using var d = await DanglingLinks.StartAsync();
        var p = d.H.Provider;
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => p.WriteFileAsync(d.H.P("dangling"), "x"));
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => p.UploadFileAsync(d.H.P("dangling"), [1]));
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => p.WriteStreamAsync(d.H.P("dangling"), new MemoryStream([1]), 1));
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => p.WriteFileAsync(d.H.P("danglingdir/f.txt"), "x"));
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => p.MkdirAsync(d.H.P("danglingdir/sub"), true));
        Assert.Empty(Directory.GetFileSystemEntries(d.Outside));
    }

    [SkippableOnWindowsFact]
    public async Task M1_Service_UnconditionalWrite_UsedByMcpAndFlows_IsRefused()
    {
        await using var d = await DanglingLinks.StartAsync();
        var service = new FileService(d.H.Provider);
        await Assert.ThrowsAsync<FileStoragePermissionError>(() => service.WriteAsync(d.H.P("dangling"), [1], new FsWritePrecondition { Unconditional = true }));
        Assert.Empty(Directory.GetFileSystemEntries(d.Outside));
    }

    [SkippableOnWindowsFact]
    public async Task Sym_AWorkingLinkInsideTheRoot_ActsOnItsTarget_AndALinkOutsideIs403()
    {
        await using var h = await FsHarness.StartAsync("os");
        await h.PutAsync("real/a.txt", "inside");
        var outside = Directory.CreateTempSubdirectory("qd-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
            Directory.CreateSymbolicLink(Path.Combine(h.Base, "inlink"), Path.Combine(h.Base, "real"));
            Directory.CreateSymbolicLink(Path.Combine(h.Base, "outlink"), outside);
            var ls = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}");
            var entries = ls.Json.GetProperty("entries").EnumerateArray().ToList();
            Assert.True(entries.Single(e => e.GetProperty("name").GetString() == "inlink").GetProperty("symlink").GetBoolean());
            Assert.False(entries.Single(e => e.GetProperty("name").GetString() == "real").TryGetProperty("symlink", out _));
            Assert.Equal(200, (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("inlink/a.txt"))}")).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("outlink/secret.txt"))}")).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P("outlink"))}")).Code);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    // ----- M2: deleting the root is refused on every storage

    [Theory, MemberData(nameof(Kinds))]
    public async Task M2_DeletingTheRoot_IsInvalidTarget(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("a/x.txt", "x");
        var one = await h.DeleteAsync($"{Fs}/rm?path=/");
        Assert.Equal(400, one.Code);
        Assert.Equal("invalid_target", one.ErrorCode);
        var many = await h.PostAsync($"{Fs}/rm", new { paths = new[] { "/" } });
        Assert.Equal(400, many.Code);
        Assert.Equal("invalid_target", Item(many)["code"]!.GetValue<string>());
        Assert.True(await h.Provider.ExistsAsync(h.P("a/x.txt")));
    }

    // ----- M3: S3

    [Fact]
    public void M3_TheS3Sdk_EncodesTheCopySourceKey()
    {
        var request = new Amazon.S3.Model.CopyObjectRequest { SourceBucket = "b", SourceKey = "p/100% done.txt", DestinationBucket = "b", DestinationKey = "p/dir/x" };
        var marshalled = new Amazon.S3.Model.Internal.MarshallTransformations.CopyObjectRequestMarshaller().Marshall(request);
        var source = marshalled.Headers["x-amz-copy-source"];
        Assert.Equal("b/p/100%25%20done.txt", source.TrimStart('/'));
        var tricky = new Amazon.S3.Model.CopyObjectRequest { SourceBucket = "b", SourceKey = "a.txt?versionId=X", DestinationBucket = "b", DestinationKey = "y" };
        var trickySource = new Amazon.S3.Model.Internal.MarshallTransformations.CopyObjectRequestMarshaller().Marshall(tricky).Headers["x-amz-copy-source"];
        Assert.DoesNotContain("?versionId", trickySource);
        Assert.Contains("%3F", trickySource);
        var plus = new Amazon.S3.Model.CopyObjectRequest { SourceBucket = "b", SourceKey = "a+b#c ü.txt", DestinationBucket = "b", DestinationKey = "y" };
        var plusSource = new Amazon.S3.Model.Internal.MarshallTransformations.CopyObjectRequestMarshaller().Marshall(plus).Headers["x-amz-copy-source"];
        Assert.DoesNotContain("#", plusSource);
        Assert.DoesNotContain(" ", plusSource);
        Assert.DoesNotContain("ü", plusSource);
    }

    [Fact]
    public async Task M3_DotSegments_NeverReachAnS3Key()
    {
        var s3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        var service = new FileService(new S3FileStorageProvider(new S3ProviderOptions { Bucket = "b", Region = "us-east-1", Prefix = "p/" }, s3.Object));
        var error = await Assert.ThrowsAsync<FsApiException>(() => service.StatAsync("/../other/x"));
        Assert.Equal("forbidden", error.Code);
        await Assert.ThrowsAsync<FsApiException>(() => service.ListAsync("/a/../.."));
        s3.VerifyNoOtherCalls();
    }

    // ----- M4, M5: the usage guard

    private static FakeUsageProvider UsedAt(string path)
    {
        var provider = new FakeUsageProvider("site");
        provider.Used[path] = [new FileUsage("site", "Site Blog: 1 page", "/sites/1")];
        return provider;
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task M4_AFolderBeyondMaxVisited_SaysUsageUnknown_OnDeleteMoveAndUsage(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind, o => o.MaxVisited = 3);
        for (var i = 0; i < 6; i++) await h.PutAsync($"big/f{i}.txt", "x");
        await h.PutAsync("big/zz/late.txt", "x");
        await h.MkdirAsync("dest");
        h.Usage.Register(UsedAt(h.P("big/zz/late.txt")));
        var moved = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("big") }, to = h.P("dest") });
        Assert.Equal(200, moved.Code);
        Assert.Equal("usage_unknown", Item(moved)["warning"]!.GetValue<string>());
        await h.PutAsync("big2/sub/a.txt", "x");
        for (var i = 0; i < 6; i++) await h.PutAsync($"big2/f{i}.txt", "x");
        var removed = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("big2"))}");
        Assert.Equal(200, removed.Code);
        Assert.Equal("usage_unknown", removed.Json.GetProperty("warning").GetString());
        var usage = await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("dest/big") } });
        Assert.Equal("usage_unknown", usage.Json.GetProperty("warning").GetString());
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task M5_OverwritingAFolderOfUsedFiles_RunsTheDeleteGuard(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("src/doc", "a file called doc");
        await h.PutAsync("dest/doc/inner.txt", "used");
        var provider = UsedAt(h.P("dest/doc/inner.txt"));
        h.Usage.Register(provider);
        var refused = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("src/doc") }, to = h.P("dest"), overwrite = true });
        Assert.Equal(409, refused.Code);
        Assert.Equal("in_use", Item(refused)["code"]!.GetValue<string>());
        Assert.True(await h.Provider.ExistsAsync(h.P("src/doc")));
        Assert.True(await h.Provider.ExistsAsync(h.P("dest/doc/inner.txt")));
        var copied = await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P("src/doc") }, to = h.P("dest"), overwrite = true });
        Assert.Equal("in_use", Item(copied)["code"]!.GetValue<string>());
        Assert.Empty(provider.Removed);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task M5_OverwritingAUsedFile_TellsTheProvider_AndKeepsTheWarningOfAFailingOne(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("src/a.txt", "new");
        await h.PutAsync("dest/a.txt", "old");
        var provider = UsedAt(h.P("dest/a.txt"));
        h.Usage.Register(provider);
        var res = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("src/a.txt") }, to = h.P("dest"), overwrite = true });
        Assert.Equal(200, res.Code);
        Assert.Equal([h.P("dest/a.txt")], provider.Changed);
        // a provider that fails: the move goes through, the item carries the warning
        await h.PutAsync("src/b.txt", "new");
        await h.PutAsync("dest/b.txt", "old");
        h.Usage.Register(new FakeUsageProvider("site") { Throws = true });
        var warned = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("src/b.txt") }, to = h.P("dest"), overwrite = true });
        Assert.Equal(200, warned.Code);
        Assert.Equal("usage_unknown", Item(warned)["warning"]!.GetValue<string>());
    }

    // ----- M6: request memory limits

    [Fact]
    public async Task M6_AMultipartTextFieldOver4KiB_IsRefused_ANormalRelativePathWorks()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("up/.keep", "");
        var big = await h.UploadAsync([("path", "/up"), ("note", new string('a', 5000))], [("z.txt", [1])]);
        Assert.Equal(400, big.Code);
        Assert.False(await h.Provider.ExistsAsync("/up/z.txt"));
        var ok = await h.UploadAsync([("path", "/up"), ("relativePath", "dir/z.txt")], [("z.txt", [1])]);
        Assert.Equal(200, ok.Code);
    }

    [Fact]
    public async Task M6_AJsonWriteOverMaxTextBytes_Is413WithThatLimit_AtTheLimitItWorks()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxTextBytes = 1000);
        var over = await h.WriteJsonAsync("t.txt", new string('x', 2000), ("If-None-Match", "*"));
        Assert.Equal(413, over.Code);
        Assert.Equal("too_large", over.ErrorCode);
        Assert.Equal(1000, over.Json.GetProperty("limit").GetInt64());
        var exact = await h.WriteJsonAsync("t.txt", new string('x', 900), ("If-None-Match", "*"));
        Assert.Equal(200, exact.Code);
    }

    // ----- L1, L11: zip

    [Fact]
    public void L1_TheEffectiveZipLimits_StayInsideTheZipFormat()
    {
        var service = new FileService(new InMemoryFileStorageProvider(), new FileSystemOptions { MaxZipEntries = 1_000_000, MaxZipBytes = 100L * 1024 * 1024 * 1024 });
        Assert.Equal(65_535, service.MaxZipEntries);
        Assert.True(service.MaxZipBytes <= 4L * 1024 * 1024 * 1024);
        Assert.True(service.MaxZipBytes > 4L * 1024 * 1024 * 1024 - 128L * 1024 * 1024);
        var small = new FileService(new InMemoryFileStorageProvider(), new FileSystemOptions { MaxZipEntries = 10, MaxZipBytes = 99 });
        Assert.Equal((10, 99L), (small.MaxZipEntries, small.MaxZipBytes));
    }

    [Fact]
    public async Task L11_ZipEntryNames_AreSafeToUnpack()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.Provider.MkdirAsync("/z", true);
        await h.Provider.WriteFileAsync("/z/..\\..\\evil.txt", "e");
        await h.Provider.WriteFileAsync("/z/ok.txt", "o");
        var res = await h.PostAsync($"{Fs}/zip", new { paths = new[] { "/z" } });
        Assert.Equal(200, res.Code);
        using var archive = new ZipArchive(new MemoryStream(res.Bytes));
        var names = archive.Entries.Select(e => e.FullName).ToList();
        Assert.DoesNotContain(names, n => n.Contains('\\'));
        Assert.DoesNotContain(names, n => n.Split('/').Contains(".."));
        Assert.Contains("z/ok.txt", names);
        Assert.Contains(names, n => n.EndsWith("evil.txt", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("a/../b/x", "a/b/x")]
    [InlineData("./a//b/", "a/b/")]
    [InlineData("a\\b", "a_b")]
    [InlineData("../..", "")]
    public void L11_SafeZipName(string name, string expected) => Assert.Equal(expected, FsPaths.SafeZipName(name));

    // ----- L3: names of the folders a write creates

    [Theory, MemberData(nameof(Kinds))]
    public async Task L3_Write_AndTheLegacyUpload_RefuseABadNameOfANewParent_AndCreateNothing(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("keep/a.txt", "a");
        var put = await h.SendAsync(HttpMethod.Put, $"{Fs}/write?path={FsHarness.Q(h.P("new\u0001dir/x.txt"))}", new { content = "x" }, ("If-None-Match", "*"));
        Assert.Equal(400, put.Code);
        Assert.Equal("invalid_name", put.ErrorCode);
        var up = await h.UploadAsync([("path", h.P("trail /x.txt"))], [("x.txt", [1])]);
        Assert.Equal(400, up.Code);
        Assert.Equal("invalid_name", up.ErrorCode);
        Assert.Equal(["keep"], (await h.Provider.ListAsync(h.P())).Select(e => e.Name));
    }

    private static async Task<McpToolResult> CallTool(IMcpToolProvider provider, string name, JsonObject args)
    {
        var tools = await provider.GetToolsAsync(new McpToolContext(null, null!), default);
        return await tools.Single(t => t.Name == name).CallAsync(args, new McpToolContext(null, null!), default);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task L3_McpFsWrite_RefusesItToo_AndAnExistingFolderIsNotCheckedAgain(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("keep/a.txt", "a");
        var provider = new FileSystemMcpToolProvider(new FileService(h.Provider), true);
        var bad = await CallTool(provider, "fs_write", new JsonObject { ["path"] = h.P("bad\u0001/x.txt"), ["content"] = "x" });
        Assert.True(bad.IsError);
        Assert.Equal(["keep"], (await h.Provider.ListAsync(h.P())).Select(e => e.Name));
        var ok = await CallTool(provider, "fs_write", new JsonObject { ["path"] = h.P("keep/b.txt"), ["content"] = "x" });
        Assert.False(ok.IsError);
    }

    [Fact]
    public async Task L3_FlowWriteStep_GoesThroughTheFileServiceWhenGivenAWriter()
    {
        await using var h = await FsHarness.StartAsync("os");
        var service = new FileService(h.Provider);
        var steps = new FilesystemFlowSteps(() => h.Provider, (path, bytes, overwrite, ct) =>
            service.WriteAsync(path, bytes, overwrite ? new FsWritePrecondition { Unconditional = true } : new FsWritePrecondition { IfNoneMatch = "*" }, ct));
        var step = steps.Steps.Single(s => s.Type == "filesystem.write");
        FlowStepContext Ctx(string path) => new()
        {
            Config = new JsonObject { ["path"] = path, ["content"] = "x" },
            Context = new FlowContext { Run = new FlowRunRef("run1", "corr"), Flow = new FlowRef("f1", "w", 1) },
            IdempotencyKey = "run1:w:1",
            Caller = new QdPrincipal("flow:w", "flow:w", ["files:write"]),
            Flow = new FlowRef("f1", "w", 1),
            RunId = "run1",
            NodeId = "w",
        };
        await Assert.ThrowsAnyAsync<Exception>(() => step.Execute!(Ctx(h.P("bad\u0001/x.txt")), default));
        Assert.False(await h.Provider.ExistsAsync(h.P("bad\u0001")));
        await h.MkdirAsync("good");
        await step.Execute!(Ctx(h.P("good/x.txt")), default);
        Assert.True(await h.Provider.ExistsAsync(h.P("good/x.txt")));
    }

    // ----- L6, L7, L9, L10

    [Theory]
    [InlineData("HEAD", "/api/qd/fs/download", "files:read")]
    [InlineData("GET", "/api/qd/fs/download", "files:read")]
    [InlineData("HEAD", "/api/qd/fs/ls", "files:read")]
    [InlineData("DELETE", "/api/qd/fs/rm", "files:write")]
    public void L6_HeadDownload_NeedsOnlyFilesRead(string method, string path, string permission) =>
        Assert.Equal(permission, QdRoutePolicy.Resolve(method, path).Permission);

    [Fact]
    public async Task L7_ATicketWithoutAFlag_Is400_BeforeAnyFileAccess_AlsoForAMissingFile()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        var r = await h.GetAsync($"{Fs}/download?path=/missing.txt&ticket=abc");
        Assert.Equal(400, r.Code);
        Assert.Equal("invalid_request", r.ErrorCode);
    }

    [Fact]
    public async Task L9_A500_AnswersAGenericMessage_TheStorageTextStaysInTheLog()
    {
        await using var h = await FsHarness.StartAsync("in-memory", wrap: p => new FailingListProvider(p));
        var r = await h.GetAsync($"{Fs}/ls?path=/");
        Assert.Equal(500, r.Code);
        Assert.Equal("internal", r.ErrorCode);
        Assert.DoesNotContain("SQLITE", r.Text);
        Assert.DoesNotContain("secret", r.Text);
        var mcp = new FileSystemMcpToolProvider(new FileService(new FailingListProvider(new InMemoryFileStorageProvider())), true);
        var tool = await CallTool(mcp, "fs_list", new JsonObject { ["path"] = "/" });
        Assert.True(tool.IsError);
        Assert.DoesNotContain("SQLITE", tool.Text);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("sqlite")]
    [InlineData("efcore")]
    [InlineData("in-memory")]
    [InlineData("os")]
    public async Task L10_AMove_KeepsTheEtag_ACopyGetsANewOne(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("a/f.txt", "content");
        await h.MkdirAsync("b");
        var before = (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("a/f.txt"))}")).Json.GetProperty("etag").GetString();
        var moved = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("a/f.txt") }, to = h.P("b") });
        Assert.Equal(200, moved.Code);
        var after = (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("b/f.txt"))}")).Json.GetProperty("etag").GetString();
        Assert.Equal(before, after);
        if (kind is "json" or "sqlite" or "efcore")
        {
            await h.Provider.CopyAsync(h.P("b/f.txt"), h.P("b/g.txt"));
            var copied = (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("b/g.txt"))}")).Json.GetProperty("etag").GetString();
            Assert.NotEqual(before, copied);
        }
    }

    // ----- the walk of the usage guard, unit level

    [Fact]
    public async Task Usage_AFolderWalkThatStopsAtMaxVisited_IsUsageUnknown_AndTheOperationGoesThrough()
    {
        var storage = new InMemoryFileStorageProvider();
        for (var i = 0; i < 3; i++)
        {
            await storage.MkdirAsync($"/d/s{i}", true);
            await storage.UploadFileAsync($"/d/s{i}/f.txt", [1]);
        }
        var registry = new FileUsageRegistry();
        registry.Register(new FakeUsageProvider("site"));
        var service = new FileService(storage, new FileSystemOptions { MaxVisited = 2 }, registry);
        var (items, warning) = await service.UsagesAsync(["/d"]);
        Assert.Single(items);
        Assert.Equal("usage_unknown", warning);
        var removed = await service.RemoveAsync("/d");
        Assert.Equal("usage_unknown", removed.Warning);
        Assert.False(await storage.ExistsAsync("/d"));
    }
}

/// <summary>A fact that does not run on Windows (symbolic links need a privilege there).</summary>
public sealed class SkippableOnWindowsFactAttribute : FactAttribute
{
    public SkippableOnWindowsFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "symbolic links need a privilege on Windows";
    }

    [Theory]
    [InlineData("bytes=\u0660-\u0663")]   // Arabic-Indic digits: \d matches them, JavaScript's \d does not
    [InlineData("bytes=0-1\n")]            // $ matches before a trailing newline
    [InlineData("bytes=-3\n")]
    public void L10_TheRangeGrammarIsAsciiAndAnchoredAtTheEnd(string header)
    {
        Assert.Equal("unsatisfiable", Qodalis.Server.FileSystem.FsHttp.ParseRange(header, 10).Kind);
        Assert.Equal("range", Qodalis.Server.FileSystem.FsHttp.ParseRange("bytes=0-3", 10).Kind);
    }
}

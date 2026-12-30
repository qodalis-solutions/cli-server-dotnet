using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>The contract of the filesystem API (plugins/filesystem/CONTRACT.md of the Node server), run on every storage that needs no external service.</summary>
public class FsContractTests
{
    private const string Fs = "/api/qd/fs";

    public static IEnumerable<object[]> Kinds() => FsHarness.Kinds();

    private static async Task Seed(FsHarness h)
    {
        await h.MkdirAsync("docs");
        await h.MkdirAsync("zeta dir");
        await h.PutAsync("a.txt", "alpha");
        await h.PutAsync("B.txt", "bravo");
        await h.PutAsync("c.png", "png");
        await h.PutAsync(".hidden", "h");
        await h.PutAsync("docs/readme.md", "# hi");
    }

    // ----- roots, ls, stat, cat

    [Theory, MemberData(nameof(Kinds))]
    public async Task Roots_AreListed(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var r = await h.GetAsync($"{Fs}/roots");
        Assert.Equal(200, r.Code);
        var items = r.Json.GetProperty("items");
        Assert.True(items.GetArrayLength() >= 1);
        Assert.All(items.EnumerateArray(), i => Assert.True(i.GetProperty("writable").GetBoolean()));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Ls_WithoutPage_KeepsTheOldShape_AndWithPageIsOrdered(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await Seed(h);
        var plain = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}");
        Assert.Equal(200, plain.Code);
        Assert.Equal(6, plain.Json.GetProperty("entries").GetArrayLength());

        var paged = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&page=1&size=100");
        Assert.Equal(5, paged.Json.GetProperty("total").GetInt32());
        var names = paged.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Equal(["docs", "zeta dir", "a.txt", "B.txt", "c.png"], names);

        var second = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&page=2&size=3");
        Assert.Equal(["B.txt", "c.png"], second.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
        Assert.Equal(5, second.Json.GetProperty("total").GetInt32());

        var hidden = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&hidden=1&page=1&size=100");
        Assert.Equal(6, hidden.Json.GetProperty("total").GetInt32());
        var q = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&q=ZETA");
        Assert.Single(q.Json.GetProperty("entries").EnumerateArray());
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Ls_SortKindAndErrors(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await Seed(h);
        var bySize = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&page=1&size=100&sort=size&dir=desc");
        var files = bySize.Json.GetProperty("items").EnumerateArray().Where(e => e.GetProperty("type").GetString() == "file").Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Equal(["a.txt", "B.txt", "c.png"], files);
        var images = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&kind=image&page=1");
        Assert.Equal(["docs", "zeta dir", "c.png"], images.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
        foreach (var bad in new[] { "sort=x", "dir=x", "kind=x", "hidden=2", "page=0", "size=101", "page=x" })
        {
            var r = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P())}&{bad}");
            Assert.Equal(400, r.Code);
            Assert.Equal("invalid_request", r.ErrorCode);
        }
        Assert.Equal("invalid_request", (await h.GetAsync($"{Fs}/ls")).ErrorCode);
        Assert.Equal("not_found", (await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P("nope"))}")).ErrorCode);
        var file = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P("a.txt"))}");
        Assert.Equal(400, file.Code);
        Assert.Equal("not_a_directory", file.ErrorCode);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Stat_AndCat_CarryEtagAndMime(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("note.md", "# x");
        var stat = await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("note.md"))}");
        Assert.Equal(200, stat.Code);
        var etag = stat.Json.GetProperty("etag").GetString();
        Assert.False(string.IsNullOrEmpty(etag));
        Assert.Equal("text/markdown", stat.Json.GetProperty("mime").GetString());
        Assert.Equal($"\"{etag}\"", stat.Header("ETag"));
        var cat = await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("note.md"))}");
        Assert.Equal("# x", cat.Json.GetProperty("content").GetString());
        Assert.Equal($"\"{etag}\"", cat.Header("ETag"));
        var dir = await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P())}");
        Assert.Equal("is_a_directory", dir.ErrorCode);
    }

    [Fact]
    public async Task Cat_RefusesALargeFile_AndBinaryData()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxTextBytes = 10);
        await h.PutAsync("big.txt", new string('a', 11));
        var big = await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("big.txt"))}");
        Assert.Equal(413, big.Code);
        Assert.Equal("too_large", big.ErrorCode);
        Assert.Equal(10, big.Json.GetProperty("limit").GetInt64());
        await h.PutAsync("bin.dat", [0xff, 0xfe, 0x00, 0x80]);
        var bin = await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("bin.dat"))}");
        Assert.Equal(415, bin.Code);
        Assert.Equal("not_text", bin.ErrorCode);
    }

    // ----- write

    [Theory, MemberData(nameof(Kinds))]
    public async Task Write_Preconditions(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        // no precondition: 428, before the body is read
        var none = await h.WriteJsonAsync("w.txt", "x");
        Assert.Equal(428, none.Code);
        Assert.Equal("precondition_required", none.ErrorCode);
        var created = await h.WriteJsonAsync("w.txt", "one", ("If-None-Match", "*"));
        Assert.Equal(200, created.Code);
        var etag1 = created.Json.GetProperty("etag").GetString()!;
        Assert.Equal(3, created.Json.GetProperty("size").GetInt64());
        // create again: exists
        var again = await h.WriteJsonAsync("w.txt", "two", ("If-None-Match", "*"));
        Assert.Equal(409, again.Code);
        Assert.Equal("exists", again.ErrorCode);
        // a stale etag: 412 with the current etag
        var stale = await h.WriteJsonAsync("w.txt", "two", ("If-Match", "\"nope\""));
        Assert.Equal(412, stale.Code);
        Assert.Equal("conflict", stale.ErrorCode);
        Assert.Equal(etag1, stale.Json.GetProperty("etag").GetString());
        // the current etag: written, new etag
        var ok = await h.WriteJsonAsync("w.txt", "two!", ("If-Match", $"\"{etag1}\""));
        Assert.Equal(200, ok.Code);
        var etag2 = ok.Json.GetProperty("etag").GetString();
        Assert.NotEqual(etag1, etag2);
        // If-Match: * on an existing file passes; on a missing file it is a conflict
        Assert.Equal(200, (await h.WriteJsonAsync("w.txt", "three", ("If-Match", "*"))).Code);
        var missing = await h.WriteJsonAsync("nothing.txt", "x", ("If-Match", "*"));
        Assert.Equal(412, missing.Code);
        Assert.Equal("three", (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("w.txt"))}")).Json.GetProperty("content").GetString());
        // a raw body
        var raw = await h.WriteRawAsync("raw.bin", [1, 2, 3], ("If-None-Match", "*"));
        Assert.Equal(200, raw.Code);
        Assert.Equal(3, raw.Json.GetProperty("size").GetInt64());
        Assert.Equal(428, (await h.WriteRawAsync("raw2.bin", [1])).Code);
        // a name that breaks the rules
        var bad = await h.WriteJsonAsync("bad name .", "x", ("If-None-Match", "*"));
        Assert.Equal("invalid_name", bad.ErrorCode);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Write_ParentsAreCreated(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var res = await h.WriteRawAsync("np/q/new.txt", Encoding.UTF8.GetBytes("hello"), ("If-None-Match", "*"));
        Assert.Equal(200, res.Code);
        Assert.Equal("hello", await h.Provider.ReadFileAsync(h.P("np/q/new.txt")));
        Assert.Equal("directory", (await h.Provider.StatAsync(h.P("np/q"))).Type);
        var json = await h.WriteJsonAsync("nj/k/new.txt", "j", ("If-None-Match", "*"));
        Assert.Equal(200, json.Code);
        // a conditional write that fails its condition creates nothing
        var stale = await h.WriteJsonAsync("ns/z/none.txt", "x", ("If-Match", "\"nope\""));
        Assert.Equal(412, stale.Code);
        Assert.False(await h.Provider.ExistsAsync(h.P("ns")));
        // the legacy upload form: the path is the file's
        var legacy = await h.UploadAsync([("path", h.P("up/r/legacy.txt"))], [("legacy.txt", "L"u8.ToArray())]);
        Assert.Equal(200, legacy.Code);
        Assert.Equal("L", await h.Provider.ReadFileAsync(h.P("up/r/legacy.txt")));
        // the new form: the relativePath folders are created, the target folder must exist
        var rel = await h.UploadAsync([("path", h.P()), ("relativePath", "nu/v/rel.txt")], [("rel.txt", "R"u8.ToArray())]);
        Assert.Equal(200, rel.Code);
        Assert.Equal("R", await h.Provider.ReadFileAsync(h.P("nu/v/rel.txt")));
        var missing = await h.UploadAsync([("path", h.P("no-such-folder")), ("relativePath", "a.txt")], [("a.txt", "x"u8.ToArray())]);
        Assert.Equal(404, missing.Code);
        // a streamed (big) write
        var big = await h.WriteRawAsync("bg/h/big.bin", new byte[9 * 1024 * 1024], ("If-None-Match", "*"));
        Assert.Equal(200, big.Code);
        Assert.Equal(9 * 1024 * 1024, (await h.Provider.StatAsync(h.P("bg/h/big.bin"))).Size);
        // a new parent folder still follows the name rules
        Assert.Equal("invalid_name", (await h.WriteJsonAsync("bad./x.txt", "x", ("If-None-Match", "*"))).ErrorCode);
    }

    [Fact]
    public async Task Write_Etags_AreNotRepeated_AfterDeleteAndRecreate_OrWhenTheStoreIsMadeAgain()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"qd-etag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // json and sqlite: a file deleted and written again, and a storage whose file was deleted
            var json = Path.Combine(tmp, "fs.json");
            var sqlite = Path.Combine(tmp, "fs.db");
            var factories = new Dictionary<string, Func<IFileStorageProvider>>
            {
                ["json"] = () => new Qodalis.Server.Plugin.FileSystem.Json.JsonFileStorageProvider(new Qodalis.Server.Plugin.FileSystem.Json.JsonFileStorageProviderOptions { FilePath = json }),
                ["sqlite"] = () => new Qodalis.Server.Plugin.FileSystem.Sqlite.SqliteFileStorageProvider(new Qodalis.Server.Plugin.FileSystem.Sqlite.SqliteProviderOptions { DbPath = sqlite }),
            };
            foreach (var (kind, open) in factories)
            {
                var first = open();
                await first.WriteFileAsync("/a.png", [1]);
                var before = await first.EtagAsync("/a.png");
                await first.RemoveAsync("/a.png");
                await first.WriteFileAsync("/a.png", [2, 2]);
                Assert.NotEqual(before, await first.EtagAsync("/a.png"));
                var again = await first.EtagAsync("/a.png");
                (first as IDisposable)?.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in new[] { json, sqlite, sqlite + "-wal", sqlite + "-shm" }.Where(f => f.EndsWith(kind == "json" ? ".json" : ".db") || f.Contains(".db-"))) File.Delete(f);
                await Task.Delay(5);
                var second = open();
                await second.WriteFileAsync("/a.png", [3, 3, 3]);
                Assert.NotEqual(before, await second.EtagAsync("/a.png"));
                Assert.NotEqual(again, await second.EtagAsync("/a.png"));
                (second as IDisposable)?.Dispose();
            }
            // efcore: delete and write again
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
            connection.Open();
            var db = new Qodalis.Server.Plugin.FileSystem.EfCore.FileStorageDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Qodalis.Server.Plugin.FileSystem.EfCore.FileStorageDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            var ef = new Qodalis.Server.Plugin.FileSystem.EfCore.EfCoreFileStorageProvider(db);
            await ef.WriteFileAsync("/a.png", [1]);
            var efBefore = await ef.EtagAsync("/a.png");
            await ef.RemoveAsync("/a.png");
            await ef.WriteFileAsync("/a.png", [2, 2]);
            Assert.NotEqual(efBefore, await ef.EtagAsync("/a.png"));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Write_TooLarge()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxUploadBytes = 8);
        var raw = await h.WriteRawAsync("big.bin", new byte[9], ("If-None-Match", "*"));
        Assert.Equal(413, raw.Code);
        Assert.Equal("too_large", raw.ErrorCode);
        Assert.False(await h.Provider.ExistsAsync(h.P("big.bin")));
    }

    // ----- mkdir, rename, move, copy, rm

    [Theory, MemberData(nameof(Kinds))]
    public async Task Mkdir_IsIdempotent_AndChecksNames(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var made = await h.PostAsync($"{Fs}/mkdir", new { path = h.P("a/b") });
        Assert.Equal(200, made.Code);
        Assert.Equal(h.P("a/b"), made.Json.GetProperty("path").GetString());
        Assert.Equal(200, (await h.PostAsync($"{Fs}/mkdir", new { path = h.P("a/b") })).Code);
        Assert.Equal("invalid_name", (await h.PostAsync($"{Fs}/mkdir", new { path = h.P("a/ trailing ") })).ErrorCode);
        Assert.Equal("invalid_request", (await h.PostAsync($"{Fs}/mkdir", new { })).ErrorCode);
        Assert.Contains(h.Audit.Entries, e => e.Event == "fs.mkdir" && e.Details == h.P("a/b"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Rename_Rules(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("d/x.txt", "x");
        await h.PutAsync("d/y.txt", "y");
        var ok = await h.PostAsync($"{Fs}/rename", new { path = h.P("d/x.txt"), name = "z.txt" });
        Assert.Equal(200, ok.Code);
        Assert.Equal(h.P("d/z.txt"), ok.Json.GetProperty("path").GetString());
        var exists = await h.PostAsync($"{Fs}/rename", new { path = h.P("d/z.txt"), name = "y.txt" });
        Assert.Equal(409, exists.Code);
        Assert.Equal("exists", exists.ErrorCode);
        foreach (var name in new[] { "a/b", "..", " a", "a ", "a.", "a\\b", "" })
            Assert.Equal("invalid_name", (await h.PostAsync($"{Fs}/rename", new { path = h.P("d/z.txt"), name })).ErrorCode);
        Assert.Equal("not_found", (await h.PostAsync($"{Fs}/rename", new { path = h.P("d/none"), name = "q" })).ErrorCode);
        Assert.Equal("invalid_request", (await h.PostAsync($"{Fs}/rename", new { path = h.P("d/z.txt") })).ErrorCode);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Move_IsABatch_WithItemErrors(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.MkdirAsync("to");
        await h.PutAsync("m1.txt", "1");
        await h.PutAsync("m2.txt", "2");
        await h.PutAsync("to/m2.txt", "old");
        var r = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("m1.txt"), h.P("m2.txt"), h.P("nope.txt") }, to = h.P("to") });
        Assert.Equal(200, r.Code);
        var results = r.Json.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(3, results.Count);
        Assert.Equal(h.P("m1.txt"), results[0].GetProperty("from").GetString());
        Assert.Equal(h.P("to/m1.txt"), results[0].GetProperty("path").GetString());
        Assert.Equal("exists", results[1].GetProperty("code").GetString());
        Assert.False(results[1].TryGetProperty("path", out _));
        Assert.Equal("not_found", results[2].GetProperty("code").GetString());
        // all failed: the first error's status
        var failed = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("nope.txt") }, to = h.P("to") });
        Assert.Equal(404, failed.Code);
        // overwrite replaces
        var over = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("m2.txt") }, to = h.P("to"), overwrite = true });
        Assert.Equal(200, over.Code);
        Assert.Equal("2", (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("to/m2.txt"))}")).Json.GetProperty("content").GetString());
        // a folder into itself, and the target must be a folder
        await h.MkdirAsync("self/inner");
        var self = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("self") }, to = h.P("self/inner") });
        Assert.Equal("invalid_target", self.Json.GetProperty("results")[0].GetProperty("code").GetString());
        var notDir = await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("self") }, to = h.P("to/m1.txt") });
        Assert.Equal("not_a_directory", notDir.ErrorCode);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Copy_NumbersNameClashes(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("a.txt", "A");
        await h.PutAsync(".env", "E");
        await h.PutAsync("archive.tar.gz", "Z");
        await h.MkdirAsync("docs/sub");
        await h.PutAsync("docs/sub/in.txt", "I");
        await h.MkdirAsync("out");
        async Task<string> Copy(string rel, string to)
        {
            var r = await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P(rel) }, to = h.P(to) });
            Assert.Equal(200, r.Code);
            return r.Json.GetProperty("results")[0].GetProperty("path").GetString()!;
        }
        Assert.Equal(h.P("out/a.txt"), await Copy("a.txt", "out"));
        Assert.Equal(h.P("out/a (2).txt"), await Copy("a.txt", "out"));
        Assert.Equal(h.P("out/a (3).txt"), await Copy("a.txt", "out"));
        await Copy(".env", "out");
        Assert.Equal(h.P("out/.env (2)"), await Copy(".env", "out"));
        await Copy("archive.tar.gz", "out");
        Assert.Equal(h.P("out/archive.tar (2).gz"), await Copy("archive.tar.gz", "out"));
        await Copy("docs", "out");
        Assert.Equal(h.P("out/docs (2)"), await Copy("docs", "out"));
        Assert.Equal("I", await h.Provider.ReadFileAsync(h.P("out/docs/sub/in.txt")));
        var self = await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P("docs") }, to = h.P("docs/sub") });
        Assert.Equal("invalid_target", self.Json.GetProperty("results")[0].GetProperty("code").GetString());
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Rm_DeleteAndBatch(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("r1.txt", "1");
        await h.PutAsync("r2.txt", "2");
        await h.PutAsync("dir/f.txt", "f");
        var one = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("r1.txt"))}");
        Assert.Equal(200, one.Code);
        Assert.Equal(h.P("r1.txt"), one.Json.GetProperty("deleted").GetString());
        Assert.Equal(404, (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("r1.txt"))}")).Code);
        var many = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("r2.txt"), h.P("missing") } });
        Assert.Equal(200, many.Code);
        Assert.True(many.Json.GetProperty("results")[0].GetProperty("deleted").GetBoolean());
        // a folder with content: not recursive is is_a_directory, recursive (the default) deletes it
        var flat = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("dir"))}&recursive=0");
        Assert.Equal(400, flat.Code);
        Assert.Equal("is_a_directory", flat.ErrorCode);
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("dir"))}")).Code);
        Assert.False(await h.Provider.ExistsAsync(h.P("dir")));
    }

    [Fact]
    public async Task Rm_OfTheRoot_IsInvalidTarget()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("keep.txt", "k");
        var r = await h.DeleteAsync($"{Fs}/rm?path=/");
        Assert.Equal(400, r.Code);
        Assert.Equal("invalid_target", r.ErrorCode);
        Assert.True(await h.Provider.ExistsAsync("/keep.txt"));
    }

    // ----- batches

    [Fact]
    public async Task Batches_RefuseBadLists()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.MkdirAsync("to");
        foreach (var from in new object?[] { null, Array.Empty<string>(), "x", new[] { "" }, 5 })
        {
            var r = await h.PostAsync($"{Fs}/move", new { from, to = "/to" });
            Assert.Equal(400, r.Code);
            Assert.Equal("invalid_request", r.ErrorCode);
            Assert.False(r.Json.TryGetProperty("results", out _));
        }
        Assert.Equal(400, (await h.PostAsync($"{Fs}/rm", new { paths = Enumerable.Range(0, 1001).Select(i => $"/x{i}").ToArray() })).Code);
        var ok = await h.PostAsync($"{Fs}/rm", new { paths = Enumerable.Range(0, 1000).Select(i => $"/x{i}").ToArray() });
        Assert.Equal(404, ok.Code);
        Assert.Equal(1000, ok.Json.GetProperty("results").GetArrayLength());
    }

    // ----- audit

    [Fact]
    public async Task Audit_WritesOneEntryPerChange_NeverTheContent()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.MkdirAsync("to");
        await h.WriteJsonAsync("a.txt", "SECRET-BODY", ("If-None-Match", "*"));
        Assert.Equal("fs.write", h.Audit.Entries[^1].Event);
        Assert.Equal("/a.txt (11 bytes)", h.Audit.Entries[^1].Details);
        await h.WriteJsonAsync("a.txt", "x");
        Assert.Single(h.Audit.Entries);
        await h.PostAsync($"{Fs}/copy", new { from = new[] { "/a.txt" }, to = "/to" });
        Assert.Equal("fs.copy", h.Audit.Entries[^1].Event);
        Assert.Equal("1 of 1 into /to: /a.txt", h.Audit.Entries[^1].Details);
        await h.PostAsync($"{Fs}/move", new { from = new[] { "/nope" }, to = "/to" });
        await h.PostAsync($"{Fs}/rename", new { path = "/a.txt", name = "b.txt" });
        Assert.Equal("/a.txt -> /b.txt", h.Audit.Entries[^1].Details);
        await h.DeleteAsync($"{Fs}/rm?path=/b.txt");
        Assert.Equal(["fs.write", "fs.copy", "fs.rename", "fs.delete"], h.Audit.Entries.Select(e => e.Event));
        // reads and tickets write nothing
        await h.GetAsync($"{Fs}/ls?path=/");
        await h.PostAsync($"{Fs}/ticket", new { });
        Assert.Equal(4, h.Audit.Entries.Count);
        Assert.DoesNotContain(h.Audit.Entries, e => e.Details!.Contains("SECRET"));
    }

    // ----- download

    [Theory, MemberData(nameof(Kinds))]
    public async Task Download_EtagRangesAndHeaders(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("d.txt", "0123456789");
        var url = $"{Fs}/download?path={FsHarness.Q(h.P("d.txt"))}";
        var full = await h.GetAsync(url);
        Assert.Equal(200, full.Code);
        Assert.Equal("0123456789", full.Text);
        Assert.Equal("bytes", full.Header("Accept-Ranges"));
        Assert.Contains("attachment", full.Header("Content-Disposition"));
        Assert.StartsWith("text/plain", full.Header("Content-Type"));
        var etag = full.Header("ETag")!;
        Assert.Equal(304, (await h.GetAsync(url, ("If-None-Match", etag))).Code);
        var part = await h.GetAsync(url, ("Range", "bytes=2-4"));
        Assert.Equal(206, part.Code);
        Assert.Equal("234", part.Text);
        Assert.Equal("bytes 2-4/10", part.Header("Content-Range"));
        Assert.Equal("789", (await h.GetAsync(url, ("Range", "bytes=-3"))).Text);
        Assert.Equal("89", (await h.GetAsync(url, ("Range", "bytes=8-"))).Text);
        foreach (var bad in new[] { "bytes=20-30", "bytes=0-1,3-4", "bytes=5-2", "bytes=-0", "bytes=abc", "nonsense" })
            Assert.Equal(416, (await h.GetAsync(url, ("Range", bad))).Code);
        Assert.Equal("bytes */10", (await h.GetAsync(url, ("Range", "bytes=20-30"))).Header("Content-Range"));
        // If-Range with a different etag: the whole file
        var whole = await h.GetAsync(url, ("Range", "bytes=2-4"), ("If-Range", "\"other\""));
        Assert.Equal(200, whole.Code);
        Assert.Equal("0123456789", whole.Text);
        var inline = await h.GetAsync(url + "&inline=1");
        Assert.Equal("inline", inline.Header("Content-Disposition"));
        Assert.Contains("sandbox", inline.Header("Content-Security-Policy"));
        Assert.Equal("nosniff", inline.Header("X-Content-Type-Options"));
        var both = await h.GetAsync(url + "&inline=1&attachment=1");
        Assert.Contains("attachment", both.Header("Content-Disposition"));
        Assert.Equal(400, (await h.GetAsync($"{Fs}/download?path={FsHarness.Q(h.P())}")).Code);
    }

    [Fact]
    public async Task Download_PdfInlineHasNoSandbox_AndTicketRules()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("a.pdf", "%PDF-1.4");
        var inline = await h.GetAsync($"{Fs}/download?path=/a.pdf&inline=1");
        Assert.DoesNotContain("sandbox", inline.Header("Content-Security-Policy"));
        // a ticket needs exactly one of inline=1 / attachment=1, checked before the file is looked up
        var neither = await h.GetAsync($"{Fs}/download?path=/missing.pdf&ticket=abc");
        Assert.Equal(400, neither.Code);
        Assert.Equal("invalid_request", neither.ErrorCode);
        var ticket = (await h.PostAsync($"{Fs}/ticket", new { })).Json;
        Assert.Equal(300, ticket.GetProperty("expiresIn").GetInt32());
        var ok = await h.GetAsync($"{Fs}/download?path=/a.pdf&inline=1&ticket={ticket.GetProperty("ticket").GetString()}");
        Assert.Equal(200, ok.Code);
        Assert.Equal("no-referrer", ok.Header("Referrer-Policy"));
        Assert.Contains("private", ok.Header("Cache-Control"));
        Assert.Contains("max-age=300", ok.Header("Cache-Control"));
    }

    // ----- upload

    [Theory, MemberData(nameof(Kinds))]
    public async Task Upload_LegacyForm_AndMultiFileWithRelativePathsAndConflicts(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        var single = await h.UploadAsync([("path", h.P("one.txt"))], [("one.txt", Encoding.UTF8.GetBytes("1"))]);
        Assert.True(single.Code == 200, single.Text);
        Assert.Equal(h.P("one.txt"), single.Json.GetProperty("path").GetString());
        Assert.Equal(1, single.Json.GetProperty("size").GetInt64());
        await h.MkdirAsync("up");
        var multi = await h.UploadAsync(
            [("path", h.P("up")), ("conflict", "fail"), ("relativePath", "pics/a.txt"), ("relativePath", "b.txt")],
            [("a.txt", Encoding.UTF8.GetBytes("a")), ("b.txt", Encoding.UTF8.GetBytes("b"))]);
        Assert.Equal(200, multi.Code);
        var results = multi.Json.GetProperty("results");
        Assert.Equal("pics/a.txt", results[0].GetProperty("from").GetString());
        Assert.Equal(h.P("up/pics/a.txt"), results[0].GetProperty("path").GetString());
        Assert.False(string.IsNullOrEmpty(results[0].GetProperty("etag").GetString()));
        Assert.Equal("b", await h.Provider.ReadFileAsync(h.P("up/b.txt")));
        // conflict=fail: nothing stored, 409
        var fail = await h.UploadAsync([("path", h.P("up")), ("conflict", "fail")], [("b.txt", Encoding.UTF8.GetBytes("B"))]);
        Assert.Equal(409, fail.Code);
        Assert.Equal("exists", fail.Json.GetProperty("results")[0].GetProperty("code").GetString());
        // rename gets a numbered name, replace overwrites
        var renamed = await h.UploadAsync([("path", h.P("up")), ("conflict", "rename")], [("b.txt", Encoding.UTF8.GetBytes("B2"))]);
        Assert.Equal(h.P("up/b (2).txt"), renamed.Json.GetProperty("results")[0].GetProperty("path").GetString());
        var replaced = await h.UploadAsync([("path", h.P("up")), ("conflict", "replace")], [("b.txt", Encoding.UTF8.GetBytes("B3"))]);
        Assert.Equal(200, replaced.Code);
        Assert.Equal("B3", await h.Provider.ReadFileAsync(h.P("up/b.txt")));
        // bad input
        Assert.Equal("invalid_request", (await h.UploadAsync([("path", h.P("up")), ("conflict", "x")], [("q.txt", [1])])).ErrorCode);
        Assert.Equal("invalid_request", (await h.UploadAsync([], [("q.txt", [1])])).ErrorCode);
        Assert.Equal("invalid_request", (await h.UploadAsync([("path", h.P("up"))], [])).ErrorCode);
        var bad = await h.UploadAsync([("path", h.P("up")), ("conflict", "fail"), ("relativePath", "../x.txt")], [("x.txt", [1])]);
        Assert.Equal(400, bad.Code);
        Assert.Equal("invalid_name", bad.Json.GetProperty("results")[0].GetProperty("code").GetString());
        Assert.Contains(h.Audit.Entries, e => e.Event == "fs.upload" && e.Details!.Contains("2 of 2 files into"));
    }

    [Fact]
    public async Task Upload_Limits()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => { o.MaxUploadBytes = 4; o.MaxUploadFiles = 2; o.MaxUploadTotalBytes = 6; });
        var big = await h.UploadAsync([("path", "/big.bin")], [("big.bin", new byte[5])]);
        Assert.Equal(413, big.Code);
        Assert.Equal("too_large", big.ErrorCode);
        Assert.False(await h.Provider.ExistsAsync("/big.bin"));
        var many = await h.UploadAsync([("path", "/"), ("conflict", "fail")], [("1", [1]), ("2", [1]), ("3", [1])]);
        Assert.Equal(400, many.Code);
        Assert.Equal("too_many_files", many.ErrorCode);
        var total = await h.UploadAsync([("path", "/"), ("conflict", "fail")], [("t1", new byte[4]), ("t2", new byte[4])]);
        Assert.Equal(413, total.Code);
        Assert.False(await h.Provider.ExistsAsync("/t1"));
    }

    // ----- zip

    [Theory, MemberData(nameof(Kinds))]
    public async Task Zip_StoresRelativeNames(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("p/a.txt", "AAA");
        await h.PutAsync("p/sub/b.txt", "BB");
        await h.MkdirAsync("p/empty");
        var r = await h.PostAsync($"{Fs}/zip", new { paths = new[] { h.P("p") } });
        Assert.Equal(200, r.Code);
        Assert.Equal("application/zip", r.Header("Content-Type"));
        Assert.Contains("p.zip", r.Header("Content-Disposition"));
        using var archive = new ZipArchive(new MemoryStream(r.Bytes));
        var names = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
        Assert.Equal(["p/", "p/a.txt", "p/empty/", "p/sub/", "p/sub/b.txt"], names);
        using var reader = new StreamReader(archive.GetEntry("p/sub/b.txt")!.Open());
        Assert.Equal("BB", await reader.ReadToEndAsync());
        Assert.Equal("AAA", await new StreamReader(archive.GetEntry("p/a.txt")!.Open()).ReadToEndAsync());
    }

    [Fact]
    public async Task Zip_Limits_AndInvalidTargets()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxZipEntries = 2);
        await h.PutAsync("z/1.txt", "1");
        await h.PutAsync("z/2.txt", "2");
        var tooMany = await h.PostAsync($"{Fs}/zip", new { paths = new[] { "/z" } });
        Assert.Equal(413, tooMany.Code);
        Assert.Equal("too_large", tooMany.ErrorCode);
        Assert.Equal("invalid_target", (await h.PostAsync($"{Fs}/zip", new { paths = new[] { "/" } })).ErrorCode);
        Assert.Equal("invalid_request", (await h.PostAsync($"{Fs}/zip", new { paths = Array.Empty<string>() })).ErrorCode);
    }

    // ----- search

    [Theory, MemberData(nameof(Kinds))]
    public async Task Search_IsPaged_AndFindsBelowTheRoot(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("s/Report one.txt", "1");
        await h.PutAsync("s/deep/report two.txt", "2");
        await h.PutAsync("s/other.txt", "3");
        var r = await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P("s"))}&q=REPORT");
        Assert.Equal(200, r.Code);
        Assert.Equal(2, r.Json.GetProperty("total").GetInt32());
        Assert.False(r.Json.GetProperty("truncated").GetBoolean());
        Assert.Equal(h.P("s/deep/report two.txt"), r.Json.GetProperty("items")[0].GetProperty("path").GetString());
        var paged = await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P("s"))}&q=report&page=2&size=1");
        Assert.Equal(1, paged.Json.GetProperty("items").GetArrayLength());
        Assert.Equal(400, (await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P("s"))}")).Code);
        Assert.Equal(400, (await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P("s"))}&q=%20")).Code);
    }

    [Fact]
    public async Task Search_StopsAtTheVisitLimit()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxVisited = 3);
        for (var i = 0; i < 6; i++) await h.PutAsync($"v/f{i}.txt", "x");
        var r = await h.GetAsync($"{Fs}/search?path=/v&q=f");
        Assert.True(r.Json.GetProperty("truncated").GetBoolean());
        Assert.True(r.Json.GetProperty("total").GetInt32() <= 3);
    }

    // ----- usage

    [Fact]
    public async Task Usage_BlocksDeleteAndFollowsMoves()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("site/logo.png", "png");
        await h.PutAsync("free.txt", "f");
        var provider = new FakeUsageProvider("site");
        provider.Used["/site/logo.png"] = [new FileUsage("site", "Site Blog: 3 pages", "/site/blog")];
        h.Usage.Register(provider);

        var usage = await h.PostAsync($"{Fs}/usage", new { paths = new[] { "/site", "/free.txt" } });
        Assert.Equal(200, usage.Code);
        Assert.Equal("/site/logo.png", usage.Json.GetProperty("items")[0].GetProperty("usages").GetArrayLength() == 1 ? "/site/logo.png" : "");
        Assert.Equal(0, usage.Json.GetProperty("items")[1].GetProperty("usages").GetArrayLength());

        var blocked = await h.DeleteAsync($"{Fs}/rm?path=/site");
        Assert.Equal(409, blocked.Code);
        Assert.Equal("in_use", blocked.ErrorCode);
        Assert.Equal("/site/logo.png", blocked.Json.GetProperty("usages")[0].GetProperty("path").GetString());
        Assert.True(await h.Provider.ExistsAsync("/site/logo.png"));

        // a move tells the provider; the rename of the folder follows each used file
        var renamed = await h.PostAsync($"{Fs}/rename", new { path = "/site", name = "web" });
        Assert.Equal(200, renamed.Code);
        Assert.Equal([("/site/logo.png", "/web/logo.png")], provider.Moved);
        provider.Used.Clear();
        provider.Used["/web/logo.png"] = [new FileUsage("site", "x")];
        var forced = await h.DeleteAsync($"{Fs}/rm?path=/web&force=1");
        Assert.Equal(200, forced.Code);
        Assert.Equal(["/web/logo.png"], provider.Removed);
        Assert.False(await h.Provider.ExistsAsync("/web"));
    }

    [Fact]
    public async Task Usage_AFailingProviderWarns_AndNeverBlocks()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("a.txt", "a");
        var provider = new FakeUsageProvider("site") { Throws = true };
        h.Usage.Register(provider);
        var usage = await h.PostAsync($"{Fs}/usage", new { paths = new[] { "/a.txt" } });
        Assert.Equal("usage_unknown", usage.Json.GetProperty("warning").GetString());
        var deleted = await h.DeleteAsync($"{Fs}/rm?path=/a.txt");
        Assert.Equal(200, deleted.Code);
        Assert.Equal("usage_unknown", deleted.Json.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task Usage_OnChanged_AfterAnOverwrite()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("a.txt", "a");
        var provider = new FakeUsageProvider("site");
        provider.Used["/a.txt"] = [new FileUsage("site", "x")];
        h.Usage.Register(provider);
        var etag = (await h.GetAsync($"{Fs}/stat?path=/a.txt")).Json.GetProperty("etag").GetString();
        await h.WriteJsonAsync("a.txt", "b", ("If-Match", $"\"{etag}\""));
        Assert.Equal(["/a.txt"], provider.Changed);
    }

    // ----- read-only, disabled, service

    [Fact]
    public async Task ReadOnly_Writes_AreForbidden()
    {
        await using var h = await FsHarness.StartAsync("in-memory", readOnly: true);
        var roots = await h.GetAsync($"{Fs}/roots");
        Assert.False(roots.Json.GetProperty("items")[0].GetProperty("writable").GetBoolean());
        var write = await h.WriteJsonAsync("a.txt", "x", ("If-None-Match", "*"));
        Assert.Equal(403, write.Code);
        Assert.Equal("forbidden", write.ErrorCode);
        Assert.Equal(403, (await h.PostAsync($"{Fs}/mkdir", new { path = "/d" })).Code);
        Assert.Equal(200, (await h.GetAsync($"{Fs}/ls?path=/")).Code);
    }

    [Fact]
    public async Task TheServiceAndTheUsageRegistry_AreSharedAsPluginServices()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        var services = h.Services.GetRequiredService<Qodalis.Server.Plugins.QdPluginServices>();
        Assert.NotNull(services.Get<FileService>("filesystem.files"));
        Assert.Same(h.Usage, services.Get<FileUsageRegistry>("filesystem.usage"));
        await h.PutAsync("shared.txt", "s");
        var stat = await services.Get<FileService>("filesystem.files")!.StatAsync("/shared.txt");
        Assert.Equal(1, stat.Size);
    }

    [Fact]
    public async Task TheLimitsAreSettingsOfTheFilesystemConfigProvider()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        var options = h.Services.GetRequiredService<FileSystemOptions>();
        Assert.Equal(FileSystemOptions.DefaultMaxUploadBytes, options.MaxUploadBytes);
        options.MaxUploadBytes = 2;
        var r = await h.WriteRawAsync("x.bin", new byte[3], ("If-None-Match", "*"));
        Assert.Equal(413, r.Code);
    }
}

public class FsUnitTests
{
    [Theory]
    [InlineData("a.txt", 2, "a (2).txt")]
    [InlineData(".env", 2, ".env (2)")]
    [InlineData("archive.tar.gz", 3, "archive.tar (3).gz")]
    [InlineData("noext", 2, "noext (2)")]
    public void NumberedName_FollowsTheContract(string name, int n, string expected) => Assert.Equal(expected, FsPaths.NumberedName(name, n));

    [Fact]
    public void NumberedName_OfAFolder_AppendsTheNumber() => Assert.Equal("docs.v1 (2)", FsPaths.NumberedName("docs.v1", 2, isFile: false));

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" a")]
    [InlineData("a ")]
    [InlineData("a.")]
    [InlineData("")]
    [InlineData("a\u0000b")]
    [InlineData("a\u0085b")]
    [InlineData("a\u001fb")]
    public void InvalidNames_AreRefused(string name) => Assert.Equal("invalid_name", Assert.Throws<FsApiException>(() => FsPaths.AssertValidName(name)).Code);

    [Fact]
    public void NameLength_IsCountedInCodePoints()
    {
        FsPaths.AssertValidName(new string('a', 255));
        Assert.Throws<FsApiException>(() => FsPaths.AssertValidName(new string('a', 256)));
        // 255 emoji are 510 UTF-16 units but 255 code points
        FsPaths.AssertValidName(string.Concat(Enumerable.Repeat("\U0001F600", 255)));
        Assert.Throws<FsApiException>(() => FsPaths.AssertValidName(string.Concat(Enumerable.Repeat("\U0001F600", 256))));
        FsPaths.AssertValidName("..a");
        FsPaths.AssertValidName(".hidden");
        FsPaths.AssertValidName("sp ace.txt");
    }

    [Theory]
    [InlineData("a.txt", "text/plain")]
    [InlineData("A.PNG", "image/png")]
    [InlineData("x.pdf", "application/pdf")]
    [InlineData("noext", "application/octet-stream")]
    [InlineData(".png", "application/octet-stream")]
    public void Mime_FollowsTheExtension(string name, string mime) => Assert.Equal(mime, FileMime.Of(name));

    [Fact]
    public void DefaultEtag_IsTheFirst32HexOfTheSha256()
    {
        var etag = FileStorageDefaults.DefaultEtag(3, "2026-01-01T00:00:00.000Z");
        Assert.Equal(32, etag.Length);
        Assert.Matches("^[0-9a-f]{32}$", etag);
        Assert.NotEqual(etag, FileStorageDefaults.DefaultEtag(4, "2026-01-01T00:00:00.000Z"));
    }

    [Theory]
    [InlineData("bytes=0-0", 10, "range", 0, 0)]
    [InlineData("bytes=5-", 10, "range", 5, 9)]
    [InlineData("bytes=-3", 10, "range", 7, 9)]
    [InlineData("bytes=0-99", 10, "range", 0, 9)]
    [InlineData("items=0-1", 10, "none", 0, 0)]
    [InlineData("bytes=0-1", 0, "unsatisfiable", 0, 0)]
    [InlineData("bytes=10-", 10, "unsatisfiable", 0, 0)]
    [InlineData("bytes=1-2,4-5", 10, "unsatisfiable", 0, 0)]
    [InlineData("bytes= 1-2", 10, "unsatisfiable", 0, 0)]
    public void Range_Grammar(string header, long size, string kind, long start, long end)
    {
        var r = FsHttp.ParseRange(header, size);
        Assert.Equal(kind, r.Kind);
        if (kind == "range") Assert.Equal((start, end), (r.Start, r.End));
    }

    [Theory]
    [InlineData("in-memory")]
    [InlineData("json")]
    [InlineData("sqlite")]
    [InlineData("efcore")]
    [InlineData("os")]
    public async Task Etags_ChangeOnEveryWrite_EvenWithTheSameSizeAndTime(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("e.txt", "aaaa");
        var one = await h.Provider.EtagAsync(h.P("e.txt"));
        await h.PutAsync("e.txt", "bbbb");
        var two = await h.Provider.EtagAsync(h.P("e.txt"));
        Assert.NotEqual(one, two);
        // list and stat agree with etag
        var stat = await h.Provider.StatAsync(h.P("e.txt"));
        Assert.Equal(two, stat.Etag ?? two);
    }

    [Theory]
    [InlineData("in-memory")]
    [InlineData("json")]
    [InlineData("sqlite")]
    [InlineData("efcore")]
    public async Task Providers_StoreTheBytesAsWritten(string kind)
    {
        await using var h = await FsHarness.StartAsync(kind);
        byte[] bytes = [0, 1, 2, 0xff, 0xfe, 0x80, 0xc3, 0x28];
        await h.PutAsync("b.bin", bytes);
        Assert.Equal(bytes, await h.Provider.ReadBytesAsync(h.P("b.bin"), 100));
        Assert.Equal(bytes[2..5], await ReadAll(await h.Provider.ReadRangeAsync(h.P("b.bin"), 2, 4)));
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        await using (stream)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            return ms.ToArray();
        }
    }
}

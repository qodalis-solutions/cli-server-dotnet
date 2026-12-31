using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>Cases sym-2, sym-3 and fs-1 of the Node CONTRACT.md (OS storage), and mcp-1 (the MCP fs tools).</summary>
public class FsLinksAndMcpTests
{
    private const string Fs = "/api/qd/fs";

    /// <summary>An OS storage with a file and a folder outside the root, and links inside it: to the outside file, the outside folder and an inner folder.</summary>
    private static async Task<(FsHarness H, string Outside)> LinkedAsync()
    {
        var h = await FsHarness.StartAsync("os");
        var outside = Directory.CreateTempSubdirectory("qd-outside-").FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top secret");
        await h.PutAsync("inside/real.txt", "real");
        await h.PutAsync("inside/target/t.txt", "t");
        Directory.CreateSymbolicLink(Path.Combine(h.Base, "inside", "link-dir"), outside);
        File.CreateSymbolicLink(Path.Combine(h.Base, "inside", "link-file"), Path.Combine(outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(h.Base, "inside", "link-inner"), Path.Combine(h.Base, "inside", "target"));
        return (h, outside);
    }

    [SkippableOnWindowsFact]
    public async Task Sym1_LsMarksLinks_ReadingThroughOneThatLeavesTheRootIs403()
    {
        var (h, outside) = await LinkedAsync();
        await using var _ = h;
        try
        {
            var ls = await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P("inside"))}");
            var links = ls.Json.GetProperty("entries").EnumerateArray().Where(e => e.TryGetProperty("symlink", out var s) && s.GetBoolean()).Select(e => e.GetProperty("name").GetString()).Order();
            Assert.Equal(["link-dir", "link-file", "link-inner"], links);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P("inside/link-file"))}")).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/ls?path={FsHarness.Q(h.P("inside/link-dir"))}")).Code);
        }
        finally { Directory.Delete(outside, true); }
    }

    [SkippableOnWindowsFact]
    public async Task Sym2_ZipLeavesLinksOut_SelectingALinkIs400InvalidTarget()
    {
        var (h, outside) = await LinkedAsync();
        await using var _ = h;
        try
        {
            var res = await h.PostAsync($"{Fs}/zip", new { paths = new[] { h.P("inside") } });
            Assert.Equal(200, res.Code);
            using var archive = new ZipArchive(new MemoryStream(res.Bytes));
            Assert.Equal(["inside/", "inside/real.txt", "inside/target/", "inside/target/t.txt"], archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
            foreach (var entry in archive.Entries.Where(e => e.Length > 0))
            {
                using var reader = new StreamReader(entry.Open());
                Assert.NotEqual("top secret", await reader.ReadToEndAsync());
            }
            var link = await h.PostAsync($"{Fs}/zip", new { paths = new[] { h.P("inside/link-file") } });
            Assert.Equal(400, link.Code);
            Assert.Equal("invalid_target", link.ErrorCode);
        }
        finally { Directory.Delete(outside, true); }
    }

    [SkippableOnWindowsFact]
    public async Task Sym3_SearchDoesNotWalkIntoALinkedFolder()
    {
        var (h, outside) = await LinkedAsync();
        await using var _ = h;
        try
        {
            var none = await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P())}&q=secret");
            Assert.Equal(200, none.Code);
            Assert.Equal(0, none.Json.GetProperty("total").GetInt32());
            var t = await h.GetAsync($"{Fs}/search?path={FsHarness.Q(h.P())}&q=t.txt");
            Assert.Equal([h.P("inside/target/t.txt")], t.Json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
        }
        finally { Directory.Delete(outside, true); }
    }

    [SkippableOnWindowsFact]
    public async Task Fs1_EveryRouteRefusesAPathOutsideTheStorage_With403()
    {
        await using var h = await FsHarness.StartAsync("os");
        var outside = Directory.CreateTempSubdirectory("qd-outside-").FullName;
        try
        {
            var secret = Path.Combine(outside, "secret.txt");
            File.WriteAllText(secret, "secret");
            var q = FsHarness.Q(secret);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/cat?path={q}")).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/stat?path={q}")).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/download?path={q}&attachment=1")).Code);
            using (var put = new HttpRequestMessage(HttpMethod.Put, $"{Fs}/write?path={Uri.EscapeDataString(Path.Combine(outside, "new.txt"))}") { Content = new ByteArrayContent("x"u8.ToArray()) })
            {
                put.Headers.TryAddWithoutValidation("If-None-Match", "*");
                Assert.Equal(403, (int)(await h.Client.SendAsync(put)).StatusCode);
            }
            Assert.Equal(403, (await h.PostAsync($"{Fs}/rename", new { path = secret, name = "x" })).Code);
            Assert.Equal(403, (await h.PostAsync($"{Fs}/move", new { from = new[] { secret }, to = h.P() })).Code);
            Assert.Equal(403, (await h.PostAsync($"{Fs}/copy", new { from = new[] { secret }, to = h.P() })).Code);
            Assert.Equal(403, (await h.PostAsync($"{Fs}/zip", new { paths = new[] { secret } })).Code);
            Assert.Equal(403, (await h.GetAsync($"{Fs}/search?path={FsHarness.Q(outside)}&q=secret")).Code);
            Assert.Equal(403, (await h.DeleteAsync($"{Fs}/rm?path={q}")).Code);
            Assert.True(File.Exists(secret));
            Assert.False(File.Exists(Path.Combine(outside, "new.txt")));
            Assert.Equal(403, (await h.GetAsync($"{Fs}/cat?path={FsHarness.Q(h.P() + "/../" + Path.GetFileName(outside) + "/secret.txt")}")).Code);
        }
        finally { Directory.Delete(outside, true); }
    }

    // ----- mcp-1

    [Fact]
    public async Task Mcp1_MoveAndCopyAreDestructiveOnlyWhenTheyOverwrite_SoAConversationGrantNeverCoversAnOverwrite()
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            qd.AddFileSystem(o => o.UseInMemory());
            qd.AddMcp();
        });
        var tools = h.Host.Services.GetRequiredService<Qodalis.Server.Tools.IQdTools>();
        foreach (var name in new[] { "fs_move", "fs_copy" })
        {
            Assert.Equal(Qodalis.Server.Tools.QdToolClass.Change, await tools.ClassifyAsync(null, name, new() { ["from"] = new System.Text.Json.Nodes.JsonArray("/a"), ["to"] = "/b" }));
            Assert.Equal(Qodalis.Server.Tools.QdToolClass.Change, await tools.ClassifyAsync(null, name, new() { ["from"] = new System.Text.Json.Nodes.JsonArray("/a"), ["to"] = "/b", ["overwrite"] = false }));
            Assert.Equal(Qodalis.Server.Tools.QdToolClass.Destructive, await tools.ClassifyAsync(null, name, new() { ["from"] = new System.Text.Json.Nodes.JsonArray("/a"), ["to"] = "/b", ["overwrite"] = true }));
        }
    }

    [Fact]
    public async Task Mcp1_TheFsTools_ShareTheServiceOfTheRoutes()
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            qd.AddFileSystem(o => o.UseInMemory());
            qd.AddMcp();
        });
        var site = new FakeUsageProvider("site");
        site.Used["/docs/b.txt"] = [new FileUsage("site", "Site Blog: 1 pages")];
        h.Host.Services.GetRequiredService<FileUsageRegistry>().Register(site);

        var tools = await Mcp.ToolsAsync(h.Client);
        foreach (var name in new[] { "fs_write", "fs_rename", "fs_move", "fs_copy", "fs_search", "fs_usage" })
            Assert.Contains(tools, t => t.GetProperty("name").GetString() == name);

        async Task<JsonElementResult> Call(string name, object args) => new(await Mcp.CallAsync(h.Client, name, args));

        await Call("fs_mkdir", new { path = "/docs" });
        var created = await Call("fs_write", new { path = "/docs/a.txt", content = "one", createOnly = true });
        Assert.False(created.IsError);
        var etag = created.Structured.GetProperty("etag").GetString()!;
        Assert.True((await Call("fs_write", new { path = "/docs/a.txt", content = "two", createOnly = true })).IsError);
        Assert.True((await Call("fs_write", new { path = "/docs/a.txt", content = "stale", ifMatch = "nope" })).IsError);
        Assert.False((await Call("fs_write", new { path = "/docs/a.txt", content = "second", ifMatch = etag })).IsError);
        Assert.False((await Call("fs_write", new { path = "/docs/a.txt", content = "third" })).IsError);

        Assert.False((await Call("fs_rename", new { path = "/docs/a.txt", name = "b.txt" })).IsError);
        Assert.True((await Call("fs_rename", new { path = "/docs/b.txt", name = "bad/name" })).IsError);
        await Call("fs_mkdir", new { path = "/more" });
        Assert.False((await Call("fs_copy", new { from = new[] { "/docs/b.txt" }, to = "/more" })).IsError);
        var again = await Call("fs_copy", new { from = new[] { "/docs/b.txt" }, to = "/more" });
        Assert.Equal("/more/b (2).txt", again.Structured.GetProperty("results")[0].GetProperty("path").GetString());
        Assert.False((await Call("fs_move", new { from = new[] { "/more/b (2).txt" }, to = "/docs" })).IsError);
        Assert.True((await Call("fs_move", new { from = new[] { "/nowhere" }, to = "/docs" })).IsError);

        var found = await Call("fs_search", new { path = "/", q = "B" });
        Assert.Equal(["/docs/b (2).txt", "/docs/b.txt", "/more/b.txt"], found.Structured.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("path").GetString()!).Order(StringComparer.Ordinal));
        var usage = await Call("fs_usage", new { paths = new[] { "/docs/b.txt", "/more/b.txt" } });
        Assert.Equal([1, 0], usage.Structured.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("usages").GetArrayLength()));
        Assert.True((await Call("fs_delete", new { path = "/docs/b.txt" })).IsError);
        Assert.False((await Call("fs_delete", new { path = "/docs/b.txt", force = true })).IsError);
        Assert.Equal("third", Mcp.Text((await Call("fs_read", new { path = "/more/b.txt" })).Raw));
    }

    private readonly record struct JsonElementResult(System.Text.Json.JsonElement Raw)
    {
        public bool IsError => Raw.GetProperty("isError").GetBoolean();
        public System.Text.Json.JsonElement Structured => Raw.GetProperty("structuredContent");
    }
}

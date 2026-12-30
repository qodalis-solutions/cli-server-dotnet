using System.Text.Json;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>The file usage registry of the filesystem API (cases usage-1 ... usage-10 of the Node CONTRACT.md) over every storage that needs no external service.</summary>
public class FsUsageContractTests
{
    private const string Fs = "/api/qd/fs";

    public static IEnumerable<object[]> Kinds() => FsHarness.Kinds();

    private static List<FileUsage> SiteUsage(int n = 2) => [new FileUsage("site", $"Site Blog: {n} pages", "/sites/1/media")];

    private static async Task<FsHarness> StartAsync(string kind)
    {
        var h = await FsHarness.StartAsync(kind);
        await h.PutAsync("pics/hero.png", "png");
        await h.PutAsync("pics/other.png", "png2");
        await h.PutAsync("pics/sub/deep.jpg", "jpg");
        await h.PutAsync("free.txt", "free");
        return h;
    }

    private static List<string> Labels(JsonElement usages) => [.. usages.EnumerateArray().Select(u => u.GetProperty("label").GetString()!)];

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage1_AnswersWhereEachPathIsUsed_AFolderForTheFilesBelow(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage(2);
        provider.Used[h.P("pics/sub/deep.jpg")] = SiteUsage(1);
        h.Usage.Register(provider);
        var res = await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("pics/hero.png"), h.P("free.txt"), h.P("pics") } });
        Assert.Equal(200, res.Code);
        var items = res.Json.GetProperty("items");
        Assert.Equal(h.P("pics/hero.png"), items[0].GetProperty("path").GetString());
        Assert.Equal(["Site Blog: 2 pages"], Labels(items[0].GetProperty("usages")));
        Assert.Equal(0, items[1].GetProperty("usages").GetArrayLength());
        Assert.Equal(["Site Blog: 1 pages", "Site Blog: 2 pages"], Labels(items[2].GetProperty("usages")).Order());
        Assert.Equal("invalid_request", (await h.PostAsync($"{Fs}/usage", new { paths = Array.Empty<string>() })).ErrorCode);
        Assert.Equal(404, (await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("nope") } })).Code);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage2_UsagesUnder_IsUsedForAFolder(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site")
        {
            Under = folder => new Dictionary<string, IReadOnlyList<FileUsage>> { [$"{folder}/hero.png"] = SiteUsage(3) },
        };
        h.Usage.Register(provider);
        var res = await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("pics") } });
        Assert.Equal(["Site Blog: 3 pages"], Labels(res.Json.GetProperty("items")[0].GetProperty("usages")));
        Assert.Empty(provider.UsagesCalls);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage3_DeletingAUsedFile_Is409InUse_ForceDeletesAndTellsTheProvider(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage();
        h.Usage.Register(provider);
        var refused = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("pics/hero.png"))}");
        Assert.Equal(409, refused.Code);
        Assert.Equal("in_use", refused.ErrorCode);
        Assert.Equal(h.P("pics/hero.png"), refused.Json.GetProperty("usages")[0].GetProperty("path").GetString());
        Assert.True(await h.Provider.ExistsAsync(h.P("pics/hero.png")));
        Assert.Empty(provider.Removed);
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("pics/hero.png"))}&force=1")).Code);
        Assert.False(await h.Provider.ExistsAsync(h.P("pics/hero.png")));
        Assert.Equal([h.P("pics/hero.png")], provider.Removed);
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("free.txt"))}")).Code);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage4_AFolderWithAUsedFileInside_Is409_ForceReportsEachUsedFileRemoved(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/sub/deep.jpg")] = SiteUsage(1);
        h.Usage.Register(provider);
        var refused = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("pics"))}");
        Assert.Equal(409, refused.Code);
        Assert.Equal(h.P("pics/sub/deep.jpg"), refused.Json.GetProperty("usages")[0].GetProperty("path").GetString());
        Assert.True(await h.Provider.ExistsAsync(h.P("pics/hero.png")));
        Assert.Equal(200, (await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("pics"))}&force=1")).Code);
        Assert.Equal([h.P("pics/sub/deep.jpg")], provider.Removed);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage5_PostRm_AnswersPerItem(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage();
        h.Usage.Register(provider);
        var res = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("pics/hero.png"), h.P("free.txt") } });
        Assert.Equal(200, res.Code);
        var results = res.Json.GetProperty("results");
        Assert.Equal(h.P("pics/hero.png"), results[0].GetProperty("from").GetString());
        Assert.Equal("in_use", results[0].GetProperty("code").GetString());
        Assert.Equal(h.P("pics/hero.png"), results[0].GetProperty("usages")[0].GetProperty("path").GetString());
        Assert.True(results[1].GetProperty("deleted").GetBoolean());
        var forced = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("pics/hero.png") }, force = true });
        Assert.Equal(200, forced.Code);
        Assert.True(forced.Json.GetProperty("results")[0].GetProperty("deleted").GetBoolean());
        var all = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("pics/other.png"), h.P("nope") } });
        Assert.Equal(200, all.Code);
        Assert.Equal("not_found", all.Json.GetProperty("results")[1].GetProperty("code").GetString());
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage6_Rename_TellsTheProviderTheNewPath(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage();
        h.Usage.Register(provider);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/rename", new { path = h.P("pics/hero.png"), name = "banner.png" })).Code);
        Assert.Equal([(h.P("pics/hero.png"), h.P("pics/banner.png"))], provider.Moved);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/rename", new { path = h.P("free.txt"), name = "freed.txt" })).Code);
        Assert.Single(provider.Moved);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage7_MovingAFolder_TellsEveryUsedFileMoved(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage();
        provider.Used[h.P("pics/sub/deep.jpg")] = SiteUsage(1);
        h.Usage.Register(provider);
        await h.MkdirAsync("archive");
        Assert.Equal(200, (await h.PostAsync($"{Fs}/move", new { from = new[] { h.P("pics") }, to = h.P("archive") })).Code);
        Assert.Equal(
            [(h.P("pics/hero.png"), h.P("archive/pics/hero.png")), (h.P("pics/sub/deep.jpg"), h.P("archive/pics/sub/deep.jpg"))],
            provider.Moved.OrderBy(m => m.From, StringComparer.Ordinal));
        Assert.True(await h.Provider.ExistsAsync(h.P("archive/pics/hero.png")));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage8_CopyTouchesNothing_AnOverwritingWriteOrUploadTellsTheProvider(string kind)
    {
        await using var h = await StartAsync(kind);
        var provider = new FakeUsageProvider("site");
        provider.Used[h.P("pics/hero.png")] = SiteUsage();
        h.Usage.Register(provider);
        Assert.Equal(200, (await h.PostAsync($"{Fs}/copy", new { from = new[] { h.P("pics/hero.png") }, to = h.P("pics") })).Code);
        Assert.Empty(provider.Moved);
        Assert.Empty(provider.Changed);
        var etag = (await h.GetAsync($"{Fs}/stat?path={FsHarness.Q(h.P("pics/hero.png"))}")).Json.GetProperty("etag").GetString();
        Assert.Equal(200, (await h.WriteRawAsync("pics/hero.png", "changed bytes"u8.ToArray(), ("If-Match", $"\"{etag}\""))).Code);
        Assert.Equal([h.P("pics/hero.png")], provider.Changed);
        var again = await h.UploadAsync([("path", h.P("pics")), ("conflict", "replace")], [("hero.png", "again"u8.ToArray())]);
        Assert.Equal(200, again.Code);
        Assert.Equal([h.P("pics/hero.png"), h.P("pics/hero.png")], provider.Changed);
        var fresh = await h.UploadAsync([("path", h.P("pics")), ("conflict", "replace")], [("unused.png", "fresh"u8.ToArray())]);
        Assert.Equal(200, fresh.Code);
        Assert.Equal(2, provider.Changed.Count);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage9_AFailingProvider_NeverBlocks_ItWarns(string kind)
    {
        await using var h = await StartAsync(kind);
        h.Usage.Register(new FakeUsageProvider("broken") { Throws = true });
        var renamed = await h.PostAsync($"{Fs}/rename", new { path = h.P("free.txt"), name = "r.txt" });
        Assert.Equal(200, renamed.Code);
        Assert.Equal("usage_unknown", renamed.Json.GetProperty("warning").GetString());
        Assert.Equal(h.P("r.txt"), renamed.Json.GetProperty("path").GetString());
        var removed = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("r.txt"))}");
        Assert.Equal("usage_unknown", removed.Json.GetProperty("warning").GetString());
        var batch = await h.PostAsync($"{Fs}/rm", new { paths = new[] { h.P("pics/other.png") } });
        Assert.True(batch.Json.GetProperty("results")[0].GetProperty("deleted").GetBoolean());
        Assert.Equal("usage_unknown", batch.Json.GetProperty("results")[0].GetProperty("warning").GetString());
        var asked = await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("pics/hero.png") } });
        Assert.Equal("usage_unknown", asked.Json.GetProperty("warning").GetString());
        Assert.Equal(0, asked.Json.GetProperty("items")[0].GetProperty("usages").GetArrayLength());
        // a hook that throws after the move: the move stays
        var hooked = new FakeUsageProvider("hooked") { ThrowOnMoved = true };
        hooked.Used[h.P("pics/hero.png")] = SiteUsage();
        h.Usage.Register(hooked);
        h.Usage.Register(new FakeUsageProvider("broken"));
        var moved = await h.PostAsync($"{Fs}/rename", new { path = h.P("pics/hero.png"), name = "h2.png" });
        Assert.Equal(200, moved.Code);
        Assert.Equal("usage_unknown", moved.Json.GetProperty("warning").GetString());
        Assert.True(await h.Provider.ExistsAsync(h.P("pics/h2.png")));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Usage10_SeveralPlugins_AreMerged_EachIsAskedAndTold(string kind)
    {
        await using var h = await StartAsync(kind);
        var a = new FakeUsageProvider("site");
        a.Used[h.P("pics/hero.png")] = SiteUsage();
        var b = new FakeUsageProvider("content");
        b.Used[h.P("pics/hero.png")] = [new FileUsage("content", "Article Hello")];
        h.Usage.Register(a);
        h.Usage.Register(b);
        var res = await h.PostAsync($"{Fs}/usage", new { paths = new[] { h.P("pics/hero.png") } });
        Assert.Equal(["site", "content"], res.Json.GetProperty("items")[0].GetProperty("usages").EnumerateArray().Select(u => u.GetProperty("plugin").GetString()));
        var refused = await h.DeleteAsync($"{Fs}/rm?path={FsHarness.Q(h.P("pics/hero.png"))}");
        Assert.Equal(2, refused.Json.GetProperty("usages")[0].GetProperty("usages").GetArrayLength());
        Assert.Equal(200, (await h.PostAsync($"{Fs}/rename", new { path = h.P("pics/hero.png"), name = "x.png" })).Code);
        Assert.Single(a.Moved);
        Assert.Single(b.Moved);
    }
}

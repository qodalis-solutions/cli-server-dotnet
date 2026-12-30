using System.Diagnostics;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Review batch 16: linear region scan (refused at upload, one parse per file), the data cache after a drop, content failures, one item page per parent, the one-statement check.</summary>
public sealed class SiteRegionScanTests
{
    private static string Hostile() => string.Concat(Enumerable.Repeat("<!--qs:list {", 2 * 1024 * 1024 / 13));

    [Fact]
    public void The_regions_of_a_file_are_found_in_one_pass_and_a_malformed_marker_has_an_error()
    {
        var good = "a<!--qs:list {\"collection\":\"c/d\"}-->b<!--qs:item {\"collection\":\"e/f\"}-->";
        Assert.Equal(["{\"collection\":\"c/d\"}", "{\"collection\":\"e/f\"}"], SiteServing.RegionJsons(good, out var error));
        Assert.Null(error);
        foreach (var bad in new[] { "<!--qs:list {", "<!--qs:list {\"a\":1}", "<!--qs:list []-->", "<!--qs:list {not json}-->", "<!--qs:list{}-->", "<!--qs:item nothing" })
        {
            SiteServing.RegionJsons(bad, out error);
            Assert.True(error != null, bad);
        }
        Assert.Empty(SiteServing.RegionJsons("<!-- a comment --> <!--qs ... --><!--qs:each--><!--/qs:each--><!--qs:if x--><!--qs:pager--><!--qs:empty-->", out error));
        Assert.Null(error);
        SiteServing.RegionJsons("<!--qs:each--><!--qs:grid {}-->", out error);
        Assert.Null(error);
    }

    [Fact]
    public void A_2_MB_hostile_page_is_scanned_in_well_under_the_limit_and_found_without_regions_on_serve()
    {
        var content = Hostile();
        var watch = Stopwatch.StartNew();
        SiteServing.RegionJsons(content, out var error);
        Assert.NotNull(error);
        Assert.True(watch.ElapsedMilliseconds < 1500, $"scan took {watch.ElapsedMilliseconds} ms");
        watch.Restart();
        var names = SiteServing.RegionCollections(new VersionFileRecord("/x", "text/html; charset=utf-8", 0, content, "\"hostile\""));
        Assert.True(watch.ElapsedMilliseconds < 1500, $"first visit took {watch.ElapsedMilliseconds} ms");
        Assert.NotNull(names);
        Assert.Empty(names);
    }

    [Fact]
    public async Task The_first_visit_parse_runs_once_for_a_file_etag()
    {
        var content = "<!--qs:list {\"collection\":\"a/b\"}--><!--/qs:list-->";
        var file = new VersionFileRecord("/y", "text/html; charset=utf-8", 0, content, $"\"{Guid.NewGuid():N}\"");
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => SiteServing.RegionCollections(file))));
        Assert.All(results, r => Assert.Same(results[0], r));
        Assert.Equal(["a/b"], results[0]);
    }
}

public abstract class SiteBatch16UploadTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task A_build_file_with_an_unclosed_region_marker_is_refused_at_upload_in_time()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var made = await A.BundleOf(siteId, [home]);
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        var original = files.First(f => f!["path"]!.GetValue<string>() == "/")!["content"]!.GetValue<string>();
        async Task<Res> Send(string suffix)
        {
            var copy = (JsonArray)files.DeepClone();
            copy.First(f => f!["path"]!.GetValue<string>() == "/")!["content"] = original.Replace("</body>", suffix + "</body>");
            return await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(home), ["files"] = copy, ["routes"] = routes.DeepClone() });
        }
        var watch = Stopwatch.StartNew();
        var big = await Send(string.Concat(Enumerable.Repeat("<!--qs:list {", 2 * 1024 * 1024 / 13)));
        Assert.Equal((400, "invalid_build"), (big.Status, big.Code));
        Assert.True(watch.ElapsedMilliseconds < 1500, $"upload took {watch.ElapsedMilliseconds} ms");
        foreach (var bad in new[] { "<!--qs:list {", "<!--qs:list {\"collection\":\"a/b\"}", "<!--qs:item []-->", "<!--qs:list{}-->" })
        {
            var res = await Send(bad);
            Assert.Equal((bad, 400, "invalid_build"), (bad, res.Status, res.Code));
        }
        Assert.Equal(201, (await Send("<!--qs:list {\"collection\":\"a/b\"}-->")).Status);
    }

    [Fact]
    public async Task An_external_redirect_target_must_start_with_http_or_https_as_written()
    {
        await Start();
        var siteId = Id(await A.Site());
        foreach (var toPath in new[] { "http:evil.com", "https:/evil.com", "HTTP:evil.com", "ftp://x.example/", "javascript:alert(1)", "//evil.com", "evil.com" })
        {
            var res = await A.Post($"/sites/{siteId}/redirects", new { fromPath = "/old", toPath });
            Assert.Equal((toPath, 400, "invalid", "toPath"), (toPath, res.Error.Item1, res.Error.Item2, res.Error.Item3));
        }
        foreach (var (fromPath, toPath) in new[] { ("/a", "/b"), ("/c", "https://ok.example/x"), ("/d", "HTTP://ok.example/y") })
            Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", new { fromPath, toPath })).Status);
    }

    [Fact]
    public async Task A_page_write_without_the_permission_is_403_before_any_lookup_for_a_missing_page_too()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var page = Id(await A.Page(siteId, """{ "title": "P", "slug": "p" }"""));
        var service = H.Service;
        var caller = new SiteCaller { Can = _ => false };
        foreach (var id in new[] { page, "missing" })
        {
            var e = await Assert.ThrowsAsync<SiteException>(() => service.MovePageAsync(id, new JsonObject(), caller));
            Assert.Equal(403, e.Status);
            e = await Assert.ThrowsAsync<SiteException>(() => service.DuplicatePageAsync(id, caller));
            Assert.Equal(403, e.Status);
            e = await Assert.ThrowsAsync<SiteException>(() => service.UpdatePageAsync(id, new JsonObject(), caller));
            Assert.Equal(403, e.Status);
        }
    }

    [Fact]
    public async Task Concurrent_creates_of_two_item_pages_under_one_parent_give_one_201_and_one_409()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var form = await A.Post($"/sites/{siteId}/forms", new { name = "G", fields = new[] { new { name = "who", label = "Who", type = "text" } }, publicFields = new[] { "who" } });
        Assert.Equal(201, form.Status);
        var collection = $"forms/{Id(form.Body!).ToLowerInvariant()}";
        for (var round = 0; round < 5; round++)
        {
            var parent = Id(await A.Page(siteId, $$"""{ "title": "P{{round}}", "slug": "p{{round}}" }"""));
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Task.Run(() =>
                A.Post($"/sites/{siteId}/pages", new { title = $"Item {i}", slug = $"item-{i}", parentId = parent, kind = "item", itemCollection = collection }))));
            Assert.Equal([201, 409], results.Select(r => r.Status).Order());
            Assert.Equal("item_page_exists", results.Single(r => r.Status == 409).Code);
        }
    }
}

public sealed class SiteBatch16UploadMemoryTests() : SiteBatch16UploadTests(SiteStoreKind.Memory);

public sealed class SiteBatch16UploadSqliteTests() : SiteBatch16UploadTests(SiteStoreKind.Sqlite);

public sealed class SiteBatch16DataTests
{
    private sealed class GatedSource : ISiteDataSource
    {
        public string Id => "gated";
        public string Label => "Gated";
        public Task? Gate { get; set; }
        public int Calls;
        public string Field = "old";

        public async Task<IReadOnlyList<SiteCollection>> CollectionsAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            var field = Field;
            if (Gate != null) await Gate;
            return [new SiteCollection("items", "Items", null, [new(field, field, SiteFieldType.Text)])];
        }

        public Task<IReadOnlyList<SiteRow>> RowsAsync(string collection, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SiteRow>>([]);
    }

    private readonly InMemorySiteStore _store = new();
    private readonly ManualTimeProvider _time = new();

    private SiteData Data(ISiteDataSource source) => new(new SiteDataOptions { Store = _store, Sources = () => [source], Time = _time, CacheSeconds = () => 30 });

    [Fact]
    public async Task A_drop_during_the_allowed_computation_is_not_stored()
    {
        var gate = new TaskCompletionSource();
        var source = new GatedSource { Gate = gate.Task };
        var data = Data(source);
        var site = new SiteRecord { Id = "S1", Name = "S", DataCollections = ["gated/items"] };
        var first = data.AllowedAsync(site);
        await Task.Delay(50);
        // a drop scoped to one source: it used to leave the epoch alone, so the old map was stored
        source.Field = "new";
        data.Invalidate("gated", "items");
        gate.SetResult();
        Assert.Equal("old", (await first)["gated/items"].Fields[0].Name);
        source.Gate = null;
        Assert.Equal("new", (await data.AllowedAsync(site))["gated/items"].Fields[0].Name);
    }

    [Fact]
    public async Task The_external_collections_listing_has_one_flight_and_a_drop_during_it_is_not_stored()
    {
        var gate = new TaskCompletionSource();
        var source = new GatedSource { Gate = gate.Task };
        var data = Data(source);
        var requests = Enumerable.Range(0, 10).Select(_ => data.OfferedAsync("S1")).ToList();
        await Task.Delay(50);
        Assert.Equal(1, source.Calls);
        source.Field = "new";
        data.Invalidate("gated");
        gate.SetResult();
        await Task.WhenAll(requests);
        source.Gate = null;
        var offered = await data.OfferedAsync("S1");
        Assert.Equal("new", offered.Single(c => c.Source == "gated").Fields[0].Name);
        Assert.Equal(2, source.Calls);
    }
}

public sealed class SiteBatch16MiscTests
{
    [Fact]
    public async Task A_failure_of_the_content_service_is_not_a_missing_article()
    {
        // an unbound source cannot reach the content service: that is a failure, and it used to answer "no row" (a cached 404)
        var source = new ContentSiteSource();
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetAsync("articles", "any"));
        Assert.Null(await source.GetAsync("other", "any"));
    }

    [Theory]
    [InlineData("select 1;")]
    [InlineData("select 1; ")]
    [InlineData("select 1;\u00a0\ufeff\u2028\u3000")]
    public void A_trailing_semicolon_with_JavaScript_whitespace_is_cut(string query) => Assert.Equal("select 1", SiteService.SingleStatement(query));

    [Fact]
    public void A_semicolon_followed_by_U_0085_is_refused_like_in_Node()
    {
        var error = Assert.Throws<SiteException>(() => SiteService.SingleStatement("select 1;\u0085"));
        Assert.Equal(400, error.Status);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>The cache routes and the <c>cache</c> command (contract section 14).</summary>
public sealed class CacheApiTests
{
    private const string Cache = "/api/v1/qcli/cache";

    private static async Task<(int Status, JsonElement Body)> Call(ConfigTestHost h, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, Cache + path) { Content = body == null ? null : JsonContent.Create(body) };
        var response = await h.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task Fill(ConfigTestHost h)
    {
        var cache = h.Service<ICliCache>();
        await cache.SetAsync("shop:a", new { n = 1 }, new CliCacheOptions { Tags = ["t1"] });
        await cache.SetAsync("shop:b", "two", new CliCacheOptions { Tags = ["t1", "t2"] });
        await cache.SetAsync("other:c", new string('x', 5000));
        await cache.SetAsync("bare", true);
    }

    [Fact]
    public async Task Stats_AreTheBackendTheTotalsAndTheNamespacesSortedByName()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        await h.Service<ICliCache>().GetAsync<JsonElement>("shop:a");
        await h.Service<ICliCache>().GetAsync<JsonElement>("shop:missing");
        var (status, body) = await Call(h, HttpMethod.Get, "/stats");
        Assert.Equal(200, status);
        Assert.Equal(("memory", false, true, 4), (body.GetProperty("backend").GetString(), body.GetProperty("shared").GetBoolean(), body.GetProperty("lists").GetBoolean(), body.GetProperty("entries").GetInt32()));
        Assert.Equal(300, body.GetProperty("defaultTtl").GetInt32());
        Assert.Equal(0, body.GetProperty("announceFailures").GetInt64());
        Assert.Equal(10000, body.GetProperty("maxEntries").GetInt32());
        var names = body.GetProperty("namespaces").EnumerateArray().Select(n => n.GetProperty("name").GetString()).ToList();
        Assert.Equal(["default", "other", "shop"], names.Where(n => !n!.EndsWith("(local)")));
        var shop = body.GetProperty("namespaces").EnumerateArray().Single(n => n.GetProperty("name").GetString() == "shop");
        Assert.Equal((2, 1, 1, 2), (shop.GetProperty("entries").GetInt32(), shop.GetProperty("hits").GetInt32(), shop.GetProperty("misses").GetInt32(), shop.GetProperty("sets").GetInt32()));
    }

    [Fact]
    public async Task Keys_AreSortedFilteredByNamespaceAndText_AndPaged()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        var shop = (await Call(h, HttpMethod.Get, "/keys?namespace=shop")).Body;
        Assert.Equal(2, shop.GetProperty("total").GetInt32());
        Assert.Equal(["shop:a", "shop:b"], shop.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
        Assert.Equal(["t1", "t2"], shop.GetProperty("items")[1].GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(["bare"], (await Call(h, HttpMethod.Get, "/keys?namespace=default")).Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
        Assert.Equal(["shop:b"], (await Call(h, HttpMethod.Get, "/keys?q=B&namespace=shop")).Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
        var page = (await Call(h, HttpMethod.Get, "/keys?page=2&size=2")).Body;
        Assert.Equal((4, 2), (page.GetProperty("total").GetInt32(), page.GetProperty("items").GetArrayLength()));
        Assert.Equal(400, (await Call(h, HttpMethod.Get, "/keys?page=0")).Status);
    }

    [Fact]
    public async Task Entry_ShowsTheValueCutAt4096_And404ForAMissingKey()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        var small = (await Call(h, HttpMethod.Get, "/entry?key=shop:a")).Body;
        Assert.Equal("{\"n\":1}", small.GetProperty("value").GetString());
        Assert.False(small.TryGetProperty("truncated", out _));
        var large = (await Call(h, HttpMethod.Get, "/entry?key=other:c")).Body;
        Assert.Equal(4096, large.GetProperty("value").GetString()!.Length);
        Assert.True(large.GetProperty("truncated").GetBoolean());
        var (status, body) = await Call(h, HttpMethod.Get, "/entry?key=nope:x");
        Assert.Equal((404, "not_found"), (status, body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task EntryOfAStoredHttpAnswer_ShowsThatItExistsAndItsSize_NeverItsValue()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        await cache.SetAsync("http:GET:host:/x?|en|token:tok1", new { secret = "for token one" });
        var body = (await Call(h, HttpMethod.Get, "/entry?key=" + Uri.EscapeDataString("http:GET:host:/x?|en|token:tok1"))).Body;
        Assert.True(body.GetProperty("bytes").GetInt32() > 0);
        Assert.Equal("", body.GetProperty("value").GetString());
        Assert.Equal(body.GetProperty("bytes").GetInt32(), body.GetProperty("size").GetInt32());
        Assert.True(body.GetProperty("private").GetBoolean());
    }

    [Fact]
    public async Task APrivateNamespace_ShowsKeySizeExpiryAndTags_NeverTheValue_TheEntryRouteTheCommandAndTheKeysList()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        var vault = cache.Namespace("vault", new CliCacheNamespaceOptions { Private = true });
        await vault.SetAsync("k1", new { token = "SECRET-IN-VAULT" }, new CliCacheOptions { Tags = ["t"] });
        var entry = (await Call(h, HttpMethod.Get, "/entry?key=vault:k1")).Body;
        Assert.True(entry.GetProperty("private").GetBoolean());
        Assert.Equal("vault:k1", entry.GetProperty("key").GetString());
        Assert.Equal(["vault:t"], entry.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.True(entry.GetProperty("size").GetInt32() > 10);
        Assert.StartsWith("20", entry.GetProperty("expiresAt").GetString());
        // as Node and Python answer: the value is there and empty, in this order of fields
        Assert.Equal("", entry.GetProperty("value").GetString());
        Assert.Equal(["key", "private", "size", "bytes", "expiresAt", "tags", "value"], entry.EnumerateObject().Select(f => f.Name));
        Assert.DoesNotContain("SECRET", entry.GetRawText());
        var keys = (await Call(h, HttpMethod.Get, "/keys?namespace=vault")).Body;
        Assert.True(keys.GetProperty("items")[0].GetProperty("private").GetBoolean());
        var response = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "cache", chainCommands = new[] { "get" }, rawCommand = "cache get vault:k1", args = new { key = "vault:k1" } });
        var shown = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SECRET", shown);
        Assert.Contains("vault:k1: private, ", shown);
        Assert.Contains("; its value is never shown", shown);
        // a nested namespace of a private one is private too, and the step results of the flows plugin are
        await cache.Namespace("flows.steps").SetAsync("f:1", new { auth = "SECRET-STEP" });
        Assert.DoesNotContain("SECRET", (await Call(h, HttpMethod.Get, "/entry?key=" + Uri.EscapeDataString("flows.steps:f:1"))).Body.GetRawText());
        await vault.Namespace("inner").SetAsync("x", "SECRET-INNER");
        Assert.DoesNotContain("SECRET", (await Call(h, HttpMethod.Get, "/entry?key=vault:inner:x")).Body.GetRawText());
        // the local side (never shared) and a namespace that is not private stay as they were
        await cache.Namespace("open").SetAsync("y", "VISIBLE");
        Assert.Contains("VISIBLE", (await Call(h, HttpMethod.Get, "/entry?key=open:y")).Body.GetRawText());
    }

    [Fact]
    public async Task Clear_TakesExactlyOneOfKeyTagNamespaceAll_AndAnythingElseIs400()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        Assert.Equal("invalid_request", (await Call(h, HttpMethod.Post, "/clear", new { })).Body.GetProperty("error").GetString());
        Assert.Equal(400, (await Call(h, HttpMethod.Post, "/clear", new { key = "shop:a", tag = "t1" })).Status);
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { key = "shop:a" })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { tag = "t2" })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { @namespace = "other" })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { @namespace = "default" })).Body.GetProperty("deleted").GetInt32());
        await Fill(h);
        Assert.Equal(4, (await Call(h, HttpMethod.Post, "/clear", new { all = true })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(0, (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("entries").GetInt32());
    }

    [Fact]
    public void TheRoutePolicy_StatsAndKeysAreRead_EntryAndClearAreManage()
    {
        string? Perm(string method, string path) => CliRoutePolicy.Resolve(method, path, null).Permission;
        Assert.Equal("cache:read", Perm("GET", "/api/v1/qcli/cache/stats"));
        Assert.Equal("cache:read", Perm("GET", "/api/v1/qcli/cache/keys"));
        Assert.Equal("cache:manage", Perm("GET", "/api/v1/qcli/cache/entry"));
        Assert.Equal("cache:manage", Perm("POST", "/api/v1/qcli/cache/clear"));
    }

    [Fact]
    public async Task TheCacheCommand_ShowsStatsKeysAnEntry_AndClears()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        async Task<(int, string)> Run(string sub, string raw, object args)
        {
            var response = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "cache", chainCommands = new[] { sub }, rawCommand = raw, args });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            var root = JsonDocument.Parse(text).RootElement;
            return (root.GetProperty("exitCode").GetInt32(), text);
        }
        var (stats, statsText) = await Run("stats", "cache stats", new { });
        Assert.Equal(0, stats);
        Assert.Contains("memory", statsText);
        Assert.Contains("shop", statsText);
        var (get, getText) = await Run("get", "cache get shop:a", new { key = "shop:a" });
        Assert.Equal(0, get);
        Assert.Contains("{\\u0022n\\u0022:1}".Replace("\\u0022", "\\\""), getText.Replace("\\u0022", "\\\""));
        var (refused, _) = await Run("clear", "cache clear", new { });
        Assert.Equal(1, refused);
        var (cleared, _) = await Run("clear", "cache clear --tag t1", new { tag = "t1" });
        Assert.Equal(0, cleared);
        Assert.False((await h.Service<ICliCache>().GetAsync<JsonElement>("shop:a")).Found);
    }

    [Fact]
    public async Task Clear_IsAudited_AsCacheClear_WithWhatWasCleared()
    {
        var audit = new ListAuditStore();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.Services.AddSingleton<Qodalis.Cli.Abstractions.Audit.IAuditStore>(audit));
        await Fill(h);
        await Call(h, HttpMethod.Post, "/clear", new { tag = "t1" });
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("cache.clear", "tag t1 (2)"), (entry.Event, entry.Target));
    }
}

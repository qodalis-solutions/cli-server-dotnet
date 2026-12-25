using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>Every cache the server holds is seen and managed alike (contract 24.1): stores, the store parameter, private entries.</summary>
public sealed class CacheStoresTests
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
        await cache.SetAsync("shop:a", new { n = 1 });
        await cache.Namespace("users").Local.SetAsync("principal:abc", new { name = "root", secret = "the-principal-value" });
        await cache.Local.SetAsync("scratch:x", new { n = 2 });
    }

    [Fact]
    public async Task Stats_ListTheStores_MainAndLocal_WithTheirNumbers_AndTheLocalSuffixIsGone()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        var body = (await Call(h, HttpMethod.Get, "/stats")).Body;
        var stores = body.GetProperty("stores").EnumerateArray().ToList();
        Assert.Equal(["main", "local"], stores.Select(s => s.GetProperty("id").GetString()));
        var main = stores[0];
        Assert.Equal(("memory", false, true), (main.GetProperty("kind").GetString(), main.GetProperty("shared").GetBoolean(), main.GetProperty("lists").GetBoolean()));
        Assert.Equal(1, main.GetProperty("entries").GetInt32());
        foreach (var field in new[] { "bytes", "maxEntries", "maxBytes", "hits", "misses", "evictions" }) Assert.True(main.TryGetProperty(field, out _), field);
        var local = stores[1];
        Assert.Equal(("memory", false, true, 2), (local.GetProperty("kind").GetString(), local.GetProperty("shared").GetBoolean(), local.GetProperty("lists").GetBoolean(), local.GetProperty("entries").GetInt32()));
        Assert.DoesNotContain(body.GetProperty("namespaces").EnumerateArray(), n => n.GetProperty("name").GetString()!.EndsWith("(local)"));
    }

    [Fact]
    public async Task EveryRoute_TakesAStore_AnUnknownOneIs400UnknownStore_AndEachStoreActsOnItsOwn()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, "/stats?store=nope", null), (HttpMethod.Get, "/keys?store=nope", null),
                     (HttpMethod.Get, "/entry?key=shop:a&store=nope", null), (HttpMethod.Post, "/clear", new { all = true, store = "nope" }),
                 })
        {
            var (status, answer) = await Call(h, method, path, body);
            Assert.Equal((400, "unknown_store"), (status, answer.GetProperty("error").GetString()));
        }
        // memory only exists in two-level mode
        Assert.Equal(400, (await Call(h, HttpMethod.Get, "/stats?store=memory")).Status);

        // local: its own stats, keys, entry and clear; main is not touched
        var stats = (await Call(h, HttpMethod.Get, "/stats?store=local")).Body;
        Assert.Equal(2, stats.GetProperty("entries").GetInt32());
        Assert.Equal(["scratch", "users"], stats.GetProperty("namespaces").EnumerateArray().Select(n => n.GetProperty("name").GetString()).Order());
        var keys = (await Call(h, HttpMethod.Get, "/keys?store=local&namespace=scratch")).Body;
        Assert.Equal(["scratch:x"], keys.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
        var entry = (await Call(h, HttpMethod.Get, "/entry?store=local&key=scratch:x")).Body;
        Assert.Contains("\"n\":2", entry.GetProperty("value").GetString());
        Assert.Equal(404, (await Call(h, HttpMethod.Get, "/entry?store=main&key=scratch:x")).Status);
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { key = "scratch:x", store = "local" })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Get, "/stats?store=local")).Body.GetProperty("entries").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { all = true, store = "local" })).Body.GetProperty("deleted").GetInt32());
        Assert.Equal(1, (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("entries").GetInt32()); // main still has shop:a
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/clear", new { all = true })).Body.GetProperty("deleted").GetInt32());
    }

    [Fact]
    public async Task APrincipalsValue_CannotBeReadThroughAnyRoute_Command_Or_Tool()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        // the route: private, with its size, in the store it lives in
        var (status, entry) = await Call(h, HttpMethod.Get, "/entry?store=local&key=" + Uri.EscapeDataString("users:principal:abc"));
        Assert.Equal(200, status);
        Assert.True(entry.GetProperty("private").GetBoolean());
        Assert.True(entry.GetProperty("size").GetInt32() > 0);
        Assert.False(entry.TryGetProperty("value", out var value) && !string.IsNullOrEmpty(value.GetString()));
        Assert.DoesNotContain("the-principal-value", entry.GetRawText());
        // a "users:" key placed in the main store is private too (the namespace decides, not the store)
        await h.Service<ICliCache>().Namespace("users").SetAsync("principal:def", new { secret = "in-main" });
        Assert.DoesNotContain("in-main", (await Call(h, HttpMethod.Get, "/entry?key=" + Uri.EscapeDataString("users:principal:def"))).Body.GetRawText());
        // the keys list never carried a value, and the stats neither
        Assert.DoesNotContain("the-principal-value", (await Call(h, HttpMethod.Get, "/keys?store=local")).Body.GetRawText());
        // the command (and so the MCP tool, which runs it)
        var response = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "cache", chainCommands = new[] { "get" }, rawCommand = "cache get --store local users:principal:abc", args = new { key = "users:principal:abc", store = "local" } });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.DoesNotContain("the-principal-value", text);
        Assert.Contains("private", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheCacheCommand_TakesAStore()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await Fill(h);
        async Task<string> Run(string sub, string raw, object args)
        {
            var response = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "cache", chainCommands = new[] { sub }, rawCommand = raw, args });
            return await response.Content.ReadAsStringAsync();
        }
        Assert.Contains("scratch", await Run("stats", "cache stats --store local", new { store = "local" }));
        Assert.DoesNotContain("scratch", await Run("stats", "cache stats", new { }));
        Assert.Contains("unknown", await Run("stats", "cache stats --store nope", new { store = "nope" }), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheDistributedStore_SaysItCannotList_AndOffersStatsAndClearOnly()
    {
        var shared = new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(Microsoft.Extensions.Options.Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions()));
        var cache = new CliCache(new CliCacheInit { Store = new DistributedCacheStore(shared) });
        await cache.SetAsync("shop:a", 1);
        var api = new CliCacheApi(cache, new ServiceCollection().BuildServiceProvider());
        var stats = await api.StatsAsync(null);
        var main = stats.Stores.Single(s => s.Id == "main");
        Assert.Equal(("distributed", true, false), (main.Kind, main.Shared, main.Lists));
        Assert.Empty((await api.KeysAsync(null, null, null, 1, 20)).Items);
        var refused = await Assert.ThrowsAsync<CliCacheApiException>(() => api.EntryAsync(null, "shop:a"));
        Assert.Equal((400, "not_supported"), (refused.Status, refused.Code));
        await api.ClearAsync(null, null, null, null, true, null);
        Assert.False((await cache.GetAsync<int>("shop:a")).Found);
    }

    [Fact]
    public async Task OnlyUsersAndPerTokenHttpAnswersArePrivate_ASharedPublicHttpAnswerShowsItsValue_AndTheKeysListBadgesThem()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        await cache.SetAsync("http:GET:host:/feed?|en", new { title = "the public feed" });
        await cache.SetAsync("http:GET:host:/feed?|en|token:t1", new { title = "token one feed" });
        await cache.Namespace("users").Local.SetAsync("principal:z", "p");
        await cache.Local.SetAsync("scratch:y", 1);
        var shared = (await Call(h, HttpMethod.Get, "/entry?key=" + Uri.EscapeDataString("http:GET:host:/feed?|en"))).Body;
        Assert.False(shared.TryGetProperty("private", out _));
        Assert.Contains("the public feed", shared.GetProperty("value").GetString());
        var scoped = (await Call(h, HttpMethod.Get, "/entry?key=" + Uri.EscapeDataString("http:GET:host:/feed?|en|token:t1"))).Body;
        Assert.True(scoped.GetProperty("private").GetBoolean());
        Assert.DoesNotContain("token one feed", scoped.GetRawText());
        var keys = (await Call(h, HttpMethod.Get, "/keys?namespace=http")).Body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!, i => i.GetProperty("private").GetBoolean());
        Assert.False(keys["http:GET:host:/feed?|en"]);
        Assert.True(keys["http:GET:host:/feed?|en|token:t1"]);
        var local = (await Call(h, HttpMethod.Get, "/keys?store=local")).Body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!, i => i.GetProperty("private").GetBoolean());
        Assert.True(local["users:principal:z"]);
        Assert.False(local["scratch:y"]);
    }
}

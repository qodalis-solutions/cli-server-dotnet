using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>Contract 35.4: the caches a plugin keeps in its own process register themselves, are listed under <c>stores</c> and cleared on this copy only.</summary>
public sealed class CacheRegisteredTests
{
    private const string Cache = "/api/v1/qcli/cache";

    private static async Task<(int Status, JsonElement Body)> Call(ConfigTestHost h, HttpMethod method, string path, object? body = null)
    {
        var response = await h.Client.SendAsync(new HttpRequestMessage(method, Cache + path) { Content = body == null ? null : JsonContent.Create(body) });
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static CliLocalCacheRegistration Reg(string name, Func<CliLocalCacheNumbers> stats, Action? clear = null) => new() { Name = name, Title = "Title of " + name, Stats = stats, Clear = clear };

    private static JsonElement Row(JsonElement stats, string id) => stats.GetProperty("stores").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    [Fact]
    public async Task ARegisteredCache_IsListedUnderStores_WithItsNumbers_AfterTheRealStores_NeverItsContent()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        using var b = cache.RegisterLocal(Reg("zeta.things", () => new(7, 100, 3, 1), () => { }));
        using var a = cache.RegisterLocal(Reg("alpha.things", () => new(2)));
        var (status, stats) = await Call(h, HttpMethod.Get, "/stats");
        Assert.Equal(200, status);
        var ids = stats.GetProperty("stores").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Equal(["main", "local", "alpha.things", "zeta.things"], ids);
        var row = Row(stats, "zeta.things");
        Assert.Equal(
            ["bytes", "canClear", "entries", "evictions", "hits", "id", "kind", "lists", "misses", "plugin", "shared", "title"],
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("registered", "zeta", "Title of zeta.things", false, false, true), (row.GetProperty("kind").GetString(), row.GetProperty("plugin").GetString(), row.GetProperty("title").GetString(),
            row.GetProperty("shared").GetBoolean(), row.GetProperty("lists").GetBoolean(), row.GetProperty("canClear").GetBoolean()));
        Assert.Equal((7, 100, 3, 1, 0), (row.GetProperty("entries").GetInt32(), row.GetProperty("bytes").GetInt32(), row.GetProperty("hits").GetInt32(), row.GetProperty("misses").GetInt32(), row.GetProperty("evictions").GetInt32()));
        var alpha = Row(stats, "alpha.things");
        Assert.False(alpha.GetProperty("canClear").GetBoolean());
        Assert.False(alpha.TryGetProperty("unavailable", out _));
        // the totals and namespaces are the main store's: a registered cache is not one of its namespaces
        Assert.DoesNotContain(stats.GetProperty("namespaces").EnumerateArray(), n => n.GetProperty("name").GetString()!.Contains("things"));
        // the store parameter does not accept them
        Assert.Equal(400, (await Call(h, HttpMethod.Get, "/stats?store=alpha.things")).Status);
    }

    [Fact]
    public async Task AStatsFunctionThatThrows_ListsZeros_AndUnavailable_AndDoesNotBreakTheListing()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        using var bad = cache.RegisterLocal(Reg("bad.one", () => throw new InvalidOperationException("boom")));
        using var good = cache.RegisterLocal(Reg("good.one", () => new(5)));
        var (status, stats) = await Call(h, HttpMethod.Get, "/stats");
        Assert.Equal(200, status);
        var row = Row(stats, "bad.one");
        Assert.Equal((0, 0, 0, 0, true), (row.GetProperty("entries").GetInt32(), row.GetProperty("bytes").GetInt32(), row.GetProperty("hits").GetInt32(), row.GetProperty("misses").GetInt32(), row.GetProperty("unavailable").GetBoolean()));
        Assert.Equal(5, Row(stats, "good.one").GetProperty("entries").GetInt32());
    }

    [Fact]
    public async Task TheNumbersAreReadOnEveryCall_AndNegativeOrBadNumbersAreZero()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var n = 1L;
        using var reg = h.Service<ICliCache>().RegisterLocal(Reg("live.count", () => new(n, -4)));
        Assert.Equal(1, Row((await Call(h, HttpMethod.Get, "/stats")).Body, "live.count").GetProperty("entries").GetInt32());
        n = 9;
        var row = Row((await Call(h, HttpMethod.Get, "/stats")).Body, "live.count");
        Assert.Equal((9, 0), (row.GetProperty("entries").GetInt32(), row.GetProperty("bytes").GetInt32()));
    }

    [Theory]
    [InlineData("nodot")]
    [InlineData(".x")]
    [InlineData("a.")]
    [InlineData("a b.c")]
    [InlineData("")]
    public async Task TheNameIsPluginDotWhat(string name)
    {
        await using var h = await ConfigTestHost.StartAsync();
        Assert.Throws<ArgumentException>(() => h.Service<ICliCache>().RegisterLocal(Reg(name, () => new(0))));
    }

    [Fact]
    public async Task ANameIsUnique_TheHandleUnregisters_AndTheLocalViewSharesTheTable()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        var first = cache.RegisterLocal(Reg("dup.name", () => new(1)));
        var error = Assert.Throws<InvalidOperationException>(() => cache.Local.RegisterLocal(Reg("dup.name", () => new(1))));
        Assert.Contains("already registered", error.Message);
        Assert.Contains("dup.name", (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("stores").ToString());
        first.Dispose();
        Assert.DoesNotContain("dup.name", (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("stores").ToString());
        // free again; registered through the local view and through a plugin's namespace view it is the same table
        using var again = cache.Local.RegisterLocal(Reg("dup.name", () => new(1)));
        Assert.Contains("dup.name", (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("stores").ToString());
        first.Dispose(); // a handle disposed twice, or after the name was taken again, never removes the newer one
        Assert.Contains("dup.name", (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("stores").ToString());
    }

    [Fact]
    public async Task WhenThePluginStops_ItsRegistrationsGo_OnlyItsOwn()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var root = (CliCache)h.Service<ICliCache>();
        var mine = root.NamespaceFor("mine", "mine-owner");
        var other = root.NamespaceFor("other", "other-owner");
        mine.RegisterLocal(Reg("mine.a", () => new(1)));
        mine.Local.RegisterLocal(Reg("mine.b", () => new(1)));
        other.RegisterLocal(Reg("other.a", () => new(1)));
        root.UnregisterOwner("mine-owner");
        var ids = (await Call(h, HttpMethod.Get, "/stats")).Body.GetProperty("stores").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Contains("other.a", ids);
        Assert.DoesNotContain("mine.a", ids);
        Assert.DoesNotContain("mine.b", ids);
    }

    [Fact]
    public async Task Clear_Registered_RunsTheClearOnThisCopy_AnswersHowManyWentAndIsAudited()
    {
        var audit = new ListAuditStore();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.Services.AddSingleton<Qodalis.Cli.Abstractions.Audit.IAuditStore>(audit));
        var entries = 5;
        using var reg = h.Service<ICliCache>().RegisterLocal(Reg("clear.me", () => new(entries), () => entries = 1));
        var (status, body) = await Call(h, HttpMethod.Post, "/clear", new { registered = "clear.me" });
        Assert.Equal(200, status);
        Assert.Equal(4, body.GetProperty("deleted").GetInt32());
        // it says it was cleared and where: this copy, by the name its heartbeats use (contract 36)
        Assert.True(body.GetProperty("cleared").GetBoolean());
        Assert.Equal(h.Service<Qodalis.Cli.Events.CliServerInstance>().InstanceId, body.GetProperty("copy").GetString());
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("cache.clear", "registered clear.me (this copy only): 4 cleared"), (entry.Event, entry.Target));
    }

    [Fact]
    public async Task Clear_Registered_Refusals()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var cache = h.Service<ICliCache>();
        using var noClear = cache.RegisterLocal(Reg("no.clear", () => new(1)));
        using var throws = cache.RegisterLocal(Reg("throws.clear", () => new(1), () => throw new InvalidOperationException("nope")));
        var unknown = await Call(h, HttpMethod.Post, "/clear", new { registered = "no.such" });
        Assert.Equal((404, "not_found"), (unknown.Status, unknown.Body.GetProperty("error").GetString()));
        var refused = await Call(h, HttpMethod.Post, "/clear", new { registered = "no.clear" });
        Assert.Equal((400, "invalid_request"), (refused.Status, refused.Body.GetProperty("error").GetString()));
        var failed = await Call(h, HttpMethod.Post, "/clear", new { registered = "throws.clear" });
        Assert.Equal((500, "clear_failed"), (failed.Status, failed.Body.GetProperty("error").GetString()));
        Assert.Contains("nope", failed.Body.GetProperty("message").GetString());
        // exactly one of key, tag, namespace, all and registered
        Assert.Equal(400, (await Call(h, HttpMethod.Post, "/clear", new { registered = "no.clear", key = "a:b" })).Status);
        Assert.Equal(400, (await Call(h, HttpMethod.Post, "/clear", new { registered = "no.clear", all = true })).Status);
        // empty text is not a name
        Assert.Equal(400, (await Call(h, HttpMethod.Post, "/clear", new { registered = 3 })).Status);
    }

    [Fact]
    public async Task TheCacheCommand_ShowsTheRegisteredCaches_AndClearsOneWithRegistered()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var entries = 3;
        using var reg = h.Service<ICliCache>().RegisterLocal(Reg("cmd.cache", () => new(entries, 2048, 3, 1), () => entries = 0));
        async Task<(int, string)> Run(string sub, string raw, object args)
        {
            var response = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "cache", chainCommands = new[] { sub }, rawCommand = raw, args });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return (JsonDocument.Parse(text).RootElement.GetProperty("exitCode").GetInt32(), text);
        }
        var (stats, text) = await Run("stats", "cache stats", new { });
        Assert.Equal(0, stats);
        Assert.Contains("Kept in this process", text);
        Assert.Contains("cmd.cache", text);
        Assert.Contains("Title of cmd.cache", text);
        Assert.Equal(1, (await Run("clear", "cache clear --registered no.such --yes", new { registered = "no.such", yes = true })).Item1);
        Assert.Equal(1, (await Run("clear", "cache clear --registered cmd.cache --key a:b --yes", new { registered = "cmd.cache", key = "a:b", yes = true })).Item1);
        // it deletes entries: without --yes it refuses, as on the Node server
        var (refused, refusedText) = await Run("clear", "cache clear --registered cmd.cache", new { registered = "cmd.cache" });
        Assert.Equal(1, refused);
        Assert.Contains("--yes", refusedText);
        Assert.Equal(3, entries);
        var (cleared, clearedText) = await Run("clear", "cache clear --registered cmd.cache --yes", new { registered = "cmd.cache", yes = true });
        Assert.Equal(0, cleared);
        Assert.Contains("Cleared cmd.cache: 3 entries on this copy", clearedText);
        Assert.Equal(0, entries);
    }
}

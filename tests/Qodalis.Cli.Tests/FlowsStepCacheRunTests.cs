using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>The step result cache in whole runs (contract 35.6): a hit skips the call, only successes are stored, a new version, disabling or deleting the flow drops the entries.</summary>
public sealed class FlowsStepCacheRunTests
{
    private const string Url = "https://desk.example/rate";

    private static string[] HttpPermissions => ["http:request"];

    private static JsonObject HttpFlow(string key = "{{ trigger.input.code }}", string method = "GET", int ttl = 300) =>
        ActionsRig.FlowWith("action.http", "{\"method\":\"" + method + "\",\"url\":\"" + Url + "\",\"cache\":{\"key\":\"" + key + "\",\"ttlSeconds\":" + ttl + "}}", HttpPermissions);

    private static async Task<int> StoredAsync(ActionsRig rig) => (await ((CliCache)rig.Host.Service<ICliCache>()).KeysAsync("flows.steps", "", 1, 100)).Total;

    private static JsonObject Input(string code) => new() { ["code"] = code };

    [Fact]
    public async Task ASecondRunWithTheSameKeyIsAnsweredFromTheCache_WithoutTheCall_AndSaysCached()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("rates", HttpFlow());
        var first = await rig.RunAsync("rates", Input("EUR"));
        Assert.Equal("completed", first.Status);
        Assert.Null(first.Output!["out"]!["cached"]);
        var second = await rig.RunAsync("rates", Input("EUR"));
        Assert.True(second.Output!["out"]!["cached"]!.GetValue<bool>());
        Assert.Equal(200, second.Output["out"]!["status"]!.GetValue<int>());
        Assert.Equal(1, rig.Desk.Requests.Count);
        // another key runs
        var other = await rig.RunAsync("rates", Input("SEK"));
        Assert.Null(other.Output!["out"]!["cached"]);
        Assert.Equal(2, rig.Desk.Requests.Count);
        Assert.Equal(2, await StoredAsync(rig));
    }

    [Fact]
    public async Task OnlyASuccessIsStored()
    {
        await using var rig = await ActionsRig.StartAsync();
        rig.Desk.Status = 500;
        await rig.PublishAsync("rates", HttpFlow());
        Assert.Equal("failed", (await rig.RunAsync("rates", Input("EUR"))).Status);
        Assert.Equal("failed", (await rig.RunAsync("rates", Input("EUR"))).Status);
        Assert.Equal(2, rig.Desk.Requests.Count);
        Assert.Equal(0, await StoredAsync(rig));
    }

    [Fact]
    public async Task ACommandIsCachedToo()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("say", ActionsRig.FlowWith("action.command", """{"command":"echo hi","cache":{"key":"k","ttlSeconds":60}}""", ["commands:execute"]));
        await rig.RunAsync("say");
        var second = await rig.RunAsync("say");
        Assert.Equal(["echo hi"], rig.Ran);
        Assert.True(second.Output!["out"]!["cached"]!.GetValue<bool>());
    }

    [Fact]
    public async Task PublishingANewVersion_DisablingAndDeletingTheFlow_DropTheEntriesOfThatFlowOnly()
    {
        await using var rig = await ActionsRig.StartAsync();
        var rates = await rig.PublishAsync("rates", HttpFlow());
        var other = await rig.PublishAsync("other", HttpFlow());
        await rig.RunAsync("rates", Input("EUR"));
        await rig.RunAsync("other", Input("EUR"));
        Assert.Equal(2, await StoredAsync(rig));
        // a new version of `rates` (the draft must differ from the published one)
        await rig.Service.SaveDraftAsync(FlowsService.SystemCaller, "rates", new FlowSaveRequest { Definition = HttpFlow(ttl: 301), ExpectedRevision = JsonValue.Create(rates.DraftRevision) });
        await rig.Service.PublishAsync(FlowsService.SystemCaller, "rates");
        Assert.Equal(1, await StoredAsync(rig));
        var run = await rig.RunAsync("rates", Input("EUR"));
        Assert.Null(run.Output!["out"]!["cached"]);
        Assert.Equal(2, await StoredAsync(rig));
        await rig.Service.SetEnabledAsync(FlowsService.SystemCaller, "rates", false);
        Assert.Equal(1, await StoredAsync(rig));
        await rig.Service.SetEnabledAsync(FlowsService.SystemCaller, "other", false);
        Assert.Equal(0, await StoredAsync(rig));
        await rig.Service.SetEnabledAsync(FlowsService.SystemCaller, "other", true);
        await rig.RunAsync("other", Input("EUR"));
        Assert.Equal(1, await StoredAsync(rig));
        await rig.Service.RemoveAsync(FlowsService.SystemCaller, other.Id, force: true);
        Assert.Equal(0, await StoredAsync(rig));
        _ = rates;
    }

    [Fact]
    public async Task ADebugRunReadsAHitButNeverStores_AndTheTraceSaysFromCache()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("rates", HttpFlow());
        var debug = await rig.Service.StartRunAsync("rates", new FlowRunRequest { Input = Input("EUR"), Debug = true });
        await rig.Service.WaitForRunAsync(FlowsService.SystemCaller, debug, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15), Poll = TimeSpan.FromMilliseconds(20) });
        Assert.Equal(0, await StoredAsync(rig));
        await rig.RunAsync("rates", Input("EUR"));
        Assert.Equal(1, await StoredAsync(rig));
        var again = await rig.Service.StartRunAsync("rates", new FlowRunRequest { Input = Input("EUR"), Debug = true });
        await rig.Service.WaitForRunAsync(FlowsService.SystemCaller, again, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15), Poll = TimeSpan.FromMilliseconds(20) });
        Assert.Equal(2, rig.Desk.Requests.Count);
        var steps = (await rig.Service.StepsAsync(FlowsService.SystemCaller, again)).Items;
        var act = steps.Single(s => s.NodeId == "act");
        var events = ((JsonArray)act.Trace!["events"]!).Select(e => (string)e!["what"]!).ToList();
        Assert.Contains("from cache", events);
        // a run that did not come from the cache says nothing of it
        var fresh = (await rig.Service.StepsAsync(FlowsService.SystemCaller, debug)).Items.Single(s => s.NodeId == "act");
        Assert.DoesNotContain("from cache", ((JsonArray)fresh.Trace!["events"]!).Select(e => (string)e!["what"]!));
    }

    [Fact]
    public async Task TheKeyIsATemplate_AndTheEntryKeyHashesTheRenderedTextAndTheRequest()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("rates", HttpFlow(key: "rate-{{ trigger.input.code }}"));
        var flow = await rig.Service.GetAsync(FlowsService.SystemCaller, "rates");
        var run = await rig.RunAsync("rates", Input("EUR"));
        var keys = (await ((CliCache)rig.Host.Service<ICliCache>()).KeysAsync("flows.steps", "", 1, 10)).Items;
        static string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        var request = "{\"body\":null,\"headers\":{},\"method\":\"GET\",\"url\":\"https://desk.example/rate\"}";
        // The name is a HMAC-SHA-256 keyed with the kept key (contract 39), not the sha256 of the old scheme
        var secret = Convert.FromBase64String((await rig.Host.Service<ICliCache>().GetAsync<string>("flows.steps-key:key")).Value!);
        var mac = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(secret, System.Text.Encoding.UTF8.GetBytes("rate-EUR\0" + Sha(request)))).ToLowerInvariant();
        Assert.Equal($"flows.steps:{flow.Id}:{run.FlowVersion}:act:{mac}", Assert.Single(keys).Key);
        Assert.NotEqual($"flows.steps:{flow.Id}:{run.FlowVersion}:act:{Sha("rate-EUR\0" + Sha(request))}", keys[0].Key);
        Assert.Equal([$"flows.steps:flow:{flow.Id}"], Assert.Single(keys).Tags);
    }

    [Fact]
    public async Task CacheInvalidate_InAFlow_DeletesTheEntriesAndAnswersHowMany_AndNeedsTheFlowToGrantFlowsCache()
    {
        await using var rig = await ActionsRig.StartAsync();
        var rates = await rig.PublishAsync("rates", HttpFlow());
        await rig.RunAsync("rates", Input("EUR"));
        await rig.RunAsync("rates", Input("SEK"));
        Assert.Equal(2, await StoredAsync(rig));
        var forget = ActionsRig.FlowWith("cache.invalidate", $$"""{"namespace":"flows.steps","tags":["flow:{{rates.Id}}"]}""", ["flows:cache"]);
        await rig.PublishAsync("forget", forget);
        var done = await rig.RunAsync("forget");
        Assert.Equal("completed", done.Status);
        Assert.Equal((2, "flows.steps"), (done.Output!["out"]!["deleted"]!.GetValue<int>(), done.Output["out"]!["namespace"]!.GetValue<string>()));
        Assert.Equal(0, await StoredAsync(rig));
        // without the permission the flow does not publish
        var refused = await Assert.ThrowsAsync<FlowsException>(() => rig.PublishAsync("nogrant", ActionsRig.FlowWith("cache.invalidate", """{"namespace":"flows.steps","tags":["x"]}""")));
        Assert.Equal(400, refused.Status);
    }

    [Fact]
    public async Task TheOptionCacheNamespaces_LetsAFlowInvalidateAnotherNamespace()
    {
        var namespaces = new List<string>();
        await using var rig = await ActionsRig.StartAsync(f => f.SetSettings(() => new FlowsRuntimeSettings { CacheNamespaces = namespaces }));
        var cache = rig.Host.Service<ICliCache>();
        await cache.Namespace("content").SetAsync("a", 1, new CliCacheOptions { Tags = ["articles"] });
        var definition = ActionsRig.FlowWith("cache.invalidate", """{"namespace":"content","tags":["articles"]}""", ["flows:cache"]);
        // not allowed yet: the flow does not publish
        var created = await rig.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("articles"), Definition = definition });
        var refusedAtPublish = await Assert.ThrowsAsync<FlowsException>(() => rig.Service.PublishAsync(FlowsService.SystemCaller, created.Id));
        Assert.Equal(400, refusedAtPublish.Status);
        namespaces.Add("content");
        await rig.Service.PublishAsync(FlowsService.SystemCaller, created.Id);
        var done = await rig.RunAsync("articles");
        Assert.Equal(1, done.Output!["out"]!["deleted"]!.GetValue<int>());
        Assert.False((await cache.Namespace("content").GetAsync<int>("a")).Found);
        // the option changed after the flow was published: the run refuses
        namespaces.Clear();
        var refused = await rig.RunAsync("articles");
        Assert.Equal("failed", refused.Status);
        Assert.Equal("namespace_not_allowed", refused.Error!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ThePermissionFlowsCache_IsInTheCatalogWithItsDescription()
    {
        await using var rig = await ActionsRig.StartAsync();
        var entry = rig.Host.Service<Qodalis.Cli.Security.ICliPermissionCatalog>().Find("flows:cache");
        Assert.NotNull(entry);
        Assert.Contains("cache.invalidate", entry!.Description);
        Assert.Equal("Flows", entry.Group);
    }

    // ------------------------------------------------------------------ the key of the step cache stays secret (contract 39)

    private static async Task<string> BodyAsync(ActionsRig rig, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body == null ? null : System.Net.Http.Json.JsonContent.Create(body) };
        var response = await rig.Host.Client.SendAsync(request);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    [Fact]
    public async Task TheKeyIsListedAsPrivate_NeverShown_AndClearingEverythingIsHarmless()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("rates", HttpFlow());
        var first = await rig.RunAsync("rates", Input("EUR"));
        var cache = rig.Host.Service<ICliCache>();
        var secret = (await cache.GetAsync<string>("flows.steps-key:key")).Value!;
        Assert.Equal(32, Convert.FromBase64String(secret).Length);
        var listing = await ((CliCache)cache).KeysAsync("flows.steps-key", "", 1, 10);
        var item = Assert.Single(listing.Items);
        Assert.Equal("flows.steps-key:key", item.Key);
        Assert.True(((CliCache)cache).IsPrivate(item.Key));
        var everything = string.Join('\n',
            await BodyAsync(rig, HttpMethod.Get, "/api/v1/qcli/cache/keys?namespace=flows.steps-key"),
            await BodyAsync(rig, HttpMethod.Get, "/api/v1/qcli/cache/entry?key=" + Uri.EscapeDataString("flows.steps-key:key")),
            await BodyAsync(rig, HttpMethod.Get, "/api/v1/qcli/cache/stats"),
            await BodyAsync(rig, HttpMethod.Get, "/api/v1/qcli/cache/keys?namespace=flows.steps"),
            System.Text.Json.JsonSerializer.Serialize(first),
            (await rig.Host.Get($"/runs/{first.Id}/steps")).Body?.ToJsonString() ?? "",
            (await rig.Host.Get("/rates")).Body?.ToJsonString() ?? "");
        Assert.Contains("flows.steps-key:key", everything);
        Assert.DoesNotContain(secret, everything);
        Assert.DoesNotContain(Uri.EscapeDataString(secret), everything);
        var entry = await BodyAsync(rig, HttpMethod.Get, "/api/v1/qcli/cache/entry?key=" + Uri.EscapeDataString("flows.steps-key:key"));
        Assert.Contains("\"private\":true", entry);
        // "Clear everything" removes the key with the results: the process keeps its copy, and the next run calls again and stores again
        Assert.True(await cache.DeleteByPrefixAsync("") >= 2);
        Assert.False((await cache.GetAsync<string>("flows.steps-key:key")).Found);
        Assert.Null((await rig.RunAsync("rates", Input("EUR"))).Output!["out"]!["cached"]);
        Assert.True((await rig.RunAsync("rates", Input("EUR"))).Output!["out"]!["cached"]!.GetValue<bool>());
        Assert.Equal(2, rig.Desk.Requests.Count);
    }

    [Fact]
    public async Task ALostKeyAnnouncedByTheBus_MakesTheNextRunMakeANewKey_AndTheOldResultIsNeverHit()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("rates", HttpFlow());
        await rig.RunAsync("rates", Input("EUR"));
        var cache = rig.Host.Service<ICliCache>();
        var before = (await cache.GetAsync<string>("flows.steps-key:key")).Value!;
        await cache.DeleteByPrefixAsync("flows.steps-key:");
        await rig.Host.Service<Qodalis.Cli.Abstractions.Events.ICliEventBus>().PublishAsync("cache:invalidated", new Dictionary<string, object?> { ["origin"] = "another-copy", ["namespace"] = "flows.steps-key", ["all"] = true });
        var run = await rig.RunAsync("rates", Input("EUR"));
        Assert.Null(run.Output!["out"]!["cached"]);
        var after = (await cache.GetAsync<string>("flows.steps-key:key")).Value;
        Assert.NotNull(after);
        Assert.NotEqual(before, after);
        Assert.Equal(2, rig.Desk.Requests.Count);
    }
}

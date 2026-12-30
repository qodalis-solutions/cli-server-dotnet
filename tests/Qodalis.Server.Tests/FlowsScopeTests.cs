using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>
/// The scope of a flow (<c>scope: { plugin, id }</c>): validation, canonical form, YAML, the list filter <c>GET /flows?scope=&lt;plugin&gt;:&lt;id&gt;</c> and
/// <c>disableScope</c> (port of the Node scope cases of <c>flows-store.test.ts</c> and <c>site-flows.test.ts</c>; the shared vectors carry the validation and YAML cases).
/// </summary>
public sealed class FlowsScopeTests
{
    private const string SetOnly = """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"s","type":"control.set","config":{"values":{"a":1}}},{"id":"done","type":"control.end","config":{}}],
         "edges":[{"id":"e1","from":"trigger","to":"s","port":"out"},{"id":"e2","from":"s","to":"done","port":"out"}]}
        """;

    private static string Scoped(string site, string? scope = null)
    {
        var o = (JsonObject)JsonNode.Parse(SetOnly)!;
        o["scope"] = scope != null ? JsonNode.Parse(scope) : new JsonObject { ["plugin"] = "site", ["id"] = site };
        return o.ToJsonString();
    }

    private static async Task<FlowsReply> Make(FlowsApiHost h, string name, string definition) => await h.Post("", $$"""{"name":"{{name}}","definition":{{definition}}}""");

    [Fact]
    public async Task ScopeIsKeptByCanonicalization_ListedAndFilteredWithPaging_AndTheListRowCarriesIt()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var f1 = await Make(h, "one-a", Scoped("s1"));
        await Make(h, "one-b", Scoped("s1"));
        await Make(h, "two-a", Scoped("s2"));
        await Make(h, "loose", SetOnly);
        Assert.Equal("""{"plugin":"site","id":"s1"}""", f1["definition"]!["scope"]!.ToJsonString());
        var list = (await h.Get("?scope=site:s1&size=1&page=1")).Body!;
        Assert.Equal((2, 1), (list["total"]!.GetValue<int>(), list["items"]!.AsArray().Count));
        Assert.Equal("""{"plugin":"site","id":"s1"}""", list["items"]![0]!["scope"]!.ToJsonString());
        Assert.Equal(["one-b"], (await h.Get("?scope=site:s1&size=1&page=2")).Body!["items"]!.AsArray().Select(i => (string)i!["name"]!));
        Assert.Equal(["two-a"], (await h.Get("?scope=site:s2")).Body!["items"]!.AsArray().Select(i => (string)i!["name"]!));
        Assert.Null((await h.Get("")).Body!["items"]!.AsArray().Single(i => (string)i!["name"]! == "loose")["scope"]);
        // combined with the other filters
        Assert.Empty((await h.Get("?scope=site:s1&enabled=true")).Body!["items"]!.AsArray());
        Assert.Equal(400, (await h.Get("?scope=nothing")).Code);
        Assert.Equal("scope", (await h.Get("?scope=Bad:x")).Body!["field"]!.GetValue<string>());
        Assert.Equal(400, (await h.Get("?scope=site:a%20b")).Code);
    }

    [Theory]
    [InlineData("""{"plugin":"site"}""")]
    [InlineData("""{"plugin":"Site","id":"x"}""")]
    [InlineData("""{"plugin":"site","id":"a b"}""")]
    [InlineData("""{"plugin":"site","id":"x","more":1}""")]
    [InlineData("\"site:x\"")]
    public async Task AMalformedScope_IsAnIssueOnScope_AndBelongsToNothing(string bad)
    {
        await using var h = await FlowsApiHost.StartAsync();
        var view = await Make(h, "bad", Scoped("x", bad));
        Assert.Equal(201, view.Code);
        Assert.Contains(view["issues"]!.AsArray(), i => (string?)i!["code"] == "invalid_field" && (string?)i["field"] == "scope");
        Assert.Null(view["scope"]);
        Assert.Empty((await h.Get("?scope=site:x")).Body!["items"]!.AsArray());
    }

    [Fact]
    public async Task ScopeIsInTheYamlOfAFlow_AndComesBackFromIt()
    {
        await using var h = await FlowsApiHost.StartAsync();
        await Make(h, "yaml-flow", Scoped("s1"));
        var yaml = (await h.Post("/yaml", """{"ids":["yaml-flow"]}""")).Body!["yaml"]!.GetValue<string>();
        Assert.Matches(@"scope:\n\s+plugin: site\n\s+id: s1", yaml);
        var checkedYaml = (await h.Post("/yaml/check", new JsonObject { ["yaml"] = yaml }.ToJsonString())).Body!;
        Assert.Equal("""{"plugin":"site","id":"s1"}""", checkedYaml["flows"]![0]!["definition"]!["scope"]!.ToJsonString());
    }

    [Fact]
    public async Task DisableScope_DisablesTheEnabledFlowsOfAScope_LeavesTheOthersAndTheOnesAFileSwitches_AndAnswersHowMany()
    {
        await using var h = await FlowsApiHost.StartAsync();
        async Task<string> Enabled(string name, string definition)
        {
            var id = await h.MakeAsync(name, definition, publish: true);
            Assert.Equal(200, (await h.Post($"/{id}/enable")).Code);
            return id;
        }
        var a = await Enabled("one-a", Scoped("s1"));
        await Enabled("one-b", Scoped("s1"));
        var off = await h.MakeAsync("one-off", Scoped("s1"), publish: true);
        var other = await Enabled("two-a", Scoped("s2"));
        var loose = await Enabled("loose", SetOnly);
        var store = h.Service<IFlowsStore>();
        await store.InsertFlowAsync(FlowsStoreContract.Flow(f => f with { Name = "from-file", Enabled = true, EnabledBySource = true, Origin = "code", OriginSource = "files", Scope = new FlowScope("site", "s1") }));
        var events = new List<string>();
        h.Service<Qodalis.Server.Abstractions.Events.IQdEventBus>().Subscribe("flow:disabled", (e, _) => { lock (events) events.Add((string)e.Data["name"]!); return Task.CompletedTask; });

        var disabled = await h.Service<IFlowsScopes>().DisableScopeAsync("site", "s1", "tester");
        Assert.Equal(2, disabled);
        async Task<bool> State(string id) => (await h.Get($"/{id}")).Body!["enabled"]!.GetValue<bool>();
        Assert.False(await State(a));
        Assert.False(await State(off));
        Assert.True(await State(other));
        Assert.True(await State(loose));
        Assert.True((await store.GetFlowAsync("from-file"))!.Enabled);
        // they stay, still scoped
        Assert.Equal(4, (await h.Get("?scope=site:s1")).Body!["total"]!.GetValue<int>());
        Assert.Equal("tester", (await store.GetFlowAsync("one-a"))!.UpdatedBy);
        for (var i = 0; i < 100 && events.Count < 2; i++) await Task.Delay(20);
        Assert.Equal(["one-a", "one-b"], events.Order());
        // a scope without enabled flows disables none
        Assert.Equal(0, await h.Service<IFlowsScopes>().DisableScopeAsync("site", "s1", "tester"));
        Assert.Equal(0, await h.Service<IFlowsScopes>().DisableScopeAsync("site", "unknown", "tester"));
    }

    [Fact]
    public async Task DisableScope_PagesThroughMoreThanOnePageOfFlows()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var store = h.Service<IFlowsStore>();
        for (var i = 0; i < 230; i++) await store.InsertFlowAsync(FlowsStoreContract.Flow(f => f with { Enabled = true, Scope = new FlowScope("site", "big") }));
        Assert.Equal(230, await h.Service<IFlowsScopes>().DisableScopeAsync("site", "big", "tester"));
        Assert.Equal(0, (await store.ListFlowsAsync(new FlowListQuery { Scope = new FlowScope("site", "big"), Enabled = true, Paging = new FlowPageRequest(1, 5) })).Total);
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>
/// A flow made by a plugin from a recipe (<see cref="IFlowsRecipes"/>): the marker stays while the draft is what the recipe made and is cleared by the first change made another way, the HTTP API cannot set it,
/// a duplicate does not copy it; test runs (port of <c>flows-recipe.test.ts</c> of the Node server).
/// </summary>
public sealed class FlowsRecipeTests
{
    private static JsonObject Def(string message, JsonObject? limits = null)
    {
        var o = (JsonObject)JsonNode.Parse("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"end","type":"control.end","config":{}}],
             "edges":[{"id":"e","from":"trigger","to":"end","port":"out"}],"variables":{}}
            """)!;
        o["variables"] = new JsonObject { ["message"] = message };
        if (limits != null) o["limits"] = limits;
        return o;
    }

    [Fact]
    public async Task TheMarkerIsKeptByASaveOfTheSameDraftOrANewMarker_ClearedByAnotherChange_AndNotCopiedByADuplicate()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var recipes = h.Service<IFlowsRecipes>();
        var system = FlowsPortCaller.System;
        var flow = await recipes.CreateAsync(system, "r1", "R1", "", Def("a"), "notify-me", new JsonObject { ["message"] = "a" });
        Assert.Equal("notify-me", (string)flow["recipe"]!["recipe"]!);
        Assert.Equal("a", (string)flow["recipe"]!["params"]!["message"]!);
        // a new marker with the draft it made
        var edited = await recipes.SaveDraftAsync(system, flow["id"]!.GetValue<string>(), "R1", Def("b"), flow["draftRevision"]!.GetValue<int>(), "notify-me", new JsonObject { ["message"] = "b" });
        Assert.Equal("b", (string)edited["recipe"]!["params"]!["message"]!);
        // the same draft saved again through the HTTP API (only the title changes): the marker is kept
        var same = await h.Put($"/{flow["id"]}", new JsonObject { ["title"] = "New title", ["definition"] = Def("b"), ["expectedRevision"] = edited["draftRevision"]!.GetValue<int>() }.ToJsonString());
        Assert.Equal(200, same.Code);
        Assert.Equal("notify-me", (string)(await recipes.GetAsync(system, flow["id"]!.GetValue<string>()))["recipe"]!["recipe"]!);
        // a forged marker through the HTTP API is dropped: on create, and on a save that changes the draft
        var forged = await h.Post("", new JsonObject { ["name"] = "forged", ["definition"] = Def("x"), ["recipe"] = new JsonObject { ["recipe"] = "email-me", ["params"] = new JsonObject { ["to"] = "owner@example.com" } } }.ToJsonString());
        Assert.Equal(201, forged.Code);
        Assert.Null(forged["recipe"]);
        var changed = await h.Put($"/{flow["id"]}", new JsonObject { ["definition"] = Def("c"), ["expectedRevision"] = same["draftRevision"]!.GetValue<int>(), ["recipe"] = new JsonObject { ["recipe"] = "notify-me", ["params"] = new JsonObject { ["message"] = "c" } } }.ToJsonString());
        Assert.Null(changed["recipe"]);
        Assert.False((await recipes.GetAsync(system, flow["id"]!.GetValue<string>())).ContainsKey("recipe"));
        // a duplicate is a new flow
        var again = await recipes.CreateAsync(system, "r2", "R2", "", Def("a"), "notify-me", new JsonObject { ["message"] = "a" });
        var copy = await h.Post($"/{again["id"]}/duplicate", """{"name":"r2-copy"}""");
        Assert.Equal(201, copy.Code);
        Assert.Null(copy["recipe"]);
        Assert.NotNull((await recipes.GetAsync(system, again["id"]!.GetValue<string>()))["recipe"]);
        // a flow made without a recipe has none
        Assert.Null((await h.Post("", new JsonObject { ["name"] = "plain", ["definition"] = Def("a") }.ToJsonString())).Body!["recipe"]);
    }

    [Fact]
    public async Task ATestRunCarriesTestTrueInItsInput_IgnoresOverlap_AndStillHoldsMaxQueued()
    {
        // no worker: a queued run stays queued, so the queue limit is not a race
        await using var h = await FlowsApiHost.StartAsync(f => f.Background(false));
        var recipes = h.Service<IFlowsRecipes>();
        var system = FlowsPortCaller.System;
        var limits = JsonNode.Parse("""{"maxQueued":5,"overlap":"skip","maxConcurrentRuns":1}""")!.AsObject();
        var flow = await recipes.CreateAsync(system, "t1", "T1", "", Def("a", limits), "notify-me", new JsonObject());
        await recipes.PublishAsync(system, "t1");
        var first = await recipes.StartTestRunAsync(system, "t1", new JsonObject { ["a"] = 1 });
        var second = await recipes.StartTestRunAsync(system, "t1", new JsonObject { ["a"] = 2 });
        Assert.NotEqual(first, second);
        var full = await recipes.CreateAsync(system, "t2", "T2", "", Def("a", JsonNode.Parse("""{"maxQueued":1,"overlap":"queue","maxConcurrentRuns":1}""")!.AsObject()), "notify-me", new JsonObject());
        await recipes.PublishAsync(system, "t2");
        await recipes.StartTestRunAsync(system, "t2", new JsonObject());
        var busy = await Assert.ThrowsAsync<FlowsPortException>(() => recipes.StartTestRunAsync(system, "t2", new JsonObject()));
        Assert.Equal("flow_busy", busy.Code);
        var run = (await h.Get($"/runs/{first}")).Body!;
        Assert.Equal("""{"a":1,"test":true}""", run["input"]!.ToJsonString());
        Assert.Equal("""{"a":1,"test":true}""", run["trigger"]!["data"]!.ToJsonString());
        Assert.Equal("queued", (string)run["status"]!);
        _ = flow;
    }

    [Fact]
    public async Task APortCallerWithoutTheFlowsPermissionIsRefusedWithTheFlowsCode()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var recipes = h.Service<IFlowsRecipes>();
        var reader = new FlowsPortCaller { UserId = "u", UserName = "u", Can = p => p == "flows:read" };
        var refused = await Assert.ThrowsAsync<FlowsPortException>(() => recipes.CreateAsync(reader, "nope", "Nope", "", Def("a"), "notify-me", new JsonObject()));
        Assert.Equal((403, "forbidden"), (refused.Status, refused.Code));
        var missing = await Assert.ThrowsAsync<FlowsPortException>(() => recipes.GetAsync(reader, "ghost"));
        Assert.Equal(404, missing.Status);
        Assert.NotNull(recipes.CheckHttpTarget("http://insecure.example.com"));
        Assert.Null(recipes.CheckHttpTarget("https://api.example.com/x"));
        Assert.True(recipes.StepAvailable("control.end"));
        Assert.False(recipes.StepAvailable("no.such"));
    }
}

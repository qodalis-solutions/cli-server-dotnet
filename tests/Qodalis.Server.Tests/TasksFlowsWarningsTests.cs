using System.Text.Json.Nodes;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>Every answer that carries <c>issues</c> carries the same guard warnings (<c>tasks_use_missing</c>, <c>not_a_member</c>) for the same definition.</summary>
public class TasksFlowsWarningsTests
{
    private static JsonObject Def(string[] permissions, string project = "DEMO") => (JsonObject)JsonNode.Parse(
        "{\"schema\":1,\"permissions\":" + System.Text.Json.JsonSerializer.Serialize(permissions) + ",\"nodes\":[{\"id\":\"trigger\",\"type\":\"trigger.task\",\"config\":{\"on\":[\"created\"],\"project\":\"" + project + "\"}},{\"id\":\"finish\",\"type\":\"control.end\",\"config\":{}}],\"edges\":[{\"id\":\"e1\",\"from\":\"trigger\",\"to\":\"finish\",\"port\":\"out\"}]}")!;

    private static string[] Codes(JsonNode? issues) => [.. issues!.AsArray().Where(i => i!["severity"]?.GetValue<string>() == "warning").Select(i => i!["code"]!.GetValue<string>()).Order()];

    private static readonly string[] Both = ["not_a_member", "tasks_use_missing"];

    private static async Task<FlowTasksHost> WorldAsync(bool flowsFirst)
    {
        var h = await FlowTasksHost.StartAsync(flowsFirst);
        await h.ProjectAsync("DEMO");
        return h;
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Create_AnswersTheWarnings_NoGrantAndNoMembership_AndTasksUseWithoutMembership(bool flowsFirst)
    {
        await using var h = await WorldAsync(flowsFirst);
        var a = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "", "root", new JsonObject { ["name"] = "no-grant", ["definition"] = Def([]) }));
        Assert.Equal(Both, Codes(a["issues"]));
        var b = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "", "root", new JsonObject { ["name"] = "no-member", ["definition"] = Def(["tasks:use"]) }));
        Assert.Equal(["not_a_member"], Codes(b["issues"]));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task SaveDraft_Get_Validate_Publish_Restore_AndDuplicate_CarryTheSameWarnings(bool flowsFirst)
    {
        await using var h = await WorldAsync(flowsFirst);
        var made = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "", "root", new JsonObject { ["name"] = "w1", ["definition"] = Def(["tasks:use"]) }));
        var id = made["id"]!.GetValue<string>();
        var saved = await h.OkAsync(h.FlowsApi(HttpMethod.Put, $"/{id}", "root", new JsonObject { ["definition"] = Def([]), ["expectedRevision"] = made["draftRevision"]!.GetValue<int>() }));
        Assert.Equal(Both, Codes(saved["issues"]));
        Assert.Equal(Both, Codes((await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/{id}")))["issues"]));
        Assert.Equal(Both, Codes((await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/validate", "root", "{}")))["issues"]));
        var published = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/publish", "root", "{}"));
        Assert.Equal(Both, Codes(published["issues"]));
        var restored = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/versions/{published["version"]}/restore", "root"));
        Assert.Equal(Both, Codes(restored["issues"]));
        var copy = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/duplicate", "root", new JsonObject { ["name"] = "w1-copy" }));
        Assert.Equal(Both, Codes(copy["issues"]));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task YamlCheckAndImport_CarryThemToo_TheCheckOfANameNotStoredYetJudgesOnlyTheGrant(bool flowsFirst)
    {
        await using var h = await WorldAsync(flowsFirst);
        var yaml = (await h.OkAsync(h.FlowsApi(HttpMethod.Post, "/yaml", "root", new JsonObject { ["name"] = "fromyaml", ["definition"] = Def([]) })))["yaml"]!.GetValue<string>();
        var checkedYaml = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "/yaml/check", "root", new JsonObject { ["yaml"] = yaml }));
        // not stored yet: no id, so only the grant can be judged
        Assert.Equal(["tasks_use_missing"], Codes(checkedYaml["flows"]![0]!["issues"]));
        var imported = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "/import", "root", new JsonObject { ["yaml"] = yaml }));
        Assert.Equal(Both, Codes(imported["flows"]![0]!["issues"]));
        // stored now: the check knows the flow by name and judges the membership too
        Assert.Equal(Both, Codes((await h.OkAsync(h.FlowsApi(HttpMethod.Post, "/yaml/check", "root", new JsonObject { ["yaml"] = yaml })))["flows"]![0]!["issues"]));
    }
}

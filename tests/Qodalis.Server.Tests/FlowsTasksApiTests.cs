using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Notifications;

namespace Qodalis.Server.Tests;

/// <summary>The task routes through HTTP (contract 7c): who sees a task, every error code of every route, and who is told.</summary>
public sealed partial class FlowsTasksTests
{
    private static string Code(FlowsReply r) => r["error"]!.GetValue<string>();

    // ------------------------------------------------------------------ visibility per kind of actor

    [Fact]
    public async Task Visibility_AUserNamedAGroupMemberAPermissionHolderAnAdminAndAnotherUser_EachSeeWhatTheyMay()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("by-name", Obj("""{"actors":{"users":["bob"]},"form":[]}"""));
        await t.MakeAsync("by-group", Obj("""{"actors":{"groups":["anns"]},"form":[]}"""));
        await t.MakeAsync("by-perm", Obj("""{"actors":{"permission":"flows:admin"},"form":[]}"""));
        foreach (var f in new[] { "by-name", "by-group", "by-perm" }) await t.StartRunAsync(f);
        await t.WaitFor(async () => (await t.Get("/tasks?scope=all", "cara")).Body!["total"]!.GetValue<int>() == 3 ? "ok" : null);
        string[] Mine(JsonNode body) => [.. body["items"]!.AsArray().Select(x => x!["flowName"]!.GetValue<string>()).Order()];
        Assert.Equal(["by-name"], Mine((await t.Get("/tasks", "bob")).Body!));
        Assert.Equal(["by-group"], Mine((await t.Get("/tasks", "ann")).Body!));
        Assert.Equal(["by-perm"], Mine((await t.Get("/tasks", "cara")).Body!));
        Assert.Empty(Mine((await t.Get("/tasks", "eve")).Body!));
        Assert.Equal(["by-group", "by-name", "by-perm"], Mine((await t.Get("/tasks?scope=all", "cara")).Body!));
        // the count follows the same rule
        Assert.Equal(1, (await t.Get("/tasks/count", "bob")).Body!["open"]!.GetValue<int>());
        Assert.Equal(0, (await t.Get("/tasks/count", "eve")).Body!["open"]!.GetValue<int>());
        // a single task: an actor and an admin see it, another user gets 404 (the task is not even confirmed), someone without flows:tasks 403
        var named = (await t.Get("/tasks", "bob")).Body!["items"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(200, (await t.Get($"/tasks/{named}", "bob")).Code);
        Assert.Equal(200, (await t.Get($"/tasks/{named}", "cara")).Code);
        Assert.Equal(("not_found", 404), (Code(await t.Get($"/tasks/{named}", "eve")), (await t.Get($"/tasks/{named}", "eve")).Code));
        Assert.Equal(("forbidden", 403), (Code(await t.Get($"/tasks/{named}", "dave")), (await t.Get($"/tasks/{named}", "dave")).Code));
        // scope=all is for flows:admin only, even for an actor
        Assert.Equal(("forbidden", 403), (Code(await t.Get("/tasks?scope=all", "bob")), (await t.Get("/tasks?scope=all", "bob")).Code));
    }

    [Fact]
    public async Task ATaskIClaimed_IsInMyList_AndTheCountSaysSo_AClosedOneLeavesTheOpenList()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds", Obj("""{"form":[]}"""));
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        await t.Post($"/tasks/{id}/claim", "ann");
        Assert.Equal("""{"open":1,"claimedByMe":1}""", (await t.Get("/tasks/count", "ann")).Body!.ToJsonString());
        await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" });
        Assert.Equal("""{"open":0,"claimedByMe":0}""", (await t.Get("/tasks/count", "ann")).Body!.ToJsonString());
        Assert.Equal(0, (await t.Get("/tasks", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal(1, (await t.Get("/tasks?status=completed", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal(1, (await t.Get("/tasks?status=open,completed", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal(0, (await t.Get("/tasks?status=completed", "bob")).Body!["total"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ every error code of the task routes

    [Fact]
    public async Task AnUnknownTask_Is404NotFound_OnEveryRoute()
    {
        await using var t = await Rig.StartAsync();
        (HttpMethod, string)[] routes =
        [
            (HttpMethod.Get, "/tasks/nope"), (HttpMethod.Post, "/tasks/nope/claim"), (HttpMethod.Post, "/tasks/nope/release"),
            (HttpMethod.Post, "/tasks/nope/complete"), (HttpMethod.Post, "/tasks/nope/reassign"), (HttpMethod.Post, "/tasks/nope/cancel"),
        ];
        foreach (var (method, path) in routes)
        {
            var reply = await t.Api(method, path, "cara", method == HttpMethod.Post ? """{"outcome":"approve","actors":{"users":["bob"]}}""" : null);
            Assert.Equal((path, 404, "not_found"), (path, reply.Code, Code(reply)));
        }
    }

    [Fact]
    public async Task TheErrorsOfClaimReleaseAndComplete_NotAnActor403_Conflict409WithWhoClaimed_TaskClosed409WithItsStatus()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("shared", Obj("""{"actors":{"groups":["anns"],"users":["bob"]},"form":[]}"""));
        await t.StartRunAsync("shared");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        // not an actor
        foreach (var verb in new[] { "claim", "complete" })
        {
            var reply = await t.Post($"/tasks/{id}/{verb}", "eve", new { outcome = "approve" });
            Assert.Equal((verb, 403, "not_actor"), (verb, reply.Code, Code(reply)));
        }
        // claimed by ann: bob gets a conflict that names her, on claim, release and complete
        await t.Post($"/tasks/{id}/claim", "ann");
        foreach (var (verb, body) in new[] { ("claim", new { outcome = "" }), ("release", new { outcome = "" }), ("complete", new { outcome = "approve" }) })
        {
            var reply = await t.Post($"/tasks/{id}/{verb}", "bob", body);
            Assert.Equal((verb, 409, "conflict"), (verb, reply.Code, Code(reply)));
            Assert.Equal("ann", reply["claimedBy"]!.GetValue<string>());
        }
        // closed by completion: every verb answers task_closed with the status
        Assert.Equal(200, (await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" })).Code);
        foreach (var (verb, who, body) in new (string, string, object)[] { ("claim", "bob", new { }), ("release", "ann", new { }), ("complete", "bob", new { outcome = "approve" }), ("cancel", "cara", new { }), ("reassign", "cara", new { actors = new { users = new[] { "bob" } } }) })
        {
            var reply = await t.Post($"/tasks/{id}/{verb}", who, body);
            Assert.Equal((verb, 409, "task_closed", "completed"), (verb, reply.Code, Code(reply), reply["status"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task ACancelledTaskAnAnExpiredTask_AnswerTaskClosedWithTheirStatus()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("cancelled", Obj("""{"form":[]}"""));
        await t.MakeAsync("expiring", Obj("""{"form":[],"due":"1s"}"""));
        await t.StartRunAsync("cancelled");
        var first = (await t.FirstTask())["id"]!.GetValue<string>();
        await t.Post($"/tasks/{first}/cancel", "cara");
        var gone = await t.Post($"/tasks/{first}/complete", "ann", new { outcome = "approve" });
        Assert.Equal(("task_closed", "cancelled"), (Code(gone), gone["status"]!.GetValue<string>()));
        await t.StartRunAsync("expiring");
        var second = (await t.WaitFor<JsonNode>(async () => (await t.Get("/tasks?scope=all&flow=expiring", "cara")).Body!["items"]!.AsArray().FirstOrDefault()))["id"]!.GetValue<string>();
        t.Time.Skew = TimeSpan.FromSeconds(3);
        var late = await t.Post($"/tasks/{second}/claim", "ann");
        Assert.Equal((409, "task_closed", "expired"), (late.Code, Code(late), late["status"]!.GetValue<string>()));
    }

    [Fact]
    public async Task InvalidInput400_NamesTheField_ForTheOutcomeTheValuesTheCommentTheActorsAndTheFilters()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds", Obj("""{"form":[]}"""));
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        async Task Field(string path, string who, object body, string field)
        {
            var reply = await t.Post(path, who, body);
            Assert.Equal((path, 400, "invalid_input", field), (path, reply.Code, Code(reply), reply["field"]?.GetValue<string>()));
        }
        await Field($"/tasks/{id}/complete", "ann", new { }, "outcome");
        await Field($"/tasks/{id}/complete", "ann", new { outcome = 5 }, "outcome");
        await Field($"/tasks/{id}/complete", "ann", new { outcome = "nope" }, "outcome");
        await Field($"/tasks/{id}/complete", "ann", new { outcome = "approve", comment = 5 }, "comment");
        await Field($"/tasks/{id}/complete", "ann", new { outcome = "approve", values = new { extra = 1 } }, "values.extra");
        await Field($"/tasks/{id}/reassign", "cara", new { }, "actors");
        await Field($"/tasks/{id}/reassign", "cara", new { actors = new { users = Array.Empty<string>() } }, "actors");
        await Field($"/tasks/{id}/reassign", "cara", new { actors = new { nobody = new[] { "x" } } }, "actors.nobody");
        var status = await t.Get("/tasks?status=nonsense", "ann");
        Assert.Equal((400, "invalid_field", "status"), (status.Code, Code(status), status["field"]!.GetValue<string>()));
        // a body that is not JSON is refused, and nothing changed
        var broken = await t.Api(HttpMethod.Post, $"/tasks/{id}/complete", "ann", "{not json");
        Assert.Equal(400, broken.Code);
        Assert.Equal("open", (await t.Get($"/tasks/{id}", "ann"))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReassignAndCancel_AreForbidden403ForAnActorWhoIsNotAnAdmin_AndForAnyoneWithoutFlowsTasks()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds", Obj("""{"form":[]}"""));
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        foreach (var who in new[] { "ann", "dave" })
            foreach (var (verb, body) in new (string, object)[] { ("reassign", new { actors = new { users = new[] { "bob" } } }), ("cancel", new { }) })
            {
                var reply = await t.Post($"/tasks/{id}/{verb}", who, body);
                Assert.Equal((who, verb, 403, "forbidden"), (who, verb, reply.Code, Code(reply)));
            }
        Assert.Equal("open", (await t.Get($"/tasks/{id}", "ann"))["status"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ the notifications go to the actors only

    [Fact]
    public async Task ANotificationForAGroup_IsAddressedToItsMembers_NobodyElseSeesIt_AndItLinksToTheTask()
    {
        await using var t = await Rig.StartAsync();
        const string title = "Approve 515151";
        await t.MakeAsync("grouped", Obj("""{"form":[]}"""));
        await t.StartRunAsync("grouped", new { amount = 515151 });
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        var note = t.Notifications.Get($"flows:task:{id}")!;
        Assert.Equal(["ann"], note.AudienceUsers);
        Assert.Equal($"/x/flows/tasks/{id}", note.Link);
        // every person of the case, whatever they hold, but ann gets nothing; there is no broadcast copy
        foreach (var who in new[] { "bob", "cara", "dave", "eve", "root" })
        {
            var seen = t.Notifications.List(new QdNotificationViewer(who, _ => true)).Items.Where(n => n.Title == title);
            Assert.Empty(seen);
        }
        Assert.Single(t.Notifications.List(new QdNotificationViewer("ann", _ => true)).Items.Where(n => n.Title == title));
        // the reminder keeps the link; answering takes every copy away
        await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "reject" });
        foreach (var who in new[] { "ann", "bob", "cara", "root" })
            Assert.Empty(t.Notifications.List(new QdNotificationViewer(who, _ => true)).Items.Where(n => n.Title == title));
    }
}

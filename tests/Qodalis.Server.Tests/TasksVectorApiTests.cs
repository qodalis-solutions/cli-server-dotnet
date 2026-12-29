using Qodalis.Server.Abstractions.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared vectors that need the whole plugin: the permission matrix (every route, every caller, both kinds of project) and the other sections that run on the real
/// functions (the order of My work, who is told what, the query and the words of the <c>todo</c> commands, the statuses a command reaches, due days).
/// </summary>
public class TasksVectorApiTests
{
    private static string? S(JsonNode? n) => TasksVectors.Str(n);

    [Fact]
    public Task PermissionMatrix_EveryRoute_EveryCaller_BothKindsOfProject() => RunPermissionMatrixAsync(false);

    [Fact]
    public Task PermissionMatrix_OnAProtectedServer_TheRouteGateDoesNotShadowThePlugin() => RunPermissionMatrixAsync(true);

    private static async Task RunPermissionMatrixAsync(bool protectedServer)
    {
        var matrix = TasksVectors.Section("permissionMatrix");
        var actors = matrix["actors"]!.AsObject().ToDictionary(a => a.Key, a => a.Value!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        await using var h = await TasksApiHost.StartAsync(d =>
        {
            foreach (var (name, permissions) in actors) d.Add(name, [], permissions);
        }, qd: protectedServer ? c => c.ServerOptions.RequireAuthentication = true : null);
        var roleOf = matrix["members"]!.AsObject().ToDictionary(m => m.Key, m => m.Value!.GetValue<string>());
        var members = roleOf.Select(m => new { kind = "user", subjectId = m.Key, role = m.Value }).ToArray();
        var counter = 0;
        var failures = new List<string>();
        var worlds = new Dictionary<string, (string Key, bool Private)>();
        foreach (var (kind, spec) in matrix["projects"]!.AsObject())
        {
            var key = S(spec!["key"])!;
            var isPrivate = spec["private"]!.GetValue<bool>();
            await h.ProjectAsync(key, "root", isPrivate, members);
            worlds[kind] = (key, isPrivate);
        }
        foreach (var route in matrix["routes"]!.AsArray())
        {
            foreach (var (kind, (worldKey, isPrivate)) in worlds)
            {
                foreach (var actor in actors.Keys)
                {
                    counter++;
                    var key = worldKey;
                    var vars = new Dictionary<string, string> { ["unique"] = counter.ToString(), ["newKey"] = $"N{counter:D5}" };
                    string? taskRef = null;
                    var prepare = route!["prepare"]?.AsArray().Select(p => p!.GetValue<string>()).ToList() ?? [];
                    if (prepare.Contains("project"))
                    {
                        key = $"P{counter:D5}";
                        await h.ProjectAsync(key, "root", isPrivate, members);
                    }
                    vars["key"] = key;
                    if (prepare.Contains("archived")) Assert.Equal(200, (await h.Post($"/projects/{key}/archive", null, "root")).Code);
                    vars["doneStatusId"] = await h.StatusIdAsync(key, "Done");
                    if (prepare.Contains("task"))
                    {
                        var task = await h.TaskAsync(key, "A task", "root");
                        taskRef = task["ref"]!.GetValue<string>();
                        vars["ref"] = taskRef;
                        vars["version"] = task["version"]!.GetValue<int>().ToString();
                    }
                    if (prepare.Contains("status")) vars["extraStatusId"] = (await h.Post($"/projects/{key}/statuses", new { name = $"Prep {counter}", category = "active" }, "root"))["id"]!.GetValue<string>();
                    if (prepare.Contains("label")) vars["labelId"] = (await h.Post($"/projects/{key}/labels", new { name = $"prep {counter}" }, "root"))["id"]!.GetValue<string>();
                    if (prepare.Contains("ownComment") || prepare.Contains("otherComment"))
                    {
                        var own = prepare.Contains("ownComment") && (roleOf.ContainsKey(actor) && roleOf[actor] is "member" or "admin" || actor == "tasksAdmin");
                        vars["commentId"] = (await h.Post($"/tasks/{taskRef}/comments", new { body = "prepared" }, own ? actor : "root"))["id"]!.GetValue<string>();
                    }
                    string Fill(string text) => vars.Aggregate(text, (t, v) => t.Replace($"{{{v.Key}}}", v.Value));
                    var path = Fill(S(route["path"])! + (S(route["query"]) ?? ""));
                    JsonNode? body = route["body"]?.DeepClone();
                    if (body != null) body = Substitute(body, Fill, members, (await h.Get($"/projects/{key}/statuses"))["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToArray(), vars);
                    var reply = await h.SendAsync(new HttpMethod(S(route["method"])!), path, actor, body?.ToJsonString());
                    var expected = route["expect"]![kind]![actor]!.GetValue<int>();
                    if (reply.Code != expected) failures.Add($"{S(route["id"])} {kind} {actor}: expected {expected}, got {reply.Code} ({reply.Error})");
                }
            }
        }
        Assert.Empty(failures);
    }

    private static JsonNode? Substitute(JsonNode node, Func<string, string> fill, object members, string[] statusIds, Dictionary<string, string> vars)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                if (text == "$members") return JsonSerializer.SerializeToNode(members);
                if (text == "$statusIds") return JsonSerializer.SerializeToNode(statusIds);
                if (text == "{version}") return JsonValue.Create(int.Parse(vars["version"]));
                return JsonValue.Create(fill(text));
            case JsonObject o:
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, p.Value == null ? null : Substitute(p.Value, fill, members, statusIds, vars))));
            case JsonArray a:
                return new JsonArray(a.Select(p => p == null ? null : Substitute(p, fill, members, statusIds, vars)).ToArray());
            default:
                return node.DeepClone();
        }
    }

    [Fact]
    public void MyWorkOrder_UrgentFirstThenNewestThenKindThenId()
    {
        foreach (var c in TasksVectors.Section("myWorkOrder").AsArray())
        {
            var items = c!["items"]!.AsArray().Select(i => new MyWorkItem(S(i!["kind"])!, S(i["id"])!, "t", "", "", null, S(i["priority"]), "open", "tasks", S(i["createdAt"])!)).ToList();
            items.Sort(TasksService.CompareItems);
            Assert.Equal(c["expect"]!.AsArray().Select(e => S(e)), items.Select(i => i.Id));
        }
    }

    [Fact]
    public void NotifyPlan_WhoIsToldWhat()
    {
        static string[]? List(JsonNode? n) => n?.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        foreach (var c in TasksVectors.Section("notifyPlan")["cases"]!.AsArray())
        {
            var cannot = List(c!["cannotSee"]) ?? [];
            var disabled = List(c["disabled"]) ?? [];
            var plan = TasksNotifications.Plan(new NotifySituation
            {
                ActorId = S(c["actorId"]), Assigned = List(c["assigned"]), Mentioned = List(c["mentioned"]), CommentAudience = List(c["commentAudience"]), StatusAudience = List(c["statusAudience"]),
                Due = List(c["due"]), Overdue = List(c["overdue"]), CanSee = u => !cannot.Contains(u), Enabled = k => !disabled.Contains(k),
            });
            Assert.Equal(c["expect"]!.AsArray().Select(e => (S(e![0])!, S(e[1])!)), plan.Select(t => (t.UserId, t.Kind)));
        }
    }

    [Fact]
    public void ListQuery_OfTheTodoLsOptions()
    {
        foreach (var c in TasksVectors.Section("listQuery")["cases"]!.AsArray())
        {
            var o = c!["options"]!;
            var options = new ListOptions
            {
                Project = S(o["project"]), Status = S(o["status"]), Label = S(o["label"]), Assignee = S(o["assignee"]), Priority = S(o["priority"]), Q = S(o["q"]), Sort = S(o["sort"]),
                Page = o["page"]?.ToString(), Size = o["size"]?.ToString(), All = o["all"]?.GetValue<bool>() ?? false, Pending = o["pending"]?.GetValue<bool>() ?? false, Completed = o["completed"]?.GetValue<bool>() ?? false,
                Overdue = o["overdue"]?.GetValue<bool>() ?? false,
            };
            if (c["error"]?.GetValue<bool>() == true)
            {
                Assert.Throws<TasksException>(() => TasksActions.ListQueryOf(options));
                continue;
            }
            var got = TasksActions.ListQueryOf(options).Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value);
            var want = c["expect"]!.AsObject().ToDictionary(p => p.Key, p => S(p.Value));
            Assert.Equal(want.OrderBy(p => p.Key), got.OrderBy(p => p.Key));
        }
    }

    [Fact]
    public void CommandLine_TheWordsOfEditAndTheSignedLists()
    {
        var spec = new LineSpec(["due", "priority", "status", "description"], ["label", "assignee"], ["json"], new Dictionary<string, string> { ["p"] = "project", ["a"] = "assignee", ["l"] = "label", ["d"] = "due" });
        foreach (var c in TasksVectors.Section("commandLine")["edit"]!.AsArray())
        {
            var parsed = TasksLine.Parse(Qodalis.Server.Abstractions.Helpers.QdValueHelpers.SplitShellWords(S(c!["line"])!), spec);
            var want = c["expect"]!;
            Assert.Equal(want["positionals"]!.AsArray().Select(S), parsed.Positionals);
            Assert.Equal(want["lists"]!.AsObject().OrderBy(p => p.Key).Select(p => (p.Key, string.Join("|", p.Value!.AsArray().Select(S)))), parsed.Lists.OrderBy(p => p.Key).Select(p => (p.Key, string.Join("|", p.Value))));
            Assert.Equal(want["values"]!.AsObject().OrderBy(p => p.Key).Select(p => (p.Key, S(p.Value))), parsed.Values.OrderBy(p => p.Key).Select(p => (p.Key, (string?)p.Value)));
            Assert.Equal(want["bools"]!.AsArray().Select(S).Order(), parsed.Bools.Order());
        }
        foreach (var c in TasksVectors.Section("commandLine")["signed"]!.AsArray())
        {
            var signed = TasksLine.SignedOf(c!["input"]!.AsArray().Select(S)!, c["person"]!.GetValue<bool>());
            Assert.Equal(c["expect"]!["add"]!.AsArray().Select(S), signed.Add);
            Assert.Equal(c["expect"]!["remove"]!.AsArray().Select(S), signed.Remove);
        }
    }

    [Fact]
    public void StatusTargets_TheWorkflowOrderDecides()
    {
        var v = TasksVectors.Section("statusTargets");
        var statuses = v["statuses"]!.AsArray().Select(s => new StatusLike(S(s!["id"])!, S(s["name"])!, S(s["category"])!, s["position"]!.GetValue<int>())).ToList();
        Assert.Equal(S(v["done"]), TasksActions.FirstOfCategory(statuses, "done")!.Id);
        foreach (var t in v["toggle"]!.AsArray()) Assert.Equal(S(t!["expect"]), TasksActions.ToggleTarget(statuses, S(t["current"])!)!.Id);
        foreach (var p in v["pick"]!.AsArray()) Assert.Equal(S(p!["expect"]), TasksActions.PickStatus(statuses, S(p["text"]))?.Id);
    }

    [Fact]
    public void DueDay_KeepsOnlyTheDatePart()
    {
        foreach (var c in TasksVectors.Section("dueDay")["inputs"]!.AsArray()) Assert.Equal(S(c!["expect"]), TasksRules.ParseDueDay(S(c["input"])));
    }
}

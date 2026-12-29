using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The definitions API, terminal commands and MCP tools: every route and command once for success and once for its permission (port of Node's jobs-definitions-api.test.ts).</summary>
public sealed class JobDefinitionsApiTests
{
    private static readonly Dictionary<string, string[]> Users = new()
    {
        ["reader"] = ["jobs:read", "commands:execute"],
        ["editor"] = ["jobs:read", "jobs:manage", "jobs:edit", "commands:execute", "http:request"],
        ["manager"] = ["jobs:read", "jobs:manage", "commands:execute"],
        ["author"] = ["jobs:read", "jobs:edit", "commands:execute"],
        ["none"] = ["commands:execute"],
        ["root"] = ["*"],
    };

    private static string Who(string name) => JobsHost.User(name, Users[name]);

    private static JsonObject Def(string name, Action<JsonObject>? extra = null)
    {
        var def = (JsonObject)JsonNode.Parse($$$"""{"name":"{{{name}}}","title":"{{{name}}} title","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}""")!;
        extra?.Invoke(def);
        return def;
    }

    private static string Body(JsonNode node) => node.ToJsonString();

    private static string Create(JsonObject def) => Body(new JsonObject { ["definition"] = def });

    private static string One(string name, string interval = "1m") =>
        $"'{new JsonObject { ["name"] = name, ["interval"] = interval, ["permissions"] = new JsonArray("commands:execute"), ["run"] = new JsonObject { ["type"] = "command", ["commands"] = new JsonArray("echo hi") } }.ToJsonString()}'";

    private static string Yaml(string name) => $"name: {name}\ninterval: 1m\npermissions: [commands:execute]\nrun:\n  type: command\n  commands: [echo hi]\n";

    private static string Obj(params (string Key, object? Value)[] members) => JsonSerializer.Serialize(members.ToDictionary(m => m.Key, m => m.Value));

    // ------------------------------------------------------------------ API

    [Fact]
    public async Task JobCreatedJobUpdatedAndJobDeletedArePublishedByTheApi_WithTheIdsTheCatalogDescribes()
    {
        await using var h = await JobsHost.StartAsync();
        var seen = new EventRecorder(h.Service<IQdEventBus>(), "job:*");
        Assert.Equal(201, (await h.Post("", Create(Def("evented")), Who("editor"))).Code);
        Assert.Equal(200, (await h.Put("/evented", new { definition = Def("evented", d => d["title"] = "new title"), expectedRevision = 1 }, Who("editor"))).Code);
        Assert.Equal(204, (await h.Delete("/evented", Who("editor"))).Code);
        var relevant = seen.Events.Where(e => e.Type is "job:created" or "job:updated" or "job:deleted").ToList();
        Assert.Equal(["job:created", "job:updated", "job:deleted"], relevant.Select(e => e.Type));
        Assert.All(relevant, e => Assert.Equal("def:evented", e.Data["jobId"]));
        var catalog = h.Service<IQdEventCatalog>();
        foreach (var type in new[] { "job:created", "job:updated", "job:deleted", "job:source-error" }) Assert.NotNull(catalog.Find(type));
    }

    [Fact]
    public async Task CreateListGetUpdateTestVersionsRestoreDelete_TheAnswersOfSection17FieldByField()
    {
        await using var h = await JobsHost.StartAsync();
        var created = await h.Post("", Create(Def("nightly", d => { d["schedule"] = "0 3 * * *"; d["timeZone"] = "Europe/Bucharest"; d["enabled"] = true; })), Who("editor"));
        Assert.Equal(201, created.Code);
        Assert.Equal(["definition", "definitionVersion", "enabled", "id", "kind", "name", "origin", "revision"], created.Body!.AsObject().Select(p => p.Key).Order());
        Assert.Equal(("def:nightly", "nightly", "ui", "command", 1, true, 1), ((string?)created["id"], (string?)created["name"], (string?)created["origin"], (string?)created["kind"], (int)created["revision"]!, (bool)created["enabled"]!, (int)created["definitionVersion"]!));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"name":"nightly","title":"nightly title","enabled":true,"schedule":"0 3 * * *","timeZone":"Europe/Bucharest","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}"""), created["definition"]));

        foreach (var id in new[] { "nightly", "def:nightly", Uri.EscapeDataString("def:nightly") })
        {
            var got = await h.Get($"/{id}", Who("reader"));
            Assert.Equal(200, got.Code);
            Assert.Equal(("def:nightly", 1, "ui"), ((string?)got["id"], (int)got["revision"]!, (string?)got["origin"]));
        }
        var list = await h.Get("?size=10", Who("reader"));
        Assert.Equal(1, (int)list["total"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"id":"def:nightly","name":"nightly","title":"nightly title","enabled":true,"origin":"ui","kind":"command","revision":1,"definitionVersion":1}"""), list["items"]![0]));
        Assert.Equal(1, (int)(await h.Get("?q=NIGHT", Who("reader")))["total"]!);
        Assert.Equal("""{"items":[],"total":0}""", (await h.Get("?q=zzz", Who("reader"))).Body!.ToJsonString());

        var updated = await h.Put("/nightly", new { definition = Def("nightly", d => d["title"] = "Two"), expectedRevision = 1 }, Who("editor"));
        Assert.Equal(200, updated.Code);
        Assert.Equal((2, 2, "def:nightly", "Two"), ((int)updated["revision"]!, (int)updated["definitionVersion"]!, (string?)updated["id"], (string?)updated["definition"]!["title"]));
        var stale = await h.Put("/nightly", new { definition = Def("nightly"), expectedRevision = 1 }, Who("editor"));
        Assert.Equal(409, stale.Code);
        Assert.Equal(["error", "message", "revision"], stale.Body!.AsObject().Select(p => p.Key).Order());
        Assert.Equal(("conflict", 2), ((string?)stale["error"], (int)stale["revision"]!));

        var tested = await h.Post("/nightly/test", "{}", Who("editor"));
        Assert.Equal(200, tested.Code);
        Assert.Equal(["duration", "logs", "status"], tested.Body!.AsObject().Select(p => p.Key).Order());
        Assert.Equal("completed", (string?)tested["status"]);
        Assert.Equal(["$ echo hi", "hi"], tested["logs"]!.AsArray().Select(l => (string?)l!["message"]));
        Assert.Equal("info", (string?)tested["logs"]![0]!["level"]);
        Assert.NotEmpty((string?)tested["logs"]![0]!["timestamp"]!);
        Assert.Equal(201, (await h.Post("", Create(Def("failing", d => d["run"]!["commands"] = new JsonArray("boom"))), Who("editor"))).Code);
        var failed = await h.Post("/failing/test", "{}", Who("editor"));
        Assert.Equal(("failed", "command failed: boom (exit code 1)"), ((string?)failed["status"], (string?)failed["error"]));

        var versions = await h.Get("/nightly/versions", Who("reader"));
        Assert.Equal(2, (int)versions["total"]!);
        Assert.Equal([2, 1], versions["items"]!.AsArray().Select(v => (int)v!["version"]!));
        var one = await h.Get("/nightly/versions/1", Who("reader"));
        Assert.Equal((1, "nightly title"), ((int)one["version"]!, (string?)one["definition"]!["title"]));
        Assert.Equal(404, (await h.Get("/nightly/versions/9", Who("reader"))).Code);
        var restored = await h.Post("/nightly/versions/1/restore", "{}", Who("editor"));
        Assert.Equal(200, restored.Code);
        Assert.Equal((3, 3, "nightly title"), ((int)restored["revision"]!, (int)restored["definitionVersion"]!, (string?)restored["definition"]!["title"]));

        Assert.Equal(204, (await h.Delete("/nightly", Who("editor"))).Code);
        Assert.Equal(404, (await h.Get("/nightly", Who("reader"))).Code);
        Assert.Equal(404, (await h.Put("/nightly", new { definition = Def("nightly"), expectedRevision = 1 }, Who("editor"))).Code);
    }

    [Fact]
    public async Task EveryRouteAnswers403WithoutItsPermission_ReadsNeedJobsRead_WritesOfADefinitionJobsEdit_TestsJobsManage()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Post("", Create(Def("x")), Who("editor"));
        (HttpMethod Method, string Path, string? Body)[] reads =
        [
            (HttpMethod.Get, "", null), (HttpMethod.Get, "/x", null), (HttpMethod.Get, "/x/versions", null), (HttpMethod.Get, "/x/versions/1", null), (HttpMethod.Get, "/schema", null),
            (HttpMethod.Post, "/yaml/check", Obj(("yaml", Yaml("y")))), (HttpMethod.Post, "/yaml", Obj(("ids", new[] { "x" }))),
        ];
        foreach (var (method, path, body) in reads)
        {
            Assert.Equal((method.Method, path, "none", 403), (method.Method, path, "none", (await h.SendAsync(method, path, Who("none"), body)).Code));
            Assert.Equal((method.Method, path, "reader", 200), (method.Method, path, "reader", (await h.SendAsync(method, path, Who("reader"), body)).Code));
        }
        (HttpMethod Method, string Path, string? Body)[] writes =
        [
            (HttpMethod.Post, "", Create(Def("z"))), (HttpMethod.Put, "/x", Body(JsonSerializer.SerializeToNode(new { definition = Def("x"), expectedRevision = 1 })!)),
            (HttpMethod.Delete, "/x", null), (HttpMethod.Post, "/x/test", "{}"), (HttpMethod.Post, "/x/versions/1/restore", "{}"), (HttpMethod.Post, "/import", Obj(("yaml", Yaml("imp")))),
        ];
        foreach (var (method, path, body) in writes)
        {
            var refused = await h.SendAsync(method, path, Who("reader"), body);
            Assert.Equal((method.Method, path, 403), (method.Method, path, refused.Code));
            Assert.Contains(path.EndsWith("/test") ? "jobs:manage" : "jobs:edit", (string?)refused["message"]);
        }
        // jobs:manage alone cannot write a definition; jobs:edit alone can write but not test
        foreach (var (method, path, body) in writes.Where(w => !w.Path.EndsWith("/test")))
            Assert.Equal((method.Method, path, 403), (method.Method, path, (await h.SendAsync(method, path, Who("manager"), body)).Code));
        Assert.Equal(201, (await h.Post("", Create(Def("by-author")), Who("author"))).Code);
        Assert.Equal(403, (await h.Post("/by-author/test", "{}", Who("author"))).Code);
        Assert.NotEqual(403, (await h.Post("/x/test", "{}", Who("manager"))).Code);
    }

    [Fact]
    public async Task AnswersABodyThatIsNotAnObject_AMissingFieldAndAnUnknownVersionWithTheErrorShape()
    {
        await using var h = await JobsHost.StartAsync();
        var none = await h.Post("", "{}", Who("editor"));
        Assert.Equal(400, none.Code);
        Assert.Equal(("invalid_field", "definition"), ((string?)none["error"], (string?)none["field"]));
        var invalid = await h.Post("", """{"definition":{"name":"a","schedule":"x","run":{"type":"command","commands":[]}}}""", Who("editor"));
        Assert.Equal(400, invalid.Code);
        Assert.Equal("invalid_definition", (string?)invalid["error"]);
        Assert.Equal([("invalid_field", "schedule"), ("missing_field", "run.commands")], invalid["issues"]!.AsArray().Select(i => ((string?)i!["code"]!, (string?)i["field"]!)));
        Assert.Equal("error", (string?)invalid["issues"]![0]!["severity"]);
        Assert.Contains("cron", (string?)invalid["issues"]![0]!["message"]);
        Assert.Equal(400, (await h.Get("?page=0", Who("reader"))).Code);
        Assert.True((await h.Post("", "{ nope", Who("editor"))).Code >= 400);
    }

    [Fact]
    public async Task PermissionEscalation_AnEditorMayNotGrantWhatTheyLack_403WithThePermissions()
    {
        await using var h = await JobsHost.StartAsync();
        var refused = await h.Post("", Create(Def("e", d => d["permissions"] = new JsonArray("commands:execute", "flows:admin"))), Who("editor"));
        Assert.Equal(403, refused.Code);
        Assert.Equal(("permission_escalation", "permissions"), ((string?)refused["error"], (string?)refused["field"]));
        Assert.Equal("""["flows:admin"]""", refused["permissions"]!.ToJsonString());
        Assert.Equal(201, (await h.Post("", Create(Def("e", d => d["permissions"] = new JsonArray("commands:execute", "flows:admin"))), Who("root"))).Code);
    }

    [Fact]
    public async Task GetSchema_TheSchemaOfOneJob_TheKindsWithTheirSettings_AndAnETagThat304s()
    {
        await using var h = await JobsHost.StartAsync();
        var res = await h.Get("/schema", Who("reader"));
        Assert.Equal(200, res.Code);
        var etag = res.Headers.ETag!.Tag;
        Assert.Matches("^\"[0-9a-f]{20}\"$", etag);
        Assert.Equal([("command", true), ("http", true), ("flow", false)], res["kinds"]!.AsArray().Select(k => ((string?)k!["type"]!, (bool)k["available"]!)));
        Assert.Equal("Command", (string?)res["kinds"]![0]!["title"]);
        Assert.Equal(["commands"], res["kinds"]![0]!["configSchema"]!["required"]!.AsArray().Select(r => (string?)r));
        Assert.Equal(["method", "url", "headers", "body", "expectStatus"], res["kinds"]![1]!["configSchema"]!["properties"]!.AsObject().Select(p => p.Key));
        Assert.Contains("2020-12", (string?)res["$schema"]);
        Assert.Equal(["name", "run"], res["required"]!.AsArray().Select(r => (string?)r));
        Assert.Equal(["name", "title", "description", "enabled", "schedule", "time_zone", "interval", "on_event", "filter", "permissions", "params", "run", "retry", "timeout", "overlap", "notify_on_failure", "group", "tags"],
            res["properties"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["command", "http"], res["properties"]!["run"]!["oneOf"]!.AsArray().Select(r => (string?)r!["properties"]!["type"]!["const"]));
        Assert.Equal("""{"type":"boolean","title":"Continue when a command fails"}""", res["properties"]!["run"]!["oneOf"]![0]!["properties"]!["continue_on_error"]!.ToJsonString());
        Assert.Equal(304, (await h.SendAsync(HttpMethod.Get, "/schema", Who("reader"), ifNoneMatch: etag)).Code);
    }

    [Fact]
    public async Task WithFlowsInstalledTheSchemaListsFlowAndEveryActionStepType_NotControlTriggerActionCommandOrActionHttp()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var kinds = (await h.Get("/schema", Who("reader")))["kinds"]!.AsArray();
        string[] types = [.. kinds.Select(k => (string)k!["type"]!)];
        Assert.Subset(types.ToHashSet(), new HashSet<string> { "command", "http", "flow", "jobs.trigger" });
        Assert.True((bool)kinds.Single(k => (string?)k!["type"] == "flow")!["available"]!);
        Assert.DoesNotContain(types, t => t.StartsWith("trigger.") || t.StartsWith("control.") || t is "action.command" or "action.http");
        var publish = kinds.Single(k => (string?)k!["type"] == "action.publishEvent")!;
        Assert.Equal((true, "Publish an event"), ((bool)publish["available"]!, (string?)publish["title"]));
        Assert.NotNull(kinds.Single(k => (string?)k!["type"] == "jobs.trigger")!["configSchema"]!["properties"]!["job"]);
    }

    [Fact]
    public async Task Yaml_CheckAnswersJobsAndErrors_ExportAnswersYamlForADefinitionOrIds_ImportAnswersDefinitions()
    {
        await using var h = await JobsHost.StartAsync();
        var ok = await h.Post("/yaml/check", Obj(("yaml", Yaml("a"))), Who("reader"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"jobs":[{"name":"a","definition":{"name":"a","interval":"1m","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}},"line":1,"issues":[]}],"errors":[]}"""), ok.Body));
        var bad = await h.Post("/yaml/check", Obj(("yaml", "name: a\nbogus: 1\n")), Who("reader"));
        Assert.Equal("[]", bad["jobs"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"line":2,"column":1,"code":"unknown_key","message":"bogus is not a key of a job"}]"""), bad["errors"]));
        Assert.Equal(400, (await h.Post("/yaml/check", """{"yaml":5}""", Who("reader"))).Code);

        var exported = await h.Post("/yaml", Body(new JsonObject { ["definition"] = Def("b", d => d["schedule"] = "0 3 * * *") }), Who("reader"));
        Assert.Equal("name: b\ntitle: b title\nschedule: 0 3 * * *\npermissions: [commands:execute]\nrun:\n  type: command\n  commands: [echo hi]\n", (string?)exported["yaml"]);

        var imported = await h.Post("/import", Obj(("yaml", $"{Yaml("i1")}---\n{Yaml("i2")}")), Who("editor"));
        Assert.Equal(201, imported.Code);
        Assert.Equal([("i1", "ui", 1, "command"), ("i2", "ui", 1, "command")], imported["definitions"]!.AsArray().Select(d => ((string?)d!["name"]!, (string?)d["origin"]!, (int)d["revision"]!, (string?)d["kind"]!)));
        Assert.Contains("---\nname: i2", (string?)(await h.Post("/yaml", """{"ids":["i1","def:i2"]}""", Who("reader")))["yaml"]);
        var taken = await h.Post("/import", Obj(("yaml", Yaml("i1"))), Who("editor"));
        Assert.Equal((409, "name_taken"), (taken.Code, (string?)taken["error"]));
        var over = await h.Post("/import", Obj(("yaml", Yaml("i1").Replace("1m", "2m")), ("overwrite", true)), Who("editor"));
        Assert.Equal((2, 2), ((int)over["definitions"]![0]!["revision"]!, (int)over["definitions"]![0]!["definitionVersion"]!));
        var broken = await h.Post("/import", Obj(("yaml", "name: n\nrun:\n  type: nope\n")), Who("editor"));
        Assert.Equal(400, broken.Code);
        Assert.Equal("invalid_yaml", (string?)broken["error"]);
        Assert.Equal((3, 9, "invalid_field"), ((int)broken["errors"]![0]!["line"]!, (int)broken["errors"]![0]!["column"]!, (string?)broken["errors"]![0]!["code"]));
        Assert.Equal(404, (await h.Get("/n", Who("reader"))).Code);
        var big = await h.Post("/import", Obj(("yaml", $"name: n\n# {new string('x', 300 * 1024)}\n")), Who("editor"));
        Assert.Equal(413, big.Code);
    }

    [Fact]
    public async Task TheJobsListAndDetailAnswersCarryOriginKindAndDefinitionVersion()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Configure = c => c.AddJob(new NoopJob(), o => { o.Id = "code-job"; o.Name = "Code job"; o.Interval = TimeSpan.FromHours(1); }) });
        await h.Post("", Create(Def("rt")), Who("editor"));
        var list = (await h.Get("", Who("reader"), "/api/v1/qd/jobs")).Body!.AsArray();
        var rt = list.Single(j => (string?)j!["id"] == "def:rt")!;
        Assert.Equal(("ui", "command", 1), ((string?)rt["origin"], (string?)rt["kind"], (int)rt["definitionVersion"]!));
        var code = list.Single(j => (string?)j!["id"] == "code-job")!;
        Assert.Equal("code", (string?)code["origin"]);
        Assert.Null(code["kind"]);
        var detail = await h.Get($"/{Uri.EscapeDataString("def:rt")}", Who("reader"), "/api/v1/qd/jobs");
        Assert.Equal(("def:rt", "ui", "command", 1), ((string?)detail["id"], (string?)detail["origin"], (string?)detail["kind"], (int)detail["definitionVersion"]!));
    }

    private sealed class NoopJob : IQdJob
    {
        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ------------------------------------------------------------------ terminal commands

    private static async Task<(int Status, int ExitCode, string Text, JsonElement Body)> Run(JobsHost h, string line, string? who = null)
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        if (who != null) h.Client.DefaultRequestHeaders.Add("X-Test-User", who);
        var (status, text, body) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        var exit = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("exitCode", out var e) ? e.GetInt32() : -1;
        return (status, exit, text, body);
    }

    [Fact]
    public async Task JobsListAndJobsDefinitionsListShowCreateUpdateVersionsRestoreTestCheckImportExportDelete()
    {
        await using var h = await JobsHost.StartAsync();
        var root = Who("root");
        var created = await Run(h, $"jobs definitions create --definition {One("term")}", root);
        Assert.Equal(0, created.ExitCode);
        Assert.Contains("term created.", created.Text);
        var listed = await Run(h, "jobs definitions list", root);
        Assert.Equal(0, listed.ExitCode);
        Assert.All(new[] { "term", "command", "ui", "enabled" }, cell => Assert.Contains(cell, listed.Text));
        Assert.Contains("term", (await Run(h, "jobs definitions", root)).Text);
        var shown = await Run(h, "jobs definitions show term --json", root);
        var json = JsonNode.Parse(shown.Text)!;
        Assert.Equal(("def:term", "ui", 1), ((string?)json["id"], (string?)json["origin"], (int)json["revision"]!));
        Assert.Contains("interval: 1m", (await Run(h, "jobs definitions show term --yaml", root)).Text);
        Assert.Contains("term updated (revision 2, version 2).", (await Run(h, $"jobs definitions update term --definition {One("term", "5m")}", root)).Text);
        Assert.Equal(2, (int)JsonNode.Parse((await Run(h, "jobs definitions versions term --json", root)).Text)!["total"]!);
        Assert.Contains("term restored from version 1 (now version 3).", (await Run(h, "jobs definitions restore term 1", root)).Text);
        var tested = await Run(h, "jobs definitions test term", root);
        Assert.Equal(0, tested.ExitCode);
        Assert.Matches(@"\$ echo hi[\s\S]*Test run: completed in \d+ ms", tested.Text);
        Assert.Contains("1 job(s) read, no problems.", (await Run(h, $"jobs definitions check --definition {One("c")}", root)).Text);
        var bad = await Run(h, "jobs definitions check --definition '{\"name\":\"x\",\"zzz\":1}'", root);
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches(@"1:\d+ unknown_key zzz is not a key of a job", bad.Text);
        Assert.Contains("imp imported (revision 1).", (await Run(h, $"jobs definitions import --definition {One("imp")}", root)).Text);
        Assert.Contains("name: imp", (await Run(h, "jobs definitions export imp", root)).Text);
        var noYes = await Run(h, "jobs definitions delete imp", root);
        Assert.Equal(1, noYes.ExitCode);
        Assert.Contains("add --yes", noYes.Text);
        Assert.Contains("imp deleted.", (await Run(h, "jobs definitions delete imp --yes", root)).Text);
        await Assert.ThrowsAsync<JobDefinitionException>(() => h.Jobs.GetAsync(JobDefinitionsService.SystemCaller, "imp"));
        Assert.Contains("def:term", (await Run(h, "jobs list", root)).Text);
    }

    [Fact]
    public async Task ACommandWithAMissingNameOrAFailingJobExits1WithItsMessage()
    {
        await using var h = await JobsHost.StartAsync();
        var root = Who("root");
        Assert.Equal(1, (await Run(h, "jobs definitions show", root)).ExitCode);
        Assert.Contains("job not found", (await Run(h, "jobs definitions show ghost", root)).Text);
        await h.Jobs.CreateAsync(JobDefinitionsService.SystemCaller, Def("boomer", d => d["run"]!["commands"] = new JsonArray("boom")));
        var failed = await Run(h, "jobs definitions test boomer", root);
        Assert.Equal(1, failed.ExitCode);
        Assert.Contains("Test run: failed", failed.Text);
    }

    [Fact]
    public async Task EveryCommandNeedsItsPermission_JobsReadForReads_JobsEditForWrites_JobsManageForTests()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(JobDefinitionsService.SystemCaller, Def("perm"));
        foreach (var line in new[] { "jobs definitions list", "jobs definitions show perm", "jobs definitions versions perm", "jobs definitions export perm", $"jobs definitions check --definition {One("a")}" })
        {
            Assert.Equal((line, 403), (line, (await Run(h, line, Who("none"))).Status));
            Assert.Equal((line, 200), (line, (await Run(h, line, Who("reader"))).Status));
        }
        Assert.Equal(403, (await Run(h, "jobs definitions test perm", Who("reader"))).Status);
        foreach (var line in new[] { "jobs definitions delete perm --yes", "jobs definitions restore perm 1", $"jobs definitions create --definition {One("b")}", $"jobs definitions update perm --definition {One("perm")}", $"jobs definitions import --definition {One("c")}" })
            Assert.Equal((line, 403), (line, (await Run(h, line, Who("reader"))).Status));
        Assert.Equal(0, (await Run(h, "jobs definitions test perm", Who("editor"))).ExitCode);
    }

    // ------------------------------------------------------------------ MCP tools

    [Fact]
    public async Task McpTools_TheToolsTheirPermissionsAndWhatTheyAnswer()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var provider = new JobDefinitionsMcpToolProvider(h.Host.Services);
        var context = new McpToolContext(new QdPrincipal("u", "ann", ["jobs:read", "jobs:manage", "jobs:edit", "commands:execute"]), h.Host.Services);
        var tools = await provider.GetToolsAsync(context, CancellationToken.None);
        Assert.Equal([("jobs_definitions_list", "jobs:read"), ("jobs_definitions_get", "jobs:read"), ("jobs_definitions_schema", "jobs:read"), ("jobs_definitions_check_yaml", "jobs:read"),
            ("jobs_definitions_save", "jobs:edit"), ("jobs_definitions_delete", "jobs:edit"), ("jobs_definitions_test", "jobs:manage")],
            tools.Select(t => (t.Name, t.RequiredPermissions![0])));
        Task<McpToolResult> Call(string name, string args) => tools.Single(t => t.Name == name).CallAsync!((JsonObject)JsonNode.Parse(args)!, context, CancellationToken.None);
        var saved = await Call("jobs_definitions_save", Create(Def("m")));
        Assert.False(saved.IsError);
        Assert.Equal(("def:m", 1), ((string?)saved.Structured!["id"], (int)saved.Structured["revision"]!));
        var yamlSaved = await Call("jobs_definitions_save", Obj(("yaml", Yaml("m").Replace("1m", "2m"))));
        Assert.Equal((2, 2), ((int)yamlSaved.Structured!["revision"]!, (int)yamlSaved.Structured["definitionVersion"]!));
        Assert.Equal("invalid_yaml", (string?)(await Call("jobs_definitions_save", Obj(("yaml", "name: m\nbogus: 1\n")))).Structured!["error"]);
        Assert.Equal(1, (int)(await Call("jobs_definitions_list", "{}")).Structured!["total"]!);
        var got = (await Call("jobs_definitions_get", """{"name":"m","yaml":true}""")).Structured!;
        Assert.Equal("m", (string?)got["name"]);
        Assert.Contains("interval: 2m", (string?)got["yaml"]);
        Assert.NotNull((await Call("jobs_definitions_schema", "{}")).Structured!["kinds"]);
        Assert.Equal("[]", (await Call("jobs_definitions_check_yaml", Obj(("yaml", Yaml("q"))))).Structured!["errors"]!.ToJsonString());
        Assert.Equal("completed", (string?)(await Call("jobs_definitions_test", """{"name":"m"}""")).Structured!["status"]);
        var refused = await Call("jobs_definitions_save", Create(Def("n", d => d["permissions"] = new JsonArray("flows:admin"))));
        Assert.True(refused.IsError);
        Assert.Equal("permission_escalation", (string?)refused.Structured!["error"]);
        Assert.False((await Call("jobs_definitions_delete", """{"name":"m"}""")).IsError);
        Assert.True((await Call("jobs_definitions_get", """{"name":"m"}""")).IsError);
    }

    // ------------------------------------------------------------------ the whole path, on a real host

    [Fact]
    public async Task ACommandJobDefinedThroughTheApiIsScheduled_RunNowRunsIt_AndTheExecutionIsInTheHistory()
    {
        await using var h = await JobsHost.StartAsync();
        var created = await h.Post("", Create(Def("pulse", d => d["interval"] = "1h")), Who("editor"));
        Assert.Equal(201, created.Code);
        // it is on the scheduler like a code job, with its interval, and listed by the jobs API
        var registration = h.Scheduler.Jobs["def:pulse"];
        Assert.Equal((TimeSpan.FromHours(1), JobStatus.Active), (registration.Options.Interval!.Value, registration.Status));
        Assert.Equal("def:pulse", (string?)(await h.Get("/def:pulse", Who("reader"), "/api/v1/qd/jobs"))["id"]);
        // "run now" through the jobs API (jobs:manage)
        var trigger = await h.SendAsync(HttpMethod.Post, "/def:pulse/trigger", Who("editor"), "{}", prefix: "/api/v1/qd/jobs");
        Assert.Equal(200, trigger.Code);
        var runs = await h.FinishedAsync("pulse");
        Assert.Equal(JobExecutionStatus.Completed, runs[0].Status);
        var saved = (await h.Service<IQdJobStorageProvider>().GetExecutionAsync(runs[0].Id))!;
        Assert.Equal(["$ echo hi", "hi"], saved.Logs.Select(l => l.Message));
        Assert.Equal(["echo hi"], h.Ran);
        // a test run is not in the history
        await h.Post("/pulse/test", "{}", Who("editor"));
        Assert.Equal(1, await h.RunCountAsync("pulse"));
    }
}

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Services;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Plugin.Docker;
using static Qodalis.Server.Tests.Docker.DockerRegistryFixtures;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// Sections 14.2 to 14.4 and 14.7 of the contract (the port of Node's <c>docker-stack-ux.test.ts</c>): containers that belong to a stack
/// (managed or not), what a Stack says about editing (<c>editable</c>, <c>reason</c>, no private paths), the merged logs of a stack, the
/// containers using a volume, the network connect and disconnect routes with their audit entries, and the rules found in review.
/// </summary>
public sealed class DockerStackUxTests
{
    private sealed class Ctx(DockerHarness h) : IAsyncDisposable
    {
        public DockerHarness H { get; } = h;
        public DockerApi Api { get; } = new(h);

        public static async Task<Ctx> Start(DockerHarnessOptions? options = null, Func<DockerSettings, DockerSettings>? settings = null) =>
            new(await DockerHarness.StartAsync(new DockerHarnessOptions
            {
                Settings = s =>
                {
                    var withDefault = s with { AllowPrivileged = true };
                    return settings == null ? withDefault : settings(withDefault);
                },
                Engine = options?.Engine, NoDataDir = options?.NoDataDir ?? false,
            }));

        public Task<DockerRes> Get(string path) => Api.Get(path);
        public Task<DockerRes> Post(string path, object? body = null) => Api.Post(path, body);
        public Task<DockerRes> Put(string path, object? body = null) => Api.Put(path, body);

        public DockerSettings S { get => H.Settings; set => H.Settings = value; }

        /// <summary>Edits a container through its spec and waits for the operation.</summary>
        public async Task<DockerOperation> Edit(string reference, Action<JsonObject> change)
        {
            var spec = (JsonObject)(await Api.Get($"/admin/containers/{reference}/spec"))["spec"]!.DeepClone();
            change(spec);
            var res = await Api.Put($"/admin/containers/{reference}", new JsonObject { ["spec"] = spec });
            Assert.True(res.Status == 202, res.Body?.ToJsonString());
            return await H.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        }

        public async Task<List<string>> Names() => J.Strings((await Get("/stacks"))["stacks"], "name");

        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private static async Task<List<AuditEntry>> Audits(DockerHarness h, string prefix) => (await h.AuditAsync()).Where(e => e.Event.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private static string Error(DockerRes res) => res.Error;

    private static JsonNode? Props(AuditEntry e) => JsonSerializer.SerializeToNode(e.Properties);

    private static void AddEnv(JsonObject spec, string entry)
    {
        var env = spec["env"] is JsonArray a ? (JsonArray)a.DeepClone() : [];
        env.Add(entry);
        spec["env"] = env;
    }

    // ---- 14.2 containers that belong to a stack ----

    [Fact]
    public async Task Containers_AManagedStack_TheSpecSaysEditableFalseTheReasonTheStackAndStackEditable_TheEditStays409()
    {
        await using var c = await Ctx.Start();
        var res = (await c.Get("/admin/containers/web/spec")).Body!;
        CJ.AssertHas(res, """{"stack":"shop","stackEditable":true,"editable":false,"reason":"container web belongs to stack shop; edit the stack"}""");
        Assert.False(res.AsObject().ContainsKey("warning"));
        var edit = await c.Put("/admin/containers/web", new { spec = new { image = "nginx:1.27" } });
        Assert.Equal((409, "container web belongs to stack shop; edit the stack"), (edit.Status, edit.Error));
    }

    [Fact]
    public async Task Containers_StackEditableSaysWhetherTheStackItselfCanBeEdited_TheContainerEditIsStill409()
    {
        await using var c = await Ctx.Start();
        c.S = c.S with { Protect = ["db"] };
        CJ.AssertHas((await c.Get("/admin/containers/web/spec")).Body, """{"stackEditable":false,"editable":false,"reason":"container web belongs to stack shop; edit the stack"}""");
        c.S = c.S with { Protect = [], ComposeCommand = "/nonexistent/docker compose" };
        Assert.False((await c.Get("/admin/containers/web/spec"))["stackEditable"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Containers_AStackThePluginDoesNotManage_EditableWithAWarning_TheEditWorksAndARecreateKeepsEveryComposeLabel()
    {
        await using var c = await Ctx.Start();
        var read = (await c.Get("/admin/containers/scheduler/spec")).Body!;
        CJ.AssertHas(read, $$"""{"stack":"jobs","stackEditable":false,"editable":true,"warning":{{JsonSerializer.Serialize(DockerService.UnmanagedWarning("scheduler", "jobs"))}}}""");
        Assert.Equal("container scheduler belongs to stack jobs, whose compose file the Console does not manage: docker compose up of that stack will undo these changes", read["warning"]!.ToString());
        Assert.False(read.AsObject().ContainsKey("reason"));
        // the spec does not carry the compose labels (they are reserved), the recreate keeps them anyway
        Assert.True(read["spec"]!["labels"] is null || read["spec"]!["labels"]!.AsObject().Count == 0);
        var hashBefore = (await c.Get("/containers/scheduler"))["container"]!["labels"]!["com.docker.compose.config-hash"]!.ToString();
        var op = await c.Edit("scheduler", s => AddEnv(s, "EXTRA=1"));
        Assert.Equal("done", op.State);
        var created = c.H.Engine.Calls("POST", "/containers/create").Last().Body!;
        J.Eq($$"""
            {"com.docker.compose.project":"jobs","com.docker.compose.service":"scheduler","com.docker.compose.project.working_dir":"/srv/jobs",
             "com.docker.compose.project.config_files":"{{c.H.ComposeRoot}}/jobs/compose.yaml,{{c.H.ComposeRoot}}/jobs/compose.override.yaml"}
            """, created["Labels"]);
        Assert.Contains("EXTRA=1", J.Strings(created["Env"]));
        // the config hash was on the old container and is not kept: the next `docker compose up` recreates it from its file
        Assert.False(created["Labels"]!.AsObject().ContainsKey("com.docker.compose.config-hash"));
        Assert.Matches("^[0-9a-f]{64}$", hashBefore);
        Assert.Null((await c.Get("/containers/scheduler"))["container"]!["labels"]!["com.docker.compose.config-hash"]);
    }

    [Fact]
    public async Task Containers_TheLabelsOfTheSpecAreKeptTogetherWithTheComposeOnes_TheSpecStillCannotNameAComposeLabel()
    {
        await using var c = await Ctx.Start();
        await c.Edit("scheduler", s =>
        {
            s["labels"] = new JsonObject { ["team"] = "ops" };
            AddEnv(s, "EXTRA=1");
        });
        CJ.AssertHas(c.H.Engine.Calls("POST", "/containers/create").Last().Body!["Labels"], """{"team":"ops","com.docker.compose.project":"jobs","com.docker.compose.service":"scheduler"}""");
        var res = await c.Put("/admin/containers/scheduler", new { spec = new { image = "shop/jobs:2.3", labels = new Dictionary<string, string> { ["com.docker.compose.project"] = "other" } } });
        Assert.Equal((400, "labels com.docker.compose.* are reserved"), (res.Status, res.Error));
    }

    [Fact]
    public async Task Containers_AnInPlaceEditOfAnUnmanagedStackContainerDoesNotRecreateIt()
    {
        await using var c = await Ctx.Start();
        var op = await c.Edit("scheduler", s => s["memoryBytes"] = 67108864);
        Assert.Equal("updated in place", op.Message);
        Assert.Empty(c.H.Engine.Calls("POST", "/containers/create"));
    }

    [Fact]
    public async Task Containers_WithNoComposeRootsEveryStackIsUnmanaged_SoItsContainersCanBeEditedWithTheWarning()
    {
        await using var c = await Ctx.Start(settings: s => s with { ComposeRoots = [] });
        CJ.AssertHas((await c.Get("/admin/containers/web/spec")).Body, $$"""{"editable":true,"warning":{{JsonSerializer.Serialize(DockerService.UnmanagedWarning("web", "shop"))}},"stackEditable":false}""");
        Assert.Empty(c.S.ComposeRoots!);
    }

    [Fact]
    public async Task Containers_ProtectedAndHiddenStayAsBefore_AProtectedOneOfAManagedOrUnmanagedStackIs409Protected_AHiddenOne404()
    {
        await using var c = await Ctx.Start(settings: s => s with { Protect = ["db", "scheduler"], Hide = ["worker"] });
        CJ.AssertHas((await c.Get("/admin/containers/db/spec")).Body, """{"editable":false,"reason":"container db is protected"}""");
        CJ.AssertHas((await c.Get("/admin/containers/scheduler/spec")).Body, """{"editable":false,"reason":"container scheduler is protected"}""");
        Assert.Equal(404, (await c.Get("/admin/containers/worker/spec")).Status);
        var edit = await c.Put("/admin/containers/scheduler", new { spec = new { image = "shop/jobs:2.3" } });
        Assert.Equal((409, "container scheduler is protected"), (edit.Status, edit.Error));
        Assert.Equal(["container scheduler is protected"], (await Audits(c.H, "docker.container.update")).Select(e => CJ.Prop(e, "error")).ToList());
    }

    [Fact]
    public async Task Containers_AContainerOfNoStackHasNoStackFieldsButStackNull()
    {
        await using var c = await Ctx.Start();
        var res = (await c.Get("/admin/containers/toolbox/spec")).Body!;
        CJ.AssertHas(res, """{"stack":null,"editable":true}""");
        Assert.False(res.AsObject().ContainsKey("stackEditable"));
        Assert.False(res.AsObject().ContainsKey("warning"));
    }

    // ---- 14.3 stacks ----

    [Fact]
    public async Task Stacks_EditableOrWhyNot_InTheOrderComposeTheFileAProtectedContainerAHiddenOne()
    {
        await using var c = await Ctx.Start();
        async Task<Dictionary<string, string>> Reasons() =>
            (await c.Get("/stacks"))["stacks"]!.AsArray().ToDictionary(s => s!["name"]!.ToString(), s => s!["reason"]?.ToString() ?? (s["editable"]!.GetValue<bool>() ? "editable" : "not editable"));
        Assert.Equal(
            new Dictionary<string, string> { ["analytics"] = "editable", ["jobs"] = $"the compose file of stack jobs is outside the compose folders (composeRoots): {c.H.ComposeRoot}/jobs/compose.yaml", ["shop"] = "editable" },
            await Reasons());
        c.S = c.S with { Protect = ["db"], Hide = ["cache"] };
        Assert.Equal("stack shop has a protected container", (await Reasons())["shop"]);
        c.S = c.S with { Protect = [] };
        Assert.Equal("stack shop has containers this plugin may not change", (await Reasons())["shop"]);
        // a missing file comes before a protected container, a missing compose before everything
        c.S = c.S with { Protect = ["scheduler"], Hide = [] };
        Assert.Contains("is outside the compose folders", (await Reasons())["jobs"]);
        c.S = c.S with { ComposeCommand = "/nonexistent/docker compose" };
        const string missing = "the docker compose CLI was not found on this server";
        Assert.Equal(new Dictionary<string, string> { ["analytics"] = missing, ["jobs"] = missing, ["shop"] = missing }, await Reasons());
        c.S = c.S with { ComposeRoots = [] };
        Assert.Equal("no composeRoots are set", (await Reasons())["shop"]);
    }

    [Fact]
    public async Task Stacks_AStackWithoutALabelFileAndWithoutAFileInARootSaysItHasNoComposeFile_AHostComposeIsNotEnabledForSaysSo()
    {
        await using var c = await Ctx.Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { ConfigFilesLabel = "" } });
        var jobs = (await c.Get("/stacks/jobs"))["stack"]!;
        Assert.Equal((false, "stack jobs has no compose file under composeRoots"), (jobs["editable"]!.GetValue<bool>(), jobs["reason"]!.ToString()));
        c.S = c.S with { ComposeHosts = [] };
        CJ.AssertHas((await c.Get("/stacks/shop"))["stack"], """{"editable":false,"reason":"compose is not enabled for host local"}""");
    }

    [Fact]
    public async Task Stacks_GetStackAnswersEditableAndReasonToo_AlsoForAStackThatIsDown()
    {
        await using var c = await Ctx.Start();
        CJ.AssertHas((await c.Get("/stacks/shop"))["stack"], """{"editable":true}""");
        CJ.AssertHas((await c.Get("/stacks/analytics"))["stack"], """{"state":"down","editable":true}""");
    }

    private static async Task<List<string>> StackNames(Ctx c) =>
        ((await c.Get("/stacks"))["stacks"] as JsonArray)!.Select(s => s!["name"]!.ToString()).ToList();

    /// <summary>The folder analytics is claimed: not listed, and 404 on the stack and its logs.</summary>
    private static async Task AssertGone(Ctx c)
    {
        Assert.DoesNotContain("analytics", await StackNames(c));
        var stack = await c.Get("/stacks/analytics");
        Assert.Equal(404, stack.Status);
        Assert.Equal("no such stack: analytics", stack.Body!["error"]!.ToString());
        Assert.Equal(404, (await c.Get("/stacks/analytics/logs")).Status);
    }

    [Fact]
    public async Task DownStacks_TheLabelOfARunningProjectOfAnotherNameThatNamesTheFoldersFileClaimsIt()
    {
        await using var c = await Ctx.Start();
        Assert.Contains("analytics", await StackNames(c));
        c.H.Engine.SetConfigFilesLabel($" ,{c.H.ComposeRoot}/analytics/compose.yaml, ");
        Assert.Contains("shop", await StackNames(c));
        await AssertGone(c);
    }

    [Fact]
    public async Task DownStacks_ALabelThatNamesAnotherFileDoesNotClaimIt_TheFolderStaysDown()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel($"{c.H.ComposeRoot}/shop/docker-compose.yml");
        Assert.Contains("analytics", await StackNames(c));
        CJ.AssertHas((await c.Get("/stacks/analytics"))["stack"], """{"state":"down"}""");
        Assert.Empty((await c.Get("/stacks/analytics/logs"))["lines"]!.AsArray());
    }

    [Fact]
    public async Task DownStacks_HiddenContainersClaimTheFileToo()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel($"{c.H.ComposeRoot}/analytics/compose.yaml");
        c.S = c.S with { Hide = ["web", "db", "cache", "scheduler"] };
        await AssertGone(c);
    }

    [Fact]
    public async Task DownStacks_APathThroughALinkThatResolvesToTheFileClaimsIt()
    {
        await using var c = await Ctx.Start();
        var dir = Directory.CreateTempSubdirectory("qd-link-").FullName;
        try
        {
            var link = Path.Combine(dir, "linked.yaml");
            File.CreateSymbolicLink(link, Path.Combine(c.H.ComposeRoot, "analytics", "compose.yaml"));
            c.H.Engine.SetConfigFilesLabel(link);
            await AssertGone(c);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static string Label(DockerHarness h, string rest) => Path.Combine(PluginDataDir(h), "tmp", rest);

    [Fact]
    public async Task PrivateFiles_ALabelThatPointsIntoThePrivateFolderIsReportedAsTheStacksManagedFile()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel(Label(c.H, "c-abc123/compose.json"));
        var managed = $"{c.H.ComposeRoot}/shop/docker-compose.yml";
        var shop = (await c.Get("/stacks/shop")).Body!;
        Assert.Equal([managed], J.Strings(shop["stack"]!["configFiles"]));
        Assert.Equal(managed, shop["stack"]!["composeFile"]!.ToString());
        Assert.Equal(managed, shop["composeFile"]!["path"]!.ToString());
        Assert.True(shop["stack"]!["editable"]!.GetValue<bool>());
        var listed = J.Find((await c.Get("/stacks"))["stacks"], "name", "shop")!;
        Assert.Equal([managed], J.Strings(listed["configFiles"]));
        // what the stack says never names the private folder
        Assert.DoesNotContain("c-abc123", new JsonArray(shop.DeepClone(), listed.DeepClone()).ToJsonString());
        // the containers' labels say the same (also in the container routes)
        const string key = "com.docker.compose.project.config_files";
        Assert.Equal([managed, managed, managed], shop["containers"]!.AsArray().Select(x => x!["labels"]![key]!.ToString()).ToList());
        var all = (await c.Get("/containers"))["containers"]!;
        Assert.Equal(managed, J.Find(all, "name", "web")!["labels"]![key]!.ToString());
        Assert.Equal(managed, (await c.Get("/containers/web"))["container"]!["labels"]![key]!.ToString());
        Assert.DoesNotContain("c-abc123", all.ToJsonString());
    }

    [Fact]
    public async Task PrivateFiles_OrLeftOutWhenTheStackHasNoManagedFile()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel(Label(c.H, "c-abc123/compose.json"));
        var jobs = (await c.Get("/stacks/jobs")).Body!;
        Assert.Empty(jobs["stack"]!["configFiles"]!.AsArray());
        Assert.Null(jobs["stack"]!["composeFile"]);
        CJ.AssertHas(jobs["stack"], """{"editable":false,"reason":"stack jobs has no compose file under composeRoots"}""");
        Assert.DoesNotContain("compose.json", jobs.ToJsonString());
        const string key = "com.docker.compose.project.config_files";
        Assert.Equal([false, false], jobs["containers"]!.AsArray().Select(x => x!["labels"]!.AsObject().ContainsKey(key)).ToList());
        Assert.False((await c.Get("/containers/scheduler"))["container"]!["labels"]!.AsObject().ContainsKey(key));
    }

    [Fact]
    public async Task PrivateFiles_AListOfSeveralFilesShowsEachOnce_APrivateOneReplacedByTheManagedFile()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel($"{Label(c.H, "c-1/compose.json")},{c.H.ComposeRoot}/shop/docker-compose.yml");
        Assert.Equal([$"{c.H.ComposeRoot}/shop/docker-compose.yml"], J.Strings((await c.Get("/stacks/shop"))["stack"]!["configFiles"]));
    }

    [Fact]
    public async Task PrivateFiles_TheSystemTempFoldersQdDockerCountsToo_AFolderThatOnlyStartsWithTheSameLettersDoesNot()
    {
        await using var c = await Ctx.Start();
        c.H.Engine.SetConfigFilesLabel(Path.Combine(Path.GetTempPath(), "qd-docker-xyz", "compose.json"));
        Assert.Equal([$"{c.H.ComposeRoot}/shop/docker-compose.yml"], J.Strings((await c.Get("/stacks/shop"))["stack"]!["configFiles"]));
        c.H.Engine.SetConfigFilesLabel(Path.Combine(PluginDataDir(c.H), "tmpfoo", "compose.json"));
        Assert.Equal([Path.Combine(PluginDataDir(c.H), "tmpfoo", "compose.json")], J.Strings((await c.Get("/stacks/shop"))["stack"]!["configFiles"]));
    }

    // ---- GET /stacks/:name/logs ----

    private sealed record Line(string Container, string Service, string Stream, string Time, string Text);

    private static string Pad(string time) => Regex.Replace(time, @"(\.\d*)?Z$", m => $".{(m.Groups[1].Success ? m.Groups[1].Value[1..] : "").PadRight(9, '0')}Z");

    /// <summary>The merged lines the fixtures give, worked out from the fixture files: by time (nine fractional digits), then container name, then order.</summary>
    private static JsonNode Expected((string Name, string Service)[] containers, int tail = 100, string? since = null)
    {
        var lines = new List<(Line Line, int C, int I)>();
        var sorted = containers.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        for (var c = 0; c < sorted.Count; c++)
        {
            var all = JsonNode.Parse(File.ReadAllText(Path.Combine(FakeEngine.EngineFixtures, $"logs-{sorted[c].Name}.json")))!.AsArray();
            var kept = all.Where(l => since == null || DateTimeOffset.Parse(l!["time"]!.ToString()) >= DateTimeOffset.Parse(since)).TakeLast(tail).ToList();
            for (var i = 0; i < kept.Count; i++)
                lines.Add((new Line(sorted[c].Name, sorted[c].Service, kept[i]!["stream"]!.ToString(), kept[i]!["time"]!.ToString(), kept[i]!["text"]!.ToString()), c, i));
        }
        lines.Sort((a, b) =>
        {
            var byTime = string.CompareOrdinal(Pad(a.Line.Time), Pad(b.Line.Time));
            return byTime != 0 ? byTime : a.C != b.C ? a.C.CompareTo(b.C) : a.I.CompareTo(b.I);
        });
        return new JsonArray(lines.Select(l => (JsonNode)new JsonObject
        {
            ["container"] = l.Line.Container, ["service"] = l.Line.Service, ["stream"] = l.Line.Stream, ["time"] = l.Line.Time, ["text"] = l.Line.Text,
        }).ToArray());
    }

    private static readonly (string, string)[] Shop = [("web", "web"), ("db", "db"), ("cache", "cache")];
    private static readonly (string, string)[] Jobs = [("scheduler", "scheduler"), ("worker", "worker")];

    [Fact]
    public async Task Logs_TheLogsOfTheStacksContainersMergedByTime_WithContainerServiceAndStream()
    {
        await using var c = await Ctx.Start();
        var res = (await c.Get("/stacks/shop/logs")).Body!;
        Assert.Equal("local", res["host"]!.ToString());
        J.Eq(Expected(Shop).ToJsonString(), res["lines"]);
        Assert.Equal(["cache", "db", "db", "web", "web", "web", "web"], J.Strings(res["lines"], "container"));
        CJ.AssertHas(res["lines"]!.AsArray().First(l => l!["stream"]!.ToString() == "stderr"), """{"container":"web","service":"web"}""");
    }

    [Fact]
    public async Task Logs_EqualTimesKeepTheContainerOrder_EveryStreamIsKept()
    {
        await using var c = await Ctx.Start();
        var res = (await c.Get("/stacks/jobs/logs")).Body!;
        J.Eq(Expected(Jobs).ToJsonString(), res["lines"]);
        Assert.Equal(["scheduler", "worker"], J.Strings(res["lines"], "container").Take(2).ToList());
        Assert.Equal(["worker", "scheduler"], res["lines"]!.AsArray().Where(l => l!["stream"]!.ToString() == "stderr").Select(l => l!["container"]!.ToString()).ToList());
    }

    [Fact]
    public async Task Logs_TailIsEachContainersTail_Default100_1To2000_AndSincePassesOn()
    {
        await using var c = await Ctx.Start();
        J.Eq(Expected(Shop, 1).ToJsonString(), (await c.Get("/stacks/shop/logs?tail=1"))["lines"]);
        J.Eq(Expected(Shop, 100, "2026-12-04T08:00:06Z").ToJsonString(), (await c.Get("/stacks/shop/logs?since=2026-12-04T08:00:06Z"))["lines"]);
        var logsCalls = c.H.Engine.Calls("GET", "/containers/").Where(r => r.Path.EndsWith("/logs", StringComparison.Ordinal)).ToList();
        Assert.Equal(["1", "1", "1"], logsCalls.Take(3).Select(r => r.Query["tail"]).ToList());
        var seconds = (DateTimeOffset.Parse("2026-12-04T08:00:06Z").ToUnixTimeMilliseconds() / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(logsCalls.Skip(3), r => Assert.Equal(seconds, r.Query["since"]));
        foreach (var bad in new[] { "0", "2001", "x", "1.5" }) Assert.Equal((bad, 400), (bad, (await c.Get($"/stacks/shop/logs?tail={bad}")).Status));
        Assert.Equal(200, (await c.Get("/stacks/shop/logs?tail=2000")).Status);
        Assert.Equal("since must be an ISO 8601 time", (await c.Get("/stacks/shop/logs?since=yesterday")).Error);
    }

    [Fact]
    public async Task Logs_HiddenContainersAreLeftOut_ProtectedOnesAreRead_ADownStackHasNoLines_AnUnknownStackAndHostAre404()
    {
        await using var c = await Ctx.Start();
        c.S = c.S with { Hide = ["cache"], Protect = ["web"] };
        J.Eq(Expected([("web", "web"), ("db", "db")]).ToJsonString(), (await c.Get("/stacks/shop/logs"))["lines"]);
        J.Eq("""{"host":"local","lines":[]}""", (await c.Get("/stacks/analytics/logs")).Body);
        J.Eq("""{"error":"no such stack: nope"}""", (await c.Get("/stacks/nope/logs")).Body);
        J.Eq("""{"error":"unknown Docker host: nope"}""", (await c.Get("/stacks/shop/logs?host=nope")).Body);
        c.S = c.S with { Hide = ["db", "web", "cache"] };
        Assert.Equal(404, (await c.Get("/stacks/shop/logs")).Status);
    }

    [Fact]
    public async Task Logs_AStackWhoseContainersAreAllHiddenDoesNotExistEvenWhenItsFolderDoes()
    {
        await using var c = await Ctx.Start();
        c.S = c.S with { Hide = ["web", "db", "cache"] };
        Assert.Equal(404, (await c.Get("/stacks/shop/logs")).Status);
    }

    // ---- 14.4 volumes and networks ----

    [Fact]
    public async Task Volumes_GetVolumeListsTheVisibleContainersThatMountItByName()
    {
        await using var c = await Ctx.Start();
        var res = (await c.Get("/volumes/shop_pgdata")).Body!;
        var only = Assert.Single(res["containers"]!.AsArray())!;
        Assert.Matches("^[0-9a-f]{64}$", only["id"]!.ToString());
        Assert.Equal("db", only["name"]!.ToString());
        Assert.True(res["volume"]!["inUse"]!.GetValue<bool>());
        Assert.Empty((await c.Get("/volumes/old_data"))["containers"]!.AsArray());
        // a hidden container does not exist
        c.S = c.S with { Hide = ["db"] };
        var hidden = (await c.Get("/volumes/shop_pgdata")).Body!;
        Assert.Empty(hidden["containers"]!.AsArray());
        Assert.True(hidden["volume"]!["inUse"]!.GetValue<bool>());
        // the list has no containers field
        Assert.False((await c.Get("/volumes"))["volumes"]![0]!.AsObject().ContainsKey("containers"));
    }

    [Fact]
    public async Task Volumes_AContainerCreatedWithTheVolumeIsListedToo_ByName()
    {
        await using var c = await Ctx.Start();
        var create = await c.Post("/admin/containers", new { spec = new { name = "aaa-reader", image = "nginx:1.27", mounts = new[] { new { type = "volume", source = "shop_cache", destination = "/d", readOnly = true } } }, start = false });
        Assert.Equal(202, create.Status);
        await c.H.Service.WaitOperationAsync(create["operation"]!["id"]!.ToString());
        Assert.Equal(["aaa-reader", "cache"], J.Strings((await c.Get("/volumes/shop_cache"))["containers"], "name"));
    }

    private static List<(string Path, JsonNode? Body)> NetworkCalls(DockerHarness h) => h.Engine.Calls("POST", "/networks/").Select(r => (r.Path, r.Body)).ToList();

    [Fact]
    public async Task Networks_ConnectSendsTheContainersFullIdAndTheAliasesToTheNetworksId_DisconnectSendsForce()
    {
        await using var c = await Ctx.Start();
        var toolbox = (await c.Get("/containers/toolbox"))["container"]!["id"]!.ToString();
        var net = (await c.Get("/networks/backnet"))["network"]!["id"]!.ToString();
        J.Eq("""{"ok":true}""", (await c.Post("/admin/networks/backnet/connect", new { container = "toolbox", aliases = new[] { "tb", "box.internal" } })).Body);
        J.Eq("""{"ok":true}""", (await c.Post("/admin/networks/backnet/disconnect", new { container = "toolbox" })).Body);
        J.Eq("""{"ok":true}""", (await c.Post("/admin/networks/backnet/disconnect", new { container = "toolbox", force = true })).Body);
        var calls = NetworkCalls(c.H);
        Assert.Equal([$"/networks/{net}/connect", $"/networks/{net}/disconnect", $"/networks/{net}/disconnect"], calls.Select(x => x.Path).ToList());
        J.Eq($$$"""{"Container":"{{{toolbox}}}","EndpointConfig":{"Aliases":["tb","box.internal"]}}""", calls[0].Body);
        J.Eq($$"""{"Container":"{{toolbox}}","Force":false}""", calls[1].Body);
        J.Eq($$"""{"Container":"{{toolbox}}","Force":true}""", calls[2].Body);
    }

    [Fact]
    public async Task Networks_AConnectedContainerShowsOnTheNetworkAndIsGoneAfterTheDisconnect_AnEngineRefusalPassesThrough()
    {
        await using var c = await Ctx.Start();
        var made = await c.Post("/admin/containers", new { spec = new { name = "tmp1", image = "alpine:3.20" } });
        Assert.Equal(202, made.Status);
        await c.H.Service.WaitOperationAsync(made["operation"]!["id"]!.ToString());
        Assert.Equal(200, (await c.Post("/admin/networks/backnet/connect", new { container = "tmp1" })).Status);
        Assert.Contains("tmp1", J.Strings((await c.Get("/networks/backnet"))["containers"], "name"));
        Assert.Equal(200, (await c.Post("/admin/networks/backnet/disconnect", new { container = "tmp1" })).Status);
        var again = await c.Post("/admin/networks/backnet/disconnect", new { container = "tmp1" });
        Assert.Equal(400, again.Status);
        Assert.Matches("^container [0-9a-f]{64} is not connected to network backnet$", again.Error);
    }

    [Fact]
    public async Task Networks_TheNetworkByNameOrId_TheContainerByNameIdOrPrefix_BuiltInOtherThanBridgeProtectedAndHiddenAreRefused()
    {
        await using var c = await Ctx.Start(settings: s => s with { Hide = ["internal-*"], Protect = ["postgres*"] });
        var id = (await c.Get("/containers/toolbox"))["container"]!["id"]!.ToString();
        var net = (await c.Get("/networks/backnet"))["network"]!["id"]!.ToString();
        Assert.Equal(200, (await c.Post($"/admin/networks/{net}/connect", new { container = id[..8] })).Status);
        Assert.Equal(200, (await c.Post($"/admin/networks/{net[..12]}/connect", new { container = id })).Status);
        Assert.Equal(200, (await c.Post("/admin/networks/bridge/connect", new { container = "toolbox" })).Status);
        foreach (var builtin in new[] { "host", "none" })
        {
            var res = await c.Post($"/admin/networks/{builtin}/connect", new { container = "toolbox" });
            Assert.Equal((builtin, 409, $"{builtin} is a built-in network"), (builtin, res.Status, res.Error));
        }
        Assert.Equal("container postgres-prod is protected", (await c.Post("/admin/networks/backnet/connect", new { container = "postgres-prod" })).Error);
        Assert.Equal(404, (await c.Post("/admin/networks/backnet/connect", new { container = "internal-agent" })).Status);
        Assert.Equal(404, (await c.Post("/admin/networks/backnet/disconnect", new { container = "internal-agent" })).Status);
        Assert.Equal("more than one container matches aa11bb", (await c.Post("/admin/networks/backnet/connect", new { container = "aa11bb" })).Error);
        Assert.Equal(3, NetworkCalls(c.H).Count);
    }

    [Fact]
    public async Task Networks_ADriverThatReachesThePhysicalNetworkIsRefusedForAConnectUnlessAllowPrivileged_ADisconnectIsFree()
    {
        await using var c = await Ctx.Start(settings: s => s with { AllowPrivileged = false });
        Assert.Equal("network lan: driver macvlan needs the allowPrivileged setting", (await c.Post("/admin/networks/lan/connect", new { container = "toolbox" })).Error);
        Assert.Equal(200, (await c.Post("/admin/networks/lan/disconnect", new { container = "scheduler" })).Status);
        c.S = c.S with { AllowPrivileged = true };
        Assert.Equal(200, (await c.Post("/admin/networks/lan/connect", new { container = "toolbox" })).Status);
    }

    [Fact]
    public async Task Networks_InputErrors_ContainerAliasesForce()
    {
        await using var c = await Ctx.Start();
        async Task Bad(string path, object body, string text)
        {
            var res = await c.Post(path, body);
            Assert.Equal((path, JsonSerializer.Serialize(body), 400, text), (path, JsonSerializer.Serialize(body), res.Status, res.Error));
        }
        const string aliases = "aliases must be a list of up to 20 names (letters, digits, _ . -)";
        await Bad("/admin/networks/backnet/connect", new { }, "container must be a container name or id");
        await Bad("/admin/networks/backnet/connect", new { container = "  " }, "container must be a container name or id");
        await Bad("/admin/networks/backnet/connect", new { container = 5 }, "container must be a container name or id");
        await Bad("/admin/networks/backnet/connect", new { container = "toolbox", aliases = "tb" }, aliases);
        await Bad("/admin/networks/backnet/connect", new { container = "toolbox", aliases = new[] { "-x" } }, aliases);
        await Bad("/admin/networks/backnet/connect", new { container = "toolbox", aliases = new[] { 1 } }, aliases);
        await Bad("/admin/networks/backnet/disconnect", new { container = "toolbox", force = 1 }, "force must be true or false");
        Assert.Equal(200, (await c.Post("/admin/networks/backnet/connect", new { container = "toolbox", aliases = Enumerable.Range(0, 20).Select(i => $"a{i}").ToArray() })).Status);
    }

    [Fact]
    public async Task Networks_UnknownNetworkAndUnknownContainerAre404WithTheEnginesAndThePluginsTexts()
    {
        await using var c = await Ctx.Start();
        J.Eq("""{"error":"network nope not found"}""", (await c.Post("/admin/networks/nope/connect", new { container = "toolbox" })).Body);
        J.Eq("""{"error":"no such container: nope"}""", (await c.Post("/admin/networks/backnet/connect", new { container = "nope" })).Body);
        Assert.Equal(404, (await c.Post("/admin/networks/../connect", new { container = "toolbox" })).Status);
    }

    [Fact]
    public async Task Networks_ReadOnlyModeRefusesBoth_AndTheEntriesAreInTheAuditLogWithTheError()
    {
        await using var c = await Ctx.Start(settings: s => s with { Protect = ["postgres*"] });
        Assert.Equal(200, (await c.Post("/admin/networks/backnet/connect", new { container = "toolbox", aliases = new[] { "tb" } })).Status);
        Assert.Equal(200, (await c.Post("/admin/networks/backnet/disconnect", new { container = "toolbox", force = true })).Status);
        Assert.Equal(409, (await c.Post("/admin/networks/host/connect", new { container = "toolbox" })).Status);
        Assert.Equal(409, (await c.Post("/admin/networks/backnet/connect", new { container = "postgres-prod" })).Status);
        c.S = c.S with { ReadOnly = true };
        Assert.Equal(403, (await c.Post("/admin/networks/backnet/connect", new { container = "toolbox" })).Status);
        Assert.Equal(403, (await c.Post("/admin/networks/backnet/disconnect", new { container = "toolbox" })).Status);
        var entries = await Audits(c.H, "docker.network.");
        Assert.Equal(
            [
                ("docker.network.connect", "docker:local/network/backnet"), ("docker.network.disconnect", "docker:local/network/backnet"),
                ("docker.network.connect", "docker:local/network/host"), ("docker.network.connect", "docker:local/network/backnet"),
                ("docker.network.connect", "docker:local/network/backnet"), ("docker.network.disconnect", "docker:local/network/backnet"),
            ],
            entries.Select(e => (e.Event, e.Target ?? "")).ToList());
        J.Eq("""{"host":"local","network":"backnet","container":"toolbox","aliases":["tb"]}""", Props(entries[0]));
        J.Eq("""{"host":"local","network":"backnet","container":"toolbox","force":true}""", Props(entries[1]));
        J.Eq("""{"host":"local","network":"host","container":"toolbox","error":"host is a built-in network"}""", Props(entries[2]));
        J.Eq("""{"host":"local","network":"backnet","container":"postgres-prod","error":"container postgres-prod is protected"}""", Props(entries[3]));
        J.Eq("""{"host":"local","error":"the Docker plugin is read-only"}""", Props(entries[4]));
        J.Eq("""{"host":"local","error":"the Docker plugin is read-only"}""", Props(entries[5]));
    }

    [Fact]
    public async Task Networks_TheCommands_DockerNetworksConnectAndDisconnect_WithAliasAndForce()
    {
        await using var c = await Ctx.Start();
        var registry = c.H.Services.GetRequiredService<ICliCommandRegistry>();
        async Task<string> Run(string line)
        {
            var res = await c.H.Client.PostAsJsonAsync("/api/v1/qd/execute", DockerCommandTranscriptTests.Body(registry, line, 2));
            var body = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            return string.Join('\n', body["outputs"]!.AsArray().Select(o => o!["value"]!.ToString()));
        }
        Assert.Equal("Connected toolbox to backnet", await Run("docker networks connect backnet toolbox --alias tb"));
        J.Eq("""{"Aliases":["tb"]}""", c.H.Engine.Calls("POST", "/networks/").Last().Body!["EndpointConfig"]);
        Assert.Equal("Disconnected toolbox from backnet", await Run("docker networks disconnect backnet toolbox --force"));
        Assert.True(c.H.Engine.Calls("POST", "/networks/").Last().Body!["Force"]!.GetValue<bool>());
    }

    // ---- 14.7 rules found in review ----

    [Fact]
    public async Task Review_PutAndDeleteOfAStacksComposeFileAreRefusedLikeUp_AProtectedContainer409_HiddenOnes409_RecordedInTheAuditLog()
    {
        await using var c = await Ctx.Start();
        c.S = c.S with { Protect = ["db"] };
        var res = await c.Put("/admin/stacks/shop/compose", new { content = NewFile });
        Assert.Equal((409, "container db is protected"), (res.Status, res.Error));
        res = await c.Api.Del("/admin/stacks/shop/compose");
        Assert.Equal((409, "container db is protected"), (res.Status, res.Error));
        c.S = c.S with { Protect = [], Hide = ["cache"] };
        res = await c.Put("/admin/stacks/shop/compose", new { content = NewFile });
        Assert.Equal((409, "stack shop has containers this plugin may not change"), (res.Status, res.Error));
        res = await c.Api.Del("/admin/stacks/shop/compose");
        Assert.Equal((409, "stack shop has containers this plugin may not change"), (res.Status, res.Error));
        c.S = c.S with { Hide = [] };
        Assert.Equal("stack shop still has containers", (await c.Api.Del("/admin/stacks/shop/compose")).Error);
        Assert.Equal(
            [("docker.stack.compose.write", "container db is protected"), ("docker.stack.compose.remove", "container db is protected"),
             ("docker.stack.compose.write", "stack shop has containers this plugin may not change"), ("docker.stack.compose.remove", "stack shop has containers this plugin may not change")],
            (await Audits(c.H, "docker.stack.compose.")).Select(e => (e.Event, CJ.Prop(e, "error") ?? "")).ToList());
        // the file is untouched
        var content = (await c.Get("/stacks/shop"))["composeFile"]!["content"]!.ToString();
        Assert.Contains("image: nginx:1.27", content);
        Assert.Contains("pgdata", content);
    }

    private static string Folder(DockerHarness h, params string[] parts)
    {
        var path = Path.Combine([h.ComposeRoot, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task DataFolder_AStackFolderThatHoldsALinkToTheDataFolderIsIgnoredForDiscoveryUpWriteDownAndDelete_WithOneWarning()
    {
        await using var c = await Ctx.Start();
        File.WriteAllText(Path.Combine(Folder(c.H, "holder"), "compose.yaml"), NewFile);
        Directory.CreateSymbolicLink(Path.Combine(c.H.ComposeRoot, "holder", "data"), c.H.DataDir);
        Assert.Equal(["analytics", "jobs", "shop"], await c.Names());
        J.Eq("""{"error":"no such stack: holder"}""", (await c.Get("/stacks/holder")).Body);
        Assert.Equal("stack holder has no compose file under composeRoots", (await c.Post("/admin/stacks/holder/up", new { })).Error);
        Assert.Equal("the folder of the compose file is not a plain folder under composeRoots", (await c.Put("/admin/stacks/holder/compose", new { content = NewFile })).Error);
        Assert.Equal(NewFile, File.ReadAllText(Path.Combine(c.H.ComposeRoot, "holder", "compose.yaml")));
        Assert.Equal("stack holder has no compose file under composeRoots", (await c.Api.Del("/admin/stacks/holder/compose")).Error);
        Assert.Equal(404, (await c.Post("/admin/stacks/holder/down", new { })).Status);
        var warnings = c.H.Logs.Where(l => l.Contains("ignoring the stack folder")).ToList();
        Assert.Contains(Path.Combine(c.H.ComposeRoot, "holder"), Assert.Single(warnings));
    }

    [Fact]
    public async Task DataFolder_TheFolderThatIsThePluginsOwnFoundThroughASecondPathToTheDataFolderOrContainsItIsIgnored_OthersAreNot()
    {
        await using var c = await Ctx.Start();
        // a root that is a link to the server's data folder: its folder `plugin-data` contains the plugin's folder
        var link = Path.Combine(c.H.ComposeRoot, "via-link");
        Directory.CreateSymbolicLink(link, c.H.DataDir);
        File.WriteAllText(Path.Combine(c.H.DataDir, "plugin-data", "compose.yaml"), NewFile);
        c.S = c.S with { ComposeRoots = [link, c.H.ComposeRoot] };
        var listed = await c.Names();
        Assert.DoesNotContain("plugin-data", listed);
        Assert.Contains("analytics", listed);
        Assert.Contains("shop", listed);
        Assert.Equal(404, (await c.Get("/stacks/plugin-data")).Status);
    }

    [Fact]
    public async Task DataFolder_TheSearchGoes4LevelsDeep_ALinkAtLevel4IsFound_OneAtLevel5IsNot()
    {
        await using var c = await Ctx.Start();
        foreach (var (name, levels) in new[] { ("deep4", new[] { "a", "b", "c" }), ("deep5", new[] { "a", "b", "c", "d" }) })
        {
            var dir = Folder(c.H, [name, .. levels]);
            File.WriteAllText(Path.Combine(c.H.ComposeRoot, name, "compose.yaml"), NewFile);
            Directory.CreateSymbolicLink(Path.Combine(dir, "link"), c.H.DataDir);
        }
        var listed = await c.Names();
        Assert.DoesNotContain("deep4", listed);
        Assert.Contains("deep5", listed);
    }

    [Fact]
    public async Task DataFolder_AtMost2000EntriesAreLookedAt()
    {
        await using var c = await Ctx.Start();
        var dir = Folder(c.H, "wide");
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), NewFile);
        for (var i = 0; i < 2001; i++) File.WriteAllText(Path.Combine(dir, $"f{i:0000}"), "");
        Directory.CreateSymbolicLink(Path.Combine(dir, "zz-link"), c.H.DataDir);
        Assert.Contains("wide", await c.Names());
    }

    [Fact]
    public async Task DataFolder_WithoutDataFoldersNothingIsIgnored()
    {
        await using var c = await Ctx.Start(new DockerHarnessOptions { NoDataDir = true });
        File.WriteAllText(Path.Combine(Folder(c.H, "holder"), "compose.yaml"), NewFile);
        Directory.CreateSymbolicLink(Path.Combine(c.H.ComposeRoot, "holder", "data"), c.H.DataDir);
        Assert.Contains("holder", await c.Names());
    }
}

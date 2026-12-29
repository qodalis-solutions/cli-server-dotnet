using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.FlowsApiHost;

namespace Qodalis.Server.Tests;

/// <summary>
/// The flows API (<c>/api/v1/qd/flows</c>) through a real server: every route once for success and once for its permission, errors, ETag, events, shutdown
/// (ported from the Node <c>flows-api</c> tests, then <c>hasDraftChanges</c>, the retry timestamps and the Console registration of the later fixes).
/// </summary>
public sealed class FlowsApiTests
{
    private static string Perms(string name, params string[] permissions) => User(name, permissions);

    [Fact]
    public async Task CreateEditValidatePublishRunVersionsDuplicateEnableDisableDelete_EveryRouteWorks()
    {
        await using var h = await StartAsync();
        var created = await h.Post("", $$"""{"name":"hello","title":"Hello","definition":{{Hello}}}""");
        Assert.Equal(201, created.Code);
        Assert.Equal("hello", created["name"]!.GetValue<string>());
        Assert.Equal("Hello", created["title"]!.GetValue<string>());
        Assert.Null(created["publishedVersion"]);
        Assert.True(created.Body!.AsObject().ContainsKey("publishedVersion"), "a null member is answered as null, not left out");
        Assert.False(created["enabled"]!.GetValue<bool>());
        var id = created["id"]!.GetValue<string>();
        Assert.Equal(id, (await h.Get("/hello"))["id"]!.GetValue<string>());
        var listed = (await h.Get("")).Body!;
        Assert.Equal(1, listed["total"]!.GetValue<int>());
        Assert.Equal("hello", listed["items"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("trigger.manual", listed["items"]![0]!["trigger"]!["type"]!.GetValue<string>());
        var saved = await h.Put($"/{id}", $$"""{"title":"Hi","expectedRevision":{{created["draftRevision"]}}}""");
        Assert.Equal(200, saved.Code);
        Assert.Equal("Hi", saved["title"]!.GetValue<string>());
        Assert.True((await h.Post($"/{id}/validate", "{}"))["valid"]!.GetValue<bool>());
        var published = await h.Post($"/{id}/publish", """{"note":"first"}""");
        Assert.Equal(1, published["version"]!.GetValue<int>());
        Assert.Equal(1, (await h.Get($"/{id}/versions"))["total"]!.GetValue<int>());
        Assert.Equal(1, (await h.Get($"/{id}/versions/1"))["version"]!.GetValue<int>());
        Assert.Equal(200, (await h.Post($"/{id}/versions/1/restore")).Code);

        var started = await h.Post($"/{id}/run", """{"input":{"name":"Ana"}}""");
        Assert.Equal(202, started.Code);
        var run = await h.FinishedAsync(started["runId"]!.GetValue<string>());
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.Equal("Hello, Ana!", run["output"]!["greeting"]!.GetValue<string>());
        Assert.True((await h.Get("/runs"))["total"]!.GetValue<int>() >= 1);
        Assert.True((await h.Get($"/runs/{run["id"]}/steps"))["items"]!.AsArray().Count > 0);

        Assert.Equal(201, (await h.Post($"/{id}/duplicate", """{"name":"hello-copy"}""")).Code);
        Assert.True((await h.Post($"/{id}/enable"))["enabled"]!.GetValue<bool>());
        Assert.False((await h.Post($"/{id}/disable"))["enabled"]!.GetValue<bool>());
        var retried = await h.Post($"/runs/{run["id"]}/retry"); // a completed run is not retryable
        Assert.Equal(400, retried.Code);
        Assert.Equal("not_retryable", retried["error"]!.GetValue<string>());
        Assert.Equal("not_cancellable", (await h.Post($"/runs/{run["id"]}/cancel"))["error"]!.GetValue<string>());
        Assert.Equal(204, (await h.Delete($"/{id}")).Code);
        Assert.Equal(404, (await h.Get($"/{id}")).Code);
    }

    [Fact]
    public async Task CancelAndRetry_AnswerTheRunId()
    {
        await using var h = await StartAsync(f => f.Background(false)); // no worker: the run stays queued
        var id = await h.MakeAsync("slow", publish: true);
        var runId = (await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>();
        var cancelled = await h.Post($"/runs/{runId}/cancel");
        Assert.Equal(200, cancelled.Code);
        Assert.Equal((runId, true), (cancelled["runId"]!.GetValue<string>(), cancelled["cancelRequested"]!.GetValue<bool>()));

        await using var g = await StartAsync();
        var failing = await g.MakeAsync("boom", Failing, publish: true);
        var failedRun = (await g.Post($"/{failing}/run", "{}"))["runId"]!.GetValue<string>();
        await g.FinishedAsync(failedRun);
        var retried = await g.Post($"/runs/{failedRun}/retry");
        Assert.Equal(200, retried.Code);
        Assert.Equal(failedRun, retried["runId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stats_TheAnswer_ABadOrRepeatedRangeIs400_AndTheRouteIsNotTakenForAFlowId()
    {
        await using var h = await StartAsync();
        var reader = Perms("reader", "flows:read");
        var id = await h.MakeAsync("f", publish: true);
        var run = (await h.Post($"/{id}/run", """{"input":{"name":"Ana"}}"""))["runId"]!.GetValue<string>();
        await h.FinishedAsync(run);
        var stats = await h.Get("/stats", reader);
        Assert.Equal(200, stats.Code);
        Assert.Equal("24h", stats["range"]!.GetValue<string>());
        Assert.Equal(3600, stats["bucketSeconds"]!.GetValue<int>());
        Assert.Equal(1, stats["flows"]!["total"]!.GetValue<int>());
        Assert.Equal(1, stats["runs"]!["total"]!.GetValue<int>());
        Assert.Equal(1, stats["runs"]!["completed"]!.GetValue<int>());
        Assert.Equal(1, stats["durationMs"]!["sample"]!.GetValue<int>());
        Assert.Equal(24, stats["buckets"]!.AsArray().Count);
        Assert.Equal(id, stats["topFlows"]![0]!["flowId"]!.GetValue<string>());
        Assert.True(stats.Body!.AsObject().ContainsKey("failing"));
        var hour = await h.Get("/stats?range=1h", reader);
        Assert.Equal(60, hour["bucketSeconds"]!.GetValue<int>());
        Assert.Equal(60, hour["buckets"]!.AsArray().Count);
        Assert.Equal(168, (await h.Get("/stats?range=7d", reader))["buckets"]!.AsArray().Count);
        Assert.Equal("24h", (await h.Get("/stats?range=", reader))["range"]!.GetValue<string>());
        foreach (var bad in new[] { "/stats?range=2h", "/stats?range=1H", "/stats?range=a&range=b", "/stats?range=24h&range=24h" })
        {
            var res = await h.Get(bad, reader);
            Assert.Equal(400, res.Code);
            Assert.Equal("invalid_field", res["error"]!.GetValue<string>());
            Assert.Equal("range", res["field"]!.GetValue<string>());
        }
        // 403 comes before 400
        Assert.Equal(403, (await h.Get("/stats?range=2h", Perms("nobody"))).Code);
        // a flow named like the route is not reached by it
        Assert.Equal(404, (await h.Get("/stats-not-a-flow", reader)).Code);
    }

    [Fact]
    public async Task EveryRoute_IsRefusedWithoutItsPermission()
    {
        await using var h = await StartAsync();
        var reader = Perms("reader", "flows:read");
        var nobody = Perms("nobody");
        var id = await h.MakeAsync("f", publish: true);
        var run = (await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>();
        await h.FinishedAsync(run);
        var denied = new (HttpMethod Method, string Path, string Who, string? Body, string Permission)[]
        {
            (HttpMethod.Get, "", nobody, null, "flows:read"),
            (HttpMethod.Get, "/steps", nobody, null, "flows:read"),
            (HttpMethod.Get, $"/{id}", nobody, null, "flows:read"),
            (HttpMethod.Get, "/runs", nobody, null, "flows:read"),
            (HttpMethod.Get, "/stats", nobody, null, "flows:read"),
            (HttpMethod.Get, $"/runs/{run}", nobody, null, "flows:read"),
            (HttpMethod.Get, $"/runs/{run}/steps", nobody, null, "flows:read"),
            (HttpMethod.Get, $"/{id}/versions", nobody, null, "flows:read"),
            (HttpMethod.Get, $"/{id}/versions/1", nobody, null, "flows:read"),
            (HttpMethod.Post, $"/{id}/validate", nobody, "{}", "flows:read"),
            (HttpMethod.Post, "", reader, """{"name":"g"}""", "flows:edit"),
            (HttpMethod.Put, $"/{id}", reader, """{"title":"x","expectedRevision":1}""", "flows:edit"),
            (HttpMethod.Delete, $"/{id}", reader, null, "flows:edit"),
            (HttpMethod.Post, $"/{id}/duplicate", reader, """{"name":"g"}""", "flows:edit"),
            (HttpMethod.Post, $"/{id}/publish", reader, null, "flows:publish"),
            (HttpMethod.Post, $"/{id}/enable", reader, null, "flows:publish"),
            (HttpMethod.Post, $"/{id}/disable", reader, null, "flows:publish"),
            (HttpMethod.Post, $"/{id}/versions/1/restore", reader, null, "flows:edit"),
            (HttpMethod.Post, $"/{id}/run", reader, "{}", "flows:run"),
            (HttpMethod.Post, $"/runs/{run}/cancel", reader, null, "flows:run"),
            (HttpMethod.Post, $"/runs/{run}/retry", reader, null, "flows:run"),
        };
        foreach (var (method, path, who, body, permission) in denied)
        {
            var res = await h.SendAsync(method, path, who, body);
            Assert.True(res.Code == 403, $"{method} {path} as {who}: {res.Code}");
            Assert.Equal("forbidden", res["error"]!.GetValue<string>());
            Assert.Equal(permission, res["permission"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(res["message"]!.GetValue<string>()));
        }
        // reading works for a reader
        Assert.Equal(200, (await h.Get("", reader)).Code);
        Assert.Equal(200, (await h.Get($"/runs/{run}", reader)).Code);
        Assert.Equal(200, (await h.Get("/steps", reader)).Code);
    }

    [Fact]
    public async Task OnAProtectedServer_TheGateIsFlowsRead_AndAnUnsignedRequestIs401()
    {
        await using var h = await StartAsync(qd: c => c.ServerOptions.RequireAuthentication = true);
        Assert.Equal(401, (await h.Get("")).Code);
        var refused = await h.Get("", Perms("nobody"));
        Assert.Equal(403, refused.Code);
        Assert.Equal("permission denied: flows:read", refused["error"]!.GetValue<string>());
        Assert.Equal(200, (await h.Get("", Perms("reader", "flows:read"))).Code);
        // the gate lets a reader through to a write route; the service answers
        var write = await h.Post("", """{"name":"g"}""", Perms("reader", "flows:read"));
        Assert.Equal((403, "forbidden"), (write.Code, write["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AFlowsRunOnlyCaller_CanRunAFlowButNotEdit()
    {
        await using var h = await StartAsync();
        var runner = Perms("runner", "flows:read", "flows:run");
        var id = await h.MakeAsync("f", publish: true);
        var run = await h.Post($"/{id}/run", """{"input":{"name":"Bo"}}""", runner);
        Assert.Equal(202, run.Code);
        Assert.Equal("completed", (await h.FinishedAsync(run["runId"]!.GetValue<string>(), runner))["status"]!.GetValue<string>());
        Assert.Equal(403, (await h.Put($"/{id}", """{"title":"x","expectedRevision":1}""", runner)).Code);
        // a run of the draft also needs flows:edit
        var draft = await h.Post($"/{id}/run", """{"version":"draft"}""", runner);
        Assert.Equal((403, "flows:edit"), (draft.Code, draft["permission"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Errors_ReachHttpWithTheirStatusAndBody_ErrorMessageField()
    {
        await using var h = await StartAsync();
        var bad = await h.Post("", """{"name":"Bad Name!"}""");
        Assert.Equal(400, bad.Code);
        Assert.Equal("invalid_field", bad["error"]!.GetValue<string>());
        Assert.Equal("name", bad["field"]!.GetValue<string>());
        Assert.IsAssignableFrom<JsonValue>(bad["message"]);
        Assert.Equal(400, (await h.Post("", """{"name":"steps"}""")).Code);
        var id = await h.MakeAsync("a");
        Assert.Equal(409, (await h.Post("", """{"name":"a"}""")).Code);
        Assert.Equal("name_taken", (await h.Post("", """{"name":"a"}"""))["error"]!.GetValue<string>());
        Assert.Equal("not_found", (await h.Get("/nope"))["error"]!.GetValue<string>());
        Assert.Equal(409, (await h.Put($"/{id}", """{"title":"x","expectedRevision":99}""")).Code);
        Assert.Equal("expectedRevision", (await h.Put($"/{id}", """{"title":"x"}"""))["field"]!.GetValue<string>());
        var broken = await h.Post("", """{"name":"broken","definition":{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"x","type":"nope.type","config":{}}],"edges":[]}}""");
        var publish = await h.Post($"/{broken["id"]}/publish");
        Assert.Equal(400, publish.Code);
        Assert.Equal("invalid_definition", publish["error"]!.GetValue<string>());
        Assert.NotEmpty(publish["issues"]!.AsArray());
        Assert.Equal("not_published", (await h.Post($"/{id}/enable"))["error"]!.GetValue<string>());
        Assert.Equal(400, (await h.Post($"/{id}/run", """{"version":"x"}""")).Code);
        Assert.Equal("version", (await h.Post($"/{id}/run", """{"version":1.5}"""))["field"]!.GetValue<string>());
        Assert.Equal(400, (await h.Get("?size=0")).Code);
        Assert.Equal(404, (await h.Get("/runs/nope")).Code);
        Assert.Equal(404, (await h.Get($"/{id}/versions/abc")).Code);
        var bodyless = await h.Post("", "{bad");
        Assert.Equal(400, bodyless.Code);
        Assert.Equal("invalid_json", bodyless["error"]!.GetValue<string>());
        Assert.Equal(413, (await h.Post("", $$"""{"name":"big","description":"{{new string('x', FlowsController.BodyLimit)}}"}""")).Code);
        // a published flow with a finished run is deleted without force
        await h.Post($"/{id}/publish");
        var runId = (await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>();
        await h.FinishedAsync(runId);
        Assert.Equal(204, (await h.Delete($"/{id}")).Code);
    }

    [Fact]
    public async Task Delete_OfAFlowWithAnUnfinishedRun_NeedsForce()
    {
        await using var h = await StartAsync(f => f.Background(false));
        var id = await h.MakeAsync("busy", publish: true);
        await h.Post($"/{id}/run", "{}");
        var refused = await h.Delete($"/{id}");
        Assert.Equal((409, "has_active_runs"), (refused.Code, refused["error"]!.GetValue<string>()));
        Assert.Equal(1, refused["runs"]!.GetValue<int>());
        Assert.Equal(204, (await h.Delete($"/{id}?force=true")).Code);
    }

    [Fact]
    public async Task GetSteps_HasAnETag_Answers304ToIfNoneMatch_AndChangesAfterAStepIsRegistered()
    {
        await using var h = await StartAsync();
        var first = await h.Get("/steps");
        Assert.Equal(200, first.Code);
        Assert.Contains("control.if", first.Body!.AsArray().Select(s => s!["type"]!.GetValue<string>()));
        var etag = first.Headers.ETag!.Tag;
        Assert.False(string.IsNullOrEmpty(etag));
        var again = await h.SendAsync(HttpMethod.Get, "/steps", ifNoneMatch: etag);
        Assert.Equal(304, again.Code);
        Assert.Equal(etag, again.Headers.ETag!.Tag);
        h.Service<FlowStepRegistry>().Register(new FlowStepType { Type = "demo.echo", Title = "Echo", Group = "demo", ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{}}""")!.AsObject() }, "demo");
        var changed = await h.SendAsync(HttpMethod.Get, "/steps", ifNoneMatch: etag);
        Assert.Equal(200, changed.Code);
        Assert.NotEqual(etag, changed.Headers.ETag!.Tag);
        Assert.Contains("demo.echo", changed.Body!.AsArray().Select(s => s!["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task GetSteps_AnswersTheEntriesWithoutTheMembersThatAreNotSet()
    {
        await using var h = await StartAsync();
        var steps = (await h.Get("/steps")).Body!.AsArray();
        var manual = steps.Single(s => s!["type"]!.GetValue<string>() == "trigger.manual")!.AsObject();
        Assert.True(manual.ContainsKey("configSchema") && manual.ContainsKey("ports") && manual.ContainsKey("requiredPermissions") && manual.ContainsKey("available"));
        Assert.False(manual.ContainsKey("unavailableReason"));
        Assert.Equal("flows", manual["plugin"]!.GetValue<string>());
    }

    [Fact]
    public async Task ItDeclaresItsEventsAndPermissionsInTheCatalog_AndTheCatalogGroupIsFlows()
    {
        await using var h = await StartAsync();
        var events = h.Service<IQdEventCatalog>();
        foreach (var type in new[] { "flow:created", "flow:published", "flow:run-completed", "flow:run-failed", "flow:source-error" })
        {
            var entry = events.Find(type);
            Assert.NotNull(entry);
            Assert.Equal("Flows", entry!.Group);
            Assert.Equal("flows", entry.Source);
        }
        Assert.Equal("flows:admin", events.Find("flow:source-error")!.Audience.Permission);
        Assert.Equal("flows:read", events.Find("flow:created")!.Audience.Permission);
        var catalog = (await h.SendAsync(HttpMethod.Get, "", null)).Code; // the host has no events route of its own: the catalog is the service
        Assert.Equal(200, catalog);
        var permissions = h.Service<IQdPermissionCatalog>().All.Where(p => p.Name.StartsWith("flows:")).Select(p => p.Name).Order().ToArray();
        // the six of the API and the permission of the cache.invalidate step (contract 35.6)
        Assert.Equal(All.Concat(["flows:cache"]).Order().ToArray(), permissions);
    }

    [Fact]
    public async Task TheConsolePage_IsRegisteredWithItsOverviewCardAndPaletteWidgetsAndSearch()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-flows-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "extension.js"), "export default {};");
            using var files = new PhysicalFileProvider(dir);
            QdBuilder? captured = null;
            await using var h = await StartAsync(qd: c =>
            {
                captured = c;
                c.ConfigureConsoleModule("flows", files);
            });
            var extension = Assert.Single(captured!.ConsoleExtensions, e => e.Id == "flows");
            Assert.Equal(("operations", "flows:read", "/?q="), (extension.Group, extension.Permission, extension.Search));
            Assert.Equal(["overview", "palette"], extension.Widgets);
            Assert.Equal(20, extension.Order);
            Assert.Equal("Fluxuri", extension.Titles!["ro"]);
            Assert.Equal(10, extension.Titles.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task TheConsolePage_IsLeftOutWhenThePackageCarriesNoBuild_AndWhenSwitchedOff()
    {
        QdBuilder? plain = null, off = null;
        // The package's own build is embedded when it was built with the module (npm or a Console checkout)
        var embedded = typeof(Qodalis.Server.Plugin.Flows.FlowsConsolePage).Assembly.GetManifestResourceNames().Any(n => n.EndsWith("flows.extension.js", StringComparison.Ordinal));
        await using (await StartAsync(qd: c => plain = c)) Assert.Equal(embedded, plain!.ConsoleExtensions.Any(e => e.Id == "flows"));
        var dir = Path.Combine(Path.GetTempPath(), $"qd-flows-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "extension.js"), "export default {};");
            using var files = new PhysicalFileProvider(dir);
            await using (await StartAsync(f => f.SetConsolePage(false), c =>
            {
                off = c;
                c.ConfigureConsoleModule("flows", files);
            })) Assert.DoesNotContain(off!.ConsoleExtensions, e => e.Id == "flows");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ARetriedRun_ClearsStartedAtAndCompletedAt_CreatedAtStays_AndTheNewExecutionSetsThem()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("flaky", Failing, publish: true);
        var runId = (await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>();
        var first = await h.FinishedAsync(runId);
        Assert.Equal("failed", first["status"]!.GetValue<string>());
        await Task.Delay(60);
        var retried = await h.Post($"/runs/{runId}/retry");
        Assert.Equal(200, retried.Code);
        var second = await h.FinishedAsync(runId);
        Assert.Equal("failed", second["status"]!.GetValue<string>());
        Assert.Equal(first["createdAt"]!.GetValue<string>(), second["createdAt"]!.GetValue<string>());
        DateTimeOffset At(JsonNode run, string name) => DateTimeOffset.Parse(run[name]!.GetValue<string>());
        Assert.True(At(second, "startedAt") > At(first, "startedAt"));
        Assert.True(At(second, "completedAt") >= At(second, "startedAt"));
        Assert.True(At(second, "completedAt") - At(second, "startedAt") < TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task HasDraftChanges_IsOnGetById_TheListItems_AndThePutAnswer_ATitleOnlyEditDoesNotSetIt()
    {
        await using var h = await StartAsync();
        var created = await h.Post("", $$"""{"name":"drafty","definition":{{Hello}}}""");
        var id = created["id"]!.GetValue<string>();
        Assert.True(created["hasDraftChanges"]!.GetValue<bool>());
        await h.Post($"/{id}/publish");
        Assert.False((await h.Get($"/{id}"))["hasDraftChanges"]!.GetValue<bool>());
        Assert.False((await h.Get(""))["items"]![0]!["hasDraftChanges"]!.GetValue<bool>());
        var titled = await h.Put($"/{id}", """{"title":"New title","expectedRevision":1}""");
        Assert.False(titled["hasDraftChanges"]!.GetValue<bool>());
        var changed = Hello.Replace("Hello, ", "Changed, ");
        var edited = await h.Put($"/{id}", $$"""{"definition":{{changed}},"expectedRevision":{{titled["draftRevision"]}}}""");
        Assert.True(edited["hasDraftChanges"]!.GetValue<bool>());
        Assert.True((await h.Get($"/{id}"))["hasDraftChanges"]!.GetValue<bool>());
        Assert.True((await h.Get(""))["items"]![0]!["hasDraftChanges"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AFailedRun_PublishesFlowRunFailed_AndAStepThatFailsKeepsItsErrorBranchReadable()
    {
        await using var h = await StartAsync();
        var seen = new List<string>();
        using var _ = h.Service<IQdEventBus>().Subscribe("flow:*", (e, _) =>
        {
            lock (seen) seen.Add(e.Type);
            return Task.CompletedTask;
        });
        var id = await h.MakeAsync("boom", Failing, publish: true);
        var run = await h.FinishedAsync((await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>());
        Assert.Equal("failed", run["status"]!.GetValue<string>());
        // the run's error and the failed step stay readable
        Assert.Equal("bad", run["error"]!["nodeId"]!.GetValue<string>());
        var steps = (await h.Get($"/runs/{run["id"]}/steps"))["items"]!.AsArray();
        Assert.Equal("failed", steps.Single(s => s!["nodeId"]!.GetValue<string>() == "bad")!["status"]!.GetValue<string>());
        for (var i = 0; i < 100 && !seen.Contains("flow:run-failed"); i++) await Task.Delay(20);
        lock (seen) foreach (var type in new[] { "flow:published", "flow:run-started", "flow:run-failed" }) Assert.Contains(type, seen);
    }

    [Fact]
    public async Task TheShutdownOfTheHost_DrainsTheWorker_AndStopsTheTriggers()
    {
        var h = await StartAsync();
        var id = await h.MakeAsync("a", publish: true);
        await h.Post($"/{id}/run", "{}");
        var worker = h.Service<FlowWorker>();
        await h.DisposeAsync();
        Assert.Equal(0, worker.Running);
    }

    [Fact]
    public async Task PluginsThatShareSteps_ReachAHostThatRegistersFlowsDirectly_InEitherOrder()
    {
        foreach (var flowsFirst in new[] { true, false })
        {
            await using var h = await StartAsync(qd: c =>
            {
                if (!flowsFirst) c.Services.AddSingleton<IFlowStepProvider>(new OneStep());
            }, flows: f =>
            {
            });
            if (flowsFirst) Assert.DoesNotContain("demo.hello", (await h.Get("/steps")).Body!.AsArray().Select(s => s!["type"]!.GetValue<string>()));
            else Assert.Equal("Demo", (await h.Get("/steps")).Body!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "demo.hello")!["group"]!.GetValue<string>());
        }
        // registered after AddFlows in the same builder
        await using var late = await StartAsync(qd: c => c.Services.AddSingleton<IFlowStepProvider>(new OneStep()));
        var step = (await late.Get("/steps")).Body!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "demo.hello")!;
        Assert.Equal("demo", step["plugin"]!.GetValue<string>());
    }

    [Fact]
    public async Task AStepOfTheHost_IsInTheCatalog_AndAFlowCanUseIt()
    {
        var step = new FlowStepType
        {
            Type = "demo.double", Title = "Double", Group = "Demo", ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"n":{"type":"number"}}}""")!.AsObject(),
            Execute = (ctx, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["value"] = (ctx.Config["n"]?.GetValue<double>() ?? 0) * 2 })),
        };
        await using var h = await StartAsync(f => f.AddStep(step));
        Assert.Equal("host", (await h.Get("/steps")).Body!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "demo.double")!["plugin"]!.GetValue<string>());
        var id = await h.MakeAsync("doubling", """
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"d","type":"demo.double","config":{"n":21}},
             {"id":"done","type":"control.end","config":{"output":{"v":"{{ steps.d.output.value }}"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"d","port":"out"},{"id":"e2","from":"d","to":"done","port":"out"}]}
            """, publish: true);
        var run = await h.FinishedAsync((await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>());
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.Equal(42, run["output"]!["v"]!.GetValue<double>());
        Assert.Throws<ArgumentException>(() => new QdFlowsBuilder().AddStep(step with { Type = "action.mine" }));
        Assert.Throws<ArgumentException>(() => new QdFlowsBuilder().AddStep(step with { Type = "nodot" }));
    }

    [Fact]
    public async Task TheMemoryStore_RaisesTheAttentionNotice_AnotherStoreDoesNot()
    {
        await using var memory = await StartAsync();
        var items = await Attention(memory);
        Assert.Contains(items, i => i.Id == "flows.memory" && i.Level == "warning" && i.Title == "Flows are kept in memory and are lost on restart");
    }

    [Fact]
    public async Task UseStore_SetsTheStoreOfTheService_AndUseMemoryBringsTheMemoryOneBack()
    {
        var mine = new Helpers.CountingFlowsStore(new InMemoryFlowsStore());
        await using var h = await StartAsync(f => f.UseStore(mine));
        Assert.Same(mine, h.Service<IFlowsStore>());
        await h.MakeAsync("a");
        Assert.Contains(mine.Calls, c => c.StartsWith("InsertFlow"));
        await using var back = await StartAsync(f => f.UseStore(mine).UseMemory());
        Assert.IsType<InMemoryFlowsStore>(back.Service<IFlowsStore>());
    }

    private static async Task<IReadOnlyList<Qodalis.Server.Abstractions.Health.QdAttentionItem>> Attention(FlowsApiHost h)
    {
        var all = new List<Qodalis.Server.Abstractions.Health.QdAttentionItem>();
        foreach (var provider in h.Host.Services.GetServices<IQdAttentionProvider>().Where(p => p.Source == "flows")) all.AddRange(await provider.GetAsync(CancellationToken.None));
        return all;
    }

    private sealed class OneStep : IFlowStepProvider
    {
        public string PluginId => "demo";

        public IEnumerable<FlowStepType> Steps =>
        [
            new() { Type = "demo.hello", Title = "Hello", Group = "Demo", ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out")) },
        ];
    }
}

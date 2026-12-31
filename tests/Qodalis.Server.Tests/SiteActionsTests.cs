using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Members of tasks projects the site plugin changes: a stand-in for the tasks plugin's answer (its own rules are the tasks plugin's tests).</summary>
internal sealed class FakeTasksMembers : ITasksMembers
{
    public readonly Dictionary<string, List<JsonObject>> Projects = new() { ["DEMO"] = [new JsonObject { ["kind"] = "user", ["subjectId"] = "owner", ["role"] = "admin" }], ["OTHER"] = [new JsonObject { ["kind"] = "user", ["subjectId"] = "owner", ["role"] = "admin" }] };
    public bool RefuseChanges;

    public Task<JsonObject> GetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, CancellationToken cancellationToken = default)
    {
        if (!Projects.TryGetValue(project, out var members)) throw new TasksPortException(404, "not_found", "not found");
        return Task.FromResult(new JsonObject { ["items"] = new JsonArray(members.Select(m => (JsonNode?)m.DeepClone()).ToArray()), ["total"] = members.Count });
    }

    public Task<JsonObject> SetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, JsonObject members, CancellationToken cancellationToken = default)
    {
        if (!Projects.ContainsKey(project)) throw new TasksPortException(404, "not_found", "not found");
        if (RefuseChanges) throw new TasksPortException(403, "forbidden", "requires admin");
        Projects[project] = [.. ((JsonArray)members["members"]!).OfType<JsonObject>().Select(m => (JsonObject)m.DeepClone())];
        return GetMembersAsync(userId, userName, can, project, cancellationToken);
    }
}

/// <summary>The flows plugin as the site plugin sees it, with a switch that makes switching a flow on or off fail (the all-or-nothing rule of a removal).</summary>
internal sealed class FlakyRecipes(IFlowsRecipes inner) : IFlowsRecipes
{
    public bool FailSetEnabled;
    public Task<JsonObject> GetAsync(FlowsPortCaller caller, string idOrName, CancellationToken ct = default) => inner.GetAsync(caller, idOrName, ct);
    public Task<JsonObject> ListScopeRowsAsync(string plugin, string id, int page, int size, CancellationToken ct = default) => inner.ListScopeRowsAsync(plugin, id, page, size, ct);
    public Task<JsonObject> ListEnabledOnEventAsync(string eventType, CancellationToken ct = default) => inner.ListEnabledOnEventAsync(eventType, ct);
    public Task<JsonObject> CreateAsync(FlowsPortCaller caller, string name, string title, string description, JsonObject definition, string recipe, JsonObject recipeParams, CancellationToken ct = default) => inner.CreateAsync(caller, name, title, description, definition, recipe, recipeParams, ct);
    public Task<JsonObject> SaveDraftAsync(FlowsPortCaller caller, string idOrName, string title, JsonObject definition, int expectedRevision, string recipe, JsonObject recipeParams, CancellationToken ct = default) => inner.SaveDraftAsync(caller, idOrName, title, definition, expectedRevision, recipe, recipeParams, ct);
    public Task PublishAsync(FlowsPortCaller caller, string idOrName, CancellationToken ct = default) => inner.PublishAsync(caller, idOrName, ct);
    public Task SetEnabledAsync(FlowsPortCaller caller, string idOrName, bool enabled, CancellationToken ct = default) =>
        FailSetEnabled && !enabled ? throw new FlowsPortException(503, "unavailable", "the flows plugin is not answering") : inner.SetEnabledAsync(caller, idOrName, enabled, ct);
    public Task RemoveAsync(FlowsPortCaller caller, string idOrName, bool force, CancellationToken ct = default) => inner.RemoveAsync(caller, idOrName, force, ct);
    public Task<string> StartTestRunAsync(FlowsPortCaller caller, string idOrName, JsonObject input, CancellationToken ct = default) => inner.StartTestRunAsync(caller, idOrName, input, ct);
    public Task<int> RunCountSinceAsync(string flowId, string from, CancellationToken ct = default) => inner.RunCountSinceAsync(flowId, from, ct);
    public Task<JsonObject?> RunErrorAsync(string runId, CancellationToken ct = default) => inner.RunErrorAsync(runId, ct);
    public string? CheckHttpTarget(string url) => inner.CheckHttpTarget(url);
    public bool StepAvailable(string type) => inner.StepAvailable(type);
}

/// <summary>
/// Buttons that start a flow (port of the Node <c>site-actions.test.ts</c>): recipes, actions, the public press with its checks and limits, counters, automations, test runs and the rules of the second review. Run for real on
/// the site, flows and tasks plugins; the flows plugin's <c>messaging.send</c> is the messaging plugin's own step (a capture provider takes the mail). This server never renders: the page with the button is a hand-made build.
/// </summary>
public abstract class SiteActionsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private readonly FakeTasksMembers _members = new();
    private FlakyRecipes? _flaky;
    private string _siteId = "";
    private string _page = "";
    private string _home = "";

    private FlowsService Flows => H.Host.Services.GetRequiredService<FlowsService>();

    private async Task World(Action<SiteOptions>? options = null, bool spy = false)
    {
        var directory = new TestTasksDirectory();
        directory.Add("root", [], ["*"]);
        await Start(options, qd =>
        {
            qd.AddMessaging(o => { o.TickInterval = TimeSpan.Zero; o.Secret = "test-secret"; });
            qd.AddTasks(t => t.Background(false).SetDirectory(() => directory));
            qd.AddFlows(f => f.WorkerIntervalMs = 20);
            qd.Services.AddSingleton<ITasksMembers>(_members);
        }, spy: spy);
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _page = Id(await A.Page(_siteId, """{ "title": "Pricing", "slug": "pricing" }"""));
        await A.Publish(_siteId, [_home, _page]);
    }

    /// <summary>A flow of this site that starts on an event; with <paramref name="fail"/> it ends in a failing step.</summary>
    private JsonNode Listener(string evt, string filter, string? fail = null)
    {
        var o = (JsonObject)JsonNode.Parse("""{"schema":1,"permissions":["site:edit","site:read"],"nodes":[],"edges":[]}""")!;
        o["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = _siteId };
        var last = fail == null ? new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() } : new JsonObject { ["id"] = "boom", ["type"] = "control.fail", ["config"] = new JsonObject { ["message"] = fail } };
        o["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.event", ["config"] = new JsonObject { ["event"] = evt, ["filter"] = filter } }, last);
        o["edges"] = new JsonArray(new JsonObject { ["id"] = "e", ["from"] = "trigger", ["to"] = (string)last["id"]!, ["port"] = "out" });
        return o;
    }

    private object Target() => new { kind = "button", pageId = _page, blockId = "cta", field = "primaryLink" };

    private Task<Res> Recipe(string recipe, object? @params = null, object? target = null, string? name = null, object? extra = null)
    {
        var body = new JsonObject { ["recipe"] = recipe, ["params"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(@params ?? new { })), ["target"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(target ?? Target())) };
        if (name != null) body["name"] = name;
        if (extra != null) foreach (var (k, v) in JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra))!.AsObject()) body[k] = v?.DeepClone();
        return A.Post($"/sites/{_siteId}/actions/from-recipe", body);
    }

    private Task<Res> Email(string name = "Request a callback", object? extra = null) => Recipe("email-me", new { to = "owner@example.com" }, name: name, extra: extra);

    /// <summary>A visitor's press: a JSON post from the site's own origin unless said otherwise.</summary>
    private Task<Res> Press(string actionId, object? body = null, string? origin = "http://localhost", bool json = true, Action<HttpRequestMessage>? more = null) =>
        A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Public}/sites/{_siteId}/actions/{actionId}", body ?? new { }, configure: r =>
        {
            if (json) r.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (origin != null) r.Headers.TryAddWithoutValidation("Origin", origin);
            more?.Invoke(r);
        });

    private async Task<List<FlowRunItem>> RunsOf(string flowId) => [.. (await Flows.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = flowId, Size = "50" })).Items];

    private async Task<FlowRunItem?> Completed(string flowId, int count = 1)
    {
        for (var i = 0; i < 300; i++)
        {
            var runs = (await RunsOf(flowId)).Where(r => r.Status == "completed").ToList();
            if (runs.Count >= count) return runs.First();
            await Task.Delay(20);
        }
        return null;
    }

    private async Task<int> RunCount(string flowId) => (await RunsOf(flowId)).Count;

    [Fact]
    public async Task Recipes_the_catalogue_says_what_each_needs_and_unknown_unmet_and_bad_values_are_refused_with_their_codes()
    {
        await World();
        var list = (await A.Get("/action-recipes")).Items;
        Assert.Equal(["email-me", "notify-me", "create-task", "call-url", "run-flow", "add-row", "entry-approved", "page-not-found", "publish-failed"], list.Select(r => (string)r!["id"]!));
        Assert.True(list.Single(r => (string)r!["id"]! == "add-row")!["needs"]!.AsArray().Any(n => !(bool)n!["installed"]!));
        Assert.Equal("recipe_unknown", (await Recipe("nope")).Code);
        var needs = await Recipe("add-row");
        Assert.Equal((409, "recipe_needs"), (needs.Status, needs.Code));
        var bad = await Recipe("notify-me", new { nonsense = "x" });
        Assert.Equal((400, "invalid_params", "nonsense"), (bad.Status, bad.Code, (string)bad.Body!["errors"]![0]!["field"]!));
        Assert.Equal("unknown_page", (await Recipe("notify-me", target: new { kind = "button", pageId = "zzz", blockId = "b", field = "x" })).Code);
    }

    [Fact]
    public async Task A_button_made_from_a_recipe_is_an_action_with_a_flow_and_a_link_and_a_press_starts_the_flow_with_the_fields_and_the_counters_follow()
    {
        await World();
        var made = await Email(extra: new { success = new { type = "message", text = "We will call you" }, confirm = "Sure?" });
        Assert.Equal(201, made.Status);
        var actionId = (string)made["action"]["id"]!;
        Assert.Matches("^act-[0-9a-f]{12}$", actionId);
        Assert.Equal(actionId, (string)made["link"]["actionId"]!);
        var flowId = (string)made["flow"]["id"]!;
        var flow = await Flows.GetAsync(FlowsService.SystemCaller, flowId);
        Assert.True(flow.Enabled);
        Assert.Equal(("email-me", "owner@example.com"), (flow.Recipe!.Recipe, (string)flow.Recipe.Params["to"]!));
        Assert.Equal(("site", _siteId), (flow.Scope!.Plugin, flow.Scope.Id));
        var put = await A.Put($"/sites/{_siteId}/actions/{actionId}", new JsonObject { ["name"] = "Request a callback", ["enabled"] = true, ["success"] = new JsonObject { ["message"] = "We will call you" }, ["fields"] = JsonNode.Parse("""[{"name":"plan","type":"text","maxLength":10},{"name":"seats","type":"number","maxLength":5}]""") });
        Assert.Equal(200, put.Status);
        var ok = await Press(actionId, new { plan = "pro", seats = "3", _page = "/pricing", _t = "5000", other = "dropped" });
        Assert.Equal((200, true, "We will call you"), (ok.Status, (bool)ok["ok"], (string)ok["message"]!));
        var run = await Completed(flowId);
        Assert.NotNull(run);
        var detail = await Flows.RunAsync(FlowsService.SystemCaller, run!.Id);
        var data = detail.Trigger!["data"]!;
        Assert.Equal(("Request a callback", "/pricing", "pro"), ((string)data["actionName"]!, (string)data["pagePath"]!, (string)data["fields"]!["plan"]!));
        Assert.Equal(3, (int)data["fields"]!["seats"]!);
        Assert.Null(data["fields"]!["other"]);
        var one = (await A.Get($"/sites/{_siteId}/actions/{actionId}")).Body!;
        Assert.Equal((1, 1, "on"), ((int)one["stats"]!["total"]!, (int)one["stats"]!["last7Days"]!, (string)one["flow"]!["state"]!));
        var autos = (await A.Get($"/sites/{_siteId}/automations")).Items;
        var row = autos.Single(r => (string)r!["kind"]! == "action")!;
        Assert.Equal(("recipe", "email owner@example.com", "Request a callback"), ((string)row["editable"]!, (string)row["then"]!["text"]!, (string)row["when"]!["label"]!));
        Assert.Equal(0, (await A.Get($"/sites/{_siteId}/automations?actionId=nope")).Body!["total"]!.GetValue<int>());
        Assert.Empty((await A.Get($"/sites/{_siteId}/actions/{actionId}/usage")).Items);
    }

    [Fact]
    public async Task A_browser_form_posts_without_a_script_303_back_to_the_page_with_a_short_cookie_and_a_success_page_redirects_there()
    {
        await World();
        var made = (await Email("Plain")).Body!;
        var id = (string)made["action"]!["id"]!;
        var res = await Press(id, new { _page = "/pricing" }, json: false, more: r => r.Headers.TryAddWithoutValidation("Accept", "text/html"));
        Assert.Equal(303, res.Status);
        Assert.Equal("/shop/pricing", res.Response.Headers.Location!.OriginalString);
        Assert.Contains("qs_action=ok:Done.", string.Join(";", res.Response.Headers.GetValues("Set-Cookie")));
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}", new JsonObject { ["name"] = "Plain", ["enabled"] = true, ["success"] = new JsonObject { ["pageId"] = _home } })).Status);
        var back = await Press(id, new { _page = "/pricing" }, json: false, more: r => r.Headers.TryAddWithoutValidation("Accept", "text/html"));
        Assert.Equal("/shop", back.Response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Rule_6_the_303_goes_only_to_a_page_of_the_site_the_live_version_has_or_to_the_site_root()
    {
        await World();
        var id = (string)(await Email("Back")).Body!["action"]!["id"]!;
        string Where(Res r) => r.Response.Headers.Location!.OriginalString;
        Task<Res> Browser(object body, Action<HttpRequestMessage>? more = null) => Press(id, body, json: false, more: r => { r.Headers.TryAddWithoutValidation("Accept", "text/html"); more?.Invoke(r); });
        Assert.Equal("/shop/pricing", Where(await Browser(new { _page = "/pricing" })));
        // a path the live version does not have, an address that points elsewhere, a path with other characters: the site root
        Assert.Equal("/shop", Where(await Browser(new { _page = "/not-a-page" })));
        Assert.Equal("/shop", Where(await Browser(new { _page = "//evil.example.org/x" })));
        Assert.Equal("/shop", Where(await Browser(new { _page = "https://evil.example.org/" })));
        Assert.Equal("/shop", Where(await Browser(new { _page = "/pricing\r\nSet-Cookie: a=b" })));
        // the Referer is read the same way
        Assert.Equal("/shop/pricing", Where(await Browser(new { }, r => r.Headers.TryAddWithoutValidation("Referer", "http://localhost/shop/pricing"))));
        Assert.Equal("/shop", Where(await Browser(new { }, r => r.Headers.TryAddWithoutValidation("Referer", "http://localhost/shop/nowhere"))));
    }

    [Fact]
    public async Task A_site_in_maintenance_answers_503_with_retry_after_to_presses_and_form_posts_nothing_stored_no_flow_started_and_after_it_they_work_again()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var form = await A.Form(_siteId, name: "Guestbook");
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = "Back soon" })).Status);
        var pressed = await Press(id);
        Assert.Equal((503, "300", "maintenance"), (pressed.Status, pressed.Response.Headers.GetValues("Retry-After").Single(), pressed.Code));
        var posted = await A.PostFormJson(Id(form), new() { ["a"] = "x" });
        Assert.Equal((503, "maintenance"), (posted.Status, posted.Code));
        Assert.Equal(0, await RunCount((string)made["flow"]!["id"]!));
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = false })).Status);
        Assert.True((bool)(await Press(id))["ok"]);
    }

    [Fact]
    public async Task A_site_in_maintenance_asks_before_the_body_is_read_a_body_that_does_not_parse_or_is_too_large_is_still_503_and_outside_maintenance_it_is_not()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var form = await A.Form(_siteId, name: "Guestbook");
        var tooLarge = "{\"a\":\"" + new string('x', 70 * 1024) + "\"}";
        Task<Res> Post(string url, string body) => A.SendAsync(HttpMethod.Post, url, body, configure: r => { r.Headers.TryAddWithoutValidation("Accept", "application/json"); r.Headers.TryAddWithoutValidation("Origin", "http://localhost"); });
        var pressUrl = $"{SiteTestHost.Public}/sites/{_siteId}/actions/{id}";
        var formUrl = $"{SiteTestHost.Public}/forms/{Id(form)}";
        // the control: not in maintenance, the same bodies are the visitor's mistake
        Assert.Equal([400, 400], [(await Post(pressUrl, "{not json")).Status, (await Post(formUrl, "{not json")).Status]);
        Assert.Equal([413, 413], [(await Post(pressUrl, tooLarge)).Status, (await Post(formUrl, tooLarge)).Status]);
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = "Back soon" })).Status);
        foreach (var url in new[] { pressUrl, formUrl })
            foreach (var body in new[] { "{not json", tooLarge })
            {
                var answered = await Post(url, body);
                Assert.Equal((503, "300", "maintenance"), (answered.Status, answered.Response.Headers.GetValues("Retry-After").Single(), answered.Code));
            }
    }

    [Fact]
    public async Task Refusals_another_origin_a_filled_honeypot_too_fast_bad_fields_and_the_limits_per_visitor_all_counted_and_answered_alike()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var flowId = (string)made["flow"]!["id"]!;
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}", new JsonObject { ["name"] = "Request a callback", ["enabled"] = true, ["fields"] = JsonNode.Parse("""[{"name":"n","type":"number","maxLength":5},{"name":"t","type":"text","maxLength":3}]"""), ["limit"] = new JsonObject { ["perVisitor"] = 2 } })).Status);
        var generic = """{"ok":false,"message":"That did not work. Please try again later.","redirect":null,"code":"refused"}""";
        Assert.Equal(generic, (await Press(id, origin: "https://evil.example.org")).Text);
        Assert.Equal(403, (await Press(id, origin: null)).Status);
        Assert.True((bool)(await Press(id, new { website = "http://spam" }))["ok"]);
        Assert.Equal(generic, (await Press(id, new { _t = "50" })).Text);
        Assert.Equal(generic, (await Press(id, new { n = "abc" })).Text);
        Assert.Equal(generic, (await Press(id, new { t = "toolong" })).Text);
        Assert.Equal(200, (await Press(id, new { n = "1" })).Status);
        Assert.Equal(200, (await Press(id, new { n = "2" })).Status);
        var limited = await Press(id);
        Assert.Equal((429, generic), (limited.Status, limited.Text));
        var stats = (await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["stats"]!;
        Assert.Equal((2, "limit_visitor"), ((int)stats["total"]!, (string)stats["lastRefused"]!["reason"]!));
        await Completed(flowId, 2);
        Assert.Equal(2, await RunCount(flowId));
        Assert.Equal(404, (await Press("nope")).Status);
        Assert.Equal(false, (await A.Put($"/sites/{_siteId}/actions/{id}/enabled", new { enabled = false })).Body!["enabled"]!.GetValue<bool>());
        Assert.Equal(404, (await Press(id)).Status);
    }

    [Fact]
    public async Task Rule_2_the_origin_is_checked_whole_scheme_host_and_port_not_the_host_alone()
    {
        await World();
        var id = (string)(await Email()).Body!["action"]!["id"]!;
        // the site names its address: only that origin presses
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { hosts = new[] { "shop.example.com" }, baseUrl = "https://shop.example.com" })).Status);
        Task<Res> From(string origin) => Press(id, origin: origin);
        Assert.True((bool)(await From("https://shop.example.com"))["ok"]);
        Assert.False((bool)(await From("https://shop.example.com:8443"))["ok"]);
        Assert.False((bool)(await From("https://shop.example.com.evil.example.org"))["ok"]);
        Assert.False((bool)(await From("https://evil.example.org"))["ok"]);
        Assert.Equal(403, (await From("ftp://shop.example.com")).Status);
        // a site that names no address: the origin the request came to, with its port
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { hosts = Array.Empty<string>(), baseUrl = "" })).Status);
        Assert.True((bool)(await Press(id, origin: "http://localhost"))["ok"]);
        Assert.False((bool)(await Press(id, origin: "http://localhost:9999"))["ok"]);
        Assert.False((bool)(await Press(id, origin: "https://localhost:444"))["ok"]);
    }

    [Fact]
    public async Task Rule_2_the_port_is_read_from_the_Host_header_itself_an_absent_port_being_the_default_of_the_scheme()
    {
        await World();
        var id = (string)(await Email()).Body!["action"]!["id"]!;
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { hosts = new[] { "demo.example.com" }, baseUrl = "" })).Status);
        Task<Res> From(string host, string origin) => Press(id, origin: origin, more: r => r.Headers.Host = host);
        // no port: the default of the scheme (the test server speaks http, so both http and https are the site's)
        Assert.True((bool)(await From("demo.example.com", "https://demo.example.com"))["ok"]);
        Assert.True((bool)(await From("demo.example.com", "http://demo.example.com"))["ok"]);
        Assert.False((bool)(await From("demo.example.com", "https://demo.example.com:80"))["ok"]);
        // `:80` written in the header is a port of the https origin too (it is the default of http only)
        Assert.True((bool)(await From("demo.example.com:80", "https://demo.example.com:80"))["ok"]);
        Assert.True((bool)(await From("demo.example.com:80", "http://demo.example.com"))["ok"]);
        Assert.False((bool)(await From("demo.example.com:80", "https://demo.example.com"))["ok"]);
        // a site with no address takes a plain Host (both schemes while the request is http), another origin never
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { hosts = Array.Empty<string>(), baseUrl = "" })).Status);
        Assert.True((bool)(await From("a.example.com:8080", "http://a.example.com:8080"))["ok"]);
        Assert.True((bool)(await From("a.example.com:8080", "https://a.example.com:8080"))["ok"]);
        Assert.False((bool)(await From("a.example.com:8080", "http://evil.example:8080"))["ok"]);
    }

    [Theory]
    [InlineData("\u0661\u0662")]
    [InlineData("\uFF11\uFF12")]
    [InlineData("1.\u0665")]
    public async Task A_number_field_with_digits_that_are_not_ascii_is_refused_like_any_bad_number_never_a_500(string value)
    {
        await World();
        var id = (string)(await Email()).Body!["action"]!["id"]!;
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}", new JsonObject { ["name"] = "Request a callback", ["enabled"] = true, ["fields"] = JsonNode.Parse("""[{"name":"n","type":"number","maxLength":5}]""") })).Status);
        var refused = await Press(id, new { n = value });
        Assert.Equal(400, refused.Status);
        Assert.Contains("\"code\":\"refused\"", refused.Text);
        Assert.Equal(200, (await Press(id, new { n = "12" })).Status);
    }

    [Fact]
    public async Task L10_AStoreThatCannotTakeTheRefusalCountersDoesNotTurnARefusedPressIntoA500_TheCountIsKeptAndWrittenLater()
    {
        await World(spy: true);
        var id = (string)(await Email()).Body!["action"]!["id"]!;
        var down = true;
        H.Spy!.Before["AddRefusalsAsync"] = _ => down ? Task.FromException(new InvalidOperationException("database is down")) : Task.CompletedTask;
        var refused = await Press(id, origin: "https://evil.example.org");
        Assert.Equal(403, refused.Status);
        Assert.Contains("\"code\":\"refused\"", refused.Text);
        // the refusal is still counted (in memory), and written once the store answers
        down = false;
        await H.Service.FlushRefusalsAsync();
        var stats = (await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["stats"]!;
        Assert.Equal((1, "origin"), ((int)stats["refused"]!, (string)stats["lastRefused"]!["reason"]!));
    }

    [Fact]
    public async Task Rule_5_a_flow_that_is_gone_or_off_answers_the_failure_message_and_a_press_it_could_not_take_does_not_use_the_visitors_budget()
    {
        await World();
        var made = (await Email(extra: new { failure = "Call us instead" })).Body!;
        var id = (string)made["action"]!["id"]!;
        var flowId = (string)made["flow"]!["id"]!;
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}", new JsonObject { ["name"] = "Request a callback", ["enabled"] = true, ["failure"] = "Call us instead", ["limit"] = new JsonObject { ["perVisitor"] = 2, ["perSite"] = 3 } })).Status);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, flowId, false);
        for (var i = 0; i < 6; i++)
        {
            var off = await Press(id);
            Assert.Equal((503, """{"ok":false,"message":"Call us instead","redirect":null,"code":"refused"}"""), (off.Status, off.Text));
        }
        Assert.Equal("off", (string)(await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["flow"]!["state"]!);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, flowId, true);
        // the refused presses used neither the visitor's two nor the site's three: two presses go through, the third is the visitor's limit
        Assert.Equal(200, (await Press(id)).Status);
        Assert.Equal(200, (await Press(id)).Status);
        Assert.Equal(429, (await Press(id)).Status);
    }

    [Fact]
    public async Task Actions_are_checked_the_engines_validation_an_unknown_flow_and_a_delete_is_refused_while_a_button_uses_it()
    {
        await World();
        var bad = await A.Post($"/sites/{_siteId}/actions", new { name = "", enabled = true, flowId = (string?)null });
        Assert.Equal((400, "invalid_action"), (bad.Status, bad.Code));
        var ghost = await A.Post($"/sites/{_siteId}/actions", new { name = "Ghost", enabled = true, flowId = "no-such-flow" });
        Assert.Equal((400, "unknown_flow"), (ghost.Status, ghost.Code));
        var unbound = await A.Post($"/sites/{_siteId}/actions", new { name = "Later", enabled = true });
        Assert.Equal(201, unbound.Status);
        Assert.Equal(404, (await A.Put($"/sites/{_siteId}/actions/made-up", new { name = "Made up", enabled = true })).Status);
        Assert.Equal(("unbound", true), ((string)unbound["flow"]["state"]!, unbound["flowId"] == null));
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var doc = DocOf($$"""{ "id": "cta", "type": "hero", "settings": { "title": "T", "primaryLabel": "Go", "primaryLink": { "type": "action", "actionId": "{{id}}" } } }""");
        var current = (await A.Get($"/pages/{_page}")).Body!;
        Assert.Equal(200, (await A.Put($"/pages/{_page}", new JsonObject { ["revision"] = (int)current["revision"]!, ["document"] = JsonNode.Parse(doc) })).Status);
        var used = await A.Delete($"/sites/{_siteId}/actions/{id}");
        Assert.Equal((409, "in_use"), (used.Status, used.Code));
        Assert.Single((await A.Get($"/sites/{_siteId}/actions/{id}/usage")).Items);
        // a link to an action the site does not have is an invalid document
        var ghostLink = await A.Put($"/pages/{_page}", new JsonObject { ["revision"] = (int)(await A.Get($"/pages/{_page}")).Body!["revision"]!, ["document"] = JsonNode.Parse(doc.Replace(id, "zz")) });
        Assert.Equal(400, ghostLink.Status);
        Assert.Contains("unknown_action", ghostLink.Text);
        current = (await A.Get($"/pages/{_page}")).Body!;
        await A.Put($"/pages/{_page}", new JsonObject { ["revision"] = (int)current["revision"]!, ["document"] = JsonNode.Parse(DocOf()) });
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/actions/{id}")).Status);
        Assert.Equal(404, (await Flows.GetAsync(FlowsService.SystemCaller, (string)made["flow"]!["id"]!).ContinueWith(t => t.IsFaulted ? 404 : 200)));
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/actions")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_test_run_marks_test_true_is_not_counted_and_the_recipe_form_edits_the_flow_until_it_is_changed_elsewhere()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var flowId = (string)made["flow"]!["id"]!;
        var test = await A.Post($"/sites/{_siteId}/actions/{id}/test");
        Assert.Equal((200, "queued"), (test.Status, (string)test["status"]!));
        var run = await Completed(flowId);
        Assert.True((bool)(await Flows.RunAsync(FlowsService.SystemCaller, run!.Id)).Input!["test"]!);
        Assert.Equal(0, (int)(await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["stats"]!["total"]!);
        var edited = await A.Put($"/sites/{_siteId}/actions/{id}/recipe", new { @params = new { to = "other@example.com" } });
        Assert.Equal(200, edited.Status);
        var flow = await Flows.GetAsync(FlowsService.SystemCaller, flowId);
        Assert.Equal("other@example.com", (string)flow.Recipe!.Params["to"]!);
        Assert.Contains("other@example.com", flow.Definition.ToJsonString());
        // changed in the flow editor: the marker goes
        var body = new JsonObject { ["definition"] = flow.Definition.DeepClone(), ["expectedRevision"] = flow.DraftRevision };
        ((JsonObject)body["definition"]!)["variables"] = new JsonObject { ["x"] = 1 };
        await Flows.SaveDraftAsync(FlowsService.SystemCaller, flowId, new FlowSaveRequest { Definition = body["definition"], ExpectedRevision = JsonValue.Create(flow.DraftRevision) });
        var detached = await A.Put($"/sites/{_siteId}/actions/{id}/recipe", new { @params = new { to = "again@example.com" } });
        Assert.Equal((409, "recipe_detached"), (detached.Status, detached.Code));
    }

    [Fact]
    public async Task A_form_recipe_makes_a_flow_only_its_test_run_takes_sample_values_and_the_flow_is_removed_through_the_site()
    {
        await World();
        var form = await A.Form(_siteId, name: "Contact");
        var made = await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "email-me", @params = new { to = "a@b.co" }, target = new { kind = "form", formId = Id(form) } });
        Assert.Equal(201, made.Status);
        Assert.Equal(["flow"], made.Body!.AsObject().Select(p => p.Key));
        var autos = (await A.Get($"/sites/{_siteId}/automations?formId={Id(form)}")).Items;
        var row = Assert.Single(autos)!;
        Assert.Equal(("form", "Contact", "recipe"), ((string)row["kind"]!, (string)row["when"]!["formName"]!, (string)row["editable"]!));
        var flowId = (string)made["flow"]["id"]!;
        var test = await A.Post($"/sites/{_siteId}/forms/{Id(form)}/flows/{flowId}/test", new { values = new { a = "x" } });
        Assert.Equal(200, test.Status);
        var run = await Completed(flowId);
        Assert.True((bool)(await Flows.RunAsync(FlowsService.SystemCaller, run!.Id)).Input!["test"]!);
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/automations/flow:{flowId}")).Status);
        Assert.Equal(0, (await A.Get($"/sites/{_siteId}/automations")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Event_recipes_three_are_offered_one_makes_a_flow_filtered_to_the_event_and_the_effect_decides_what_else_it_needs()
    {
        await World();
        var list = (await A.Get("/action-recipes")).Items;
        Assert.Equal(["entry-approved", "page-not-found", "publish-failed"], list.Where(r => r!["for"]!.AsArray().Any(f => (string)f! == "event")).Select(r => (string)r!["id"]!));
        var form = await A.Form(_siteId, name: "Guestbook");
        var made = await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "entry-approved", @params = new { @do = "notify-me", message = "An entry is live" }, target = new { kind = "event", @event = "site:submission-status-changed", formId = Id(form) } });
        Assert.Equal(201, made.Status);
        Assert.Equal(["flow"], made.Body!.AsObject().Select(p => p.Key));
        var flow = await Flows.GetAsync(FlowsService.SystemCaller, (string)made["flow"]["id"]!);
        Assert.Equal("site:submission-status-changed", flow.Trigger.Event);
        Assert.Contains("data.status == 'approved'", flow.Trigger.Filter);
        Assert.Contains(Id(form), flow.Trigger.Filter);
        var autos = (await A.Get($"/sites/{_siteId}/automations?kind=event")).Items;
        var row = Assert.Single(autos)!;
        Assert.Equal(("An entry is approved", "notify me in the Console"), ((string)row["when"]!["label"]!, (string)row["then"]!["text"]!));
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "page-not-found", @params = new { @do = "notify-me" }, target = new { kind = "event", @event = "site:page-not-found" } })).Status);
        Assert.Equal("invalid_target", (await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "page-not-found", @params = new { @do = "notify-me" }, target = new { kind = "event", @event = "site:published" } })).Code);
        Assert.Equal("invalid_target", (await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "publish-failed", @params = new { @do = "notify-me" }, target = new { kind = "event", @event = "site:publish-failed", formId = Id(form) } })).Code);
        var bad = await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "publish-failed", @params = new { @do = "email-me" }, target = new { kind = "event", @event = "site:publish-failed" } });
        Assert.Equal((400, "invalid_params"), (bad.Status, bad.Code));
    }

    [Fact]
    public async Task Rule_7_an_event_recipe_that_needs_a_plugin_that_is_absent_answers_409_recipe_needs_also_when_it_says_nothing_about_what_to_do()
    {
        // no messaging, no tasks plugin: only the flows plugin
        await Start(null, qd => qd.AddFlows(f => f.WorkerIntervalMs = 20));
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        var siteId = Id(site);
        async Task<Res> Make(object parameters) => await A.Post($"/sites/{siteId}/actions/from-recipe", new { recipe = "publish-failed", @params = parameters, target = new { kind = "event", @event = "site:publish-failed" } });
        var email = await Make(new { @do = "email-me", to = "a@b.co" });
        Assert.Equal((409, "recipe_needs"), (email.Status, email.Code));
        Assert.Contains(email.Body!["needs"]!.AsArray(), n => (string)n!["plugin"]! == "messaging");
        var task = await Make(new { @do = "create-task", project = "DEMO", title = "x" });
        Assert.Equal((409, "recipe_needs"), (task.Status, task.Code));
        Assert.Contains(task.Body!["needs"]!.AsArray(), n => (string)n!["plugin"]! == "tasks");
        // without a `do` it is notify-me, which the flows plugin has
        Assert.Equal(201, (await Make(new { })).Status);
    }

    [Fact]
    public async Task The_page_of_a_press_comes_from_the_referer_when_the_form_has_no_page_and_the_event_carries_the_page_id_path_and_title()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var res = await Press(id, new { _t = "4000" }, more: r => r.Headers.TryAddWithoutValidation("Referer", "http://localhost/shop/pricing"));
        Assert.Equal(200, res.Status);
        var flowId = (string)made["flow"]!["id"]!;
        var run = await Completed(flowId);
        var data = (await Flows.RunAsync(FlowsService.SystemCaller, run!.Id)).Trigger!["data"]!;
        Assert.Equal((_page, "/pricing", "Pricing"), ((string)data["pageId"]!, (string)data["pagePath"]!, (string)data["pageTitle"]!));
        // another site's path or a page the site does not have is left out
        Assert.Equal(200, (await Press(id, new { _t = "4000" }, more: r => r.Headers.TryAddWithoutValidation("Referer", "http://localhost/elsewhere/x"))).Status);
        await Completed(flowId, 2);
        var paths = new List<string>();
        foreach (var r in await RunsOf(flowId)) paths.Add((string)(await Flows.RunAsync(FlowsService.SystemCaller, r.Id)).Trigger!["data"]!["pagePath"]!);
        Assert.Equal(["", "/pricing"], paths.Order());
    }

    [Fact]
    public async Task A_create_task_recipe_adds_its_flow_to_the_projects_members_and_a_person_who_may_not_manage_the_project_is_told_who_can_and_nothing_is_left_behind()
    {
        await World();
        bool IsMember(string project, string flowId) => _members.Projects[project].Any(m => (string)m["kind"]! == "flow" && (string)m["subjectId"]! == flowId);
        var made = await Recipe("create-task", new { project = "DEMO", title = "Follow up" }, name: "Task me");
        Assert.Equal(201, made.Status);
        var flowId = (string)made["flow"]["id"]!;
        Assert.True(IsMember("DEMO", flowId));
        // an event recipe whose effect is create-task does the same
        var ev = await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "publish-failed", @params = new { @do = "create-task", project = "DEMO", title = "Fix publishing" }, target = new { kind = "event", @event = "site:publish-failed" } });
        Assert.Equal(201, ev.Status);
        Assert.Equal(2, _members.Projects["DEMO"].Count(m => (string)m["kind"]! == "flow"));
        var nope = await Recipe("create-task", new { project = "NOPE", title = "x" }, name: "Nope");
        Assert.Equal((400, "invalid_params"), (nope.Status, nope.Code));
        var before = (await Flows.ListAsync(FlowsService.SystemCaller, new FlowQuery { Scope = $"site:{_siteId}", Size = "50" })).Total;
        _members.RefuseChanges = true;
        var refused = await Recipe("create-task", new { project = "DEMO", title = "y" }, name: "Refused");
        Assert.Equal((409, "recipe_needs", "tasks"), (refused.Status, refused.Code, (string)refused.Body!["needs"]![0]!["plugin"]!));
        Assert.Equal(before, (await Flows.ListAsync(FlowsService.SystemCaller, new FlowQuery { Scope = $"site:{_siteId}", Size = "50" })).Total);
        _members.RefuseChanges = false;
        // moved to another project, the flow follows the recipe
        var moved = await A.Put($"/sites/{_siteId}/automations/action:{(string)made["action"]["id"]!}/recipe", new { @params = new { project = "OTHER", title = "Follow up" } });
        Assert.Equal(200, moved.Status);
        Assert.True(IsMember("OTHER", flowId));
        Assert.False(IsMember("DEMO", flowId));
    }

    [Fact]
    public async Task What_decides_where_something_goes_is_a_literal_no_placeholder_in_to_url_flow_or_project_the_url_passes_the_allowed_hosts_and_limits_are_capped()
    {
        await World();
        string FieldOf(Res r) => $"{r.Status} {r.Code} {(string?)r.Body!["errors"]?[0]?["field"]}";
        Task<Res> Make(string recipe, object parameters) => Recipe(recipe, parameters, name: $"T {Guid.NewGuid():N}"[..12]);
        Assert.Equal("400 invalid_params to", FieldOf(await Make("email-me", new { to = "{{ trigger.data.fields.email }}" })));
        Assert.Equal("400 invalid_params to", FieldOf(await Make("email-me", new { to = "a@b.co, c@d.co, e@f.co, g@h.co, i@j.co, k@l.co" })));
        Assert.Equal(201, (await Make("email-me", new { to = "a@b.co; c@d.co", subject = "Hi\r\nBcc: x@y.z" })).Status);
        var mail = (await A.Get($"/sites/{_siteId}/automations")).Items.First(r => (string?)r!["recipe"]?["id"] == "email-me")!;
        Assert.Equal("a@b.co, c@d.co", (string)mail["recipe"]!["params"]!["to"]!);
        Assert.Equal("Hi Bcc: x@y.z", (string)mail["recipe"]!["params"]!["subject"]!);
        Assert.Equal("400 invalid_params url", FieldOf(await Make("call-url", new { url = "{{ trigger.data.fields.u }}" })));
        Assert.Equal("400 invalid_params url", FieldOf(await Make("call-url", new { url = "http://insecure.example.com/x" })));
        Assert.Equal("400 invalid_params flow", FieldOf(await Make("run-flow", new { flow = "{{ trigger.data.fields.f }}" })));
        Assert.Equal("400 invalid_params flow", FieldOf(await Make("run-flow", new { flow = "no-such-flow" })));
        Assert.Equal("400 invalid_params project", FieldOf(await Make("create-task", new { project = "{{ x }}", title = "T" })));
        var made = (await Email("Cap")).Body!;
        var raised = await A.Put($"/sites/{_siteId}/actions/{(string)made["action"]!["id"]!}", new JsonObject { ["name"] = "Cap", ["enabled"] = true, ["limit"] = new JsonObject { ["perVisitor"] = 5000 } });
        Assert.Equal((400, "invalid_action"), (raised.Status, raised.Code));
    }

    [Fact]
    public async Task A_flow_made_through_the_flows_api_is_never_a_recipe_flow_the_site_does_not_offer_to_remove_it_and_a_change_made_elsewhere_ends_the_marker()
    {
        await World();
        var definition = Listener("site:action-pressed", $"data.siteId == '{_siteId}'");
        var forged = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("forged"), Definition = definition });
        Assert.Null(forged.Recipe);
        var attempt = await A.Delete($"/sites/{_siteId}/automations/flow:{forged.Id}");
        Assert.Equal((409, "not_recipe_made"), (attempt.Status, attempt.Code));
        // the row is there but a recipe form is not offered
        var row = (await A.Get($"/sites/{_siteId}/automations")).Items.Single(r => (string)r!["flow"]!["name"]! == "forged")!;
        Assert.Equal("flow", (string)row["editable"]!);
    }

    [Fact]
    public async Task Removing_an_action_is_refused_with_403_before_anything_changes_when_the_person_may_not_remove_its_flow_otherwise_the_flows_go_or_are_switched_off_and_the_id_is_never_given_again()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var definition = Listener("site:action-pressed", $"data.siteId == '{_siteId}' && data.actionId == '{id}'");
        var own = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("mine-on-button"), Definition = definition });
        await Flows.PublishAsync(FlowsService.SystemCaller, own.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, own.Id, true);
        var unrelated = JsonNode.Parse(definition.ToJsonString())!;
        unrelated["nodes"]![0]!["config"]!["filter"] = $"data.siteId == '{_siteId}' && data.actionId == 'some-other'";
        var other = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("unrelated"), Definition = unrelated });
        await Flows.PublishAsync(FlowsService.SystemCaller, other.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, other.Id, true);
        // a person without flows:edit: 403, and nothing changed
        var denied = await A.SendAsync(HttpMethod.Delete, $"{SiteTestHost.Admin}/sites/{_siteId}/actions/{id}", null, "p;site:read,site:edit,flows:read,flows:publish");
        Assert.Equal(403, denied.Status);
        Assert.Equal(200, (await A.Get($"/sites/{_siteId}/actions/{id}")).Status);
        Assert.True((await Flows.GetAsync(FlowsService.SystemCaller, own.Id)).Enabled);
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/actions/{id}")).Status);
        Assert.False((await Flows.GetAsync(FlowsService.SystemCaller, own.Id)).Enabled);
        Assert.True((await Flows.GetAsync(FlowsService.SystemCaller, other.Id)).Enabled);
        await Assert.ThrowsAsync<FlowsException>(() => Flows.GetAsync(FlowsService.SystemCaller, (string)made["flow"]!["id"]!));
        Assert.NotEqual(id, (string)(await Email()).Body!["action"]!["id"]!);
    }

    [Fact]
    public async Task Rule_3_and_4_removal_is_all_or_nothing_when_the_flows_plugin_fails_the_action_stays_and_no_flow_stays_off_by_half()
    {
        await World();
        var flaky = new FlakyRecipes(H.Host.Services.GetRequiredService<IFlowsRecipes>());
        typeof(SiteServiceOptions).GetField("<Flows>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(typeof(SiteService).GetField("_options", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(H.Service), (Func<IFlowsRecipes?>)(() => flaky));
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var flowId = (string)made["flow"]!["id"]!;
        var definition = Listener("site:action-pressed", $"data.siteId == '{_siteId}' && data.actionId == '{id}'");
        var own = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("also-listens"), Definition = definition });
        await Flows.PublishAsync(FlowsService.SystemCaller, own.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, own.Id, true);
        // a flow of no scope that also starts on this button
        var loose = (JsonObject)Listener("site:action-pressed", $"data.siteId == '{_siteId}' && data.actionId == '{id}'");
        loose.Remove("scope");
        var unscoped = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("unscoped-listener"), Definition = loose });
        await Flows.PublishAsync(FlowsService.SystemCaller, unscoped.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, unscoped.Id, true);
        flaky.FailSetEnabled = true;
        var failed = await A.Delete($"/sites/{_siteId}/actions/{id}");
        Assert.Equal(503, failed.Status);
        // nothing changed: the action is there and the flows still listen
        Assert.Equal(200, (await A.Get($"/sites/{_siteId}/actions/{id}")).Status);
        Assert.True((await Flows.GetAsync(FlowsService.SystemCaller, flowId)).Enabled);
        Assert.True((await Flows.GetAsync(FlowsService.SystemCaller, own.Id)).Enabled);
        Assert.True((await Flows.GetAsync(FlowsService.SystemCaller, unscoped.Id)).Enabled);
        flaky.FailSetEnabled = false;
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/actions/{id}")).Status);
        // no enabled flow is left pointing at the removed action
        Assert.False((await Flows.GetAsync(FlowsService.SystemCaller, own.Id)).Enabled);
        Assert.False((await Flows.GetAsync(FlowsService.SystemCaller, unscoped.Id)).Enabled);
        await Assert.ThrowsAsync<FlowsException>(() => Flows.GetAsync(FlowsService.SystemCaller, flowId));
    }

    [Theory]
    [InlineData("email-me", "send an email")]
    [InlineData("notify-me", "notify me in the Console")]
    [InlineData("create-task", "create a task")]
    [InlineData("call-url", "call an address")]
    [InlineData("run-flow", "run a flow")]
    public void Rule_1_the_masked_sentence_says_what_is_done_and_no_value(string recipe, string sentence)
    {
        var values = new JsonObject { ["to"] = "a@b.c", ["url"] = "https://secret.example/x", ["title"] = "T", ["project"] = "P", ["flow"] = "f" };
        Assert.Equal(sentence, SiteActionRecipes.Sentence(recipe, values, true));
        Assert.Equal(sentence, SiteActionRecipes.Sentence("page-not-found", new JsonObject { ["do"] = recipe }, true));
    }

    [Fact]
    public async Task Rule_1_the_automations_list_shows_what_a_recipe_was_given_only_to_someone_who_may_read_flows_the_others_see_it_masked()
    {
        await World();
        var made = (await Recipe("email-me", new { to = "owner@example.com", subject = "Secret subject" }, name: "Mail me")).Body!;
        var failing = Listener("site:page-published", $"data.siteId == '{_siteId}'", "secret provider answer");
        var flow = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("fails"), Title = JsonValue.Create("Fails for owner@example.com"), Definition = failing });
        await Flows.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        var runId = await Flows.StartRunAsync(flow.Id, null, FlowsService.SystemCaller);
        await Flows.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
        var withFlows = (await A.SendAsync(HttpMethod.Get, $"{SiteTestHost.Admin}/sites/{_siteId}/automations", null, "p;site:read,flows:read")).Body!;
        var plain = (await A.SendAsync(HttpMethod.Get, $"{SiteTestHost.Admin}/sites/{_siteId}/automations", null, "q;site:read")).Body!;
        var seenRecipe = withFlows["items"]!.AsArray().Single(r => (string)r!["kind"]! == "action")!;
        Assert.Equal(("owner@example.com", "email owner@example.com"), ((string)seenRecipe["recipe"]!["params"]!["to"]!, (string)seenRecipe["then"]!["text"]!));
        var maskedRecipe = plain["items"]!.AsArray().Single(r => (string)r!["kind"]! == "action")!;
        Assert.Equal(0, maskedRecipe["recipe"]!["params"]!.AsObject().Count);
        Assert.True((bool)maskedRecipe["recipe"]!["masked"]!);
        Assert.Equal(("send an email", "send an email"), ((string)maskedRecipe["then"]!["text"]!, (string)maskedRecipe["flow"]!["title"]!));
        // a flow that is no recipe has no values to hide: its own title stays (as in Node)
        Assert.Contains("Fails for owner@example.com", plain["items"]!.AsArray().Single(r => (string)r!["flow"]!["name"]! == "fails")!["flow"]!["title"]!.ToString());
        Assert.DoesNotContain("Secret subject", plain.ToJsonString());
        // the last error of a failed flow is shown only with flows:read
        var failedFor = (JsonNode? JsonNode) => JsonNode!["items"]!.AsArray().Single(r => (string)r!["flow"]!["name"]! == "fails")!["stats"]!["lastRun"]!;
        Assert.Contains("secret provider answer", failedFor(withFlows)!["error"]!.ToJsonString());
        Assert.Null(failedFor(plain)!["error"]);
        // the action list hides the flow's title and recipe values the same way
        var hiddenAction = (await A.SendAsync(HttpMethod.Get, $"{SiteTestHost.Admin}/sites/{_siteId}/actions", null, "q;site:read")).Body!;
        Assert.DoesNotContain("owner@example.com", hiddenAction.ToJsonString());
        _ = made;
    }

    [Fact]
    public async Task Refused_presses_are_not_stored_a_storm_of_them_moves_one_counter_row_and_answers_one_generic_body()
    {
        await World();
        var made = (await Email()).Body!;
        var id = (string)made["action"]!["id"]!;
        var bodies = new HashSet<string>();
        for (var i = 0; i < 300; i++) bodies.Add((await Press(id, origin: i % 2 == 0 ? "https://evil.example.org" : null)).Text);
        Assert.Single(bodies);
        var stats = (await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["stats"]!;
        Assert.Equal((0, 0, 300, "origin"), ((int)stats["total"]!, (int)stats["last7Days"]!, (int)stats["refused"]!, (string)stats["lastRefused"]!["reason"]!));
        var store = H.Service.Store;
        var written = await store.PressStatsAsync(_siteId, id, "0000");
        Assert.Equal(0, written.Last7Days);
        // accepted presses are rows and counted; a refusal after them does not hide them
        Assert.Equal(200, (await Press(id, new { _t = "5000" })).Status);
        var after = (await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["stats"]!;
        Assert.Equal((1, 1, 300), ((int)after["total"]!, (int)after["last7Days"]!, (int)after["refused"]!));
    }

    [Fact]
    public async Task The_limits_count_an_ipv6_visitor_by_its_56_and_a_second_bucket_by_its_48_and_a_full_visitor_map_fails_closed()
    {
        Assert.Equal(SitePressLimiter.IpKey("2001:db8:1:2:aaaa:bbbb:cccc:dddd"), SitePressLimiter.IpKey("2001:db8:1:2::1"));
        Assert.Equal(SitePressLimiter.IpKey("2001:db8:1:2::1"), SitePressLimiter.IpKey("2001:db8:1:3::1"));
        Assert.NotEqual(SitePressLimiter.IpKey("2001:db8:1:2::1"), SitePressLimiter.IpKey("2001:db8:1:100::1"));
        Assert.Equal(SitePressLimiter.IpWideKey("2001:db8:1:2::1"), SitePressLimiter.IpWideKey("2001:db8:1:ff00::1"));
        Assert.NotEqual(SitePressLimiter.IpWideKey("2001:db8:2::1"), SitePressLimiter.IpWideKey("2001:db8:1::1"));
        Assert.Null(SitePressLimiter.IpWideKey("192.0.2.7"));
        Assert.Equal("10.0.0.1", SitePressLimiter.IpKey("::ffff:10.0.0.1"));
        Assert.Equal("192.0.2.7", SitePressLimiter.IpKey("192.0.2.7"));
        var now = new DateTimeOffset(2026, 12, 31, 10, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var l = new SitePressLimiter();
        for (var i = 0; i < 50; i++) Assert.Equal("ok", l.Hit("s", "a", $"v{i}", null, 3, 50, now));
        Assert.Equal("limit_site", l.Hit("s", "a", "v50", null, 3, 50, now));
        for (var i = 0; i < 2 * SitePressLimiter.MaxVisitorKeys; i++) l.Hit("s", "a", $"flood{i}", null, 3, 50, now);
        Assert.Equal("limit_site", l.Hit("s", "a", "another", null, 3, 50, now));
        Assert.Equal("ok", l.Hit("t", "a", "v0", null, 3, 50, now));
        Assert.Equal("ok", l.Hit("s", "a", "v0", null, 3, 50, now + 3_600_000));
        var full = new SitePressLimiter();
        for (var i = 0; i < SitePressLimiter.MaxVisitorKeys; i++) full.Hit("s", "a", $"v{i}", null, 3, 1_000_000, now);
        Assert.Equal(["ok", "ok", "ok", "limit_visitor", "limit_visitor"], new[] { "n1", "n2", "n3", "n4", "n5" }.Select(v => full.Hit("s", "a", v, null, 3, 1_000_000, now)));
        Assert.Equal("ok", full.Hit("s", "a", "v0", null, 3, 1_000_000, now));
        var wide = new SitePressLimiter();
        var outcomes = Enumerable.Range(0, 32).Select(i => wide.Hit("s", "a", $"p{i}", "w", 3, 1000, now)).ToList();
        Assert.Equal(30, outcomes.Count(o => o == "ok"));
        Assert.Equal("limit_visitor", outcomes[30]);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Commands_recipes_add_from_a_recipe_list_set_disable_stats_test_usage_and_remove_and_the_automations_group()
    {
        await World();
        // the commands are exercised by SiteActionsCommandsTests; here the service paths they use
        var made = (await Email("Call me")).Body!;
        var id = (string)made["action"]!["id"]!;
        Assert.Equal(("Call me", 1), (((string)(await A.Get($"/sites/{_siteId}/actions")).Items[0]!["name"]!), (await A.Get($"/sites/{_siteId}/actions")).Body!["total"]!.GetValue<int>()));
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}/enabled", new { enabled = false })).Status);
        Assert.False((bool)(await A.Get($"/sites/{_siteId}/actions/{id}")).Body!["enabled"]!);
    }

    /// <summary>A build whose page <c>/pricing</c> has a button written as a small form that posts to <paramref name="target"/> (the engine writes a button with an action that way).</summary>
    private Task<Res> PublishWithButtonTo(string target) =>
        A.TryPublish(_siteId, [_home, _page], change: (files, _) =>
        {
            var file = files.First(f => f!["path"]!.GetValue<string>() == "/pricing")!;
            file["content"] = file["content"]!.GetValue<string>().Replace("</body>", $"<form method=\"post\" action=\"{target}\"><button>Request a callback</button></form></body>");
        });

    [Fact]
    public async Task A_build_may_post_to_the_route_of_an_enabled_action_that_starts_a_flow_and_to_no_other_action()
    {
        await World();
        var id = (string)(await Email()).Body!["action"]!["id"]!;
        var route = $"{SiteTestHost.Public}/sites/{_siteId}/actions/{id}";
        // an enabled action of this site: the engine writes the button that way, so the build is accepted
        Assert.Equal(201, (await PublishWithButtonTo(route)).Status);
        // an action that is switched off, one that does not exist, and the route of another site's actions are refused
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}/enabled", new { enabled = false })).Status);
        foreach (var target in new[] { route, $"{SiteTestHost.Public}/sites/{_siteId}/actions/nope", $"{SiteTestHost.Public}/sites/{Guid.NewGuid():N}/actions/{id}", "/somewhere" })
        {
            var refused = await PublishWithButtonTo(target);
            Assert.True(refused.Status == 400 && refused.Text.Contains("A <form> may only post to a form or an action of this site", StringComparison.Ordinal), $"{target}: {refused.Status} {refused.Text}");
        }
        // switched on again it is accepted again
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/actions/{id}/enabled", new { enabled = true })).Status);
        Assert.Equal(201, (await PublishWithButtonTo(route)).Status);
    }
}

public sealed class SiteActionsMemoryTests() : SiteActionsTests(SiteStoreKind.Memory);

public sealed class SiteActionsSqliteTests() : SiteActionsTests(SiteStoreKind.Sqlite);

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Processors;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The event catalog: declarations, <c>GET /events/catalog</c>, the <c>events</c> command and its permissions.</summary>
public sealed class EventCatalogTests
{
    private const string V1 = "/api/v1/qcli";

    private static CliEventDeclaration Decl(string type, string? description = null, string? permission = null, JsonObject? sample = null) =>
        new(type, description ?? $"{type} happened", "Test", permission, null, sample);

    // ----- the catalog

    [Fact]
    public void Catalog_SortsByTypeAndQMatchesTypeAndDescriptionIgnoringCase()
    {
        var catalog = new CliEventCatalog();
        catalog.Add("core", [Decl("zeta:one"), Decl("alpha:two", "Disk is FULL"), Decl("mid:three")]);
        Assert.Equal(["alpha:two", "mid:three", "zeta:one"], catalog.All().Select(e => e.Type));
        Assert.Equal(["zeta:one"], catalog.Search("ZETA").Select(e => e.Type));
        Assert.Equal(["alpha:two"], catalog.Search("full").Select(e => e.Type));
        Assert.Equal("core", catalog.Find("mid:three")!.Source);
    }

    [Fact]
    public void Catalog_ADuplicateTypeFromTwoSourcesThrowsNamingBoth_AndNothingIsAdded()
    {
        var catalog = new CliEventCatalog();
        catalog.Add("plugin-a", [Decl("x:done")]);
        var error = Assert.Throws<InvalidOperationException>(() => catalog.Add("plugin-b", [Decl("y:other"), Decl("x:done")]));
        Assert.Matches("x:done.*plugin-a.*plugin-b", error.Message);
        Assert.Null(catalog.Find("y:other"));
        catalog.Add("plugin-a", [Decl("x:done")]);
    }

    [Fact]
    public void Builder_ADuplicateTypeFromTwoSourcesThrowsAtStartup_ASourceTwiceIsDeclaredOnce()
    {
        var cli = new CliBuilder(new ServiceCollection());
        cli.AddEventsOnce("first", e => e.Add("dup:type", "d", "G"));
        cli.AddEventsOnce("first", e => e.Add("never:added", "d", "G"));
        Assert.Null(cli.EventCatalog.Find("never:added"));
        var error = Assert.Throws<InvalidOperationException>(() => cli.AddEventsOnce("second", e => e.Add("dup:type", "d", "G")));
        Assert.Matches("dup:type.*first.*second", error.Message);
    }

    [Fact]
    public async Task APluginDeclaringEvents_IsInTheCatalogServiceUnderItsId_AndTheCoreUnderCore()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("mine", e => e.Add("mine:done", "Mine is done", "Mine")));
        var catalog = host.Service<ICliEventCatalog>();
        Assert.Equal("mine", catalog.Find("mine:done")!.Source);
        Assert.Same(catalog, host.Service<CliEventCatalog>());
    }

    // ----- GET /events/catalog

    [Fact]
    public async Task Get_PagesAndFiltersByQ()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("mine", e => e
            .Add("mine:a", "mine:a happened", "Test")
            .Add("mine:b", "Needle here", "Test", "mine:read", sample: new JsonObject { ["n"] = 1 })
            .Add("mine:c", "mine:c happened", "Test")
            .Add("mine:d", "mine:d happened", "Test")
            .Add("mine:e", "mine:e happened", "Test")));
        var all = await Json(host, $"{V1}/events/catalog?size=100");
        var types = all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("type").GetString()!).ToList();
        Assert.Equal(types.Order(StringComparer.Ordinal), types);
        Assert.Equal(types.Count, all.GetProperty("total").GetInt32());
        var page = await Json(host, $"{V1}/events/catalog?page=2&size=2");
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.Equal(types[2], page.GetProperty("items")[0].GetProperty("type").GetString());
        var q = await Json(host, $"{V1}/events/catalog?q=NEEDLE");
        Assert.Equal(1, q.GetProperty("total").GetInt32());
        Assert.Equal("""{"type":"mine:b","description":"Needle here","group":"Test","source":"mine","audience":{"permission":"mine:read"},"triggers":true,"schema":{"type":"object","properties":{"n":{"type":"number"}}},"sample":{"n":1}}""",
            q.GetProperty("items")[0].GetRawText());
        Assert.Equal(400, (int)(await host.Client.GetAsync($"{V1}/events/catalog?size=500")).StatusCode);
        Assert.Equal(400, (int)(await host.Client.GetAsync($"{V1}/events/catalog?page=0")).StatusCode);
    }

    [Fact]
    public async Task Get_NeedsEventsReadOnAProtectedServer()
    {
        await using var host = await UsersTestHost.StartAsync();
        var root = await host.RootTokenAsync();
        var reader = await host.UserWithPermissionsAsync(root, "reader", "events:read");
        var other = await host.UserWithPermissionsAsync(root, "other", "jobs:read");
        Assert.Equal(401, (int)(await host.GetAsync($"{V1}/events/catalog")).StatusCode);
        Assert.Equal(403, (int)(await host.GetAsync($"{V1}/events/catalog", other)).StatusCode);
        Assert.Equal(200, (int)(await host.GetAsync($"{V1}/events/catalog", reader)).StatusCode);
        Assert.Equal(200, (int)(await host.GetAsync($"{V1}/events/catalog", root)).StatusCode);
    }

    [Fact]
    public async Task ThePermissions_AreInTheCatalogInGroupEvents()
    {
        await using var host = await ConfigTestHost.StartAsync();
        var names = host.Service<ICliPermissionCatalog>().All.Where(p => p.Group == "Events").Select(p => p.Name);
        Assert.Equal(["events:read", "events:publish", "events:admin", "events:operate"], names);
    }

    // ----- the events command

    [Fact]
    public async Task Command_ListsTheCatalogFiltersWithQAndPrintsJson()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("mine", e => e
            .Add("mine:alpha", "Alpha", "Mine").Add("other:beta", "Beta", "Mine")));
        var table = await Run(host.Client, null, "events", ["catalog"], [], new() { ["q"] = "mine:" });
        Assert.Equal(0, table.GetProperty("exitCode").GetInt32());
        Assert.Contains("mine:alpha", table.GetRawText());
        Assert.DoesNotContain("other:beta", table.GetRawText());
        var json = await Run(host.Client, null, "events", ["catalog"], [], new() { ["q"] = "other:", ["json"] = true });
        var parsed = JsonDocument.Parse(json.GetProperty("outputs")[0].GetProperty("value").GetString()!).RootElement;
        Assert.Equal(["other:beta"], parsed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("type").GetString()));
        Assert.Equal(1, parsed.GetProperty("total").GetInt32());
        // no sub-command: the catalog
        Assert.Contains("mine:alpha", (await Run(host.Client, null, "events", [], [], new() { ["q"] = "mine:" })).GetRawText());
    }

    [Fact]
    public async Task Publish_PublishesWithSourceManualAndTheDeclarationsAudience()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("mine", e => e.Add("mine:secret", "Secret", "Mine", "mine:read", publishable: true)));
        using var recorder = new EventRecorder(host.Service<ICliEventBus>());
        Assert.Equal(0, (await Run(host.Client, null, "events", ["publish"], ["mine:secret"], new() { ["data"] = """{"a":1}""" })).GetProperty("exitCode").GetInt32());
        Assert.Equal(0, (await Run(host.Client, null, "events", ["publish"], ["free:thing"], [])).GetProperty("exitCode").GetInt32());
        var events = recorder.Events.Where(e => e.Type != "command:executed").ToList();
        Assert.Equal(("mine:secret", "manual", "mine:read", 0), (events[0].Type, events[0].Source, events[0].Audience.Permission, events[0].Hops));
        Assert.Equal(1L, events[0].Data["a"]);
        Assert.Equal(("free:thing", "manual"), (events[1].Type, events[1].Source));
        Assert.True(events[1].Audience.Internal); // undeclared types are internal: no socket sees them
        Assert.Equal(1, (await Run(host.Client, null, "events", ["publish"], ["nonsense"], [])).GetProperty("exitCode").GetInt32());
        Assert.Equal(1, (await Run(host.Client, null, "events", ["publish"], ["a:b"], new() { ["data"] = "[1]" })).GetProperty("exitCode").GetInt32());
        Assert.Equal(1, (await Run(host.Client, null, "events", ["publish"], ["a:b"], new() { ["data"] = "{nope" })).GetProperty("exitCode").GetInt32());
        Assert.Equal(2, recorder.Events.Count(e => e.Type != "command:executed"));
    }

    [Fact]
    public async Task Publish_NeedsEventsPublish_AndCatalogNeedsEventsRead()
    {
        await using var host = await UsersTestHost.StartAsync();
        var root = await host.RootTokenAsync();
        var reader = await host.UserWithPermissionsAsync(root, "reader", "commands:execute", "events:read");
        var publisher = await host.UserWithPermissionsAsync(root, "publisher", "commands:execute", "events:publish");
        using var recorder = new EventRecorder(host.Service<ICliEventBus>(), "x:*");
        Assert.Equal(403, await Status(host.Client, reader, "events", ["publish"], ["x:y"]));
        Assert.Empty(recorder.Events);
        Assert.Equal(200, await Status(host.Client, publisher, "events", ["publish"], ["x:y"]));
        Assert.Single(recorder.Events);
        Assert.Equal(200, await Status(host.Client, reader, "events", ["catalog"], []));
        Assert.Equal(403, await Status(host.Client, publisher, "events", ["catalog"], []));
        // the root command (no sub-command) answers the catalog, so it is checked against events:read
        var denied = await Run(host.Client, publisher, "events", [], []);
        Assert.Equal(1, denied.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task TheEventsCommands_ListTransportTypesConnectionsAndDeadLetters()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("mine", e => e.Add("mine:ping", "Ping", "Mine", audience: CliEventAudienceSpec.Authenticated, publishable: true)));
        Assert.Equal(0, (await Run(host.Client, null, "events", ["publish"], ["mine:ping"], [])).GetProperty("exitCode").GetInt32());
        var list = await Run(host.Client, null, "events", ["list"], [], new() { ["json"] = true });
        Assert.Equal(0, list.GetProperty("exitCode").GetInt32());
        Assert.Contains("mine:ping", list.GetRawText());
        var transport = await Run(host.Client, null, "events", ["transport"], [], new() { ["json"] = true });
        Assert.Contains("memory", transport.GetRawText());
        Assert.Equal(0, (await Run(host.Client, null, "events", ["types"], [])).GetProperty("exitCode").GetInt32());
        Assert.Equal(0, (await Run(host.Client, null, "events", ["connections"], [])).GetProperty("exitCode").GetInt32());
        var missing = await Run(host.Client, null, "events", ["dead-letters"], []);
        Assert.Equal(1, missing.GetProperty("exitCode").GetInt32());
        Assert.Contains("group is required", missing.GetRawText());
        Assert.Equal(1, (await Run(host.Client, null, "events", ["replay"], [], new() { ["group"] = "no.such" })).GetProperty("exitCode").GetInt32());
    }

    // ----- helpers

    private static async Task<JsonElement> Json(ConfigTestHost host, string path) =>
        JsonDocument.Parse(await host.Client.GetStringAsync(path)).RootElement.Clone();

    private static async Task<HttpResponseMessage> Send(HttpClient client, string? token, string command, string[] chain, string[] positionals, Dictionary<string, object>? args)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{V1}/execute")
        {
            Content = JsonContent.Create(new
            {
                command,
                chainCommands = chain,
                rawCommand = string.Join(' ', [command, .. chain, .. positionals]),
                value = string.Join(' ', positionals),
                positionals,
                args = args ?? [],
            }),
        };
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Run(HttpClient client, string? token, string command, string[] chain, string[] positionals, Dictionary<string, object>? args = null)
    {
        var response = await Send(client, token, command, chain, positionals, args);
        Assert.Equal(200, (int)response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<int> Status(HttpClient client, string? token, string command, string[] chain, string[] positionals) =>
        (int)(await Send(client, token, command, chain, positionals, null)).StatusCode;
}

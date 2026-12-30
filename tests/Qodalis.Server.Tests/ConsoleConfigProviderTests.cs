using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// The <c>console</c> config provider (admin plugin): settings of the Qodalis Console for every user.
/// <c>navigation.hiddenPages</c> (plugin ids left out of the left menu): defaults, validation, duplicates,
/// <c>menu: false</c> in the extensions list (and its absence when nothing is hidden), the <c>config:changed</c> event.
/// </summary>
public sealed class ConsoleConfigProviderTests : IAsyncLifetime
{
    private const string V1 = "/api/v1/qd";
    private ConfigTestHost _host = null!;
    private readonly List<QdEvent> _events = [];

    public async Task InitializeAsync()
    {
        _host = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "billing", Title = "Billing", Entry = "/billing/admin.js" });
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "weather", Title = "Weather", Entry = "/weather/admin.js" });
        }, admin: true);
        _host.Service<IQdEventBus>().Subscribe("config:*", (e, _) => { _events.Add(e); return Task.CompletedTask; });
        await _host.SignInAdminAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private Task<HttpResponseMessage> Patch(string json) => _host.Client.SendAsync(ConfigApi.Patch("console/navigation", json));

    private Task<HttpResponseMessage> PatchPages(string valueJson) => Patch("{\"changes\":{\"hiddenPages\":" + valueJson + "}}");

    private async Task<JsonElement> EntryAsync()
    {
        var body = await _host.Client.GetFromJsonAsync<JsonElement>($"{V1}/config/console");
        return body.GetProperty("sections")[0].GetProperty("entries")[0];
    }

    private async Task<string> ExtensionsAsync(string path = "console")
    {
        var res = await _host.Client.GetAsync($"{V1}/{path}/extensions");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadAsStringAsync()).Replace(" ", "");
    }

    private const string Billing = """{"id":"billing","title":"Billing","entry":"/billing/admin.js"}""";
    private const string Weather = """{"id":"weather","title":"Weather","entry":"/weather/admin.js"}""";

    [Fact]
    public async Task IsListedAfterLogs_WithItsTitleDescriptionOrderAndOneNavigationEntryDefaultingToEmpty()
    {
        var list = (await _host.Client.GetFromJsonAsync<JsonElement>($"{V1}/config")).GetProperty("providers").EnumerateArray().ToList();
        var ids = list.Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Equal(ids.IndexOf("logs") + 1, ids.IndexOf("console"));
        var provider = list.Single(p => p.GetProperty("id").GetString() == "console");
        Assert.Equal(("Qodalis Console", "Settings of the Qodalis Console for every user", 85, true),
            (provider.GetProperty("title").GetString(), provider.GetProperty("description").GetString(), provider.GetProperty("order").GetInt32(),
             provider.GetProperty("writable").GetBoolean()));
        Assert.Equal("store", provider.GetProperty("storage").GetProperty("kind").GetString());
        var sections = provider.GetProperty("sections").EnumerateArray().ToList();
        Assert.Equal(["navigation", "address", "errorPages"], sections.Select(x => x.GetProperty("id").GetString()));
        var section = sections[0];
        Assert.Equal(("navigation", "Navigation"), (section.GetProperty("id").GetString(), section.GetProperty("title").GetString()));
        var entry = Assert.Single(section.GetProperty("entries").EnumerateArray());
        Assert.Equal(("hiddenPages", "Pages hidden from the menu", "string[]"),
            (entry.GetProperty("key").GetString(), entry.GetProperty("label").GetString(), entry.GetProperty("type").GetString()));
        Assert.Equal("Console pages (plugin ids) left out of the left menu for every user; they stay reachable from the Plugins page and by their address",
            entry.GetProperty("description").GetString());
        Assert.Equal("[]", entry.GetProperty("value").GetRawText());
        Assert.Equal("[]", entry.GetProperty("default").GetRawText());
    }

    [Fact]
    public async Task AcceptsIds_StoresThem_AndAResetReturnsTheDefault()
    {
        var res = await PatchPages("""["billing","weather"]""");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("""["hiddenPages"]""", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("applied").GetRawText());
        Assert.Equal("""["billing","weather"]""", (await EntryAsync()).GetProperty("value").GetRawText());
        Assert.Equal(HttpStatusCode.OK, (await PatchPages("null")).StatusCode);
        Assert.Equal("[]", (await EntryAsync()).GetProperty("value").GetRawText());
    }

    [Fact]
    public async Task Validates_AtMost100Ids_Each1To100CharactersOfLettersDigitsDotUnderscoreDash()
    {
        var ok = JsonSerializer.Serialize(Enumerable.Range(0, 100).Select(i => $"page-{i}"));
        Assert.Equal(HttpStatusCode.OK, (await PatchPages(ok)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchPages(JsonSerializer.Serialize(Enumerable.Range(0, 100).Select(i => $"page-{i}").Append("one-more")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchPages($"[\"{new string('a', 100)}\"]")).StatusCode);
        foreach (var bad in new[]
                 {
                     $"[\"{new string('a', 101)}\"]", "[\"\"]", "[\"has space\"]", "[\"slash/id\"]", "[\"ünï\"]", "[\"ok\",\"bad id\"]", "\"billing\"", "[1]", "[[\"x\"]]",
                     // The pattern's $ also matches before a final line break
                     "[\"billing\\n\"]", "[\"billing\\r\"]", "[\"bill\\ning\"]", "[\"billing\\r\\n\"]",
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await PatchPages(bad)).StatusCode);
        // nothing invalid was kept
        Assert.Equal($"[\"{new string('a', 100)}\"]", (await EntryAsync()).GetProperty("value").GetRawText());
        foreach (var good in new[] { "[\"a\"]", "[\"A.b_c-1\"]", "[\"x.y\"]", "[]" })
            Assert.Equal(HttpStatusCode.OK, (await PatchPages(good)).StatusCode);
    }

    [Fact]
    public async Task AnIdWithATrailingLineBreak_IsRefusedByThePatternWithTheNodeText()
    {
        var res = await PatchPages("[\"billing\\n\"]");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("'billing\n' must match ^[A-Za-z0-9._-]+$", FindString(body, "must match"));
    }

    private static string? FindString(JsonElement e, string part) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!.Contains(part) ? e.GetString() : null,
        JsonValueKind.Object => e.EnumerateObject().Select(p => FindString(p.Value, part)).FirstOrDefault(x => x != null),
        JsonValueKind.Array => e.EnumerateArray().Select(x => FindString(x, part)).FirstOrDefault(x => x != null),
        _ => null,
    };

    [Fact]
    public async Task TheStoredArrayIsReturnedAsSent_DuplicatesAndAll()
    {
        Assert.Equal(HttpStatusCode.OK, (await PatchPages("""["weather","weather","billing","weather"]""")).StatusCode);
        Assert.Equal("""["weather","weather","billing","weather"]""", (await EntryAsync()).GetProperty("value").GetRawText());
        var hidden = _host.Service<AdminConfigProviders.ConsoleConfigProvider>().HiddenPages();
        Assert.Equal(["billing", "weather"], hidden.Order());
        Assert.Equal(2, hidden.Count);
    }

    [Fact]
    public async Task TheExtensionsListMarksHiddenPagesMenuFalse_BothRoutes_AndLeavesTheOthersUntouched()
    {
        var before = await ExtensionsAsync();
        Assert.Equal($$"""{"extensions":[{{Billing}},{{Weather}}]}""", before);
        Assert.DoesNotContain("menu", before);

        await PatchPages("""["weather","weather","unknown-page"]""");
        foreach (var path in new[] { "console" })
        {
            var after = await ExtensionsAsync(path);
            Assert.Equal($$"""{"extensions":[{{Billing}},{"id":"weather","title":"Weather","entry":"/weather/admin.js","menu":false}]}""", after);
        }

        await PatchPages("[]");
        Assert.Equal(before, await ExtensionsAsync());
        await PatchPages("null");
        Assert.Equal(before, await ExtensionsAsync());
    }

    [Fact]
    public async Task AChangePublishesConfigChanged_ForProviderConsoleSectionNavigation()
    {
        var count = _events.Count;
        await PatchPages("""["billing"]""");
        Assert.Equal(count + 1, _events.Count);
        var evt = _events[^1];
        Assert.Equal("config:changed", evt.Type);
        var data = JsonSerializer.SerializeToNode(evt.Data)!.AsObject();
        Assert.Equal(("console", "navigation", """["hiddenPages"]""", "admin"),
            (data["provider"]!.GetValue<string>(), data["section"]!.GetValue<string>(), data["keys"]!.ToJsonString(), data["user"]!.GetValue<string>()));
    }
}

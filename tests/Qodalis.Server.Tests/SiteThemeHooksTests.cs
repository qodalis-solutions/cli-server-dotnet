using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.SiteApi;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// What a theme does besides its own change: the audit entries and the events of install, update, remove, apply, restore, export and a site made from a theme, the flow step
/// <c>site.theme.apply</c> and the two MCP tools of themes (ports of the theme parts of <c>site-themes-*.test.ts</c>, <c>site-flows.test.ts</c> and <c>site-commands-mcp.test.ts</c>).
/// </summary>
public abstract class SiteThemeHooksTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private readonly List<(string Type, Dictionary<string, object?> Data)> _seen = [];

    private async Task StartWithEvents(Action<QdBuilder>? qd = null)
    {
        await Start(qd: qd);
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:*", (e, _) =>
        {
            lock (_seen) _seen.Add((e.Type, e.Data.ToDictionary(p => p.Key, p => p.Value)));
            return Task.CompletedTask;
        });
    }

    private async Task<List<Dictionary<string, object?>>> Events(string type, int count)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (_seen) if (_seen.Count(s => s.Type == type) >= count) break;
            await Task.Delay(20);
        }
        lock (_seen) return [.. _seen.Where(s => s.Type == type).Select(s => s.Data)];
    }

    private async Task<List<AuditEntry>> Audits(string name) =>
        [.. (await H.Audit.GetEntriesAsync(new AuditQueryOptions { Limit = 1000 })).Where(e => e.Event == name).Reverse()];

    [Fact]
    public async Task Install_update_and_remove_are_audited_and_raise_their_events_the_bundled_install_at_start_does_not()
    {
        await StartWithEvents();
        Assert.Empty(await Audits("site.theme.install"));
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor", WithVersion("1.0.0")))).Status);
        Assert.Equal(200, (await UploadAsync(A, "/themes/upload?replace=true", Pack("harbor", WithVersion("1.1.0")))).Status);
        var installed = await Events("site:theme-installed", 2);
        Assert.Equal(("harbor", "1.0.0", "upload", false), ((string?)installed[0]["themeId"], (string?)installed[0]["version"], (string?)installed[0]["source"], (bool?)installed[0]["updated"]));
        Assert.False(installed[0].ContainsKey("previousVersion"));
        Assert.Equal((true, "1.0.0"), ((bool?)installed[1]["updated"], (string?)installed[1]["previousVersion"]));
        Assert.Equal("Harbor", (string?)installed[1]["name"]);

        var install = Assert.Single(await Audits("site.theme.install"));
        Assert.Equal("theme:harbor", install.Target);
        Assert.Equal("1.0.0", install.Properties!["version"]?.ToString());
        Assert.Equal("upload", install.Properties["source"]?.ToString());
        var update = Assert.Single(await Audits("site.theme.update"));
        Assert.Contains("updated from 1.0.0 to 1.1.0", update.Details);
        Assert.Equal("1.0.0", update.Properties!["previousVersion"]?.ToString());

        // the same package again changes nothing and says nothing
        Assert.Equal(200, (await UploadAsync(A, "/themes/upload?replace=true", Pack("harbor", WithVersion("1.1.0")))).Status);
        Assert.Single(await Audits("site.theme.install"));
        Assert.Single(await Audits("site.theme.update"));

        Assert.Equal(204, (await A.SendAsync(HttpMethod.Delete, $"{SiteTestHost.Admin}/themes/harbor")).Status);
        var removed = (await Events("site:theme-removed", 1)).Single();
        Assert.Equal(("harbor", "Harbor", "1.1.0", "upload"), ((string?)removed["themeId"], (string?)removed["name"], (string?)removed["version"], (string?)removed["source"]));
        var remove = Assert.Single(await Audits("site.theme.remove"));
        Assert.Equal("theme:harbor", remove.Target);
    }

    [Fact]
    public async Task Apply_restore_a_site_made_from_a_theme_and_the_theme_form_raise_theme_applied_with_the_change()
    {
        await StartWithEvents();
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        var site = await A.Site();
        var applied = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", scheme = "pine" });
        Assert.Equal(200, applied.Status);
        var apply = Assert.Single(await Audits("site.theme.apply"));
        Assert.Equal($"site:{Id(site)}", apply.Target);
        Assert.Contains("applied to", apply.Details);
        Assert.Equal(("harbor", "pine"), (apply.Properties!["themeId"]?.ToString(), apply.Properties["scheme"]?.ToString()));
        var first = (await Events("site:theme-applied", 1))[0];
        Assert.Equal(("apply", "harbor", "pine", "Demo"), ((string?)first["change"], (string?)first["themeId"], (string?)first["scheme"], (string?)first["siteName"]));
        Assert.NotNull(first["themeVersion"]);

        Assert.Equal(200, (await A.Post($"/sites/{Id(site)}/theme", new JsonObject { ["restore"] = applied["undo"].DeepClone() })).Status);
        var audits = await Audits("site.theme.apply");
        Assert.Equal(2, audits.Count);
        Assert.Contains("restored on", audits[1].Details);
        Assert.Equal("restore", (string?)(await Events("site:theme-applied", 2))[1]["change"]);
        Assert.Equal("base", (string?)(await Events("site:theme-applied", 2))[1]["themeId"]);

        // the theme form of the site (colours and fonts) is a change of its tokens
        var tokens = (await A.Get($"/sites/{Id(site)}")).Body!["theme"]!.DeepClone().AsObject();
        tokens["radius"] = 4;
        Assert.Equal(200, (await A.Put($"/sites/{Id(site)}", new JsonObject { ["theme"] = tokens })).Status);
        Assert.Equal("tokens", (string?)(await Events("site:theme-applied", 3))[2]["change"]);

        // a new site made from a theme: its own audit entry, the event says create
        var made = await A.Post("/sites", new { name = "Made", pathPrefix = "/made", themeId = "harbor" });
        Assert.Equal(201, made.Status);
        var created = (await Events("site:theme-applied", 4))[3];
        Assert.Equal(("create", "harbor", "Made"), ((string?)created["change"], (string?)created["themeId"], (string?)created["siteName"]));
        Assert.Equal(2, (await Audits("site.theme.apply")).Count);
    }

    [Fact]
    public async Task Exporting_a_site_audits_the_export_and_installs_the_package_as_an_export()
    {
        await StartWithEvents();
        var site = await A.Site();
        var res = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "my-look", name = "My look", version = "1.0.0", author = "Me", pages = new[] { Id(site, "homePageId") }, sections = Array.Empty<string>() });
        Assert.True(res.Status is 200 or 201, res.Text);
        var export = Assert.Single(await Audits("site.theme.export"));
        Assert.Equal($"site:{Id(site)}", export.Target);
        Assert.Equal(("my-look", "1.0.0"), (export.Properties!["themeId"]?.ToString(), export.Properties["version"]?.ToString()));
        Assert.Equal("export", (string?)(await Events("site:theme-installed", 1))[0]["source"]);
        Assert.Single(await Audits("site.theme.install"));
    }

    // ---------------------------------------------------------------- the flow step

    private static FlowStepContext Context(JsonObject config, params string[] permissions) => new()
    {
        Config = config, IdempotencyKey = "r:n:1", Caller = new QdPrincipal("flow:x", "flow:x", permissions), Flow = new FlowRef("f", "x", 1), RunId = "r", NodeId = "n",
        Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef("f", "x", 1) },
    };

    [Fact]
    public async Task The_step_site_theme_apply_puts_a_theme_on_a_site_as_the_flow_and_checks_the_permission_and_the_settings()
    {
        await StartWithEvents();
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        var site = await A.Site();
        var step = new SiteFlowSteps(() => H.Service).Steps.Single(s => s.Type == "site.theme.apply");
        Assert.Equal(["site:design"], step.RequiredPermissions);

        var denied = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = Id(site), ["theme"] = "harbor" }), default));
        Assert.Equal("step_error", denied.Code);
        Assert.Contains("site:design", denied.Message);
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = "" , ["theme"] = "harbor" }, "site:design"), default))).Code);
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = "nope", ["theme"] = "harbor" }, "site:design"), default))).Code);
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = Id(site) }, "site:design"), default))).Code);
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = Id(site), ["theme"] = "nope" }, "site:design"), default))).Code);
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Context(new JsonObject { ["site"] = Id(site), ["theme"] = "harbor", ["scheme"] = "nope" }, "site:design"), default))).Code);

        var result = await step.Execute!(Context(new JsonObject { ["site"] = "Demo", ["theme"] = "harbor", ["scheme"] = "pine", ["chrome"] = "keep" }, "site:design"), default);
        var next = Assert.IsType<FlowStepNext>(result);
        Assert.Equal("out", next.Port);
        var output = next.Output!.AsObject();
        Assert.Equal("harbor", (string?)output["themeId"]);
        Assert.False((bool)output["chrome"]!);
        Assert.True((bool)output["tokens"]!);
        Assert.False(string.IsNullOrEmpty((string?)output["themeVersion"]));
        var now = (await A.Get($"/sites/{Id(site)}")).Body!;
        Assert.Equal(("harbor", "pine"), ((string?)now["themeId"], (string?)now["themeScheme"]));
        Assert.Null(now["activeVersionId"]);
        Assert.Equal("apply", (string?)(await Events("site:theme-applied", 1))[0]["change"]);
    }

    // ---------------------------------------------------------------- MCP

    [Fact]
    public async Task The_mcp_tools_list_the_themes_and_apply_one_with_the_permission_of_the_caller()
    {
        await StartWithEvents(c => c.AddMcp());
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        var site = await A.Site();
        var list = await Mcp.RpcAsync(H.Client, "tools/call", new { name = "site_themes_list", arguments = new { q = "harbor" } });
        var structured = JsonNode.Parse(list.GetProperty("result").GetProperty("structuredContent").GetRawText())!;
        Assert.Equal(["harbor"], structured["items"]!.AsArray().Select(i => (string)i!["id"]!));
        Assert.Equal(1, (int)structured["total"]!);
        Assert.Contains("harbor Harbor", list.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        var apply = await Mcp.RpcAsync(H.Client, "tools/call", new { name = "site_theme_apply", arguments = new { siteId = Id(site), themeId = "harbor", chrome = "keep" } });
        var result = apply.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var e) && e.GetBoolean(), result.GetRawText());
        Assert.Contains("Theme harbor is on the site (not published)", result.GetProperty("content")[0].GetProperty("text").GetString());
        var done = JsonNode.Parse(result.GetProperty("structuredContent").GetRawText())!;
        Assert.Equal("base", (string)done["undo"]!["themeId"]!);
        Assert.Equal("harbor", (string)(await A.Get($"/sites/{Id(site)}")).Body!["themeId"]!);

        var bad = await Mcp.RpcAsync(H.Client, "tools/call", new { name = "site_theme_apply", arguments = new { siteId = Id(site), themeId = "nope" } });
        Assert.True(bad.GetProperty("result").GetProperty("isError").GetBoolean());
    }
}

public sealed class SiteThemeHooksMemoryTests() : SiteThemeHooksTests(SiteStoreKind.Memory);

public sealed class SiteThemeHooksSqliteTests() : SiteThemeHooksTests(SiteStoreKind.Sqlite);

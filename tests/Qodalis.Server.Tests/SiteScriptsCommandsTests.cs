using System.Text.Json.Nodes;
using Qodalis.Server.Extensions;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The permission <c>site:scripts</c> (403 before the body is read), the commands <c>site scripts ...</c> and the MCP tools of site scripts (ports of the Node cases of <c>site-scripts.test.ts</c>).</summary>
public abstract class SiteScriptsCommandsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private static readonly Dictionary<string, string[]> Roles = new()
    {
        ["editor"] = ["commands:execute", "site:read", "site:edit", "site:design", "site:publish", "site:admin"],
        ["scripter"] = ["commands:execute", "site:read", "site:scripts"],
    };

    private static string Code() => """{ "id": "hello", "name": "Hello", "enabled": true, "kind": "code", "code": "window.__hello = 1;", "placement": "bodyEnd", "pages": "all", "consent": "none" }""";

    [Fact]
    public async Task Changing_scripts_or_the_consent_texts_needs_site_scripts_403_before_anything_is_read_and_reading_needs_site_read()
    {
        await BeginProtected(Roles);
        var body = JsonNode.Parse($$"""{ "scripts": [{{Code()}}], "name": "not valid scripts are not looked at first" }""")!;
        Assert.Equal(403, (await A.Put($"/sites/{SiteId}", body, Bearer("editor"))).Status);
        Assert.Equal(403, (await A.Put($"/sites/{SiteId}", new { scripts = "not a list" }, Bearer("editor"))).Status);
        Assert.Equal(403, (await A.Put($"/sites/{SiteId}", new { consent = new { text = "x" } }, Bearer("editor"))).Status);
        Assert.Equal(200, (await A.Put($"/sites/{SiteId}", new { name = "Renamed" }, Bearer("editor"))).Status);
        // the same value again is no change and needs nothing
        Assert.Equal(200, (await A.Put($"/sites/{SiteId}", new { scripts = Array.Empty<object>() }, Bearer("editor"))).Status);
        Assert.Equal(200, (await A.Put($"/sites/{SiteId}", JsonNode.Parse($$"""{ "scripts": [{{Code()}}] }""")!, Bearer("scripter"))).Status);
        Assert.Equal(200, (await A.Get($"/sites/{SiteId}/scripts", Bearer("editor"))).Status);
        Assert.Equal(200, (await A.Get("/script-presets", Bearer("editor"))).Status);
    }

    [Fact]
    public async Task The_commands_list_add_set_enable_disable_and_remove_follow_the_permission_and_read_value_and_attr_words()
    {
        await BeginProtected(Roles);
        await A.Put($"/sites/{SiteId}", JsonNode.Parse($$"""{ "scripts": [{{Code()}}] }""")!, Bearer("scripter"));
        Assert.Matches("hello", (await Run("site scripts list Demo --json", "scripter")).Plain);
        Assert.Matches("ga4", (await Run("site scripts presets", "editor")).Plain);
        // an editor without site:scripts is refused
        Assert.DoesNotMatch("added", (await Run("site scripts add Demo second name=Second kind=external src=https://x.example.com/a.js", "editor")).Plain);
        Assert.Matches("site:scripts", (await Run("site scripts add Demo second name=Second kind=external src=https://x.example.com/a.js", "editor")).Plain);
        Assert.Matches("added", (await Run("site scripts add Demo second name=Second kind=external src=https://x.example.com/a.js attr.async=true", "scripter")).Plain);
        var list = (await A.Get($"/sites/{SiteId}/scripts", Bearer("scripter"))).Body!["scripts"]!;
        Assert.Equal(["hello", "second"], list.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.True(list[1]!["attributes"]!["async"]!.GetValue<bool>());
        Assert.Matches("exists", (await Run("site scripts add Demo second name=X kind=code code=x", "scripter")).Plain);
        var id = "123e4567-e89b-12d3-a456-426614174000";
        Assert.Matches("added", (await Run($"site scripts add Demo um name=Umami kind=preset preset=umami value.websiteId={id} value.scriptUrl=https://stats.example.org/script.js consent=analytics", "scripter")).Plain);
        Assert.Matches("changed", (await Run("site scripts set Demo um value.scriptUrl=https://other.example.org/script.js", "scripter")).Plain);
        Assert.Equal("https://other.example.org/script.js", (await A.Get($"/sites/{SiteId}/scripts", Bearer("scripter"))).Body!["scripts"]!.AsArray().First(s => s!["id"]!.GetValue<string>() == "um")!["values"]!["scriptUrl"]!.GetValue<string>());
        Assert.Matches("changed", (await Run("site scripts set Demo second pages=only:" + Home, "scripter")).Plain);
        Assert.Matches("pages must be", (await Run("site scripts set Demo second pages=nonsense", "scripter")).Plain);
        Assert.Matches("unknown setting", (await Run("site scripts set Demo second nope=1", "scripter")).Plain);
        Assert.Matches("no script", (await Run("site scripts set Demo missing name=x", "scripter")).Plain);
        await Run("site scripts disable Demo second", "scripter");
        Assert.False((await A.Get($"/sites/{SiteId}/scripts", Bearer("scripter"))).Body!["scripts"]![1]!["enabled"]!.GetValue<bool>());
        await Run("site scripts enable Demo second", "scripter");
        Assert.True((await A.Get($"/sites/{SiteId}/scripts", Bearer("scripter"))).Body!["scripts"]![1]!["enabled"]!.GetValue<bool>());
        Assert.Matches("Would remove|remove the script", (await Run("site scripts remove Demo second", "scripter")).Plain);
        await Run("site scripts remove Demo second --yes", "scripter");
        Assert.Equal(2, (await A.Get($"/sites/{SiteId}/scripts", Bearer("scripter"))).Body!["scripts"]!.AsArray().Count);
        Assert.Matches("usage: site scripts add", (await Run("site scripts add Demo", "scripter")).Plain);
    }
}

public sealed class SiteScriptsCommandsMemoryTests() : SiteScriptsCommandsTests(SiteStoreKind.Memory);

public sealed class SiteScriptsCommandsSqliteTests() : SiteScriptsCommandsTests(SiteStoreKind.Sqlite);

/// <summary>The MCP tools <c>site_scripts_list</c>, <c>site_script_presets_list</c> and <c>site_script_set</c>.</summary>
public abstract class SiteScriptsMcpTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task The_tools_list_the_scripts_and_presets_and_set_one_script_keeping_the_others()
    {
        await Start(qd: c => c.AddMcp());
        var site = await A.Site("""{ "name": "Demo" }""");
        var siteId = Id(site);
        async Task<(bool IsError, string Text, JsonNode? Structured)> Call(string name, object args)
        {
            var json = await Mcp.RpcAsync(H.Client, "tools/call", new { name, arguments = args });
            if (!json.TryGetProperty("result", out var result)) return (true, json.GetProperty("error").GetProperty("message").GetString() ?? "", null);
            var text = result.TryGetProperty("content", out var content) && content.GetArrayLength() > 0 ? content[0].GetProperty("text").GetString() ?? "" : "";
            return (result.TryGetProperty("isError", out var e) && e.GetBoolean(), text, result.TryGetProperty("structuredContent", out var s) ? JsonNode.Parse(s.GetRawText()) : null);
        }
        Assert.Equal(10, (await Call("site_script_presets_list", new { })).Structured!["items"]!.AsArray().Count);
        Assert.Contains("No scripts", (await Call("site_scripts_list", new { siteId })).Text);
        var first = await Call("site_script_set", new { siteId, script = new { id = "a", name = "A", enabled = true, kind = "external", src = "https://a.example.com/a.js", placement = "head", pages = "all", consent = "none" } });
        Assert.False(first.IsError, first.Text);
        var second = await Call("site_script_set", new { siteId, script = new { id = "b", name = "B", enabled = true, kind = "code", code = "x=1", placement = "bodyEnd", pages = "all", consent = "none" } });
        Assert.Equal(["a", "b"], second.Structured!["scripts"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        var replaced = await Call("site_script_set", new { siteId, script = new { id = "a", name = "A2", enabled = false, kind = "external", src = "https://a.example.com/a.js", placement = "head", pages = "all", consent = "none" } });
        Assert.Equal(["b", "a"], replaced.Structured!["scripts"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal("A2", replaced.Structured["scripts"]![1]!["name"]!.GetValue<string>());
        Assert.True((await Call("site_script_set", new { siteId, script = new { id = "bad", name = "Bad", enabled = true, kind = "external", src = "http://x.example.com/a.js", placement = "head", pages = "all", consent = "none" } })).IsError);
        Assert.Equal(2, (await Call("site_scripts_list", new { siteId })).Structured!["scripts"]!.AsArray().Count);
    }
}

public sealed class SiteScriptsMcpMemoryTests() : SiteScriptsMcpTests(SiteStoreKind.Memory);

public sealed class SiteScriptsMcpSqliteTests() : SiteScriptsMcpTests(SiteStoreKind.Sqlite);

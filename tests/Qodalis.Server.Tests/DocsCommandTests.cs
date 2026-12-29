using System.Text.Json;
using Qodalis.Server.Plugin.Docs;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The docs plugin's <c>docs</c> terminal command through <c>POST /execute</c> (v1 plain text) and the v2 stream:
/// list (a table Group, Slug, Title; --group, --json), read
/// (markdown with variables, --json, heading from the title), no pages, unknown or missing slugs, and a protected
/// server (no permission beyond commands:execute, like the public pages).
/// </summary>
public sealed class DocsCommandTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
    }

    private static void Docs(DocsOptions o, Action<DocsOptions>? configure)
    {
        o.Name = "RateBell API";
        o.Variables["support"] = "help@ratebell.app";
        (configure ?? WithPages)(o);
    }

    private static void WithPages(DocsOptions o) => o
        .AddPage("intro", "---\ntitle: Welcome to {{name}}\norder: 1\n---\nWrite to {{support}}. API at {{baseUrl}}/api.")
        .AddPage("auth", "---\ntitle: Authentication\norder: 2\n---\n# Sign in\n\nUse a token.")
        .AddPage("limits", "---\ntitle: Rate limits\ngroup: Reference\norder: 10\n---\n")
        .AddPage("errors", "---\ntitle: Errors\ngroup: Reference\norder: 10\n---\n{{unknown}} stays.");

    private async Task<ConfigTestHost> StartAsync(Action<DocsOptions>? configure = null)
    {
        var host = await ConfigTestHost.StartAsync(qd => qd.AddDocs(o => Docs(o, configure)));
        _hosts.Add(host);
        return host;
    }

    /// <summary>The plain text a v1 client (and MCP) sees; asserts exit code 0.</summary>
    private static async Task<string> Run(ConfigTestHost h, string line)
    {
        var (exitCode, text) = await ConfigCommands.PlainAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(0, exitCode);
        return text;
    }

    /// <summary>An error: exit code 1 and one error text.</summary>
    private static async Task<string> Error(ConfigTestHost h, string line)
    {
        var result = await OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(1, result.ExitCode);
        var text = Assert.IsType<Qodalis.Server.Models.TextOutput>(Assert.Single(result.Blocks));
        Assert.Equal("error", text.Style);
        Assert.Equal((1, text.Value), await ConfigCommands.PlainAsync(h.Client, h.Service<ICliCommandRegistry>(), line));
        return text.Value!;
    }

    [Fact]
    public async Task IsRegisteredWithListAndRead_NeedingNoPermissionBeyondCommandsExecute()
    {
        var h = await StartAsync();
        var docs = h.Service<ICliCommandRegistry>().FindProcessor("docs")!;
        Assert.Null(docs.RequiredPermissions);
        Assert.Equal(["list", "read"], docs.Processors!.Select(p => p.Command));
        Assert.All(docs.Processors!, p => Assert.Null(p.RequiredPermissions));
    }

    [Fact]
    public async Task DocsAndDocsList_ThePagesByGroup_SlugAndTitle_WithVariablesReplaced()
    {
        var h = await StartAsync();
        var expected = string.Join('\n', "Group | Slug | Title", "Guides | intro | Welcome to RateBell API", "Guides | auth | Authentication",
            "Reference | errors | Errors", "Reference | limits | Rate limits");
        Assert.Equal(expected, await Run(h, "docs"));
        Assert.Equal(expected, await Run(h, "docs list"));
        Assert.Equal(expected, await Run(h, "docs ls"));
    }

    [Fact]
    public async Task DocsList_V2_ATableGroupSlugTitle_EachRowOpensThePage()
    {
        var h = await StartAsync();
        var result = await OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), "docs list");
        Assert.Equal(0, result.ExitCode);
        var table = Assert.IsType<Qodalis.Server.Models.TableOutput>(Assert.Single(result.Blocks));
        Assert.Equal(["Group", "Slug", "Title"], table.Headers);
        Assert.Equal(["group text", "slug code", "title text"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal(["docs read intro", "docs read auth", "docs read errors", "docs read limits"], table.RowCommands!);
    }

    [Fact]
    public async Task GroupFilters_CaseInsensitive_AndJsonPrintsTheList()
    {
        var h = await StartAsync();
        Assert.Equal("Group | Slug | Title\nReference | errors | Errors\nReference | limits | Rate limits", await Run(h, "docs list --group reference"));
        Assert.Equal("No documentation pages in the group Nope.", await Run(h, "docs list --group Nope"));
        Assert.Equal("Error: --group needs a group name", await Error(h, "docs list --group"));
        var info = Assert.IsType<Qodalis.Server.Models.TextOutput>(Assert.Single(
            (await OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), "docs list --group Nope")).Blocks));
        Assert.Equal("info", info.Style);
        var jsonText = Assert.IsType<Qodalis.Server.Models.TextOutput>(Assert.Single(
            (await OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), "docs list --json")).Blocks));
        Assert.Null(jsonText.Style);
        var json = JsonDocument.Parse(await Run(h, "docs list --json")).RootElement;
        Assert.Equal(4, json.GetArrayLength());
        Assert.Equal("""{"slug":"intro","title":"Welcome to RateBell API","group":"Guides","order":1}""",
            JsonSerializer.Serialize(json[0]));
    }

    [Fact]
    public async Task ListsAGroupOnce_EvenWhenItsPagesAreNotNextToEachOther()
    {
        var h = await StartAsync(o => o
            .AddPage("a", "---\ntitle: A\norder: 1\n---\n")
            .AddPage("b", "---\ntitle: B\ngroup: Other\norder: 2\n---\n")
            .AddPage("c", "---\ntitle: C\norder: 3\n---\n"));
        Assert.Equal("Group | Slug | Title\nGuides | a | A\nGuides | c | C\nOther | b | B", await Run(h, "docs"));
    }

    [Fact]
    public async Task SaysSo_WhenThereAreNoPages()
    {
        var h = await StartAsync(_ => { });
        Assert.Equal("No documentation pages.", await Run(h, "docs"));
        Assert.Equal("[]", await Run(h, "docs list --json"));
    }

    [Fact]
    public async Task Read_TheMarkdownWithVariables_TheTitleAsAHeadingUnlessThePageHasItsOwn()
    {
        var h = await StartAsync();
        Assert.Equal("# Welcome to RateBell API\n\nWrite to help@ratebell.app. API at /api.", await Run(h, "docs read intro"));
        Assert.Equal("# Sign in\n\nUse a token.", await Run(h, "docs read auth"));
        Assert.Equal("# Rate limits", await Run(h, "docs read limits"));
        Assert.Equal("# Errors\n\n{{unknown}} stays.", await Run(h, "docs show errors"));
        Assert.Equal("# Sign in\n\nUse a token.", await Run(h, "docs cat auth"));
        var code = Assert.IsType<Qodalis.Server.Models.CodeOutput>(Assert.Single(
            (await OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), "docs read auth")).Blocks));
        Assert.Equal(("# Sign in\n\nUse a token.", "markdown", (string?)null), (code.Value, code.Language, code.Title));
    }

    [Fact]
    public async Task Read_UsesTheConfiguredBaseUrl()
    {
        var h = await StartAsync(o =>
        {
            WithPages(o);
            o.BaseUrl = "https://api.example.com/";
        });
        Assert.Contains("API at https://api.example.com/api.", await Run(h, "docs read intro"));
    }

    [Fact]
    public async Task ReadJson_ThePageAsTheRouteServesIt()
    {
        var h = await StartAsync();
        var json = JsonDocument.Parse(await Run(h, "docs read intro --json")).RootElement;
        Assert.Equal(
            """{"slug":"intro","title":"Welcome to RateBell API","group":"Guides","order":1,"markdown":"Write to help@ratebell.app. API at /api."}""",
            JsonSerializer.Serialize(json));
    }

    [Fact]
    public async Task Read_MissingUnknownOrSeveralSlugs()
    {
        var h = await StartAsync();
        Assert.Equal("Error: name the page: docs read <slug> (docs list shows them)", await Error(h, "docs read"));
        Assert.Equal("Error: page not found: nope (docs list shows the pages)", await Error(h, "docs read nope"));
        Assert.Equal("Error: one page at a time: docs read <slug>", await Error(h, "docs read intro auth"));
    }

    [Fact]
    public async Task OnAProtectedServer_CommandsExecuteIsEnough_AnonymousIsRefused()
    {
        var h = await UsersTestHost.StartAsync(o => o.MinPasswordLength = 4, configureQd: qd => qd.AddDocs(o => Docs(o, null)));
        _hosts.Add(h);
        var registry = h.Service<ICliCommandRegistry>();
        var runner = await h.UserWithPermissionsAsync(await h.RootTokenAsync(), "runner", "commands:execute");
        Assert.Equal(401, (await ConfigCommands.RunAsync(h.Client, registry, "docs list")).Status);
        Assert.Equal("# Sign in\n\nUse a token.", (await ConfigCommands.RunAsync(h.Client, registry, "docs read auth", runner)).Text);
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The setup the tests of the <c>site</c> terminal commands share (ports of the Node <c>site-commands-*.test.ts</c>): an open server with a site <c>Demo</c> at <c>/demo</c> and its page <c>About</c>,
/// or a protected one (the users plugin) with one user per role; <see cref="Run"/> sends a command line as the web CLI does and answers the exit code and the plain text.
/// </summary>
public abstract class SiteCommandsTestBase(SiteStoreKind kind) : SiteTestBase(kind)
{
    protected static readonly string[] ReaderRole = ["commands:execute", "site:read"];
    protected string SiteId = "";
    protected string Home = "";
    protected string About = "";
    private readonly Dictionary<string, string> _tokens = [];

    protected ICliCommandRegistry Registry => H.Host.Services.GetRequiredService<ICliCommandRegistry>();

    /// <summary>What a command line answered: the HTTP status (200 unless the command was refused before it ran), the exit code and the text of its output.</summary>
    protected sealed record Ran(int Status, int ExitCode, string Plain)
    {
        public JsonNode Json => JsonNode.Parse(Plain[Plain.IndexOfAny(['{', '['])..])!;
    }

    private async Task Seed(string? user)
    {
        var site = (await A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites", """{ "name": "Demo", "pathPrefix": "/demo" }""", user)).Body!;
        SiteId = Id(site);
        Home = Id(site, "homePageId");
        About = Id((await A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{SiteId}/pages", $$"""{ "title": "About", "document": {{Doc(("b1", "About us"))}} }""", user)).Body!);
    }

    /// <summary>An open server with the site <c>Demo</c> (home page and <c>About</c>).</summary>
    protected async Task Begin(Action<QdBuilder>? qd = null, Action<Qodalis.Server.Plugin.Site.SiteOptions>? options = null, bool files = true)
    {
        await Start(options, qd, files: files);
        await Seed(null);
    }

    /// <summary>A protected server (the users plugin) with one user per role (the permissions it holds) and the root account; the site is made as root. <see cref="Run"/> takes the role's name.</summary>
    protected async Task BeginProtected(Dictionary<string, string[]> roles, Action<QdBuilder>? qd = null)
    {
        await Start(qd: c =>
        {
            c.AddUsers(o => o.DefaultAdminPassword = "root");
            qd?.Invoke(c);
        }, afterRouting: app => app.UseQodalisUsers());
        var login = await A.SendAsync(HttpMethod.Post, "/api/v1/qd/sessions", new { username = "root", password = "root" });
        _tokens["root"] = login["token"].GetValue<string>();
        foreach (var (role, permissions) in roles)
        {
            await A.SendAsync(HttpMethod.Post, "/api/v1/qd/groups", new { name = $"{role}-group", permissions }, Bearer("root"));
            await A.SendAsync(HttpMethod.Post, "/api/v1/qd/users", new { name = role, email = $"{role}@test.com", password = "pass1234", groups = new[] { $"{role}-group" } }, Bearer("root"));
            _tokens[role] = (await A.SendAsync(HttpMethod.Post, "/api/v1/qd/sessions", new { username = role, password = "pass1234" }))["token"].GetValue<string>();
        }
        await Seed(Bearer("root"));
    }

    protected string Bearer(string role) => $"Bearer {_tokens[role]}";

    /// <summary>Runs a command line as the role (a protected server) or anonymously (an open one).</summary>
    protected async Task<Ran> Run(string line, string? role = null)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(H.Client, Registry, line, role == null ? null : _tokens[role]);
        if (status == 200 && body.ValueKind == JsonValueKind.Object && body.TryGetProperty("outputs", out var outputs))
        {
            var blocks = outputs.Deserialize<List<CliServerOutput>>(OutputV2VectorTests.Json)!;
            return new Ran(status, body.GetProperty("exitCode").GetInt32(), CliOutputDowngrade.RenderText(blocks));
        }
        return new Ran(status, 1, body.ValueKind == JsonValueKind.Undefined ? "" : body.GetRawText());
    }

    /// <summary>Puts a file into Files (the folders on the way are made).</summary>
    protected Task Put(string path, string content) => H.PutFileAsync(path, System.Text.Encoding.UTF8.GetBytes(content));

    /// <summary>A text as one word for a command line, in single quotes.</summary>
    protected static string Shell(string text) => $"'{text.Replace("'", "'\\''")}'";
}

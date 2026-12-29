using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Config;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Config;

/// <summary>Runs a command line through <c>POST /api/v1/qd/execute</c>, the way the web CLI sends it.</summary>
internal static class ConfigCommands
{
    public static readonly HashSet<string> SubCommands = ["list", "get", "set", "reset"];

    /// <summary>The body of <c>/execute</c> for <paramref name="line"/> (words, <c>--name value</c> flags, positionals).</summary>
    public static object Body(string line)
    {
        var words = QdValueHelpers.SplitShellWords(line);
        var chain = new List<string>();
        var index = 1;
        if (words.Count > 1 && SubCommands.Contains(words[1])) chain.Add(words[index++]);
        var args = new Dictionary<string, object>();
        var positionals = new List<string>();
        for (; index < words.Count; index++)
        {
            if (words[index].StartsWith("--"))
            {
                var name = words[index][2..];
                if (index + 1 < words.Count && !words[index + 1].StartsWith("--")) args[name] = words[++index];
                else args[name] = true;
            }
            else positionals.Add(words[index]);
        }
        return new { command = words[0], chainCommands = chain, value = string.Join(' ', positionals), positionals, args, rawCommand = line };
    }

    /// <summary>
    /// The body of <c>/execute</c> for <paramref name="line"/> as the web terminal sends it for any command: the
    /// sub-commands the registry knows (by command or alias) become <c>chainCommands</c>, the other words positionals,
    /// <c>--name value</c> / <c>-n value</c> args, a lone <c>--flag</c> true.
    /// </summary>
    public static object Body(string line, ICliCommandRegistry registry)
    {
        var words = QdValueHelpers.SplitShellWords(line);
        var processor = registry.FindProcessor(words[0]);
        var chain = new List<string>();
        var args = new Dictionary<string, object>();
        var positionals = new List<string>();
        for (var index = 1; index < words.Count; index++)
        {
            var word = words[index];
            var flag = System.Text.RegularExpressions.Regex.Match(word, @"^--?([A-Za-z][\w-]*)$");
            if (flag.Success)
            {
                var next = index + 1 < words.Count ? words[index + 1] : null;
                if (next != null && !System.Text.RegularExpressions.Regex.IsMatch(next, "^--?[A-Za-z]")) args[flag.Groups[1].Value] = words[++index];
                else args[flag.Groups[1].Value] = true;
                continue;
            }
            var sub = positionals.Count == 0 ? Qodalis.Server.Abstractions.CliCommandNames.Find(processor?.Processors, word) : null;
            if (sub != null)
            {
                chain.Add(word);
                processor = sub;
            }
            else positionals.Add(word);
        }
        return new { command = words[0], chainCommands = chain, value = positionals.Count > 0 ? string.Join(' ', positionals) : null, positionals, args, rawCommand = line };
    }

    public static Task<(int Status, string Text, JsonElement Body)> RunAsync(HttpClient client, string line, string? token = null) =>
        SendAsync(client, Body(line), token, structured: false);

    /// <summary>
    /// Runs <paramref name="line"/> with the chain found through <paramref name="registry"/>; the text joins the text
    /// outputs as they are and structured ones (tables, key-value, json) as JSON.
    /// </summary>
    public static Task<(int Status, string Text, JsonElement Body)> RunAsync(HttpClient client, ICliCommandRegistry registry, string line, string? token = null) =>
        SendAsync(client, Body(line, registry), token, structured: true);

    /// <summary>
    /// Runs <paramref name="line"/> (chain through <paramref name="registry"/>) as a v1 client and returns the plain
    /// text of the blocks, as MCP renders them: key-value as <c>key: value</c>, tables as <c>a | b</c> rows.
    /// </summary>
    public static Task<(int ExitCode, string Text)> PlainAsync(HttpClient client, ICliCommandRegistry registry, string line, string? token = null) =>
        PlainAsync(client, Body(line, registry), token);

    /// <summary>The plain text of <paramref name="line"/> (a <c>config</c> command line), as a v1 client and MCP see it.</summary>
    public static Task<(int ExitCode, string Text)> PlainAsync(HttpClient client, string line, string? token = null) =>
        PlainAsync(client, Body(line), token);

    private static async Task<(int ExitCode, string Text)> PlainAsync(HttpClient client, object payload, string? token)
    {
        var (_, _, body) = await SendAsync(client, payload, token, structured: true);
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    private static async Task<(int Status, string Text, JsonElement Body)> SendAsync(HttpClient client, object payload, string? token, bool structured)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await client.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        var body = raw.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
        var text = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("outputs", out var outputs)
            ? string.Join('\n', outputs.EnumerateArray()
                .Where(o => structured || (o.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String))
                .Select(o => o.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : o.GetRawText()))
            : string.Empty;
        return ((int)res.StatusCode, text, body);
    }

    public static QdStoredConfigProvider App() => new(new QdStoredConfigProviderOptions
    {
        Id = "app",
        Title = "App",
        Description = "The app",
        Sections =
        [
            new()
            {
                Id = "main",
                Title = "Main",
                Settings =
                [
                    new() { Key = "limit", Type = "number", Default = 5, Validation = new() { Min = 1, Max = 10 } },
                    new() { Key = "apiKey", Type = "secret" },
                    new() { Key = "tags", Type = "string[]", Default = new JsonArray() },
                    new() { Key = "beta", Type = "boolean", Default = false },
                    new() { Key = "mode", Type = "enum", Default = "a", Validation = new() { Options = ["a", "b"] } },
                    new() { Key = "fixed", Type = "string", Mutable = false, Default = "x" },
                    new() { Key = "timeout", Type = "duration", Default = "30s", RequiresRestart = true },
                ],
            },
            new() { Id = "main.extra", Settings = [new() { Key = "deep.key", Type = "string", Default = "d" }] },
        ],
    });
}

/// <summary>The <c>config</c> command on an open server.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConfigCommandTests : IAsyncLifetime
{
    private ConfigTestHost _host = null!;

    public async Task InitializeAsync() => _host = await ConfigTestHost.StartAsync(qd => qd.AddConfigProvider(ConfigCommands.App()));

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<string> Run(string line) => (await ConfigCommands.PlainAsync(_host.Client, line)).Text;

    [Fact]
    public void IsRegisteredWithItsSubCommandsAndPermissions()
    {
        var processor = _host.Service<ICliCommandRegistry>().FindProcessor("config");
        var config = Assert.IsType<CliConfigCommandProcessor>(processor);
        Assert.Equal(["config:read"], config.RequiredPermissions!);
        Assert.Equal(["list config:read", "get config:read", "set config:write", "reset config:write"],
            config.Processors!.Select(p => $"{p.Command} {string.Join(",", p.RequiredPermissions!)}"));
    }

    [Fact]
    public async Task ConfigList_ProvidersAndSections()
    {
        var text = await Run("config list");
        Assert.Equal("Default store: In memory, changes are lost on restart", text.Split('\n')[0]);
        Assert.Equal("Provider | Title | Section | Settings | Version | Writable | Store | From", text.Split('\n')[1]);
        Assert.Matches(@"\nserver \| Server \| \S+ \| \d+ \|  \| no \|  \| \n", text);
        Assert.Matches(@"\nhost \| Host \| \S+ \| \d+ \|  \| no \|  \| Server options", text);
        Assert.Contains("\napp | App | main | 7 | 0 | yes | In memory | \napp | App | main.extra | 1 | 0 | yes | In memory | ", text);
        Assert.Equal(text, await Run("config"));
    }

    [Fact]
    public async Task ConfigGet_ProviderSectionAndKey()
    {
        var provider = await Run("config get app");
        Assert.StartsWith("app  App\nThe app\napp.main  Main  (version 0)\nKey | Value | Type | Source | Mutable | Restart\n", provider);
        Assert.Contains("\nlimit | 5 | number | default | yes | no\n", provider);
        Assert.Contains("\napiKey | (not set) | secret | default | yes | no\n", provider);
        Assert.Contains("\nfixed | x | string | default | no | no\n", provider);
        Assert.Contains("\ntimeout | 30s | duration | default | yes | yes", provider);
        var section = await Run("config get app.main.extra");
        Assert.Contains("app.main.extra", section);
        Assert.Contains("deep.key", section);
        Assert.Equal(string.Join('\n',
            "app.main.limit",
            "Label: limit",
            "Type: number",
            "Value: 5",
            "Default: 5",
            "Source: default",
            "Origin: default",
            "Mutable: yes",
            "Restart required: no",
            "Validation: min 1; max 10",
            "Version: 0",
            "Reset: config reset app.main.limit"), await Run("config get app.main.limit"));
        Assert.Contains("Value: d", await Run("config get app.main.extra.deep.key"));
    }

    [Fact]
    public async Task Get_ErrorsForUnknownProvidersSectionsAndKeys()
    {
        Assert.Equal("Error: unknown config provider: nope", await Run("config get nope"));
        Assert.Equal("Error: unknown config section: app.nope", await Run("config get app.nope"));
        Assert.Equal("Error: unknown setting: app.main.nope", await Run("config get app.main.nope"));
    }

    [Fact]
    public async Task Set_ValuesParsedByType()
    {
        Assert.Equal("Updated app.main.limit = 7 (version 1)", await Run("config set app.main.limit 7"));
        Assert.Equal("Updated app.main.tags = [\"a\",\"b\",\"c\"] (version 2)", await Run("config set app.main.tags a,b, c"));
        Assert.Equal("Updated app.main.beta = true (version 3)", await Run("config set app.main.beta yes"));
        Assert.Equal("Updated app.main.mode = b (version 4)", await Run("config set app.main.mode b"));
        Assert.Contains("Value: [\"a\",\"b\",\"c\"]", await Run("config get app.main.tags"));
    }

    [Fact]
    public async Task Set_AChangeThatNeedsARestartSaysSo() =>
        Assert.Matches(@"^Updated app\.main\.timeout = 1m \(version \d+\)\nRestart the server for the change to take effect\.$",
            await Run("config set app.main.timeout 1m"));

    [Fact]
    public async Task Set_ValidationParseReadOnlyAndUnknownErrors()
    {
        Assert.Equal("Error: validation failed\n  limit: must be at most 10", await Run("config set app.main.limit 50"));
        Assert.Equal("Error: validation failed\n  limit: must be a number", await Run("config set app.main.limit lots"));
        Assert.Equal("Error: validation failed\n  beta: must be true or false", await Run("config set app.main.beta maybe"));
        Assert.Equal("Error: validation failed\n  mode: must be one of: a, b", await Run("config set app.main.mode z"));
        Assert.Equal("Error: validation failed\n  fixed: read-only", await Run("config set app.main.fixed y"));
        Assert.Equal("Error: validation failed\n  ghost: unknown setting", await Run("config set app.main.ghost 1"));
        Assert.Equal("Error: config provider server is read-only", await Run("config set server.runtime.pid 1"));
        Assert.Equal("Error: name a setting: <provider>.<section>.<key>", await Run("config set app.main 1"));
        Assert.Contains("usage: config set", await Run("config set app.main.limit"));
    }

    [Fact]
    public async Task Set_ExpectedVersion_RefusedWhenStale()
    {
        await Run("config set app.main.limit 2");
        Assert.Equal("Error: version conflict (current version 1)", await Run("config set app.main.limit 3 --expected-version 0"));
        Assert.Equal("Error: version conflict (current version 1)", await Run("config set app.main.limit 3 --version 0"));
        Assert.Equal("Updated app.main.limit = 3 (version 2)", await Run("config set app.main.limit 3 --expected-version 1"));
    }

    [Fact]
    public async Task Secrets_AreAcceptedNeverPrinted()
    {
        Assert.Matches(@"^Updated app\.main\.apiKey = \(set\) \(version \d+\)$", await Run("config set app.main.apiKey sk_cmd_secret"));
        var all = await Run("config get app") + await Run("config get app.main.apiKey");
        Assert.DoesNotContain("sk_cmd_secret", all);
        var entry = await Run("config get app.main.apiKey");
        Assert.Contains("Value: (set)", entry);
        Assert.DoesNotContain("Default", entry);
        Assert.Matches(@"^Reset app\.main\.apiKey = \(not set\)", await Run("config reset app.main.apiKey"));
    }

    [Fact]
    public async Task Reset_BackToTheDefault_FreeKeysRemoved()
    {
        await Run("config set app.main.limit 9");
        Assert.Matches(@"^Reset app\.main\.limit = 5 \(version \d+\)$", await Run("config reset app.main.limit"));
        Assert.Equal("Updated custom.custom.motd = Hello there (version 1)", await Run("config set custom.custom.motd Hello there"));
        Assert.Equal("Updated custom.custom.retries = 3 (version 2)", await Run("config set custom.custom.retries 3"));
        Assert.Contains("Type: number", await Run("config get custom.custom.retries"));
        Assert.Equal("Reset custom.custom.motd (version 3)", await Run("config reset custom.custom.motd"));
        Assert.StartsWith("Error: version conflict", await Run("config reset app.main.limit --expected-version 0"));
        Assert.Contains("usage: config reset", await Run("config reset"));
    }

    [Fact]
    public void FormatValue()
    {
        Assert.Equal("x", CliConfigCommandProcessor.FormatValue("x"));
        Assert.Equal("(none)", CliConfigCommandProcessor.FormatValue((JsonNode?)null));
        Assert.Equal("{\"a\":1}", CliConfigCommandProcessor.FormatValue(JsonNode.Parse("{\"a\":1}")));
        Assert.Equal("(set)", CliConfigCommandProcessor.FormatValue((JsonNode?)null, true, true));
        Assert.Equal("(not set)", CliConfigCommandProcessor.FormatValue((JsonNode?)null, true, false));
    }

    [Fact]
    public async Task CanBeLeftOut()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.ConfigureConfig(o => o.Command = false));
        Assert.Null(host.Service<ICliCommandRegistry>().FindProcessor("config"));
    }

    [Fact]
    public async Task AHostCommandNamedConfig_Wins()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddProcessor(new McpEchoNamed("config")));
        Assert.IsType<McpEchoNamed>(host.Service<ICliCommandRegistry>().FindProcessor("config"));
    }
}

internal sealed class McpEchoNamed(string command) : CliCommandProcessor
{
    public override string Command { get; set; } = command;
    public override string Description { get; set; } = "mine";

    public override Task<string> HandleAsync(Qodalis.Server.Abstractions.CliProcessCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult("mine");
}

/// <summary>The <c>config</c> command on a server protected by the users plugin.</summary>
public sealed class ConfigCommandProtectedTests : IAsyncLifetime
{
    private UsersTestHost _h = null!;
    private string _runner = null!, _reader = null!, _writer = null!;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync(o => o.MinPasswordLength = 4, configureQd: qd => qd.AddConfigProvider(ConfigCommands.App()));
        var root = await _h.RootTokenAsync();
        _runner = await _h.UserWithPermissionsAsync(root, "runner", "commands:execute");
        _reader = await _h.UserWithPermissionsAsync(root, "reader", "commands:execute", "config:read");
        _writer = await _h.UserWithPermissionsAsync(root, "writer", "commands:execute", "config:read", "config:write");
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task ConfigRead_ForListAndGet()
    {
        Assert.Equal(403, (await ConfigCommands.RunAsync(_h.Client, "config list", _runner)).Status);
        var ok = await ConfigCommands.PlainAsync(_h.Client, "config get app.main.limit", _reader);
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("Value: 5", ok.Text);
    }

    [Fact]
    public async Task ConfigWrite_ForSetAndReset()
    {
        var denied = await ConfigCommands.RunAsync(_h.Client, "config set app.main.limit 2", _reader);
        Assert.Equal(403, denied.Status);
        Assert.Contains("config:write", denied.Body.GetRawText());
        Assert.Equal(403, (await ConfigCommands.RunAsync(_h.Client, "config reset app.main.limit", _reader)).Status);
        Assert.Equal("Updated app.main.limit = 2 (version 1)", (await ConfigCommands.RunAsync(_h.Client, "config set app.main.limit 2", _writer)).Text);
    }

    [Fact]
    public async Task Changes_AreAuditedWithViaTerminalAndTheSignedInUser()
    {
        await ConfigCommands.RunAsync(_h.Client, "config set app.main.apiKey terminal-secret", _writer);
        var entries = await _h.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "config.update" });
        var entry = Assert.Single(entries);
        Assert.Equal(("writer", "config:app.main"), (entry.Username, entry.Target));
        var properties = JsonSerializer.Serialize(entry.Properties);
        Assert.Contains("\"via\":\"terminal\"", properties);
        Assert.Contains("\"changes\":[{\"key\":\"apiKey\",\"old\":null,\"new\":\"***\"}]", properties);
        Assert.DoesNotContain("terminal-secret", JsonSerializer.Serialize(entries));
    }
}

/// <summary><c>config list</c>: where changes are saved.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConfigCommandStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("qd-config-cmd-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task AJsonFileOutsideTheApp_ItsNameOnly_KeptAcrossRestarts()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.SetConfigStore(new JsonFileConfigStore(Path.Combine(_dir, "qd-demo-config.json"))));
        var text = (await ConfigCommands.PlainAsync(host.Client, "config list")).Text;
        Assert.Equal("Default store: JSON file (qd-demo-config.json), kept across restarts", text.Split('\n')[0]);
        Assert.DoesNotContain(_dir, text);
    }

    [Fact]
    public async Task AStoreThatDoesNotDescribeItself_ACustomStoreNamedAfterItsClass()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.SetConfigStore(new VaultConfigStore()));
        var text = (await ConfigCommands.PlainAsync(host.Client, "config list")).Text;
        Assert.Equal("Default store: Custom store (VaultConfigStore), kept across restarts", text.Split('\n')[0]);
    }
}

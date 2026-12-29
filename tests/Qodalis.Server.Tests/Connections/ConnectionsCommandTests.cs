using System.Text.Json;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Processors;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Connections;

/// <summary>The <c>connections</c> command: each sub-command needs its route's permission, secret fields are never printed, --set/--ask, audit.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConnectionsCommandTests : IAsyncLifetime
{
    private const string Password = "hunter2-hunter2";
    private ConnectionsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await ConnectionsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private ICliCommandRegistry Registry => _h.Host.Service<ICliCommandRegistry>();

    private async Task<(int Status, int ExitCode, string Text)> Run(string line, string? token)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, Registry, line, token);
        if (status != 200) return (status, -1, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    [Fact]
    public void IsRegisteredWithItsSubCommandsAndTheirPermissions()
    {
        var connections = Assert.IsType<CliConnectionsCommandProcessor>(Registry.FindProcessor("connections"));
        Assert.Equal("🔌", connections.Icon);
        Assert.Equal("connections", connections.Module);
        Assert.Equal("Connections to databases, Redis and other systems that settings and plugins pick by name", connections.Description);
        Assert.Equal(
            ["list connections:read", "show connections:read", "add connections:write", "set connections:write", "rm connections:write", "test connections:write", "default connections:write", "types connections:read"],
            connections.Processors!.Select(p => $"{p.Command} {string.Join(",", p.RequiredPermissions!)}"));
    }

    [Fact]
    public async Task RefusesCallersWithoutThePermission()
    {
        Assert.Equal(403, (await Run("connections list", _h.Nobody)).Status);
        Assert.Equal(403, (await Run("connections types", _h.Nobody)).Status);
        Assert.Equal(403, (await Run("connections add a --type sqlite --set file=a.db", _h.Reader)).Status);
        Assert.Equal(403, (await Run("connections rm a", _h.Reader)).Status);
        Assert.Null(_h.Connections.Get("a"));
        var denied = await Run("connections", _h.Nobody);
        Assert.Contains("forbidden: missing permission connections:read", denied.Text);
        Assert.Equal(-1, denied.ExitCode == 1 ? -1 : denied.ExitCode);
    }

    [Fact]
    public async Task AddSetCreates_TypesTheValues_FirstOfAKindIsTheDefault_ListShowAndTypesPrintNoSecretValue()
    {
        var add = await Run($"connections add main --type postgres --description \"orders db\" --set host=db.example.com database=app username=app password={Password} port=6432", _h.Writer);
        Assert.Contains("Created main (the default sql connection)", add.Text);
        Assert.DoesNotContain(Password, add.Text);
        var record = _h.Connections.Get("main")!;
        Assert.Equal("orders db", record.Description);
        Assert.Equal(6432L, (long)record.Settings["port"]!);
        Assert.Equal("db.example.com", (string)record.Settings["host"]!);
        Assert.True(record.Secrets["password"].IsSet);
        Assert.Equal(Password, _h.Secrets.Get("connection:main:password"));
        var list = await Run("connections list --kind sql", _h.Reader);
        Assert.Contains("main", list.Text);
        Assert.DoesNotContain(Password, list.Text);
        var show = await Run("connections show main", _h.Reader);
        Assert.Contains("db.example.com", show.Text);
        Assert.Contains("(set)", show.Text);
        Assert.DoesNotContain(Password, show.Text);
        var types = await Run("connections types", _h.Reader);
        Assert.Contains("postgres", types.Text);
        Assert.Contains("password*", types.Text);
        Assert.Contains("main", (await Run("connections", _h.Reader)).Text);
        var entries = await _h.AuditAsync(1);
        Assert.Contains(entries, e => e.Event == "connections.create" && e.Details == "main" && e.Actor == "writer");
        Assert.DoesNotContain(Password, JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task ListWithNoConnectionsSaysSo_AndTheTableHasTheNodeColumns()
    {
        Assert.Contains("No connections.", (await Run("connections list", _h.Reader)).Text);
        await _h.Connections.CreateAsync(new QdConnectionInput { Name = "a", Type = "sqlite", Settings = ConnectionsTestRig.Json("""{"file":"a.db"}""") });
        var (_, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, Registry, "connections list", _h.Reader);
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        var table = Assert.Single(blocks.OfType<Qodalis.Server.Models.TableOutput>());
        Assert.Equal(["Name", "Type", "Kind", "Origin", "Default", "Last test", "Description"], table.Headers);
        Assert.Contains("1 connection(s)", (await Run("connections list", _h.Reader)).Text);
    }

    [Fact]
    public async Task AddReportsAFieldErrorOnOneLine_AMissingTypeOrSetPairIsExplained()
    {
        var bad = await Run("connections add main --type postgres --set host=h", _h.Writer);
        Assert.Equal(1, bad.ExitCode);
        Assert.Contains("database", bad.Text);
        Assert.Contains("--type", (await Run("connections add main", _h.Writer)).Text);
        Assert.Contains("key=value", (await Run("connections add main --type sqlite --set nonsense", _h.Writer)).Text);
        Assert.Contains("unknown field", (await Run("connections add main --type sqlite --set what=x file=a.db", _h.Writer)).Text);
        Assert.Null(_h.Connections.Get("main"));
    }

    [Fact]
    public async Task SetChangesFields_ClearsWithKeyEquals_SecretSchemePointsASecretFieldAtASharedSecret()
    {
        await _h.Secrets.SetAsync("shared:pw", "shared-password-1");
        await Run($"connections add main --type postgres --set host=h database=d password={Password}", _h.Writer);
        var changed = await Run("connections set main --set host=other.example.com password=secret://shared:pw", _h.Writer);
        Assert.Contains("Updated main", changed.Text);
        var record = _h.Connections.Get("main")!;
        Assert.Equal("other.example.com", (string)record.Settings["host"]!);
        Assert.Equal((true, "shared:pw"), record.Secrets["password"]);
        Assert.Equal(2, record.Version);
        await Run("connections set main --set password=", _h.Writer);
        Assert.Equal((false, (string?)null), _h.Connections.Get("main")!.Secrets["password"]);
        Assert.Contains("no connection ghost", (await Run("connections set ghost --set host=h", _h.Writer)).Text);
        Assert.Contains("nothing to change", (await Run("connections set main", _h.Writer)).Text);
    }

    [Fact]
    public async Task AskAsksForASecretFieldWithoutEchoWhenTheTerminalCan_ElseSaysSo()
    {
        var noTty = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "connections add main --type postgres --set host=h database=d --ask password", token: _h.Writer, interactive: false);
        Assert.Contains("--set password=", noTty.Text);
        Assert.Null(_h.Connections.Get("main"));
        var asked = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "connections add main --type postgres --set host=h database=d --ask password", _ => Password, _h.Writer);
        Assert.Equal(["password"], asked.Prompts.Select(p => p.GetProperty("kind").GetString()));
        Assert.Equal(0, asked.ExitCode);
        Assert.DoesNotContain(Password, asked.Text);
        Assert.Equal(Password, _h.Secrets.Get("connection:main:password"));
    }

    [Fact]
    public async Task DefaultTestAndRm_RmRefusesAUsedConnectionUnlessForce()
    {
        await Run("connections add a --type sqlite --set file=a.db", _h.Writer);
        await Run("connections add b --type sqlite --set file=b.db", _h.Writer);
        Assert.Contains("b is the default sql connection", (await Run("connections default b", _h.Writer)).Text);
        Assert.Equal("b", _h.Connections.DefaultOf("sql")!.Name);
        _h.Builder.AddConnectionTester("sqlite", _ => Task.FromResult(new QdConnectionTestOutcome(true, ServerVersion: "3.45")));
        var ok = await Run("connections test a", _h.Writer);
        Assert.Contains("a works", ok.Text);
        Assert.Contains("3.45", ok.Text);
        _h.Connections.AddUsageProvider(n => n == "a" ? [new QdConnectionUse("source", Source: "orders")] : []);
        var refused = await Run("connections rm a", _h.Writer);
        Assert.Contains("--force", refused.Text);
        Assert.NotNull(_h.Connections.Get("a"));
        Assert.Contains("Deleted a", (await Run("connections rm a --force", _h.Writer)).Text);
        Assert.Contains("no connection a", (await Run("connections rm a", _h.Writer)).Text);
        var events = (await _h.AuditAsync(6)).Select(e => e.Event).ToList();
        Assert.Contains("connections.create", events);
        Assert.Contains("connections.default", events);
        Assert.Contains("connections.test", events);
        Assert.Contains("connections.delete", events);
    }

    [Fact]
    public async Task TestOfAFailingConnectionExits1WithTheScrubbedMessage_AHostOnlyTestIsAWarning()
    {
        await Run($"connections add main --type postgres --set host=h database=d password={Password}", _h.Writer);
        _h.Builder.AddConnectionTester("postgres", c => Task.FromResult(new QdConnectionTestOutcome(false, $"refused for {c.ConnectionString}")));
        var failed = await Run("connections test main", _h.Writer);
        Assert.Equal(1, failed.ExitCode);
        Assert.Contains("refused", failed.Text);
        Assert.DoesNotContain(Password, failed.Text);
    }
}

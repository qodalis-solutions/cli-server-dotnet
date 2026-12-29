using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>
/// The <c>connections</c> sub-commands apply the rule of their routes: a signed-in caller needs the permission; an anonymous one (a server without sign-in) is refused the
/// administrator permissions unless the host allows anonymous administration. Checked through the execute route and, with no route in between, on the processors themselves.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConnectionsAnonymousCommandTests
{
    /// <summary>[command line, the permission it needs].</summary>
    public static TheoryData<string, string> Writing => new()
    {
        { "connections add c2 --type sqlite --set file=/tmp/qd-anon-c2.db", "connections:write" },
        { "connections set app --set file=/tmp/qd-anon-app2.db", "connections:write" },
        { "connections rm app", "connections:write" },
        { "connections test app", "connections:write" },
        { "connections default app", "connections:write" },
    };

    public static TheoryData<string> Reading => new() { "connections list", "connections types", "connections" };

    private static async Task<ConfigTestHost> Rig(SecretsTempDir dir, bool allowAnonymousAdmin)
    {
        var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AllowAnonymousAdmin(allowAnonymousAdmin);
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
        });
        var connections = h.Service<Qodalis.Server.Connections.QdConnections>();
        await connections.CreateAsync(new QdConnectionInput { Name = "app", Type = "sqlite", Settings = ConnectionsTestRig.Json("""{"file":"app.db"}""") });
        return h;
    }

    /// <summary>Runs a processor chain directly, as a terminal with no route in between does.</summary>
    private static async Task<(int ExitCode, string Text)> Direct(ConfigTestHost h, string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var root = h.Service<ICliCommandRegistry>().FindProcessor(parts[0])!;
        var body = ConfigCommands.Body(line, h.Service<ICliCommandRegistry>());
        var json = System.Text.Json.JsonSerializer.SerializeToElement(body);
        var command = System.Text.Json.JsonSerializer.Deserialize<CliProcessCommand>(json.GetRawText(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            ?? new CliProcessCommand();
        var processor = root;
        foreach (var chain in command.ChainCommands)
            processor = processor.Processors!.First(p => p.Command == chain);
        var output = new CliCollectingOutput(1);
        var code = await ((ICliOutputCommandProcessor)processor).HandleOutputAsync(command, output, CancellationToken.None);
        return (code, CliOutputDowngrade.RenderText(output.Blocks));
    }

    private static void Untouched(ConfigTestHost h)
    {
        var connections = h.Service<Qodalis.Server.Connections.QdConnections>();
        Assert.Null(connections.Get("c2"));
        Assert.NotNull(connections.Get("app"));
        Assert.Equal("app.db", (string)connections.Get("app")!.Settings["file"]!);
    }

    [Theory]
    [MemberData(nameof(Writing))]
    public async Task WithoutTheHostSetting_TheAdministratorCommandsAreRefusedThroughTheRoute(string line, string permission)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        var (status, _, body) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(403, status);
        Assert.StartsWith($"sign-in required: {permission}", body.GetProperty("error").GetString());
        Untouched(h);
    }

    [Theory]
    [MemberData(nameof(Writing))]
    public async Task WithoutTheHostSetting_TheProcessorsRefuseByThemselvesToo(string line, string permission)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        var (code, text) = await Direct(h, line);
        Assert.Equal(1, code);
        Assert.Contains($"forbidden: missing permission {permission}", text);
        Untouched(h);
    }

    [Theory]
    [MemberData(nameof(Reading))]
    public async Task WithoutTheHostSetting_TheReadingCommandsRun(string line)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        var (status, _, _) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(200, status);
        Assert.Equal(0, (await Direct(h, line)).ExitCode);
    }

    [Fact]
    public async Task WithTheHostSetting_EverythingRuns()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, true);
        var registry = h.Service<ICliCommandRegistry>();
        var add = await ConfigCommands.PlainAsync(h.Client, registry, "connections add c2 --type sqlite --set file=c2.db");
        Assert.Equal(0, add.ExitCode);
        Assert.NotNull(h.Service<Qodalis.Server.Connections.QdConnections>().Get("c2"));
        var rm = await Direct(h, "connections rm c2");
        Assert.Equal(0, rm.ExitCode);
        Assert.DoesNotContain("forbidden", rm.Text);
        Assert.Null(h.Service<Qodalis.Server.Connections.QdConnections>().Get("c2"));
    }

    [Fact]
    public void TheConnectionsAndDataAdminPermissionsAreSignInRequired()
    {
        Assert.Contains("connections:write", CliCommandPermissions.SignInRequired);
        Assert.Contains("data:admin", CliCommandPermissions.SignInRequired);
        Assert.DoesNotContain("connections:read", CliCommandPermissions.SignInRequired);
    }
}

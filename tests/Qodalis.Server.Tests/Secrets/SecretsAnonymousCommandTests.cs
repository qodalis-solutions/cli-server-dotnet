using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// The <c>secrets</c> sub-commands apply the rule of their routes: a signed-in caller needs the permission; an anonymous one (a server without sign-in) is
/// refused the administrator permissions unless the host allows anonymous administration. Checked through the execute route and, with no route in between,
/// on the processors themselves.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsAnonymousCommandTests
{
    /// <summary>[command line, the permission it needs].</summary>
    public static TheoryData<string, string> Writing => new()
    {
        { "secrets set a --value hunter2hunter2", "secrets:write" },
        { "secrets rm seed", "secrets:write" },
        { "secrets reveal seed --reason because", "secrets:reveal" },
        { "secrets migrate", "secrets:admin" },
        { "secrets rekey", "secrets:admin" },
    };

    public static TheoryData<string> Reading => new() { "secrets list", "secrets status", "secrets" };

    private static async Task<ConfigTestHost> Rig(SecretsTempDir dir, bool allowAnonymousAdmin)
    {
        var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AllowAnonymousAdmin(allowAnonymousAdmin);
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
        });
        await h.Service<QdSecrets>().SetAsync("seed", "seed-value-123");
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

    [Theory]
    [MemberData(nameof(Writing))]
    public async Task WithoutTheHostSetting_TheAdministratorCommandsAreRefusedThroughTheRoute(string line, string permission)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        var (status, _, body) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(403, status);
        Assert.StartsWith($"sign-in required: {permission}", body.GetProperty("error").GetString());
        Assert.Null(h.Service<QdSecrets>().Get("a"));
        Assert.Equal("seed-value-123", h.Service<QdSecrets>().Get("seed"));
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
        Assert.Null(h.Service<QdSecrets>().Get("a"));
        Assert.Equal("seed-value-123", h.Service<QdSecrets>().Get("seed"));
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
        var set = await ConfigCommands.PlainAsync(h.Client, registry, "secrets set a --value hunter2hunter2");
        Assert.Equal(0, set.ExitCode);
        Assert.Equal("hunter2hunter2", h.Service<QdSecrets>().Get("a"));
        Assert.Equal(0, (await Direct(h, "secrets rm a")).ExitCode);
        Assert.Null(h.Service<QdSecrets>().Get("a"));
        Assert.DoesNotContain("forbidden", (await Direct(h, "secrets rekey")).Text);
    }

    [Fact]
    public void TheSecretsPermissionsAreSignInRequired()
    {
        Assert.Contains("secrets:write", CliCommandPermissions.SignInRequired);
        Assert.Contains("secrets:reveal", CliCommandPermissions.SignInRequired);
        Assert.Contains("secrets:admin", CliCommandPermissions.SignInRequired);
        Assert.DoesNotContain("secrets:read", CliCommandPermissions.SignInRequired);
    }
}

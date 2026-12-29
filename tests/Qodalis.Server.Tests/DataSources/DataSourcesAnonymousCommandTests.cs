using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Connections;
using Qodalis.Server.DataSources;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>
/// The <c>data sources</c> commands apply the rule of their routes: an anonymous caller of a server without sign-in is refused <c>data:admin</c> unless the
/// host allows anonymous administration, through the execute route and on the processors themselves (a terminal with no route in between).
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DataSourcesAnonymousCommandTests
{
    public static TheoryData<string> Writing => new()
    {
        "data sources add s1 --connection app --type fake",
        "data sources set s1 --max-rows 5",
        "data sources rm s1",
        "data sources list",
        "data sources types",
    };

    private static async Task<ConfigTestHost> Rig(SecretsTempDir dir, bool allowAnonymousAdmin)
    {
        var calls = new SourceCalls();
        var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AllowAnonymousAdmin(allowAnonymousAdmin);
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            qd.AddDataExplorerSourceType(DataSourcesHost.Fake(calls));
        });
        await h.Service<QdConnections>().CreateAsync(new QdConnectionInput
        {
            Name = "app", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir.Path, "app.db") },
        });
        return h;
    }

    private static async Task<(int ExitCode, string Text)> Direct(ConfigTestHost h, string line)
    {
        var registry = h.Service<ICliCommandRegistry>();
        var json = System.Text.Json.JsonSerializer.SerializeToElement(ConfigCommands.Body(line, registry));
        var command = System.Text.Json.JsonSerializer.Deserialize<CliProcessCommand>(json.GetRawText(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            ?? new CliProcessCommand();
        var processor = registry.FindProcessor(line.Split(' ')[0])!;
        foreach (var chain in command.ChainCommands) processor = processor.Processors!.First(p => p.Command == chain);
        var output = new CliCollectingOutput(1);
        var code = await ((ICliOutputCommandProcessor)processor).HandleOutputAsync(command, output, CancellationToken.None);
        return (code, CliOutputDowngrade.RenderText(output.Blocks));
    }

    [Theory]
    [MemberData(nameof(Writing))]
    public async Task WithoutTheHostSetting_TheAdminCommandsAreRefusedThroughTheRoute(string line)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        // The `data` command is open to data:query holders, so the route lets it in and the sub-command refuses with its own message (exit code 1)
        var (code, text) = await ConfigCommands.PlainAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        Assert.Equal(1, code);
        Assert.Contains("forbidden: missing permission data:admin", text);
        Assert.False(File.Exists(Path.Combine(dir.Path, "data-explorer", "sources.json")));
    }

    [Theory]
    [MemberData(nameof(Writing))]
    public async Task WithoutTheHostSetting_TheProcessorsRefuseByThemselvesToo(string line)
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        var (code, text) = await Direct(h, line);
        Assert.Equal(1, code);
        Assert.Contains("forbidden: missing permission data:admin", text);
        Assert.False(File.Exists(Path.Combine(dir.Path, "data-explorer", "sources.json")));
    }

    [Fact]
    public async Task WithoutTheHostSetting_TheBareListRuns()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, false);
        Assert.Equal(200, (await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), "data sources")).Status);
        Assert.Equal(0, (await Direct(h, "data sources")).ExitCode);
    }

    [Fact]
    public async Task WithTheHostSetting_EverythingRuns()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Rig(dir, true);
        var registry = h.Service<ICliCommandRegistry>();
        foreach (var line in new[] { "data sources types", "data sources list", "data sources add s1 --connection app --type fake" })
            Assert.DoesNotContain("forbidden", (await ConfigCommands.PlainAsync(h.Client, registry, line)).Text);
        var rm = await Direct(h, "data sources rm s1");
        Assert.DoesNotContain("forbidden", rm.Text);
        Assert.Equal(0, rm.ExitCode);
    }
}

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Logs;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The admin command on output v2, as the Node server's reference (<c>docs/output-v2-commands.md</c>): <c>admin plugins
/// show</c>, the confirm of <c>admin plugins disable</c> (declined, <c>--yes</c>, not interactive), <c>--json</c> of enable
/// and disable, the typed tables of list, clients and logs, and exit code 1 for errors.
/// </summary>
public sealed class AdminTerminalParityTests : IAsyncLifetime
{
    private ConfigTestHost _h = null!;

    public async Task InitializeAsync()
    {
        var logs = new LogRingBuffer();
        logs.Add(new LogEntry { Timestamp = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc), Level = "WARN", Source = "", Message = "slow" });
        _h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AddModule(new WeatherTestModule());
            qd.Services.AddSingleton<ILogStore>(logs);
        }, admin: true);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private ICliCommandRegistry Registry => _h.Service<ICliCommandRegistry>();

    private Task<(int ExitCode, string Text)> Plain(string line) => ConfigCommands.PlainAsync(_h.Client, Registry, line);

    private Task<OutputCommands.Result> Stream(string line, Func<JsonElement, object?>? answer = null) =>
        OutputCommands.StreamAsync(_h.Client, Registry, line, answer);

    [Fact]
    public async Task PluginsShow_AModuleWithoutAPluginEntry()
    {
        var (exit, text) = await Plain("admin plugins show weather");
        Assert.Equal(0, exit);
        Assert.Equal(
        [
            "weather 2.0.0",
            "Source: code",
            "Module: enabled",
            "Commands: forecast",
            "Author: <author>",
            "Description: Weather",
            "Settings: none",
            "Required by: none",
            "Disable: admin plugins disable weather",
        ], System.Text.RegularExpressions.Regex.Replace(text, "(?m)^Author: .+$", "Author: <author>").Split('\n'));
        Assert.Equal(await Plain("admin plugins show weather"), await Plain("admin plugins get WEATHER"));

        var v2 = await Stream("admin plugins show weather");
        var heading = Assert.IsType<HeadingOutput>(v2.Blocks[0]);
        Assert.Equal(("weather 2.0.0", "plug"), (heading.Text, heading.Icon));
        var actions = Assert.IsType<ActionsOutput>(v2.Blocks[^1]);
        Assert.Equal(("Disable", "admin plugins disable weather", "warning"), (actions.Items[0].Label, actions.Items[0].Command, actions.Items[0].Tone));

        var json = JsonDocument.Parse((await Plain("admin plugins show weather --json")).Text).RootElement;
        Assert.Equal("weather", json.GetProperty("module").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("plugin").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("installed").ValueKind);
    }

    [Fact]
    public async Task PluginsShow_TheAdminModuleHasNoDisableAction_UnknownAndMissingIdsAreErrors()
    {
        Assert.DoesNotContain("Disable:", (await Plain("admin plugins show admin")).Text);
        Assert.Equal((1, "Error: unknown plugin: nope (admin plugins lists the command modules, admin plugins installed the plugins from the plugin store)"),
            await Plain("admin plugins show nope"));
        Assert.Equal((1, "Error: name one plugin: admin plugins show <id>"), await Plain("admin plugins show a b"));
    }

    [Fact]
    public async Task PluginsList_EachRowOpensShow()
    {
        var table = Assert.IsType<TableOutput>((await Stream("admin plugins list")).Blocks.Single());
        Assert.Equal(["id", "name", "version", "status", "commands"], table.Columns!.Select(c => c.Key));
        var weather = Array.FindIndex(table.Rows, r => r[0]?.ToString() == "weather");
        Assert.Equal("admin plugins show weather", table.RowCommands![weather]);
    }

    [Fact]
    public async Task PluginsDisable_Asks_DeclinedChangesNothing()
    {
        var declined = await Stream("admin plugins disable weather", _ => false);
        var prompt = Assert.Single(declined.Prompts);
        Assert.Equal(("confirm", "Disable weather? Its 1 command is refused until it is enabled again."),
            (prompt.GetProperty("kind").GetString(), prompt.GetProperty("message").GetString()));
        Assert.False(prompt.TryGetProperty("default", out _));
        Assert.Equal((0, "Not disabled."), (declined.ExitCode, declined.Text));
        Assert.True(_h.Service<ModuleRegistry>().IsEnabled("weather"));

        var accepted = await Stream("admin plugins disable weather", _ => true);
        Assert.Equal((0, "Disabled weather (1 command)."), (accepted.ExitCode, accepted.Text));
        Assert.Equal("success", Assert.IsType<TextOutput>(accepted.Blocks.Single()).Style);
        // already disabled: not asked
        var again = await Stream("admin plugins disable weather", _ => throw new InvalidOperationException("asked"));
        Assert.Equal(("weather is already disabled.", "info"), (again.Text, Assert.IsType<TextOutput>(again.Blocks.Single()).Style));
    }

    [Fact]
    public async Task PluginsDisable_YesAnswers_NotInteractiveWithoutItIsAnError()
    {
        Assert.Equal((1, "This command needs an answer (Disable weather? Its 1 command is refused until it is enabled again.). Run it in an interactive terminal, or pass --yes"),
            await Plain("admin plugins disable weather"));
        Assert.True(_h.Service<ModuleRegistry>().IsEnabled("weather"));
        var yes = await Stream("admin plugins disable weather --yes", _ => throw new InvalidOperationException("asked"));
        Assert.Equal((0, "Disabled weather (1 command)."), (yes.ExitCode, yes.Text));
        Assert.Equal((0, "Enabled weather (1 command)."), await Plain("admin plugins enable weather"));
        Assert.Equal((0, "Disabled weather (1 command)."), await Plain("admin plugins disable weather -y"));
    }

    [Fact]
    public async Task PluginsEnableDisable_Json_TheModuleWithChanged()
    {
        var disabled = JsonDocument.Parse((await Plain("admin plugins disable weather --yes --json")).Text).RootElement;
        Assert.Equal(("weather", false, true), (disabled.GetProperty("id").GetString(), disabled.GetProperty("enabled").GetBoolean(), disabled.GetProperty("changed").GetBoolean()));
        var enabled = JsonDocument.Parse((await Plain("admin plugins enable weather --json")).Text).RootElement;
        Assert.Equal((true, true), (enabled.GetProperty("enabled").GetBoolean(), enabled.GetProperty("changed").GetBoolean()));
        var again = JsonDocument.Parse((await Plain("admin plugins enable weather --json")).Text).RootElement;
        Assert.False(again.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task PluginsEnableDisable_ErrorsExit1()
    {
        Assert.Equal((1, "Error: unknown module: nope (admin plugins lists them)"), await Plain("admin plugins enable nope"));
        Assert.Equal((1, "Error: the admin module cannot be disabled from the terminal: it would disable this command"), await Plain("admin plugins disable admin --yes"));
    }

    [Fact]
    public async Task Logs_ATypedTable_ErrorsExit1()
    {
        var v2 = await Stream("admin logs");
        var table = Assert.IsType<TableOutput>(v2.Blocks.Single());
        Assert.Equal(["time datetime", "level status", "source text", "message text"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("warning", table.Columns![1].Tones!["WARN"]);
        Assert.Equal((0, "Time | Level | Source | Message\n2026-11-25T10:00:00.000Z | WARN | - | slow"), await Plain("admin logs"));
        Assert.Equal((1, "Error: --limit must be a whole number from 1 to 1000"), await Plain("admin logs -n 0"));
    }

    [Fact]
    public async Task Clients_None_IsInfo()
    {
        var v2 = await Stream("admin clients");
        Assert.Equal(("No WebSocket clients connected.", "info"), (v2.Text, Assert.IsType<TextOutput>(v2.Blocks.Single()).Style));
    }
}

using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Flows.FlowsPluginEntry), Id = "flows", Order = 60)]

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// The flows plugin from the Console (or <c>cli.AddPlugin&lt;FlowsPluginEntry&gt;()</c>): automations of one trigger and steps that run commands, call
/// HTTP APIs, publish events, notify, wait and branch, written in the Console's builder, and run durably. Kept in memory (with a notice in "Needs
/// attention") unless <c>Qodalis.Cli.Plugin.Flows.EfCore</c> (<c>flows-efcore</c>) sets a database store. The jobs plugin runs the schedule
/// triggers and the daily prune; other plugins share step types as <see cref="Qodalis.Cli.Abstractions.Flows.IFlowStepProvider"/>s.
/// </summary>
public sealed class FlowsPluginEntry : ICliPluginEntry
{
    public IReadOnlyList<string>? Provides => ["flows"];

    /// <summary>After the jobs and messaging plugins whose scheduler and steps it uses (its database is the flows-efcore entry).</summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["jobs"] = "*", ["messaging"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults). They apply without a restart.</summary>
    public static IReadOnlyList<CliConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "httpAllowedHosts", Label = "HTTP allowed hosts", Description = "Host names the HTTP step may call (entries may start with *.); empty: any public host",
            Type = CliConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new CliConfigValidation { Max = 100 },
        },
        new()
        {
            Key = "maxRunSeconds", Label = "Max run seconds", Description = "A run older than this ends timed_out", Type = CliConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxRunSeconds, Validation = new CliConfigValidation { Min = 1, Max = 31536000 },
        },
        new()
        {
            Key = "runRetentionDays", Label = "Run retention days", Description = "Finished runs older than this are deleted once a day", Type = CliConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultRunRetentionDays, Validation = new CliConfigValidation { Min = 1, Max = 3650 },
        },
        new()
        {
            Key = "workerIntervalMs", Label = "Worker interval (ms)", Description = "How often a server instance looks for runs to advance", Type = CliConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultWorkerIntervalMs, Validation = new CliConfigValidation { Min = 200, Max = 60000 },
        },
        new()
        {
            Key = "maxParallelRuns", Label = "Parallel runs", Description = "Runs one server instance advances at a time", Type = CliConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxParallelRuns, Validation = new CliConfigValidation { Min = 1, Max = 100 },
        },
    ];

    public void Register(CliPluginContext context)
    {
        var settings = context.BootSettings(new CliPluginSettingsOptions { Title = "Flows", Description = "Automations: triggers, commands, HTTP calls, events and notifications", Settings = [.. Settings] });
        context.Builder.AddFlows(f => f.SetSettings(() => new FlowsRuntimeSettings
        {
            MaxRunSeconds = (int)settings.Number("maxRunSeconds", FlowsServiceSettings.DefaultMaxRunSeconds),
            RunRetentionDays = (int)settings.Number("runRetentionDays", FlowsServiceSettings.DefaultRunRetentionDays),
            WorkerIntervalMs = (int)settings.Number("workerIntervalMs", FlowsServiceSettings.DefaultWorkerIntervalMs),
            MaxParallelRuns = (int)settings.Number("maxParallelRuns", FlowsServiceSettings.DefaultMaxParallelRuns),
            HttpAllowedHosts = [.. settings.List("httpAllowedHosts")],
        }));
    }
}

/// <summary>The Console's Flows page (<c>@qodalis/console-module-flows</c>, not published yet: the package carries no build and the page is left out until it does).</summary>
public static class FlowsConsolePage
{
    public static readonly CliConsoleModule Module = new()
    {
        Id = "flows",
        Title = "Flows",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Flujos", ["fr"] = "Flux", ["de"] = "Abläufe", ["pt"] = "Fluxos", ["it"] = "Flussi",
            ["ja"] = "フロー", ["ko"] = "플로우", ["zh"] = "流程", ["ru"] = "Потоки", ["ro"] = "Fluxuri",
        },
        Icon = "🔀",
        Group = "operations",
        Order = 20,
        Permission = FlowsPermissions.Read,
        Widgets = ["overview", "palette"],
        Search = "/?q=",
    };
}

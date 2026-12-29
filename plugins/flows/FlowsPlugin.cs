using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Flows.FlowsPluginEntry), Id = "flows", Order = 60)]

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The flows plugin from the Console (or <c>qd.AddPlugin&lt;FlowsPluginEntry&gt;()</c>): automations of one trigger and steps that run commands, call
/// HTTP APIs, publish events, notify, wait and branch, written in the Console's builder, and run durably. Kept in memory (with a notice in "Needs
/// attention") unless <c>Qodalis.Server.Plugin.Flows.EfCore</c> (<c>flows-efcore</c>) sets a database store. The jobs plugin runs the schedule
/// triggers and the daily prune; other plugins share step types as <see cref="Qodalis.Server.Abstractions.Flows.IFlowStepProvider"/>s.
/// </summary>
public sealed class FlowsPluginEntry : IQdPluginEntry
{
    public IReadOnlyList<string>? Provides => ["flows"];

    /// <summary>After the jobs and messaging plugins whose scheduler and steps it uses (its database is the flows-efcore entry).</summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["jobs"] = "*", ["messaging"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults). They apply without a restart.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => SettingsWith(null);

    /// <summary>The settings; a change of a definition setting calls <paramref name="definitionsChanged"/> (the definition sources are rebuilt).</summary>
    internal static IReadOnlyList<QdConfigSettingDefinition> SettingsWith(Action? definitionsChanged) =>
    [
        new()
        {
            Key = "definitionFiles", Group = "Definitions", Placeholder = "flows/*.flow.yaml", Label = "Definition files", Description = "Paths or globs (*, **) of *.flow.yaml, *.flow.yml and *.flow.json files, relative to the server data directory; flows are reloaded when the files change",
            Type = QdConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new QdConfigValidation { Max = 100 }, Apply = _ => definitionsChanged?.Invoke(),
        },
        new()
        {
            Key = "definitionDirectory", Group = "Definitions", Placeholder = "flows", Label = "Definition directory", Description = "A directory whose *.flow.yaml files are flows (relative to the server data directory); empty: none",
            Type = QdConfigEntryTypes.String, Default = "", Validation = new QdConfigValidation { Max = 500 }, Apply = _ => definitionsChanged?.Invoke(),
        },
        new()
        {
            Key = "definitionMode", Group = "Definitions", VisibleWhen = new QdConfigVisibleWhen { Key = "definitionFiles", AnyOf = [new() { Key = "definitionFiles", NotEmpty = true }, new() { Key = "definitionDirectory", NotEmpty = true }] }, Label = "Definition mode", Description = "code: the flows of these files are read-only and follow the file; seed: new flows are imported once as editable flows",
            Type = QdConfigEntryTypes.Enum, Default = "code", Validation = new QdConfigValidation { Options = ["code", "seed"] }, Apply = _ => definitionsChanged?.Invoke(),
        },
        new()
        {
            Key = "httpAllowedHosts", Group = "Limits", Placeholder = "*.example.com", Label = "HTTP allowed hosts", Description = "Host names the HTTP step may call (entries may start with *.); empty: any public host",
            Type = QdConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new QdConfigValidation { Max = 100 },
        },
        new()
        {
            Key = "cacheNamespaces", Group = "Limits", Choices = new QdConfigChoicesDeclaration { Provider = "cache-namespaces", AllowCustom = true }, Placeholder = "billing.rates", Label = "Cache namespaces flows may clear", Description = "Cache namespaces besides flows.steps that the cache.invalidate step may name; empty: only flows.steps",
            Type = QdConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new QdConfigValidation { Max = 100 },
        },
        new()
        {
            Key = "maxRunSeconds", Group = "Limits", Unit = "seconds", Label = "Max run seconds", Description = "A run that was active (since it started or was last resumed after a wait or a task) for longer than this ends timed_out", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxRunSeconds, Validation = new QdConfigValidation { Min = 1, Max = 31536000 },
        },
        new()
        {
            Key = "maxRunDays", Group = "Limits", Unit = "days", Label = "Max run days", Description = "A run older than this, waits included, ends timed_out; a task due time or wait longer than this is an issue when a flow is published", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxRunDays, Validation = new QdConfigValidation { Min = 1, Max = 365 },
        },
        new()
        {
            Key = "maxRunSteps", Group = "Limits", Unit = "steps", Label = "Max run steps", Description = "The steps one run may enter (each pass of a loop counts); a run over it fails with step_limit", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxRunSteps, Validation = new QdConfigValidation { Min = 10, Max = 100000 },
        },
        new()
        {
            Key = "runRetentionDays", Group = "Limits", Unit = "days", Label = "Run retention days", Description = "Finished runs older than this are deleted once a day", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultRunRetentionDays, Validation = new QdConfigValidation { Min = 1, Max = 3650 },
        },
        new()
        {
            Key = "workerIntervalMs", Group = "Limits", Unit = "ms", Label = "Worker interval (ms)", Description = "How often a server instance looks for runs to advance", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultWorkerIntervalMs, Validation = new QdConfigValidation { Min = 200, Max = 60000 },
        },
        new()
        {
            Key = "maxParallelRuns", Group = "Limits", Unit = "runs", Label = "Parallel runs", Description = "Runs one server instance advances at a time", Type = QdConfigEntryTypes.Number,
            Default = FlowsServiceSettings.DefaultMaxParallelRuns, Validation = new QdConfigValidation { Min = 1, Max = 100 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        // A change of a definition setting rebuilds the sources made from the settings (the link is set once the plugin is built)
        FlowDefinitionSettings? definitions = null;
        var settings = context.BootSettings(new QdPluginSettingsOptions { Title = "Flows", Description = "Automations: triggers, commands, HTTP calls, events and notifications", Settings = [.. SettingsWith(() => definitions?.Changed())] });
        // The sources the settings describe: paths are relative to the server's data directory, and a bad file never stops the server (FailOnError false)
        definitions = new FlowDefinitionSettings(() =>
        {
            var files = settings.List("definitionFiles").ToList();
            var directory = settings.Text("definitionDirectory");
            var mode = settings.Text("definitionMode") == "seed" ? Qodalis.Server.Definitions.DefinitionMode.Seed : Qodalis.Server.Definitions.DefinitionMode.Code;
            var sources = new List<Qodalis.Server.Definitions.IDefinitionSource<Qodalis.Server.Abstractions.Flows.FlowSourceItem>>();
            if (files.Count > 0)
                sources.Add(FlowDefinitionSources.FromFiles(files, new FlowFilesOptions { Id = "settings.files", Title = "definition files", Mode = mode, FailOnError = false, BaseDir = context.ServerDataDir }));
            if (!string.IsNullOrWhiteSpace(directory))
                sources.Add(FlowDefinitionSources.FromDirectory(Path.GetFullPath(directory.Trim(), context.ServerDataDir),
                    new FlowFilesOptions { Id = "settings.directory", Title = "definition directory", Mode = mode, FailOnError = false, BaseDir = context.ServerDataDir }));
            return (System.Text.Json.JsonSerializer.Serialize(new object[] { files, directory, mode.ToString() }), sources);
        });
        context.Builder.AddFlows(f => f.SetStateDir(context.DataDir).SetSettingsSources(definitions).SetSettings(() => new FlowsRuntimeSettings
        {
            MaxRunSeconds = (int)settings.Number("maxRunSeconds", FlowsServiceSettings.DefaultMaxRunSeconds),
            MaxRunDays = (int)settings.Number("maxRunDays", FlowsServiceSettings.DefaultMaxRunDays),
            MaxRunSteps = (int)settings.Number("maxRunSteps", FlowsServiceSettings.DefaultMaxRunSteps),
            RunRetentionDays = (int)settings.Number("runRetentionDays", FlowsServiceSettings.DefaultRunRetentionDays),
            WorkerIntervalMs = (int)settings.Number("workerIntervalMs", FlowsServiceSettings.DefaultWorkerIntervalMs),
            MaxParallelRuns = (int)settings.Number("maxParallelRuns", FlowsServiceSettings.DefaultMaxParallelRuns),
            HttpAllowedHosts = [.. settings.List("httpAllowedHosts")],
            CacheNamespaces = [.. settings.List("cacheNamespaces")],
        }));
    }
}

/// <summary>The Console's Flows page (<c>@qodalis/console-module-flows</c>, embedded in the package at build).</summary>
public static class FlowsConsolePage
{
    public static readonly QdConsoleModule Module = new()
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

using Qodalis.Cli.Abstractions.Actions;
using Qodalis.Cli.Abstractions.Audit;
using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Definitions;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// The options of the flows plugin in code (<c>cli.AddFlows(f =&gt; ...)</c>), the twin of the Node <c>CliFlowsBuilder</c>: the runtime numbers, the store, the
/// steps and secrets of the host and a few switches. What Node's builder takes through callbacks (the command executor, notifications, the event
/// catalog, the secret service, the plugins' steps, the jobs scheduler, the logger) the container gives here.
/// </summary>
public sealed class CliFlowsBuilder
{
    internal FlowsServiceSettings Settings { get; } = new();
    internal List<(FlowStepType Step, string Plugin)> HostSteps { get; } = [];
    internal IFlowsStore? Store { get; private set; }
    internal Type? StoreType { get; private set; }
    internal Func<AuditEntry, CancellationToken, Task>? Audit { get; private set; }
    internal TimeProvider? Time { get; private set; }
    internal bool ConsolePage { get; private set; } = true;
    internal bool BackgroundWork { get; private set; } = true;
    internal List<FlowSourceItem> CodeFlows { get; } = [];
    internal List<JsonNode> CodeActions { get; } = [];
    internal TimeSpan? ActionRefresh { get; private set; }
    internal Func<IFlowTaskDirectory?>? TaskDirectory { get; private set; }
    internal TimeSpan? TaskSweep { get; private set; }

    /// <summary>The sources made in code: each takes the content root (where relative paths resolve from).</summary>
    internal List<Func<string, IDefinitionSource<FlowSourceItem>>> DefinitionSources { get; } = [];

    internal FlowDefinitionSettings? SettingsSources { get; private set; }
    internal string? StateDir { get; private set; }
    internal TimeSpan? SourceDebounce { get; private set; }

    /// <summary>The longest a run may be active (waits do not count) before it ends <c>timed_out</c> (default 86400).</summary>
    public int? MaxRunSeconds { get => Settings.MaxRunSeconds; set => Settings.MaxRunSeconds = value; }

    /// <summary>The whole life of a run, waits included, before it ends <c>timed_out</c> (default 30, at most 365).</summary>
    public int? MaxRunDays { get => Settings.MaxRunDays; set => Settings.MaxRunDays = value; }

    /// <summary>The steps one run may enter, each pass of a loop counting (default 10000, at most 100000).</summary>
    public int? MaxRunSteps { get => Settings.MaxRunSteps; set => Settings.MaxRunSteps = value; }

    /// <summary>Finished runs older than this many days are deleted once a day (default 30).</summary>
    public int? RunRetentionDays { get => Settings.RunRetentionDays; set => Settings.RunRetentionDays = value; }

    /// <summary>How often a server instance looks for runs to advance (default 2000).</summary>
    public int? WorkerIntervalMs { get => Settings.WorkerIntervalMs; set => Settings.WorkerIntervalMs = value; }

    /// <summary>How many runs an instance advances at once (default 10).</summary>
    public int? MaxParallelRuns { get => Settings.MaxParallelRuns; set => Settings.MaxParallelRuns = value; }

    /// <summary>The hosts <c>action.http</c> may call (empty: any public host; entries may start with <c>*.</c>), read at every call.</summary>
    public Func<IReadOnlyList<string>>? HttpAllowedHosts { get => Settings.HttpAllowedHosts; set => Settings.HttpAllowedHosts = value; }

    /// <summary>Keeps flows and runs in memory (the default; lost on a restart), also after another store was set.</summary>
    public CliFlowsBuilder UseMemory()
    {
        Store = null;
        StoreType = typeof(InMemoryFlowsStore);
        return this;
    }

    /// <summary>Uses this store (<c>AddFlowsEfCore</c> of <c>Qodalis.Cli.Plugin.Flows.EfCore</c> sets a database one).</summary>
    public CliFlowsBuilder UseStore(IFlowsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        StoreType = null;
        return this;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the store.</summary>
    public CliFlowsBuilder UseStore<T>() where T : class, IFlowsStore
    {
        Store = null;
        StoreType = typeof(T);
        return this;
    }

    /// <summary>The runtime numbers and allowed hosts read when they are used (the plugin entry passes the live settings).</summary>
    public CliFlowsBuilder SetSettings(Func<FlowsRuntimeSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings.Live = settings;
        Settings.HttpAllowedHosts = () => settings().HttpAllowedHosts;
        return this;
    }

    /// <summary>A step type of the host's own (<c>demo.roll_dice</c>): any prefix except <c>trigger.</c>, <c>control.</c> and <c>action.</c>.</summary>
    public CliFlowsBuilder AddStep(FlowStepType step, string plugin = "host")
    {
        ArgumentNullException.ThrowIfNull(step);
        if (FlowPluginSteps.StepNameProblem(step.Type) is { } problem) throw new ArgumentException(problem, nameof(step));
        HostSteps.Add((step, plugin));
        return this;
    }

    /// <summary>
    /// A custom action written in code (contract section 7a): the step type <c>custom.&lt;name&gt;</c>, <c>{ name, title?, inputs?, run, output? }</c>; read-only in the Console
    /// (origin <c>code</c>). A wrong definition throws here.
    /// </summary>
    public CliFlowsBuilder AddAction(JsonNode definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = FlowActionModel.Validate(definition);
        if (issues.Count > 0)
            throw new ArgumentException($"flows: the action {(definition is JsonObject o && o["name"] != null ? Qodalis.Cli.Expressions.FlowExpression.ToText(o["name"]) : "?")} is not valid: {(issues[0].Field is { Length: > 0 } f ? $"{f}: " : "")}{issues[0].Message}", nameof(definition));
        CodeActions.Add(definition.DeepClone());
        return this;
    }

    /// <summary>How often the custom actions are looked at for another instance's change (30 s by default; tests). <see cref="TimeSpan.Zero"/> turns the timer off.</summary>
    public CliFlowsBuilder SetActionRefresh(TimeSpan every)
    {
        ActionRefresh = every;
        return this;
    }

    /// <summary>The groups and the people of the accounts, for tasks addressed to users and groups (default: the users plugin's, from the container).</summary>
    public CliFlowsBuilder SetTaskDirectory(Func<IFlowTaskDirectory?> directory)
    {
        TaskDirectory = directory ?? throw new ArgumentNullException(nameof(directory));
        return this;
    }

    /// <summary>How often tasks are swept for expiry and reminders (30 s by default; <see cref="TimeSpan.Zero"/> turns the timer off; tests).</summary>
    public CliFlowsBuilder SetTaskSweep(TimeSpan every)
    {
        TaskSweep = every;
        return this;
    }

    /// <summary><c>secrets.&lt;NAME&gt;</c> for the flows from a map (then the environment, then the <see cref="IFlowSecretService"/> of a plugin).</summary>
    public CliFlowsBuilder SetSecrets(IReadOnlyDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        Settings.HostSecrets = name => secrets.TryGetValue(name, out var value) ? value : null;
        return this;
    }

    /// <summary><c>secrets.&lt;NAME&gt;</c> for the flows from a function (null: not there), asked first.</summary>
    public CliFlowsBuilder SetSecrets(Func<string, string?> secrets)
    {
        Settings.HostSecrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        return this;
    }

    /// <summary>Writes the audit entries here instead of to the audit plugin's store.</summary>
    public CliFlowsBuilder SetAudit(Func<AuditEntry, CancellationToken, Task> audit)
    {
        Audit = audit ?? throw new ArgumentNullException(nameof(audit));
        return this;
    }

    /// <summary>The clock of the service, the engine, the worker and the triggers (tests move one).</summary>
    public CliFlowsBuilder SetTimeProvider(TimeProvider time)
    {
        Time = time ?? throw new ArgumentNullException(nameof(time));
        return this;
    }

    /// <summary>What <c>action.http</c> sends through (default: the SSRF-guarded client; tests reach a local server with a handler).</summary>
    public CliFlowsBuilder SetHttpAction(HttpActionDeps deps)
    {
        Settings.HttpAction = deps ?? throw new ArgumentNullException(nameof(deps));
        return this;
    }

    /// <summary>Whether the Console's Flows page is added when the package carries its build (default true); false leaves it out.</summary>
    public CliFlowsBuilder SetConsolePage(bool enabled)
    {
        ConsolePage = enabled;
        return this;
    }

    /// <summary>False: no worker, triggers or daily prune start (tests and tooling); the service and the API work.</summary>
    public CliFlowsBuilder Background(bool enabled)
    {
        BackgroundWork = enabled;
        return this;
    }

    // ---------------------------------------------------------------- definition sources

    /// <summary>A flow written in code (the <c>code</c> source): YAML text, one or several documents separated by <c>---</c>. It cannot be edited in the Console.</summary>
    public CliFlowsBuilder AddFlow(string yaml)
    {
        ArgumentException.ThrowIfNullOrEmpty(yaml);
        CodeFlows.Add(FlowSourceItem.FromText(yaml, $"code[{CodeFlows.Count}]"));
        return this;
    }

    /// <summary>A flow written in code as an object in the document form (<c>{ name, trigger, steps }</c>).</summary>
    public CliFlowsBuilder AddFlow(JsonNode definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        CodeFlows.Add(FlowSourceItem.FromDefinition(definition, $"code[{CodeFlows.Count}]"));
        return this;
    }

    /// <summary>Flow files by path or glob (<c>*</c>, <c>**</c>); relative paths resolve from <see cref="FlowFilesOptions.BaseDir"/> (default: the content root). Watched.</summary>
    public CliFlowsBuilder AddDefinitionFiles(IEnumerable<string> patterns, FlowFilesOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var list = patterns.ToList();
        return AddSource(root => FlowDefinitionSources.FromFiles(list, Rooted(options, root)));
    }

    /// <summary>One flow file (or glob).</summary>
    public CliFlowsBuilder AddDefinitionFile(string path, FlowFilesOptions? options = null) => AddDefinitionFiles([path], options);

    /// <summary>Every flow file of a directory (its sub-directories with <see cref="FlowFilesOptions.Recursive"/>). Watched.</summary>
    public CliFlowsBuilder AddDefinitionDirectory(string directory, FlowFilesOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        return AddSource(root => FlowDefinitionSources.FromDirectory(directory, Rooted(options, root)));
    }

    /// <summary>The <c>flows/</c> folder of a package directory (the directory itself when it has none); the id is <c>embedded.&lt;name&gt;</c>.</summary>
    public CliFlowsBuilder AddPackageFlows(string directory, FlowFilesOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        return AddSource(root => FlowDefinitionSources.FromPackageDirectory(Path.GetFullPath(directory, root), Rooted(options, root)));
    }

    /// <summary>The flows an assembly carries as embedded resources (names ending <c>.flow.yaml</c>, <c>.flow.yml</c> or <c>.flow.json</c>, optionally starting with <paramref name="prefix"/>).</summary>
    public CliFlowsBuilder AddEmbeddedFlows(Assembly assembly, string? prefix = null, FlowFilesOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return AddSource(root => FlowDefinitionSources.FromEmbedded(assembly, prefix, Rooted(options, root)));
    }

    /// <summary>Your own source: an id (not <c>code</c> or <c>ui</c>), a mode, <c>LoadAsync</c> returning items and an optional <c>Watch</c>.</summary>
    public CliFlowsBuilder AddDefinitionSource(IDefinitionSource<FlowSourceItem> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Id is FlowSources.CodeSource or "ui") throw new ArgumentException($"the definition source id \"{source.Id}\" is reserved", nameof(source));
        return AddSource(_ => source);
    }

    /// <summary>Where the plugin keeps its state (the names of seeded flows, <c>seeded.json</c>, with a database store).</summary>
    public CliFlowsBuilder SetStateDir(string directory)
    {
        StateDir = directory;
        return this;
    }

    /// <summary>The sources the plugin settings describe (files, directory), rebuilt when <see cref="FlowDefinitionSettings.Changed"/> is called.</summary>
    public CliFlowsBuilder SetSettingsSources(FlowDefinitionSettings settings)
    {
        SettingsSources = settings ?? throw new ArgumentNullException(nameof(settings));
        return this;
    }

    /// <summary>The wait before a burst of file changes is loaded (default 500 ms; tests use a shorter one).</summary>
    public CliFlowsBuilder SetSourceDebounce(TimeSpan debounce)
    {
        SourceDebounce = debounce;
        return this;
    }

    private CliFlowsBuilder AddSource(Func<string, IDefinitionSource<FlowSourceItem>> create)
    {
        DefinitionSources.Add(create);
        return this;
    }

    private static FlowFilesOptions Rooted(FlowFilesOptions? options, string contentRoot)
    {
        options ??= new();
        return options.BaseDir == null ? options with { BaseDir = contentRoot } : options with { BaseDir = Path.GetFullPath(options.BaseDir, contentRoot) };
    }
}

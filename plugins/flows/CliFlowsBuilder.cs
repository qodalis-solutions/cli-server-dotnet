using Qodalis.Cli.Abstractions.Actions;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Flows;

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

    /// <summary>The longest a run may take before it ends <c>timed_out</c> (default 86400).</summary>
    public int? MaxRunSeconds { get => Settings.MaxRunSeconds; set => Settings.MaxRunSeconds = value; }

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
}

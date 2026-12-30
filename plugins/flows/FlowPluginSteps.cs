using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The step types other plugins share as <see cref="IFlowStepProvider"/>s: collected when flows starts and again on <c>server:plugins-changed</c>. A plugin that is
/// gone keeps its types, listed with <c>Available = false</c> ("the plugin &lt;id&gt; is not installed"), so flows that use them still read and a run in flight fails
/// the step with <c>step_unavailable</c>.
/// </summary>
public sealed class FlowPluginSteps(FlowStepRegistry registry, Func<IEnumerable<(string Plugin, IReadOnlyList<FlowStepType> Steps)>> source, ILogger? logger = null)
{
    /// <summary>The prefixes the flows plugin owns.</summary>
    public static readonly IReadOnlyList<string> ReservedPrefixes = ["trigger", "control", "action", "cache"];

    private static readonly Regex PluginId = new(@"^[a-z][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant);
    private static readonly Regex StepName = new(@"^[a-z][a-zA-Z0-9_]{0,39}\z", RegexOptions.CultureInvariant);

    /// <summary>The name of a plugin's step: one to three segments joined by dots (<c>publish</c>, <c>page.unpublish</c>, <c>data.add</c>), each as <see cref="StepName"/>. A trigger type keeps the single segment.</summary>
    private static readonly Regex PluginStepName = new(@"^[a-z][a-zA-Z0-9_]{0,39}(\.[a-z][a-zA-Z0-9_]{0,39}){0,2}\z", RegexOptions.CultureInvariant);

    private readonly Dictionary<string, Dictionary<string, FlowStepType>> _contributed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>The built-in trigger types: a plugin's trigger type may not take their names.</summary>
    private static readonly HashSet<string> BuiltInTriggers = new(["trigger.manual", "trigger.event", "trigger.schedule", "trigger.webhook"], StringComparer.Ordinal);

    /// <summary>
    /// The problem of a step type name given by the plugin <paramref name="pluginId"/> (<c>&lt;pluginId&gt;.&lt;name&gt;</c>), or null. With <paramref name="step"/>, a trigger type of a plugin
    /// (group <c>trigger</c> with an <see cref="FlowStepType.EventTrigger"/>) may be named <c>trigger.&lt;name&gt;</c>, the one use of the reserved prefix <c>trigger</c> by a plugin.
    /// </summary>
    public static string? StepNameProblem(string type, string? pluginId = null, FlowStepType? step = null)
    {
        var dot = type.IndexOf('.');
        if (dot <= 0) return $"the step type {type} must be <prefix>.<name>";
        var prefix = type[..dot];
        var name = type[(dot + 1)..];
        if (prefix == "trigger" && step is { Group: "trigger", EventTrigger: not null })
        {
            if (BuiltInTriggers.Contains(type)) return $"the step type {type} is a built-in trigger";
            return StepName.IsMatch(name) ? null : $"the step type {type} has an invalid name (a letter, then letters, digits and _, at most 40)";
        }
        if (ReservedPrefixes.Contains(prefix)) return $"the step type {type} uses the reserved prefix {prefix}.";
        if (!PluginId.IsMatch(prefix)) return $"the step type {type} has an invalid prefix";
        if (!PluginStepName.IsMatch(name)) return $"the step type {type} has an invalid name (up to three parts joined by dots, each a letter, then letters, digits and _, at most 40)";
        if (pluginId != null && prefix != pluginId) return $"the step type {type} must start with {pluginId}.";
        return null;
    }

    /// <summary>Reads every plugin's steps. With <paramref name="strict"/> (the first collection, at start) a wrong name throws, naming the plugin.</summary>
    public void Collect(bool strict = false)
    {
        lock (_lock)
        {
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (plugin, steps) in source())
            {
                present.Add(plugin);
                if (!_contributed.TryGetValue(plugin, out var mine)) _contributed[plugin] = mine = new Dictionary<string, FlowStepType>(StringComparer.Ordinal);
                var now = new HashSet<string>(StringComparer.Ordinal);
                foreach (var step in steps)
                {
                    if (StepNameProblem(step.Type, plugin, step) is { } problem)
                    {
                        if (strict) throw new InvalidOperationException($"flows: the plugin {plugin} shares a wrong step type: {problem}");
                        logger?.LogWarning("flows: the plugin {Plugin} shares a wrong step type ({Problem}); it is left out", plugin, problem);
                        continue;
                    }
                    registry.Register(step, plugin);
                    _retired.Remove(step.Type);
                    mine[step.Type] = step;
                    now.Add(step.Type);
                }
                // A type the plugin shared before and no longer does is gone with it
                foreach (var type in mine.Keys.ToList()) if (!now.Contains(type)) Retire(plugin, type, mine);
            }
            foreach (var (plugin, mine) in _contributed)
                if (!present.Contains(plugin))
                    foreach (var type in mine.Keys.ToList()) Retire(plugin, type, mine, forget: false);
        }
    }

    private void Retire(string plugin, string type, Dictionary<string, FlowStepType> mine, bool forget = true)
    {
        if (!mine.TryGetValue(type, out var step) || _retired.Contains(type)) return;
        _retired.Add(type);
        var reason = $"the plugin {plugin} is not installed";
        registry.Register(step with
        {
            Available = () => false,
            UnavailableReason = () => reason,
            Execute = (_, _) => Task.FromException<FlowStepResult>(new FlowStepException("step_unavailable", reason)),
        }, plugin);
        if (forget) mine.Remove(type);
    }

    /// <summary>The providers of a container as a source: those of one plugin id are one entry.</summary>
    public static Func<IEnumerable<(string Plugin, IReadOnlyList<FlowStepType> Steps)>> FromProviders(Func<IEnumerable<IFlowStepProvider>> providers) => () =>
        providers().GroupBy(p => p.PluginId, StringComparer.Ordinal).Select(g => (g.Key, (IReadOnlyList<FlowStepType>)[.. g.SelectMany(p => p.Steps)])).ToList();
}

/// <summary>Collects the plugin steps when the host starts (a wrong name stops it, naming the plugin) and again on <c>server:plugins-changed</c>.</summary>
internal sealed class FlowPluginStepsStarter(FlowPluginSteps steps, IQdEventBus bus, ILogger? logger = null, Action? collected = null) : IHostedService
{
    private IDisposable? _subscription;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        steps.Collect(strict: true);
        _subscription = bus.ForSource(FlowsEvents.Source)!.Subscribe(PluginsChangedEvent, (_, _) =>
        {
            try
            {
                steps.Collect();
                // A trigger type may have appeared or gone: the flows that use it are indexed again now, not at the next reconcile
                collected?.Invoke();
            }
            catch (Exception ex)
            {
                logger?.LogWarning("flows: collecting the plugin steps failed: {Failure}", QdLogSafe.Failure(ex));
            }
            return Task.CompletedTask;
        }, new QdEventSubscribeOptions { Title = "Collects the steps and definition sources other plugins share", System = true });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        return Task.CompletedTask;
    }

    public const string PluginsChangedEvent = "server:plugins-changed";
}

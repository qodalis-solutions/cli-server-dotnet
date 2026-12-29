using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Tasks;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// The flow behind a step that acts (spec section 19): <see cref="RunId"/> and <see cref="Key"/> (<c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>, the step's idempotency key) become the
/// <c>sourceRef</c> of what the step makes, <see cref="Hops"/> (how deep the run is) and <see cref="CorrelationId"/> travel with the events its writes publish.
/// </summary>
public sealed record TasksCallerFlow(string Id, string Name, string? RunId = null, int? Hops = null, string? CorrelationId = null, string? Key = null);

/// <summary>Who is calling: the signed-in user with their permissions, a flow's step, or the system (a server without sign-in, a plugin), who may do everything.</summary>
public sealed class TasksCaller
{
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public IReadOnlyList<string>? Permissions { get; init; }

    /// <summary>The system caller holds everything; a user holds what their permissions grant.</summary>
    public Func<string, bool> Can { get; init; } = _ => true;

    /// <summary>
    /// Set when the caller is a step of a flow: <see cref="Can"/> and <see cref="Permissions"/> are the flow's granted permissions, and the flow sees a project only as a member of kind
    /// <c>flow</c>.
    /// </summary>
    public TasksCallerFlow? Flow { get; init; }

    public static TasksCaller System { get; } = new() { UserName = "system" };

    /// <summary>The caller of a principal (a request's, a terminal command's, an MCP call's): the user, a flow (a command or a tool that a step runs), or without one the system.</summary>
    public static TasksCaller Of(Qodalis.Server.Security.QdPrincipal? principal, bool ignoreFlow = false)
    {
        if (principal == null) return System;
        var can = (string permission) => Qodalis.Server.Security.QdPermissionMatcher.HasPermission(principal.Permissions, permission);
        // A command or a tool that a step of a flow runs: the flow is the caller (its memberships, "Flow: <name>", one level deeper), not an account
        if (!ignoreFlow && principal.Flow is { } f)
            return new TasksCaller { UserName = $"flow:{f.Name}", Permissions = principal.Permissions, Can = can, Flow = new TasksCallerFlow(f.Id, f.Name, f.RunId, f.Hops, f.CorrelationId) };
        return new TasksCaller { UserId = principal.UserId, UserName = principal.UserName, Permissions = principal.Permissions, Can = can };
    }

    /// <summary>The caller as a My work provider sees them.</summary>
    internal MyWorkUser ForMyWork() => new() { UserId = UserId, UserName = UserName, Permissions = Permissions, Can = Can };
}

/// <summary>The providers of My work. A provider that fails or is slower than the limit is left out of the answer and named in <c>unavailable</c>.</summary>
public sealed class MyWorkRegistry(int timeoutMs, Action<string>? warn = null, Action? changed = null) : ITasksMyWork
{
    private static readonly Regex KindPattern = new(@"\A[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant);
    private readonly object _gate = new();
    private readonly List<IMyWorkProvider> _providers = [];

    /// <summary>Registers a provider; returns what removes it. A source or a kind in use, or a kind of the tasks plugin, throws.</summary>
    public IDisposable Register(IMyWorkProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!KindPattern.IsMatch(provider.Source ?? "")) throw new ArgumentException("a My work provider needs a source (lower-case letters, digits, - and _)");
        if (provider.Kinds == null || provider.Kinds.Count == 0) throw new ArgumentException($"the My work provider {provider.Source} needs kinds");
        lock (_gate)
        {
            if (_providers.Any(p => p.Source == provider.Source)) throw new InvalidOperationException($"the My work source {provider.Source} is registered");
            foreach (var kind in provider.Kinds)
            {
                if (!KindPattern.IsMatch(kind ?? "")) throw new ArgumentException($"{kind} is not a kind of My work");
                if (MyWorkKinds.All.Contains(kind) || _providers.Any(p => p.Kinds.Contains(kind))) throw new InvalidOperationException($"the My work kind {kind} is taken");
            }
            _providers.Add(provider);
        }
        changed?.Invoke();
        return new Removal(() =>
        {
            lock (_gate) _providers.Remove(provider);
            changed?.Invoke();
        });
    }

    /// <summary>The event types the providers named in <see cref="IMyWorkProvider.InvalidateOn"/>.</summary>
    public IReadOnlyList<string> InvalidateOn() => [.. Snapshot().SelectMany(p => p.InvalidateOn)];

    private sealed class Removal(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }

    private List<IMyWorkProvider> Snapshot()
    {
        lock (_gate) return [.. _providers];
    }

    public IReadOnlyList<string> Kinds() => [.. Snapshot().SelectMany(p => p.Kinds)];

    public IReadOnlyList<string> Sources() => [.. Snapshot().Select(p => p.Source)];

    private async Task<T> Within<T>(Task<T> work, string source)
    {
        var timeout = Task.Delay(timeoutMs);
        if (await Task.WhenAny(work, timeout) != work) throw new TimeoutException($"the My work provider {source} took more than {timeoutMs} ms");
        return await work;
    }

    /// <summary>The counts of every provider, each bounded in time (the menu badge): a provider that fails or is slow is named in <c>unavailable</c>.</summary>
    public async Task<(Dictionary<string, int> Totals, List<string> Unavailable)> CountsAsync(TasksCaller user)
    {
        var totals = new Dictionary<string, int>();
        var unavailable = new List<string>();
        var gate = new object();
        await Task.WhenAll(Snapshot().Select(async p =>
        {
            try
            {
                var counts = await Within(Task.Run(() => p.CountAsync(user.ForMyWork())), p.Source);
                lock (gate) foreach (var k in p.Kinds) totals[k] = Math.Max(0, counts.TryGetValue(k, out var n) ? n : 0);
            }
            catch (Exception err)
            {
                lock (gate) unavailable.Add(p.Source);
                warn?.Invoke($"tasks: {err.Message}");
            }
        }));
        unavailable.Sort(StringComparer.Ordinal);
        return (totals, unavailable);
    }

    /// <summary>The items and counts of the providers (all, or the one that owns <paramref name="kind"/>), each bounded in time; the others still answer.</summary>
    public async Task<(List<MyWorkItem> Items, Dictionary<string, int> Totals, List<string> Unavailable)> CollectAsync(TasksCaller user, string? kind, int limit)
    {
        var asked = Snapshot().Where(p => kind == null || p.Kinds.Contains(kind)).ToList();
        var items = new List<MyWorkItem>();
        var totals = new Dictionary<string, int>();
        var unavailable = new List<string>();
        var gate = new object();
        await Task.WhenAll(asked.Select(async p =>
        {
            try
            {
                var kinds = kind == null ? p.Kinds : [kind];
                var mine = user.ForMyWork();
                var work = Task.Run(async () => (await p.ListAsync(mine, kinds, limit), await p.CountAsync(mine)));
                var (list, counts) = await Within(work, p.Source);
                lock (gate)
                {
                    // A provider answers for its own kinds and source only
                    foreach (var item in list) if (item != null && p.Kinds.Contains(item.Kind) && kinds.Contains(item.Kind)) items.Add(item with { Source = p.Source });
                    foreach (var k in p.Kinds) totals[k] = Math.Max(0, counts.TryGetValue(k, out var n) ? n : 0);
                }
            }
            catch (Exception err)
            {
                lock (gate) unavailable.Add(p.Source);
                warn?.Invoke($"tasks: {err.Message}");
            }
        }));
        unavailable.Sort(StringComparer.Ordinal);
        return (items, totals, unavailable);
    }
}

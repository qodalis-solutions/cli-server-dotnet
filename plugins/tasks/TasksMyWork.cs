using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Tasks;

/// <summary>Who is calling: the signed-in user with their permissions, or the system (a server without sign-in, a plugin), who may do everything.</summary>
public sealed class TasksCaller
{
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public IReadOnlyList<string>? Permissions { get; init; }

    /// <summary>The system caller holds everything; a user holds what their permissions grant.</summary>
    public Func<string, bool> Can { get; init; } = _ => true;

    public static TasksCaller System { get; } = new() { UserName = "system" };

    /// <summary>The caller of a principal (a request's, a terminal command's, an MCP call's): the user, or without one the system.</summary>
    public static TasksCaller Of(Qodalis.Cli.Security.CliPrincipal? principal) => principal == null
        ? System
        : new TasksCaller
        {
            UserId = principal.UserId, UserName = principal.UserName, Permissions = principal.Permissions,
            Can = permission => Qodalis.Cli.Security.CliPermissionMatcher.HasPermission(principal.Permissions, permission),
        };
}

/// <summary>One entry of My work (section 8).</summary>
public sealed record MyWorkItem(string Kind, string Id, string Title, string Subtitle, string Url, string? DueAt, string? Priority, string State, string Source, string CreatedAt);

/// <summary>
/// What another plugin registers with the tasks plugin's My work registry (the flows plugin: kind <c>approval</c>). <see cref="ListAsync"/> answers at most <c>limit</c>
/// items of the asked kinds, most urgent first; <see cref="CountAsync"/> the number of items per kind.
/// </summary>
public interface IMyWorkProvider
{
    string Source { get; }

    IReadOnlyList<string> Kinds { get; }

    Task<IReadOnlyList<MyWorkItem>> ListAsync(TasksCaller user, IReadOnlyList<string> kinds, int limit);

    Task<IReadOnlyDictionary<string, int>> CountAsync(TasksCaller user);
}

/// <summary>The providers of My work. A provider that fails or is slower than the limit is left out of the answer and named in <c>unavailable</c>.</summary>
public sealed class MyWorkRegistry(int timeoutMs, Action<string>? warn = null)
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
        return new Removal(() => { lock (_gate) _providers.Remove(provider); });
    }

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
                var counts = await Within(Task.Run(() => p.CountAsync(user)), p.Source);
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
                var work = Task.Run(async () => (await p.ListAsync(user, kinds, limit), await p.CountAsync(user)));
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

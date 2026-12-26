using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;

namespace Qodalis.Cli.Config;

/// <summary>
/// How a copy keeps up with the settings other copies save (contract 36): a failed reload is tried again after <see cref="RetryBase"/>, doubling up to
/// <see cref="RetryMax"/>; every <see cref="CheckInterval"/> the versions the copy holds are compared with the store's. The defaults are the contract's
/// (5 s, 5 min, 5 min); the options exist for tests (<c>cli.ConfigureConfig(o =&gt; o.CatchUp...)</c>).
/// </summary>
public sealed class CliConfigCatchUpOptions
{
    /// <summary>The first wait before a failed reload is tried again (default 5 s).</summary>
    public TimeSpan RetryBase { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two tries (default 5 min).</summary>
    public TimeSpan RetryMax { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the versions of the sections are compared with the store (default 5 min).</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The clock of the timers (tests); default the system's.</summary>
    public TimeProvider? TimeProvider { get; set; }
}

/// <summary>
/// Settings reach every copy (contract 35.2): on <c>config:changed</c> from another copy, the provider the event names reads the section again from its
/// store and applies it as a local save does. A section that fails keeps its old value, is warned about and raises the health entry
/// <c>config:reload</c> until a later reload of it works, which is tried again with a backoff; and every few minutes the versions the copy holds are
/// compared with the store's, so a lost <c>config:changed</c> is repaired (contract 36).
/// </summary>
public sealed class CliConfigReloader : IDisposable
{
    /// <summary>The title of the system subscription on <c>config:changed</c> (core and admin).</summary>
    public const string Title = "Reloads changed settings";

    /// <summary>The health entry that fails while a section could not be reloaded or is behind the store.</summary>
    public const string HealthId = "config:reload";

    private sealed class Retry
    {
        public int Attempts;
        public ITimer? Timer;
    }

    private readonly CliConfigRegistry _registry;
    private readonly string _instanceId;
    private readonly ICliServiceHealth? _health;
    private readonly ILogger _logger;
    private readonly TimeSpan _retryBase;
    private readonly TimeSpan _retryMax;
    private readonly TimeSpan _checkInterval;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, string> _failing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Retry> _retries = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private ITimer? _timer;
    private bool _stopped;

    public CliConfigReloader(CliConfigRegistry registry, string instanceId, ICliServiceHealth? health, ILogger? logger = null,
        CliConfigCatchUpOptions? catchUp = null)
    {
        _registry = registry;
        _instanceId = instanceId;
        _health = health;
        _logger = logger ?? NullLogger.Instance;
        catchUp ??= new CliConfigCatchUpOptions();
        _retryBase = catchUp.RetryBase;
        _retryMax = catchUp.RetryMax;
        _checkInterval = catchUp.CheckInterval;
        _time = catchUp.TimeProvider ?? TimeProvider.System;
    }

    /// <summary>The wait before the retry after <paramref name="attempts"/> failed tries: the base, doubling, at most the maximum.</summary>
    public static TimeSpan RetryDelay(int attempts, TimeSpan retryBase, TimeSpan retryMax)
    {
        var ticks = (double)retryBase.Ticks * Math.Pow(2, Math.Min(attempts, 40));
        return TimeSpan.FromTicks((long)Math.Min(ticks, retryMax.Ticks));
    }

    /// <summary>Starts the periodic comparison of the sections' versions with the store.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_timer != null || _stopped) return;
            _timer = _time.CreateTimer(_ => _ = SafeCheckAsync(), null, _checkInterval, _checkInterval);
        }
    }

    /// <summary>Ends the comparison and every retry.</summary>
    public void Stop()
    {
        List<ITimer> timers = [];
        lock (_lock)
        {
            _stopped = true;
            if (_timer != null) timers.Add(_timer);
            _timer = null;
            foreach (var retry in _retries.Values)
                if (retry.Timer != null) timers.Add(retry.Timer);
            _retries.Clear();
        }
        foreach (var timer in timers) timer.Dispose();
    }

    public void Dispose() => Stop();

    private async Task SafeCheckAsync()
    {
        try { await CheckAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning("[config] the comparison of the setting versions failed: {Error}", ex.Message); }
    }

    /// <summary>
    /// Compares the versions this copy holds with the store's (one query per store; none for a store without <see cref="ICliConfigStore.VersionsAsync"/>,
    /// which makes every section be read again) and reloads the sections whose version differs (a store that lost a section counts again from 1, contract 38): a lost <c>config:changed</c> is repaired.
    /// </summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        var groups = new Dictionary<ICliConfigStore, List<(ICliReloadableConfigProvider Provider, string Section, long Held)>>(ReferenceEqualityComparer.Instance);
        foreach (var candidate in _registry.Providers)
        {
            if (candidate is not ICliReloadableConfigProvider provider || provider.HeldVersions() is not { } held) continue;
            if (!groups.TryGetValue(held.Store, out var list)) groups[held.Store] = list = [];
            foreach (var (section, version) in held.Sections) list.Add((provider, section, version));
        }
        foreach (var (store, items) in groups)
        {
            var behind = items;
            IReadOnlyList<long>? known = null;
            try
            {
                known = await store.VersionsAsync(items.Select(i => (i.Provider.Id, i.Section)).ToList(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("[config] could not compare the setting versions with the store: {Error}", ex.Message);
                continue;
            }
            if (known != null && known.Count == items.Count) behind = items.Where((_, n) => known[n] != items[n].Held).ToList();
            else known = null;
            foreach (var item in behind)
            {
                var key = $"{item.Provider.Id}.{item.Section}";
                if (known != null)
                {
                    var message = $"the setting section {key} is behind the store (this copy holds version {item.Held}, the store {known[items.IndexOf(item)]})";
                    lock (_failing) _failing[key] = message;
                    BehindOrFailed(message);
                }
                await ReloadAsync(item.Provider, item.Section, ct);
            }
        }
    }

    /// <summary>Raises the entry; it is named only now, because it is listed only while a section is behind (contract 37).</summary>
    private void BehindOrFailed(string message)
    {
        _health?.Register(HealthId, "Settings reload");
        _health?.ReportFailure(HealthId, message);
    }

    /// <summary>The handler of the subscription: <paramref name="source"/> is the plugin that subscribes (<c>core</c>, or a plugin for the providers that name it).</summary>
    public Func<CliEvent, CancellationToken, Task> Handler(string source = "core") => (e, ct) => HandleAsync(e, source, ct);

    public async Task HandleAsync(CliEvent e, string source, CancellationToken ct = default)
    {
        var data = e.Data;
        if (data == null) return;
        if (data.TryGetValue("origin", out var origin) && origin?.ToString() == _instanceId) return;
        var providerId = data.TryGetValue("provider", out var p) ? p?.ToString() : null;
        var sectionId = data.TryGetValue("section", out var s) ? s?.ToString() : null;
        if (string.IsNullOrEmpty(providerId) || string.IsNullOrEmpty(sectionId)) return;
        if (_registry.Find(providerId) is not ICliReloadableConfigProvider provider || (provider.ReloadSource ?? "core") != source) return;
        await ReloadAsync(provider, sectionId, ct);
    }

    /// <summary>Reloads a section; a failure raises the health entry and is tried again after 5 s, 10 s, 20 s ... at most 5 min, until it works.</summary>
    private async Task ReloadAsync(ICliReloadableConfigProvider provider, string sectionId, CancellationToken ct)
    {
        var key = $"{provider.Id}.{sectionId}";
        // The retry slot of a section is changed only under the lock, and a timer that leaves it is disposed there: two reloads of one section at once leave one timer
        lock (_lock)
        {
            if (_retries.TryGetValue(key, out var waiting) && waiting.Timer != null)
            {
                waiting.Timer.Dispose();
                waiting.Timer = null;
            }
        }
        try
        {
            await provider.ReloadSectionAsync(sectionId, ct);
            lock (_lock)
            {
                if (_retries.Remove(key, out var done)) done.Timer?.Dispose();
            }
            bool recovered;
            lock (_failing) recovered = _failing.Remove(key) && _failing.Count == 0;
            if (recovered) _health?.ReportOk(HealthId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = $"could not reload the setting section {key}: {ex.Message}";
            _logger.LogWarning("[config] {Message}", message);
            lock (_failing) _failing[key] = message;
            BehindOrFailed(message);
            lock (_lock)
            {
                if (_stopped) return;
                var attempts = 0;
                if (_retries.TryGetValue(key, out var known))
                {
                    attempts = known.Attempts;
                    known.Timer?.Dispose();
                }
                var retry = new Retry { Attempts = attempts + 1 };
                retry.Timer = _time.CreateTimer(_ => RetryFired(provider, sectionId), null,
                    RetryDelay(attempts, _retryBase, _retryMax), Timeout.InfiniteTimeSpan);
                _retries[key] = retry;
            }
        }
    }

    private void RetryFired(ICliReloadableConfigProvider provider, string sectionId)
    {
        lock (_lock)
        {
            if (_stopped) return;
        }
        _ = ReloadAsync(provider, sectionId, CancellationToken.None);
    }
}

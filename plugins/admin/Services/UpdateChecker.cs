using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Admin.Services;

/// <summary>The periodic check for updates (<c>AddAdmin(o =&gt; o.UpdateChecks...)</c>); "Check now" works either way.</summary>
public sealed class AdminUpdateCheckOptions
{
    /// <summary>Check periodically (default true).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Between checks (default 6 hours).</summary>
    public TimeSpan Interval { get; set; } = UpdateChecker.DefaultInterval;

    /// <summary>The first check after a start (default 60 s; a fresher last result waits until it is due).</summary>
    public TimeSpan InitialDelay { get; set; } = UpdateChecker.DefaultInitialDelay;

    /// <summary>Throws <see cref="ArgumentException"/> for an interval that is not positive or a negative delay.</summary>
    public void Validate()
    {
        if (Interval <= TimeSpan.Zero) throw new ArgumentException("UpdateChecks.Interval must be positive", nameof(Interval));
        if (InitialDelay < TimeSpan.Zero) throw new ArgumentException("UpdateChecks.InitialDelay must not be negative", nameof(InitialDelay));
    }
}

/// <summary>
/// What the update checker reads: the marketplaces' annotated lists (as their <c>SearchAsync</c> answers), what is
/// installed from them, the running server version and the NuGet feed. Tests pass their own.
/// </summary>
public sealed class UpdateCheckerSources
{
    /// <summary>A page of the Console marketplace's annotated list (<c>ConsoleMarketplace.SearchAsync</c>); null when it is off.</summary>
    public Func<int, int, CancellationToken, Task<JsonObject>>? ConsoleSearch { get; init; }

    /// <summary>The Console plugins installed from the marketplace (name, version).</summary>
    public Func<IEnumerable<(string Name, string Version)>>? ConsoleInstalled { get; init; }

    /// <summary>The old name of <see cref="ConsoleSearch"/>.</summary>
    [Obsolete("Use UpdateCheckerSources.ConsoleSearch.")]
    public Func<int, int, CancellationToken, Task<JsonObject>>? DashboardSearch { get => ConsoleSearch; init => ConsoleSearch = value; }

    /// <summary>The old name of <see cref="ConsoleInstalled"/>.</summary>
    [Obsolete("Use UpdateCheckerSources.ConsoleInstalled.")]
    public Func<IEnumerable<(string Name, string Version)>>? DashboardInstalled { get => ConsoleInstalled; init => ConsoleInstalled = value; }

    /// <summary>A page of the server marketplace's annotated list for this platform (<c>ServerPluginMarketplace.SearchAsync</c>); null when it is off.</summary>
    public Func<int, int, CancellationToken, Task<JsonObject>>? ServerSearch { get; init; }

    /// <summary>The server plugins installed from the marketplace (name, version).</summary>
    public Func<IEnumerable<(string Name, string Version)>>? ServerInstalled { get; init; }

    /// <summary>The running server's version (the <c>Qodalis.Cli</c> package).</summary>
    public required Func<string?> ServerVersion { get; init; }

    /// <summary>The NuGet flat container the server package's newest version is read from.</summary>
    public string NuGetFeed { get; init; } = ServerPluginMarketplace.DefaultNuGetFeed;

    /// <summary>The HTTP handler of the NuGet request (the marketplace options'); null for a real one.</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Where the updates are published as notifications.</summary>
    public Func<ICliNotifications?>? Notifications { get; init; }

    /// <summary>The jobs plugin's registry when it is mounted (read when the checks start).</summary>
    public Func<ICliJobRegistry?>? Jobs { get; init; }

    /// <summary>
    /// The cache the last result is kept in, the namespace <c>admin</c> (key <c>updates</c>, twice the interval): one copy checks, the others read (contract 35.5).
    /// Without one the result is kept in this object.
    /// </summary>
    public Func<ICliCache?>? Cache { get; init; }

    /// <summary>The server's health list (contract 37): <c>plugin-store</c> and <c>nuget-registry</c> are ok after a check that read them, failing after one that could not.</summary>
    public Func<Qodalis.Cli.Abstractions.Health.ICliServiceHealth?>? Health { get; init; }

    /// <summary>The Plugin store's URL, the description of its health entry (null: no entry, the store is off).</summary>
    public string? StoreUrl { get; init; }

    /// <summary>The file the last result is kept in (none: memory only).</summary>
    public string? File { get; init; }

    public TimeProvider? Time { get; init; }

    public ILogger? Logger { get; init; }
}

/// <summary>
/// Checks the marketplace (and NuGet for the server package) for newer versions: Console and server plugins installed
/// from the marketplace (updated here), plugins the host adds in code (updated in code), and the server package. Every
/// update becomes a notification (<c>update:…</c>, permission <c>updates:read</c>) resolved once it no longer applies.
/// Runs every 6 hours (a job of the jobs plugin when one is mounted, else a timer), the first time 60 s after a start,
/// and on demand (<c>POST /api/v1/qcli/updates/check</c>); the last result is kept in <c>&lt;data dir&gt;/updates.json</c>.
/// The same contract as the Node and Python servers.
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    /// <summary>How often the server checks for updates.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(6);

    /// <summary>The first check after a start (unless the last result is fresher than the interval).</summary>
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(60);

    /// <summary>The job id when the jobs plugin schedules the check.</summary>
    public const string JobId = "updates:check";

    /// <summary>The file the last result is kept in, below the data directory.</summary>
    public const string FileName = "updates.json";

    /// <summary>The key of the last result in the namespace <c>admin</c> of the cache.</summary>
    public const string CacheKey = "updates";

    /// <summary>The key whose cross-copy lock makes one copy check at a time (contract 36).</summary>
    public const string CheckLockKey = "updates-check";

    /// <summary>How long the lock is held beyond the check's own time limit, so that it outlives a check that runs to its limit (contract 38).</summary>
    public const int LockMarginSeconds = 30;

    /// <summary>The Console tab the update notifications open.</summary>
    public const string Link = "/plugins?tab=updates";

    /// <summary>The API's route.</summary>
    public const string ApiPath = "/api/v1/qcli/updates";

    /// <summary>The server package (every <c>Qodalis.Cli*</c> package shares its version).</summary>
    public const string ServerPackage = ServerPluginMarketplace.ServerCorePackage;

    private const int MaxPages = 10;
    private const int PageSize = 100;

    /// <summary>
    /// The most a check can take: every fetch has its own time limit and a check makes up to <c>MaxPages</c> requests to each of the two lists and one to the registry,
    /// so its limit is their sum (contract 38). The cache's factory limit is this, not its default 30 seconds.
    /// </summary>
    internal int FactoryTimeoutSeconds => (int)Math.Ceiling((2 * MaxPages + 1) * _sources.Timeout.TotalSeconds);

    /// <summary>How long the check's cross-copy lock is held: the check's limit and a margin, so the lock outlives it.</summary>
    internal int LockSeconds => FactoryTimeoutSeconds + LockMarginSeconds;

    private readonly UpdateCheckerSources _sources;
    private readonly AdminUpdateCheckOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _lock = new();
    private readonly List<ITimer> _timers = [];
    private volatile Qodalis.Cli.Abstractions.Health.CliPluginHealthHandle? _storeHealth;
    private volatile Qodalis.Cli.Abstractions.Health.CliPluginHealthHandle? _nugetHealth;
    private CliUpdatesResult _last;
    private Task<CliUpdatesResult>? _running;
    private bool _started;

    public UpdateChecker(UpdateCheckerSources sources, AdminUpdateCheckOptions? options = null)
    {
        _sources = sources;
        _options = options ?? new AdminUpdateCheckOptions();
        _options.Validate();
        _time = sources.Time ?? TimeProvider.System;
        _logger = sources.Logger ?? NullLogger.Instance;
        _http = new HttpClient(sources.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: sources.HttpHandler == null) { Timeout = sources.Timeout };
        _last = ReadFile() ?? Empty();
    }

    private static CliUpdatesResult Empty() => new();

    /// <summary>The last result (<c>GET /api/v1/qcli/updates</c>).</summary>
    public CliUpdatesResult Result()
    {
        lock (_lock)
        {
            var copy = _last.Clone();
            copy.Checking = _running != null;
            return copy;
        }
    }

    /// <summary>The check running now, null when none (tests await it).</summary>
    internal Task? CurrentCheck
    {
        get
        {
            lock (_lock) return _running;
        }
    }

    /// <summary>Checks now; a check already running is joined.</summary>
    public Task<CliUpdatesResult> CheckAsync() => CheckAsync(force: true);

    /// <summary>Checks; <paramref name="force"/> is a check somebody asked for (a scheduled one takes the kept result when it is younger than 0.9 intervals). A check already running is joined.</summary>
    public async Task<CliUpdatesResult> CheckAsync(bool force)
    {
        Task<CliUpdatesResult> running;
        lock (_lock) running = _running ??= Task.Run(() => RunAndClearAsync(force));
        await running;
        return Result();
    }

    private async Task<CliUpdatesResult> RunAndClearAsync(bool force)
    {
        try
        {
            return await CheckSharedAsync(force);
        }
        finally
        {
            lock (_lock) _running = null;
        }
    }

    private ICliCache? Cache => _sources.Cache?.Invoke();

    /// <summary>
    /// A check that keeps its result in the cache (<c>admin:updates</c>, twice the interval). One copy checks at a time (contract 36): the check runs under the cache's cross-copy lock
    /// of the key <c>admin:updates-check</c> (held for the time its fetches can take and 30 seconds more), and a copy that does not get it waits for the result of the one that has it and takes that. The kept result is never
    /// deleted first (a copy that is late would throw away what another just stored); <paramref name="force"/> is a check somebody asked for, a scheduled one takes the kept result instead
    /// when it is younger than 0.9 intervals, also when it was stored while this copy waited for the lock. A check that failed (the result has an error) is not stored: the next one runs again.
    /// </summary>
    private async Task<CliUpdatesResult> CheckSharedAsync(bool force)
    {
        if (Cache is not { } cache) return await RunAsync(_stopping.Token);
        var ran = false;
        var kept = await cache.GetOrCreateAsync(CheckLockKey, async () =>
        {
            if (!force && await cache.GetAsync<CliUpdatesResult>(CacheKey) is { Found: true, Value: { CheckedAt: { } at } recent }
                && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var checkedAt)
                && (_time.GetUtcNow() - checkedAt).TotalMilliseconds < _options.Interval.TotalMilliseconds * 0.9)
                return recent;
            ran = true;
            var result = await RunAsync(_stopping.Token);
            result.Checking = false;
            if (string.IsNullOrEmpty(result.Error))
                await cache.SetAsync(CacheKey, result, new CliCacheOptions { Ttl = (int)Math.Max(1, Math.Ceiling(2 * _options.Interval.TotalSeconds)) });
            return result;
        },
        // The result is kept for a second only: what copies that were waiting for the lock take; the real entry is admin:updates
        new CliCacheOptions { Ttl = 1, LockSeconds = LockSeconds, FactoryTimeout = FactoryTimeoutSeconds });
        if (!ran) Adopt(kept);
        return Result();
    }

    /// <summary>The result another copy kept, as this copy's last one: its server version is this copy's own and what this copy installed meanwhile is taken off.</summary>
    private void Adopt(CliUpdatesResult kept)
    {
        var next = new CliUpdatesResult
        {
            CheckedAt = kept.CheckedAt,
            Error = kept.Error,
            Server = kept.Server,
            ConsolePlugins = kept.ConsolePlugins ?? [],
            ServerPlugins = kept.ServerPlugins ?? [],
            CodePlugins = kept.CodePlugins ?? [],
        };
        if (next.Server != null)
        {
            var current = _sources.ServerVersion();
            next.Server.Current = current;
            next.Server.UpdateAvailable = Newer(next.Server.Latest, current);
        }
        next.Count = next.CountUpdates();
        lock (_lock)
        {
            _last = next;
            Save();
        }
        var prefix = CliNotificationKeys.UpdatePrefix;
        Publish(next, [$"{prefix}dashboard:", $"{prefix}code:dashboard:", $"{prefix}server:", $"{prefix}code:server:", $"{prefix}core:"]);
        RefreshInstalled();
    }

    /// <summary>The last result, newer than this copy's own when another copy checked since (<c>GET /updates</c>, the <c>admin updates</c> command, the MCP tool).</summary>
    public async Task<CliUpdatesResult> CurrentAsync()
    {
        if (Cache is { } cache && await cache.GetAsync<CliUpdatesResult>(CacheKey) is { Found: true, Value: { CheckedAt: { } at } kept })
        {
            string? mine;
            lock (_lock) mine = _last.CheckedAt;
            if (mine == null || string.CompareOrdinal(at, mine) > 0) Adopt(kept);
        }
        return Result();
    }

    /// <summary>A scheduled check: runs unless a copy of the server checked less than 0.9 intervals ago, whose result is taken instead.</summary>
    public async Task<CliUpdatesResult> CheckIfDueAsync()
    {
        if (Cache is { } cache && await cache.GetAsync<CliUpdatesResult>(CacheKey) is { Found: true, Value: { CheckedAt: { } at } kept }
            && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var checkedAt)
            && (_time.GetUtcNow() - checkedAt).TotalMilliseconds < _options.Interval.TotalMilliseconds * 0.9)
        {
            string? mine;
            lock (_lock) mine = _last.CheckedAt;
            if (mine == null || string.CompareOrdinal(at, mine) > 0) Adopt(kept);
            return Result();
        }
        return await CheckAsync(force: false);
    }

    /// <summary>
    /// Starts the periodic checks: the first after the initial delay (or when the last result is due), then every
    /// interval, through the jobs plugin when it is mounted (job <c>updates:check</c>), else a timer.
    /// </summary>
    public void Start()
    {
        CliUpdatesResult last;
        lock (_lock)
        {
            if (_started || !_options.Enabled) return;
            _started = true;
            last = _last;
        }
        var interval = _options.Interval;
        var first = _options.InitialDelay;
        if (last.CheckedAt != null && DateTimeOffset.TryParse(last.CheckedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var checkedAt))
        {
            var due = interval - (_time.GetUtcNow() - checkedAt);
            if (due > first) first = due;
        }
        AddTimer(first, Timeout.InfiniteTimeSpan);
        if (_sources.Jobs?.Invoke() is { } jobs && interval.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            try
            {
                if (!jobs.IsRegistered(JobId))
                {
                    jobs.Register(new UpdateCheckJob(this), new CliJobOptions
                    {
                        Id = JobId,
                        Name = JobId,
                        Description = "Checks the plugin store and NuGet for newer versions of the plugins and the server",
                        Group = "system",
                        Tags = ["system", "updates"],
                        Interval = interval,
                        MaxRetries = 0,
                    });
                }
                return;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // The scheduler refused it: a timer instead
                _logger.LogWarning("[qcli-admin] the update check runs on a timer: {Error}", ex.Message);
            }
        }
        AddTimer(interval, interval);
    }

    private void AddTimer(TimeSpan due, TimeSpan period)
    {
        var timer = _time.CreateTimer(_ => _ = CheckQuietlyAsync(), null, due, period);
        lock (_lock)
        {
            // Stop() ran while Start() was adding its timers: keep none, Stop() already disposed the others
            if (_started)
            {
                _timers.Add(timer);
                return;
            }
        }
        timer.Dispose();
    }

    private async Task CheckQuietlyAsync()
    {
        try
        {
            await CheckIfDueAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[qcli-admin] the update check failed: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    /// <summary>Lists the Plugin store (when a marketplace is on) and the NuGet registry in the health list: unknown until a check read them (the host starts).</summary>
    public void ListInHealth()
    {
        if (_sources.Health?.Invoke() is not { } health) return;
        if (_sources.StoreUrl != null && (_sources.ConsoleSearch != null || _sources.ServerSearch != null))
            _storeHealth = Qodalis.Cli.Abstractions.Health.CliPluginHealth.Register(health, "plugin-store", "Plugin store", Qodalis.Cli.Abstractions.Health.CliUrlRedaction.RedactUrl(_sources.StoreUrl));
        _nugetHealth = Qodalis.Cli.Abstractions.Health.CliPluginHealth.Register(health, "nuget-registry", "NuGet registry", Qodalis.Cli.Abstractions.Health.CliUrlRedaction.RedactUrl(_sources.NuGetFeed));
    }

    /// <summary>Takes both entries out of the health list; a check that is still running no longer reports (the host stops).</summary>
    public void ClearHealth()
    {
        _storeHealth?.Unregister();
        _nugetHealth?.Unregister();
    }

    /// <summary>Stops the periodic checks (the job of the jobs plugin stays registered; it stops with the server).</summary>
    public void Stop()
    {
        List<ITimer> timers;
        lock (_lock)
        {
            timers = [.. _timers];
            _timers.Clear();
            _started = false;
        }
        foreach (var t in timers) t.Dispose();
    }

    /// <summary>
    /// After an install, update or removal: drops the marketplace updates whose installed version caught up (or that
    /// were removed) and resolves their notifications, without asking the marketplace again.
    /// </summary>
    public void RefreshInstalled()
    {
        var console = (_sources.ConsoleInstalled?.Invoke() ?? []).GroupBy(r => r.Name).ToDictionary(g => g.Key, g => g.Last().Version);
        var server = (_sources.ServerInstalled?.Invoke() ?? []).GroupBy(r => r.Name).ToDictionary(g => g.Key, g => g.Last().Version);
        static bool Stale(CliUpdateItem item, Dictionary<string, string> installed, Func<string, string, int> compare) =>
            !installed.TryGetValue(item.Name, out var current) || item.Latest == null || compare(item.Latest, current) <= 0;
        // A Console plugin installed under an official module's old name: the entry under the new name stays its update
        // until it is installed, also at the same version
        static bool StaleConsole(CliUpdateItem item, Dictionary<string, string> installed)
        {
            if (installed.ContainsKey(item.Name)) return Stale(item, installed, ConsoleMarketplace.CompareVersions);
            var renamed = installed.Keys.FirstOrDefault(n => ConsoleMarketplace.SamePlugin(n, item.Name));
            return renamed == null || item.Latest == null || ConsoleMarketplace.CompareVersions(item.Latest, installed[renamed]) < 0;
        }
        List<CliUpdateItem> gone;
        lock (_lock)
        {
            gone = [.. _last.ConsolePlugins.Where(i => StaleConsole(i, console)),
                .. _last.ServerPlugins.Where(i => Stale(i, server, NuGetPackage.CompareVersions))];
            if (gone.Count == 0) return;
            _last.ConsolePlugins = _last.ConsolePlugins.Where(i => !gone.Contains(i)).ToList();
            _last.ServerPlugins = _last.ServerPlugins.Where(i => !gone.Contains(i)).ToList();
            _last.Count = _last.CountUpdates();
            Save();
        }
        var notifications = _sources.Notifications?.Invoke();
        foreach (var item in gone) notifications?.Resolve(NotificationKey(item));
    }

    /// <summary><c>update:dashboard:&lt;name&gt;</c>, <c>update:server:&lt;name&gt;</c>, <c>update:code:&lt;kind&gt;:&lt;package&gt;</c>, <c>update:core:&lt;package&gt;</c>.</summary>
    public static string NotificationKey(CliUpdateItem item)
    {
        var prefix = CliNotificationKeys.UpdatePrefix;
        if (item.Kind == "core") return $"{prefix}core:{item.Package}";
        if (item.Source == CliUpdateSources.Code) return $"{prefix}code:{item.Kind}:{item.Package}";
        return $"{prefix}{item.Kind}:{item.Name}";
    }

    private async Task<CliUpdatesResult> RunAsync(CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        // The categories that answered: only their notifications are resolved
        var answered = new List<string>();
        var next = Empty();
        var prefix = CliNotificationKeys.UpdatePrefix;
        // What the Plugin store did: null did not matter (off), "" read, else the error
        string? consoleStore = null;
        string? serverStore = null;

        if (_sources.ConsoleSearch is { } consoleSearch)
        {
            try
            {
                foreach (var item in await ItemsAsync(consoleSearch, cancellationToken))
                {
                    if (item["installed"] is not JsonObject installed || !IsTrue(item["updateAvailable"]) || Str(item, "name") is not { } name) continue;
                    var latest = Str(item, "version") ?? Str(item, "latest");
                    var current = Str(installed, "version");
                    var title = Str(item, "title") ?? name;
                    if (Str(installed, "source") == CliUpdateSources.Code)
                    {
                        next.CodePlugins.Add(new CliUpdateItem
                        {
                            Kind = "dashboard", Name = name, Package = name, Title = title, Icon = Str(item, "icon"), Current = current, Latest = latest,
                            Source = CliUpdateSources.Code, UpdateAvailable = true, CanUpdate = false, Reason = "update in code",
                            // A Console plugin is an npm package whatever the server's platform
                            Install = new() { ["node"] = $"npm install {name}{(latest != null ? $"@{latest}" : "")}" },
                        });
                    }
                    else
                    {
                        next.ConsolePlugins.Add(new CliUpdateItem
                        {
                            Kind = "dashboard", Name = name, Package = name, Title = title, Icon = Str(item, "icon"), Current = current, Latest = latest,
                            Source = CliUpdateSources.Marketplace, UpdateAvailable = true, CanUpdate = IsTrue(item["allowed"]), Reason = Str(item, "blockedReason"),
                        });
                    }
                }
                answered.AddRange([$"{prefix}dashboard:", $"{prefix}code:dashboard:"]);
                consoleStore = "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors.Add($"Console plugins: {Reason(ex)}");
                consoleStore = Reason(ex);
            }
        }

        if (_sources.ServerSearch is { } serverSearch)
        {
            try
            {
                foreach (var item in await ItemsAsync(serverSearch, cancellationToken))
                {
                    if (item["installed"] is not JsonObject installed || !IsTrue(item["updateAvailable"]) || item["platform"] is not JsonObject platform
                        || Str(item, "name") is not { } name || Str(platform, "package") is not { } package) continue;
                    var latest = Str(platform, "latest");
                    var current = Str(installed, "version");
                    var title = Str(item, "title") ?? name;
                    if (Str(installed, "source") == CliUpdateSources.Code)
                    {
                        next.CodePlugins.Add(new CliUpdateItem
                        {
                            Kind = "server", Name = name, Package = package, Title = title, Icon = Str(item, "icon"), Current = current, Latest = latest,
                            Source = CliUpdateSources.Code, UpdateAvailable = true, CanUpdate = false, Reason = "update in code",
                            Install = InstallCommands(item["platforms"], package, latest),
                        });
                    }
                    else
                    {
                        next.ServerPlugins.Add(new CliUpdateItem
                        {
                            Kind = "server", Name = name, Package = package, Title = title, Icon = Str(item, "icon"), Current = current, Latest = latest,
                            Source = CliUpdateSources.Marketplace, UpdateAvailable = true, CanUpdate = IsTrue(item["allowed"]), Reason = Str(item, "blockedReason"),
                        });
                    }
                }
                answered.AddRange([$"{prefix}server:", $"{prefix}code:server:"]);
                serverStore = "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors.Add($"server plugins: {Reason(ex)}");
                serverStore = Reason(ex);
            }
        }

        // The Plugin store as the health list sees it: a check that read it, or the first error of the lists that could not be read
        if (new[] { consoleStore, serverStore }.FirstOrDefault(r => !string.IsNullOrEmpty(r)) is { } storeError) _storeHealth?.Failing(storeError);
        else if (consoleStore != null || serverStore != null) _storeHealth?.Ok();

        var running = _sources.ServerVersion();
        CliUpdatesResult last;
        lock (_lock) last = _last.Clone();
        try
        {
            var latest = await NuGetLatestAsync(cancellationToken);
            next.Server = new CliUpdateItem
            {
                Kind = "core", Name = ServerPackage, Package = ServerPackage, Title = "Server", Current = running, Latest = latest,
                Source = CliUpdateSources.NuGet, UpdateAvailable = Newer(latest, running), CanUpdate = false,
                Reason = "update the server packages in code (every Qodalis.Cli* package shares the version)",
                Install = new() { [ServerPluginMarketplace.Platform] = $"dotnet add package {ServerPackage}{(latest != null ? $" --version {latest}" : "")}" },
            };
            answered.Add($"{prefix}core:");
            _nugetHealth?.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _nugetHealth?.Failing(Reason(ex));
            errors.Add($"server package: {Reason(ex)}");
            next.Server = last.Server;
            if (next.Server != null)
            {
                next.Server.Current = running;
                next.Server.UpdateAvailable = Newer(next.Server.Latest, running);
            }
        }

        // A category that did not answer keeps its last items
        if (!answered.Contains($"{prefix}dashboard:"))
        {
            next.ConsolePlugins = last.ConsolePlugins;
            next.CodePlugins.AddRange(last.CodePlugins.Where(i => i.Kind == "dashboard"));
        }
        if (!answered.Contains($"{prefix}server:"))
        {
            next.ServerPlugins = last.ServerPlugins;
            next.CodePlugins.AddRange(last.CodePlugins.Where(i => i.Kind == "server"));
        }
        next.CheckedAt = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        if (errors.Count > 0) next.Error = string.Join("; ", errors);
        next.Count = next.CountUpdates();
        lock (_lock)
        {
            _last = next;
            Save();
        }
        Publish(next, answered);
        return next;
    }

    private static string Reason(Exception ex) => ex switch
    {
        ConsoleMarketplaceException d => d.Message,
        OperationCanceledException => "timed out",
        _ => ex.Message,
    };

    private static bool Newer(string? latest, string? current) =>
        latest != null && current != null && NuGetPackage.CompareVersions(latest, current) > 0;

    /// <summary>One notification per update; those of the categories that answered and no longer apply are resolved.</summary>
    private void Publish(CliUpdatesResult result, List<string> answered)
    {
        if (_sources.Notifications?.Invoke() is not { } notifications) return;
        var items = result.ConsolePlugins.Concat(result.ServerPlugins).Concat(result.CodePlugins)
            .Concat(result.Server is { UpdateAvailable: true } server ? [server] : []);
        var keys = new List<string>();
        foreach (var item in items)
        {
            var key = NotificationKey(item);
            keys.Add(key);
            var versions = $"{item.Current ?? "?"} → {item.Latest ?? "?"}";
            var title = item.Kind == "core" ? $"Server update available: {item.Latest}"
                : item.Source == CliUpdateSources.Code ? $"Update in code: {item.Title} {item.Latest}"
                : $"Update available: {item.Title} {item.Latest}";
            var message = item.Kind == "core" ? $"{item.Package} {versions}. Update the server packages in code and restart."
                : item.Source == CliUpdateSources.Code
                    ? $"{item.Package} {versions}. The host adds it in code: {item.Install?.Values.FirstOrDefault() ?? "update its package"}, then restart."
                    : $"{item.Package} {versions}.{(item.CanUpdate ? "" : $" {item.Reason}")}".Trim();
            try
            {
                notifications.Notify(new CliNotificationInput
                {
                    Key = key,
                    Kind = "update",
                    Severity = CliNotificationSeverities.Info,
                    Title = title.Length > 200 ? title[..200] : title,
                    Message = message.Length > 2000 ? message[..2000] : message,
                    Link = Link,
                    RequiredPermission = CliNotificationConstants.UpdatesReadPermission,
                    Data = new JsonObject
                    {
                        ["kind"] = item.Kind, ["name"] = item.Name, ["package"] = item.Package, ["current"] = item.Current, ["latest"] = item.Latest,
                        ["source"] = item.Source, ["canUpdate"] = item.CanUpdate,
                    },
                });
            }
            catch (ArgumentException)
            {
                // An item the notification rules refuse (a huge name): listed by GET /updates all the same
            }
        }
        foreach (var p in answered) notifications.ResolveMissing(p, keys);
    }

    /// <summary>
    /// The install commands per platform of a server plugin added in code: this platform's first, then the others' from
    /// the marketplace item (their own command when it gives one).
    /// </summary>
    internal static Dictionary<string, string> InstallCommands(JsonNode? platforms, string package, string? latest)
    {
        var result = new Dictionary<string, string> { [ServerPluginMarketplace.Platform] = Command(ServerPluginMarketplace.Platform, package, latest)! };
        var list = platforms switch
        {
            JsonArray a => a.OfType<JsonObject>().Select(p => (Str(p, "platform"), p)).ToList(),
            JsonObject m => m.Where(e => e.Value is JsonObject).Select(e => ((string?)e.Key, (JsonObject)e.Value!)).ToList(),
            _ => [],
        };
        foreach (var (platform, p) in list)
        {
            if (platform == null || platform == ServerPluginMarketplace.Platform || result.ContainsKey(platform) || Str(p, "package") is not { } pkg) continue;
            if ((Str(p, "install") ?? Command(platform, pkg, Str(p, "latest"))) is { } command) result[platform] = command;
        }
        return result;
    }

    private static string? Command(string platform, string package, string? latest) => platform switch
    {
        "dotnet" => $"dotnet add package {package}{(latest != null ? $" --version {latest}" : "")}",
        "node" => $"npm install {package}{(latest != null ? $"@{latest}" : "")}",
        "python" => $"pip install --upgrade {package}{(latest != null ? $"=={latest}" : "")}",
        _ => null,
    };

    private static async Task<List<JsonObject>> ItemsAsync(Func<int, int, CancellationToken, Task<JsonObject>> search, CancellationToken cancellationToken)
    {
        var all = new List<JsonObject>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var body = await search(page, PageSize, cancellationToken);
            var items = (body["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            all.AddRange(items);
            var total = body["total"] is JsonValue v && v.TryGetValue<int>(out var t) ? t : all.Count;
            if (items.Count == 0 || all.Count >= total) break;
        }
        return all;
    }

    /// <summary>The newest version of the server package on the NuGet flat container (<c>&lt;feed&gt;/qodalis.cli/index.json</c>); null when it has none.</summary>
    private async Task<string?> NuGetLatestAsync(CancellationToken cancellationToken)
    {
        var url = $"{_sources.NuGetFeed.TrimEnd('/')}/{ServerPackage.ToLowerInvariant()}/index.json";
        JsonNode? body;
        try
        {
            using var res = await _http.GetAsync(url, cancellationToken);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException("NuGet feed unreachable");
            body = JsonNode.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("NuGet feed unreachable");
        }
        return (body?["versions"] as JsonArray)?.OfType<JsonValue>()
            .Where(v => v.GetValueKind() == JsonValueKind.String).Select(v => v.GetValue<string>()).Where(NuGetPackage.IsVersion)
            .OrderByDescending(v => v, Comparer<string>.Create(NuGetPackage.CompareVersions)).FirstOrDefault();
    }

    private static string? Str(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim() is { Length: > 0 } s ? s : null;

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    // ---------------------------------------------------------------- file

    private CliUpdatesResult? ReadFile()
    {
        if (_sources.File is not { } file || !System.IO.File.Exists(file)) return null;
        try
        {
            var result = JsonSerializer.Deserialize<CliUpdatesResult>(System.IO.File.ReadAllText(file));
            if (result == null) return null;
            result.Checking = false;
            result.ConsolePlugins ??= [];
            result.ServerPlugins ??= [];
            result.CodePlugins ??= [];
            // The running version may have changed since (an update applied in code)
            if (result.Server != null)
            {
                var current = _sources.ServerVersion();
                result.Server.Current = current;
                result.Server.UpdateAvailable = Newer(result.Server.Latest, current);
            }
            result.Count = result.CountUpdates();
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[qcli-admin] reading {File} failed, starting without the last update check: {Error}", file, ex.Message);
            return null;
        }
    }

    /// <summary>Writes the last result (without <c>checking</c>) atomically. Call with the lock held.</summary>
    private void Save()
    {
        if (_sources.File is not { } file) return;
        var tmp = $"{file}.{Environment.ProcessId}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            var node = JsonSerializer.SerializeToNode(_last)!.AsObject();
            node.Remove("checking");
            System.IO.File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            System.IO.File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unwritable data directory: the result stays in memory
            _logger.LogWarning("[qcli-admin] saving {File} failed: {Error}", file, ex.Message);
            try
            {
                System.IO.File.Delete(tmp);
            }
            catch (Exception)
            {
                // nothing written
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _stopping.Cancel();
        _stopping.Dispose();
        _http.Dispose();
    }

    /// <summary>The job of the jobs plugin: one check, a failed one (the marketplace or NuGet unreachable) reported as failed.</summary>
    private sealed class UpdateCheckJob(UpdateChecker checker) : ICliJob
    {
        public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
        {
            var result = await checker.CheckIfDueAsync();
            context.Logger.Info($"{result.Count} update(s) available{(result.Error != null ? $" ({result.Error})" : "")}");
            if (result.Error != null) throw new InvalidOperationException(result.Error);
        }
    }
}

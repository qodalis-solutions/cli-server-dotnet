using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>Who asks (the audit log and the operations say who did it).</summary>
/// <param name="Name">The user's name, when signed in.</param>
/// <param name="SignedIn">Whether the call comes from a signed-in user (a protected server); see <see cref="DockerService.AssertCaller"/>.</param>
/// <param name="Admin">Holds <c>docker:admin</c> (or the server is not protected): sees the log and message of compose operations.</param>
public sealed record DockerCaller(string? Name = null, bool SignedIn = false, bool Admin = false)
{
    /// <summary>The caller of a request or socket: the server's principal (null on a server that is not protected: without an identity the caller can do everything).</summary>
    public static DockerCaller Of(QdPrincipal? principal) => new(principal?.UserName, principal != null, principal == null || principal.Can(DockerPermissions.Admin));
}

/// <summary>The options of a one-off exec (raw JSON values, validated by the service as Node's does).</summary>
public sealed class DockerExecOptions
{
    public JsonNode? Command { get; init; }
    public JsonNode? User { get; init; }
    public JsonNode? Workdir { get; init; }
    public JsonNode? TimeoutSeconds { get; init; }

    public static DockerExecOptions From(JsonObject body) => new()
    {
        Command = body["command"], User = body["user"], Workdir = body["workdir"], TimeoutSeconds = body["timeoutSeconds"],
    };
}

/// <summary>An exec created for an interactive session (the rules passed), not started yet.</summary>
public sealed record DockerPreparedExec(string Host, DockerContainer Container, string ExecId, IReadOnlyList<string> Command, string? User);

/// <summary>A started interactive exec: the raw TTY stream (read the output, write the input), its resize and its exit code.</summary>
public sealed class DockerExecSession(Stream stream, Func<int, int, Task> resize, Func<Task<int>> exitCode)
{
    public Stream Stream => stream;
    public Task ResizeAsync(int cols, int rows) => resize(cols, rows);

    /// <summary>The exec's exit code, read once the engine says it stopped (1 when it never does within 2 s).</summary>
    public Task<int> ExitCodeAsync() => exitCode();
}

/// <summary>
/// All the logic of the Docker plugin (server-node's service.ts): hosts, the hide / protect / read-only rules,
/// container references and the shapes of the contract. The REST routes, the terminal commands, the exec socket and
/// the MCP tools all call it, so the rules hold for each of them.
/// </summary>
public sealed partial class DockerService : IDisposable
{
    public const string LocalHost = "local";
    public const string OperationEvent = "docker:operation";
    public const string UnprotectedText = "the Docker plugin needs a protected server (sign-in); see its allowUnprotected setting";
    public static readonly string[] DefaultShell = ["/bin/sh", "-c", "command -v bash >/dev/null 2>&1 && exec bash || exec sh"];
    public static readonly string[] ContainerActions = ["start", "stop", "restart", "kill", "pause", "unpause"];

    private const int MaxOperations = 50;
    private const int MaxRunningOperations = 5;
    private const int MaxStatsIds = 100;
    private const int StatsAtATime = 10;
    private const int MaxExecUser = 256;
    private const int ExecOutputCap = 1024 * 1024;

    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string> _newId;

    /// <summary>The interval of the progress tick of commands that follow an operation (0: no tick).</summary>
    public int ProgressTickMs => Options.ProgressTickMs;
    private readonly List<OperationRecord> _operations = [];
    private readonly object _operationsLock = new();

    public DockerService(DockerPluginOptions options, IServiceProvider services, ILogger? logger = null)
    {
        Options = options;
        Services = services;
        Logger = logger;
        _now = options.Now ?? (() => DateTimeOffset.UtcNow);
        _newId = options.NewId ?? (() => Guid.NewGuid().ToString());
        Hosts = new DockerHosts(() => options.Settings(), logger, options.EngineFactory, services.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>());
        _registryStore = new RegistryStore(options.DataDir);
    }

    /// <summary>The registry logins (<c>&lt;plugin data dir&gt;/registries.json</c>).</summary>
    private readonly RegistryStore _registryStore;

    public DockerPluginOptions Options { get; }
    public IServiceProvider Services { get; }
    public ILogger? Logger { get; }

    /// <summary>The configured hosts and their connections.</summary>
    public DockerHosts Hosts { get; }

    /// <summary>The service's clock (tests fix it).</summary>
    public DateTimeOffset Clock => _now();

    public DockerSettings Settings => Options.Settings();

    public bool ReadOnly => Settings.ReadOnly;

    public TimeSpan StatsGap => Options.StatsGap ?? TimeSpan.FromSeconds(1);

    // ---------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------

    private static string Message(Exception ex) => ex.Message;

    private static List<JsonNode> Arr(JsonNode? node) => Raw.Items(node).OfType<JsonNode>().ToList();

    private static List<KeyValuePair<string, object?>> Q(params (string Key, object? Value)[] items) =>
        items.Select(i => new KeyValuePair<string, object?>(i.Key, i.Value)).ToList();

    private static Dictionary<string, object?> P(params (string Key, object? Value)[] items)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in items) d[k] = v;
        return d;
    }

    private static string Filters(string key, params string[] values) =>
        new JsonObject { [key] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) }.ToJsonString(DockerJson.Options);

    private static List<T> SortBy<T>(IEnumerable<T> items, Func<T, string> key) => items.OrderBy(key, StringComparer.Ordinal).ToList();

    private string Iso() => DockerShapes.IsoSeconds(Clock) ?? Clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static bool IsLive(string? state) => state is "running" or "paused" or "restarting";

    // ---------------------------------------------------------------------------------------------------------
    // Hosts
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The host called <paramref name="name"/> (default <c>local</c>); 404 when unknown.</summary>
    public DockerHostContext Host(string? name) => Hosts.Host(name);

    /// <summary>Every host, probed with a 3 s timeout in parallel.</summary>
    public async Task<HostsResponse> ListHostsAsync(CancellationToken ct = default)
    {
        var entries = Hosts.Configs().ToList();
        var hosts = await Task.WhenAll(entries.Select(async entry =>
        {
            var (name, config) = entry;
            var client = Hosts.Client(name, config);
            var isDefault = name == LocalHost;
            if (client == null) return new DockerHostInfo { Name = name, Endpoint = "", Default = isDefault, Reachable = false, Error = "invalid endpoint" };
            try
            {
                var probe = new EngineRequestOptions { Timeout = TimeSpan.FromSeconds(3) };
                var versionTask = client.JsonAsync("GET", "/version", probe, ct);
                var listTask = client.JsonAsync("GET", "/containers/json", new EngineRequestOptions { Query = Q(("all", 1)), Timeout = TimeSpan.FromSeconds(3) }, ct);
                await Task.WhenAll(versionTask, listTask).ConfigureAwait(false);
                var visible = Visible(Arr(listTask.Result));
                return new DockerHostInfo
                {
                    Name = name, Endpoint = client.Display, Default = isDefault, Reachable = true,
                    Version = Raw.Str((await versionTask)?["Version"]),
                    Containers = visible.Count,
                    Running = visible.Count(c => Raw.Str(c["State"]) == "running"),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var message = ex is AggregateException agg ? agg.InnerException?.Message ?? ex.Message : ex.Message;
                return new DockerHostInfo { Name = name, Endpoint = client.Display, Default = isDefault, Reachable = false, Error = message };
            }
        })).ConfigureAwait(false);
        return new HostsResponse([.. hosts], ReadOnly);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Rules
    // ---------------------------------------------------------------------------------------------------------

    private static bool MatchesAny(IReadOnlyList<string>? patterns, string name, IReadOnlyDictionary<string, string> labels) =>
        (patterns ?? []).Any(p => DockerShapes.MatchesPattern(p, name, labels));

    public bool IsHidden(string name, IReadOnlyDictionary<string, string> labels) => MatchesAny(Settings.Hide, name, labels);

    public bool IsProtected(string name, IReadOnlyDictionary<string, string> labels) => MatchesAny(Settings.Protect, name, labels);

    private bool IsHiddenRaw(JsonNode c) => IsHidden(DockerShapes.ContainerName(c), DockerShapes.LabelsOf(c));

    private bool IsProtectedRaw(JsonNode c) => IsProtected(DockerShapes.ContainerName(c), DockerShapes.LabelsOf(c));

    /// <summary>The engine's raw container items without the hidden ones.</summary>
    private List<JsonNode> Visible(List<JsonNode> raw) => raw.Where(c => !IsHiddenRaw(c)).ToList();

    private DockerContainer Map(JsonNode raw)
    {
        var container = DockerShapes.MapContainer(raw, IsProtectedRaw(raw));
        var current = container.Labels.GetValueOrDefault(DockerShapes.ComposeConfigFiles);
        var files = CleanConfigFilesLabel(container.Stack, current);
        if (files == current) return container;
        if (files == null) container.Labels.Remove(DockerShapes.ComposeConfigFiles);
        else container.Labels[DockerShapes.ComposeConfigFiles] = files;
        return container;
    }

    /// <summary>
    /// The sign-in rule: the socket is root-equivalent, so unless <c>allowUnprotected</c> is on a call without a signed-in
    /// caller (a server that is not protected) is refused: 403 with <see cref="UnprotectedText"/>. Every entry (routes,
    /// commands, the socket, MCP tools) calls it once per call.
    /// </summary>
    public void AssertCaller(DockerCaller? caller)
    {
        if (Settings.AllowUnprotected || caller?.SignedIn == true) return;
        throw new DockerEngineException(403, UnprotectedText);
    }

    public const string NeedsConfigurationText = "the Docker plugin needs configuration: set its endpoint";

    /// <summary>
    /// 409 while no host is configured at all (no <c>endpoint</c> and no valid entry of <c>hosts</c>): the routes and
    /// commands stay registered and say what to set (unlike Node, where they are not served).
    /// </summary>
    public void AssertConfigured()
    {
        if (Hosts.Configs().Count == 0) throw new DockerEngineException(409, NeedsConfigurationText);
    }

    /// <summary>403 while read-only.</summary>
    public void AssertWritable()
    {
        if (ReadOnly) throw new DockerEngineException(403, "the Docker plugin is read-only");
    }

    private static void AssertNotProtected(DockerContainer c)
    {
        if (c.Protected) throw new DockerEngineException(409, $"container {c.Name} is protected");
    }

    /// <summary><c>&lt;host&gt;/&lt;name&gt;</c> and <c>&lt;host&gt;/#&lt;id&gt;</c> of the containers a running create or update works on: no change touches them.</summary>
    private readonly Dictionary<string, int> _locks = [];

    /// <summary>Holds the names (<c>name</c>) and ids (<c>#id</c>) a create or update works on, until <see cref="NameLock.Release"/>.</summary>
    private sealed class NameLock
    {
        private readonly DockerService _service;
        private readonly string _host;
        private readonly List<string> _held = [];

        public NameLock(DockerService service, string host, IEnumerable<string> keys)
        {
            _service = service;
            _host = host;
            Add(keys.ToArray());
        }

        public void Add(params string[] more)
        {
            lock (_service._locks)
            {
                foreach (var k in more)
                {
                    var key = $"{_host}/{k}";
                    _service._locks[key] = _service._locks.GetValueOrDefault(key) + 1;
                    _held.Add(key);
                }
            }
        }

        public void Release()
        {
            lock (_service._locks)
            {
                foreach (var key in _held)
                {
                    var n = _service._locks.GetValueOrDefault(key, 1) - 1;
                    if (n <= 0) _service._locks.Remove(key);
                    else _service._locks[key] = n;
                }
                _held.Clear();
            }
        }
    }

    private NameLock Lock(string host, IEnumerable<string> keys) => new(this, host, keys);

    private bool IsLocked(string host, string id, string name)
    {
        lock (_locks) return _locks.ContainsKey($"{host}/{name}") || _locks.ContainsKey($"{host}/#{id}");
    }

    /// <summary>409 while a create or update works on the container (its old, new and temporary names).</summary>
    private void AssertNotLocked(string host, DockerContainer c)
    {
        if (IsLocked(host, c.Id, c.Name)) throw new DockerEngineException(409, $"container {c.Name} is being updated");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Audit
    // ---------------------------------------------------------------------------------------------------------

    private sealed record Target(string Kind, string Name)
    {
        /// <summary>Settable: a create names its target once the container exists.</summary>
        public string Name { get; set; } = Name;
    }

    private async Task RecordAsync(DockerCaller caller, string host, string evt, Target target, string details, Dictionary<string, object?> properties)
    {
        var store = Services.GetService<IAuditStore>();
        if (store == null) return;
        var user = string.IsNullOrEmpty(caller.Name) ? "anonymous" : caller.Name;
        var props = new Dictionary<string, object?> { ["host"] = host };
        foreach (var (k, v) in properties) props[k] = v;
        try
        {
            await store.LogAsync(new AuditEntry
            {
                Timestamp = Clock.ToUnixTimeMilliseconds(), Event = evt, Username = user, Actor = user,
                Target = $"docker:{host}/{target.Kind}/{target.Name}", Details = details, Properties = props,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger?.LogWarning("docker: audit failed: {Message}", Message(ex));
        }
    }

    /// <summary>Runs a change and records it: the entry on success, with <c>properties.error</c> on failure (the error rethrown).</summary>
    private async Task<T> AuditedAsync<T>(DockerCaller caller, string host, string evt, Target target, string details, Dictionary<string, object?> properties,
        Func<Task<T>> run, Func<T, Dictionary<string, object?>>? extra = null)
    {
        T result;
        try
        {
            result = await run().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var shown = ex is DockerEngineException { AuditText: { } auditText } ? auditText : Message(ex);
            var failed = new Dictionary<string, object?>(properties) { ["error"] = shown };
            await RecordAsync(caller, host, evt, target, $"{details} (failed: {shown})", failed).ConfigureAwait(false);
            throw;
        }
        var props = new Dictionary<string, object?>(properties);
        if (extra != null) foreach (var (k, v) in extra(result)) props[k] = v;
        await RecordAsync(caller, host, evt, target, details, props).ConfigureAwait(false);
        return result;
    }

    /// <summary>Runs a rule check of a change (read-only, protected); a refusal is recorded like any failed change (<c>properties.error</c>).</summary>
    private async Task RefusingAsync(DockerCaller caller, string? host, string evt, Target target, string details, Dictionary<string, object?> properties, Action check)
    {
        try
        {
            check();
        }
        catch (Exception ex)
        {
            var failed = new Dictionary<string, object?>(properties) { ["error"] = Message(ex) };
            await RecordAsync(caller, string.IsNullOrWhiteSpace(host) ? LocalHost : host.Trim(), evt, target, $"{details} (failed: {Message(ex)})", failed).ConfigureAwait(false);
            throw;
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Containers
    // ---------------------------------------------------------------------------------------------------------

    private async Task<List<JsonNode>> AllRawContainersAsync(DockerHostContext h, bool all = true, bool size = false, CancellationToken ct = default) =>
        Arr(await h.Client.JsonAsync("GET", "/containers/json", new EngineRequestOptions { Query = Q(("all", all ? 1 : 0), ("size", size ? 1 : null)) }, ct).ConfigureAwait(false));

    private async Task<List<JsonNode>> RawContainersAsync(DockerHostContext h, bool all = true, bool size = false, CancellationToken ct = default) =>
        Visible(await AllRawContainersAsync(h, all, size, ct).ConfigureAwait(false));

    /// <summary>The ids of the hidden containers (their events name them in their attributes).</summary>
    private async Task<HashSet<string>> HiddenIdsAsync(DockerHostContext h, CancellationToken ct) =>
        (await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false)).Where(IsHiddenRaw).Select(c => Raw.Str(c["Id"])).ToHashSet();

    /// <summary>Whether an event concerns a hidden container: a container event by its name and labels, any other by <c>attributes.container</c>.</summary>
    private bool IsHiddenEvent(DockerEvent e, HashSet<string> hidden)
    {
        if (e.Type == "container")
        {
            if (!IsHidden(e.Name, e.Attributes)) return hidden.Contains(e.Id);
            // a hidden container created while following: later events of other types name it by id only
            if (!string.IsNullOrEmpty(e.Id)) hidden.Add(e.Id);
            return true;
        }
        return e.Attributes.TryGetValue("container", out var container) && hidden.Contains(container);
    }

    public async Task<ContainersResponse> ListContainersAsync(string? hostName = null, bool? all = null, string? stack = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var containers = (await RawContainersAsync(h, all != false, ct: ct).ConfigureAwait(false)).Select(Map).ToList();
        if (!string.IsNullOrEmpty(stack)) containers = containers.Where(c => c.Stack == stack).ToList();
        return new ContainersResponse(h.Name, SortBy(containers, c => c.Name));
    }

    /// <summary>The visible container a reference (full id, id prefix of 3+ characters, or name) names; 404 / 400.</summary>
    private async Task<JsonNode> ResolveAsync(DockerHostContext h, string? reference, CancellationToken ct = default) =>
        ResolveIn(await RawContainersAsync(h, ct: ct).ConfigureAwait(false), reference);

    /// <summary>Resolves against a container list already fetched.</summary>
    private static JsonNode ResolveIn(List<JsonNode> list, string? reference)
    {
        var wanted = (reference ?? "").Trim();
        if (wanted.Length == 0) throw new DockerEngineException(400, "a container is required");
        var exact = list.Where(c => Raw.Str(c["Id"]) == wanted || DockerShapes.ContainerName(c) == wanted).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) throw new DockerEngineException(400, $"more than one container matches {wanted}");
        if (wanted.Length >= 3 && Regex.IsMatch(wanted, "^[0-9a-f]+$", RegexOptions.IgnoreCase))
        {
            var lower = wanted.ToLowerInvariant();
            var byPrefix = list.Where(c => Raw.Str(c["Id"]).StartsWith(lower, StringComparison.Ordinal)).ToList();
            if (byPrefix.Count == 1) return byPrefix[0];
            if (byPrefix.Count > 1) throw new DockerEngineException(400, $"more than one container matches {wanted}");
        }
        throw new DockerEngineException(404, $"no such container: {wanted}");
    }

    private static async Task<JsonNode> InspectAsync(DockerHostContext h, string id, CancellationToken ct) =>
        await h.Client.JsonAsync("GET", $"/containers/{id}/json", null, ct).ConfigureAwait(false) ?? new JsonObject();

    public async Task<ContainerResponse> GetContainerAsync(string? hostName, string? reference, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var raw = await ResolveAsync(h, reference, ct).ConfigureAwait(false);
        var inspect = await InspectAsync(h, Raw.Str(raw["Id"]), ct).ConfigureAwait(false);
        return new ContainerResponse(h.Name, DockerShapes.MapDetail(Map(raw), inspect));
    }

    private static DateTimeOffset? ParseSince(string? since)
    {
        if (string.IsNullOrEmpty(since)) return null;
        if (!DateTimeOffset.TryParse(since, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t))
            throw new DockerEngineException(400, "since must be an ISO 8601 time");
        return t;
    }

    public async Task<LogsResponse> LogsAsync(string? hostName, string? reference, int? tail = null, string? since = null, bool? timestamps = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var count = tail ?? 100;
        if (count < 1 || count > 2000) throw new DockerEngineException(400, "tail must be a whole number from 1 to 2000");
        var sinceTime = ParseSince(since);
        var stamps = timestamps != false;
        var raw = await ResolveAsync(h, reference, ct).ConfigureAwait(false);
        var id = Raw.Str(raw["Id"]);
        var inspect = await InspectAsync(h, id, ct).ConfigureAwait(false);
        var res = await h.Client.RequestAsync("GET", $"/containers/{id}/logs", new EngineRequestOptions
        {
            Query = Q(("stdout", 1), ("stderr", 1), ("tail", count), ("since", sinceTime == null ? null : sinceTime.Value.ToUnixTimeMilliseconds() / 1000.0), ("timestamps", stamps ? 1 : 0)),
            Timeout = TimeSpan.FromSeconds(30),
        }, ct).ConfigureAwait(false);
        return new LogsResponse(h.Name, DockerShapes.ParseLogs(res.Body, Raw.IsTrue(inspect["Config"]?["Tty"]), stamps));
    }

    /// <summary>A live log stream for <c>--follow</c>: lines as they come until <paramref name="ct"/> is canceled.</summary>
    public async Task FollowLogsAsync(string? hostName, string? reference, int? tail, string? since, bool? timestamps, Action<List<DockerLogLine>> onLines, CancellationToken ct)
    {
        var h = Host(hostName);
        var raw = await ResolveAsync(h, reference, ct).ConfigureAwait(false);
        var id = Raw.Str(raw["Id"]);
        var inspect = await InspectAsync(h, id, ct).ConfigureAwait(false);
        var tty = Raw.IsTrue(inspect["Config"]?["Tty"]);
        var stamps = timestamps != false;
        var sinceTime = ParseSince(since);
        await using var stream = await h.Client.StreamAsync("GET", $"/containers/{id}/logs", new EngineRequestOptions
        {
            Query = Q(("stdout", 1), ("stderr", 1), ("follow", 1), ("tail", tail ?? 100), ("since", sinceTime == null ? null : sinceTime.Value.ToUnixTimeMilliseconds() / 1000.0), ("timestamps", stamps ? 1 : 0)),
            Timeout = TimeSpan.FromSeconds(30),
        }, ct).ConfigureAwait(false);
        var assembler = new DockerLogAssembler(tty, stamps);
        var chunk = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (read == 0) break;
                var lines = assembler.Push(chunk.AsSpan(0, read));
                if (lines.Count > 0) onLines(lines);
            }
            var rest = assembler.Finish();
            if (rest.Count > 0) onLines(rest);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or HttpRequestException)
        {
            // aborted or dropped: the follow ends
        }
    }

    public async Task<StatsResponse> StatsAsync(string? hostName, IReadOnlyList<string>? ids = null, CancellationToken ct = default)
    {
        if (ids != null && ids.Count > MaxStatsIds) throw new DockerEngineException(400, $"too many ids ({MaxStatsIds} at most)");
        var h = Host(hostName);
        var withIds = ids is { Count: > 0 };
        // one container list for every reference; the same container named twice is sampled once
        var list = await RawContainersAsync(h, withIds, ct: ct).ConfigureAwait(false);
        var targets = list.Where(c => Raw.Str(c["State"]) == "running").ToList();
        if (withIds)
        {
            targets = [];
            foreach (var reference in ids!)
            {
                var c = ResolveIn(list, reference);
                if (!targets.Any(t => Raw.Str(t["Id"]) == Raw.Str(c["Id"]))) targets.Add(c);
            }
        }
        var gap = StatsGap;
        async Task<JsonNode> Sample(string id) =>
            await h.Client.JsonAsync("GET", $"/containers/{id}/stats", new EngineRequestOptions { Query = Q(("stream", 0), ("one-shot", 1)), Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false) ?? new JsonObject();
        async Task<DockerStats> One(JsonNode c)
        {
            var id = Raw.Str(c["Id"]);
            var first = await Sample(id).ConfigureAwait(false);
            if (gap > TimeSpan.Zero) await Task.Delay(gap, ct).ConfigureAwait(false);
            var second = await Sample(id).ConfigureAwait(false);
            return DockerShapes.MapStats(id, DockerShapes.ContainerName(c), first, second);
        }
        // at most StatsAtATime containers are sampled at once
        var stats = new List<DockerStats>();
        for (var i = 0; i < targets.Count; i += StatsAtATime)
            stats.AddRange(await Task.WhenAll(targets.Skip(i).Take(StatsAtATime).Select(One)).ConfigureAwait(false));
        return new StatsResponse(h.Name, Iso(), SortBy(stats, s => s.Name));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Info, disk usage, events
    // ---------------------------------------------------------------------------------------------------------

    public async Task<InfoResponse> InfoAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var infoTask = h.Client.JsonAsync("GET", "/info", null, ct);
        var versionTask = h.Client.JsonAsync("GET", "/version", null, ct);
        var listTask = RawContainersAsync(h, ct: ct);
        await Task.WhenAll(infoTask, versionTask, listTask).ConfigureAwait(false);
        var info = infoTask.Result ?? new JsonObject();
        var version = versionTask.Result ?? new JsonObject();
        var list = listTask.Result;
        int Count(string state) => list.Count(c => Raw.Str(c["State"]) == state);
        return new InfoResponse(
            h.Name,
            Raw.Str(info["ServerVersion"] ?? version["Version"]),
            Raw.Str(version["ApiVersion"]), Raw.Str(info["OperatingSystem"]), Raw.Str(info["KernelVersion"]), Raw.Str(info["Architecture"]),
            Raw.Num(info["NCPU"]), Raw.Num(info["MemTotal"]), Raw.Str(info["Name"]), Raw.Str(info["Driver"]), Raw.Str(info["DockerRootDir"]),
            new ContainerCounts(list.Count, Count("running"), Count("paused"), list.Count(c => Raw.Str(c["State"]) is not ("running" or "paused"))),
            Raw.Num(info["Images"]));
    }

    public async Task<DfResponse> DfAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var dfTask = h.Client.JsonAsync("GET", "/system/df", null, ct);
        var listTask = RawContainersAsync(h, ct: ct);
        await Task.WhenAll(dfTask, listTask).ConfigureAwait(false);
        var df = dfTask.Result ?? new JsonObject();
        var visibleIds = listTask.Result.Select(c => Raw.Str(c["Id"])).ToHashSet();
        static double Sum(IEnumerable<JsonNode> items, Func<JsonNode, double> pick) => items.Sum(i => Math.Max(0, pick(i)));
        var images = Arr(df["Images"]);
        var containers = Arr(df["Containers"]).Where(c => visibleIds.Contains(Raw.Str(c["Id"]))).ToList();
        var volumes = Arr(df["Volumes"]);
        var cache = Arr(df["BuildCache"]);
        return new DfResponse(h.Name,
            new DfUsage(images.Count, Sum(images, i => Raw.Num(i["Size"])), Sum(images.Where(i => Raw.Num(i["Containers"]) == 0), i => Raw.Num(i["Size"]))),
            new DfUsage(containers.Count, Sum(containers, c => Raw.Num(c["SizeRw"])), Sum(containers.Where(c => Raw.Str(c["State"]) is not ("running" or "paused")), c => Raw.Num(c["SizeRw"]))),
            new DfUsage(volumes.Count, Sum(volumes, v => Raw.Num(v["UsageData"]?["Size"])), Sum(volumes.Where(v => Raw.Num(v["UsageData"]?["RefCount"]) == 0), v => Raw.Num(v["UsageData"]?["Size"]))),
            new DfUsage(cache.Count, Sum(cache, c => Raw.Num(c["Size"])), Sum(cache.Where(c => !Raw.IsTrue(c["InUse"])), c => Raw.Num(c["Size"]))));
    }

    private DockerEvent MapEvent(JsonNode raw)
    {
        var attributes = new Dictionary<string, string>();
        foreach (var (k, v) in Raw.Props(raw["Actor"]?["Attributes"])) attributes[k] = Raw.Str(v);
        var files = CleanConfigFilesLabel(attributes.GetValueOrDefault(DockerShapes.ComposeProject), attributes.GetValueOrDefault(DockerShapes.ComposeConfigFiles));
        if (files == null) attributes.Remove(DockerShapes.ComposeConfigFiles);
        else attributes[DockerShapes.ComposeConfigFiles] = files;
        JsonNode? time = raw["time"];
        if (time == null && Raw.Truthy(raw["timeNano"])) time = JsonValue.Create(Raw.Num(raw["timeNano"]) / 1e9);
        return new DockerEvent
        {
            Time = DockerShapes.IsoSeconds(time),
            Type = Raw.Str(raw["Type"] ?? raw["type"]),
            Action = Raw.Str(raw["Action"] ?? raw["status"]),
            Id = Raw.Str(raw["Actor"]?["ID"] ?? raw["id"]),
            Name = Raw.Str(attributes.GetValueOrDefault("name")),
            Attributes = attributes,
        };
    }

    private List<DockerEvent> ParseEvents(string text)
    {
        var events = new List<DockerEvent>();
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonNode.Parse(line) is { } node) events.Add(MapEvent(node));
            }
            catch (JsonException)
            {
                // a partial line
            }
        }
        return events;
    }

    public async Task<EventsResponse> EventsAsync(string? hostName, int? since = null, int? limit = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var seconds = since ?? 3600;
        var max = limit ?? 200;
        if (seconds < 1 || seconds > 86400) throw new DockerEngineException(400, "since must be a whole number of seconds from 1 to 86400");
        if (max < 1 || max > 1000) throw new DockerEngineException(400, "limit must be a whole number from 1 to 1000");
        var now = Clock.ToUnixTimeSeconds();
        var res = await h.Client.RequestAsync("GET", "/events", new EngineRequestOptions { Query = Q(("since", now - seconds), ("until", now)), Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false);
        var hidden = await HiddenIdsAsync(h, ct).ConfigureAwait(false);
        var kept = ParseEvents(Encoding.UTF8.GetString(res.Body)).Where(e => !IsHiddenEvent(e, hidden)).ToList();
        // newest first; the engine's order is oldest first
        kept.Reverse();
        return new EventsResponse(h.Name, kept.Take(max).ToList());
    }

    /// <summary>Events as they happen, for <c>docker system events --follow</c>.</summary>
    public async Task FollowEventsAsync(string? hostName, int since, Action<List<DockerEvent>> onEvents, CancellationToken ct)
    {
        var h = Host(hostName);
        var now = Clock.ToUnixTimeSeconds();
        await using var stream = await h.Client.StreamAsync("GET", "/events", new EngineRequestOptions { Query = Q(("since", now - since)), Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false);
        var hidden = await HiddenIdsAsync(h, ct).ConfigureAwait(false);
        var splitter = new DockerLineSplitter(DockerStreams.MaxLine);
        var decoder = Encoding.UTF8.GetDecoder();
        var chunk = new byte[16 * 1024];
        var chars = new char[16 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (read == 0) break;
                var complete = splitter.Push(new string(chars, 0, decoder.GetChars(chunk, 0, read, chars, 0)));
                if (complete.Count == 0) continue;
                var events = ParseEvents(string.Join('\n', complete)).Where(e => !IsHiddenEvent(e, hidden)).ToList();
                if (events.Count > 0) onEvents(events);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or HttpRequestException)
        {
            // aborted or dropped
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Container actions
    // ---------------------------------------------------------------------------------------------------------

    private async Task<DockerContainer> RefreshedAsync(DockerHostContext h, string id, CancellationToken ct)
    {
        var list = Arr(await h.Client.JsonAsync("GET", "/containers/json", new EngineRequestOptions { Query = Q(("all", 1), ("filters", Filters("id", id))) }, ct).ConfigureAwait(false));
        var raw = list.FirstOrDefault(c => Raw.Str(c["Id"]) == id) ?? throw new DockerEngineException(404, $"no such container: {id}");
        return Map(raw);
    }

    private static Task RunActionAsync(DockerHostContext h, string id, string action, CancellationToken ct)
    {
        var slow = action is "stop" or "restart";
        return h.Client.RequestAsync("POST", $"/containers/{id}/{action}", new EngineRequestOptions { Allow304 = true, Timeout = slow ? TimeSpan.FromSeconds(90) : null }, ct);
    }

    public async Task<ActionResponse> ContainerActionAsync(string? hostName, string? reference, string action, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        if (!ContainerActions.Contains(action)) throw new DockerEngineException(400, $"unknown action: {action}");
        var evt = $"docker.container.{action}";
        await RefusingAsync(caller, hostName, evt, new Target("container", reference ?? ""), $"{action} container {reference}", P(("container", reference)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var raw = await ResolveAsync(h, reference, ct).ConfigureAwait(false);
        var container = Map(raw);
        var target = new Target("container", container.Name);
        var props = P(("container", container.Name), ("id", container.ShortId));
        await RefusingAsync(caller, h.Name, evt, target, $"{action} container {container.Name}", props, () =>
        {
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        await AuditedAsync<object?>(caller, h.Name, evt, target, $"{action} container {container.Name}", props, async () =>
        {
            await RunActionAsync(h, container.Id, action, ct).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        return new ActionResponse(true, await RefreshedAsync(h, container.Id, ct).ConfigureAwait(false));
    }

    public async Task<OkResponse> RemoveContainerAsync(string? hostName, string? reference, bool force = false, bool volumes = false, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.container.remove";
        await RefusingAsync(caller, hostName, evt, new Target("container", reference ?? ""), $"remove container {reference}", P(("container", reference)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        var target = new Target("container", container.Name);
        await RefusingAsync(caller, h.Name, evt, target, $"remove container {container.Name}", P(("container", container.Name), ("id", container.ShortId)), () =>
        {
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        await AuditedAsync<object?>(caller, h.Name, evt, target, $"remove container {container.Name}",
            P(("container", container.Name), ("id", container.ShortId), ("force", force), ("volumes", volumes)), async () =>
            {
                await h.Client.RequestAsync("DELETE", $"/containers/{container.Id}", new EngineRequestOptions { Query = Q(("force", force ? 1 : 0), ("v", volumes ? 1 : 0)) }, ct).ConfigureAwait(false);
                return null;
            }).ConfigureAwait(false);
        return new OkResponse();
    }

    public async Task<PruneResult> PruneContainersAsync(string? hostName = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.containers.prune";
        var target = new Target("containers", "stopped");
        await RefusingAsync(caller, hostName, evt, target, "prune stopped containers", P(), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var stopped = (await RawContainersAsync(h, true, true, ct).ConfigureAwait(false))
            .Where(c => Raw.Str(c["State"]) is "exited" or "dead" or "created" && !Map(c).Protected && !IsLocked(h.Name, Raw.Str(c["Id"]), DockerShapes.ContainerName(c))).ToList();
        return await AuditedAsync(caller, h.Name, evt, target, "prune stopped containers", P(), async () =>
        {
            var removed = new List<string>();
            double reclaimed = 0;
            foreach (var c in SortBy(stopped, DockerShapes.ContainerName))
            {
                try
                {
                    await h.Client.RequestAsync("DELETE", $"/containers/{Raw.Str(c["Id"])}", new EngineRequestOptions { Query = Q(("force", 0), ("v", 0)) }, ct).ConfigureAwait(false);
                    removed.Add(DockerShapes.ContainerName(c));
                    reclaimed += Raw.Num(c["SizeRw"]);
                }
                catch (DockerEngineException ex) when (ex.Status == 404)
                {
                    // gone already
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning("docker: prune skipped {Container}: {Message}", DockerShapes.ContainerName(c), Message(ex));
                }
            }
            return new PruneResult(removed, reclaimed);
        }, r => P(("removed", r.Removed.Count), ("reclaimedBytes", r.ReclaimedBytes))).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Exec
    // ---------------------------------------------------------------------------------------------------------

    private sealed record ExecInput(List<string> Command, string? User, string? Workdir, int Timeout);

    private static string? OptionalString(JsonNode? value, string key)
    {
        if (value == null) return null;
        if (value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 256) return s.Length == 0 ? null : s;
        throw new DockerEngineException(400, $"{key} must be a string");
    }

    private static ExecInput ValidateExec(DockerExecOptions options)
    {
        if (options.Command is not JsonArray array || array.Count == 0
            || array.Any(c => c is not JsonValue v || !v.TryGetValue<string>(out _)))
            throw new DockerEngineException(400, "command must be a non-empty array of strings");
        var command = array.Select(c => c!.GetValue<string>()).ToList();
        if (command.Count > 256 || command.Any(c => c.Length > 65536)) throw new DockerEngineException(400, "command is too long");
        var user = OptionalString(options.User, "user");
        var workdir = OptionalString(options.Workdir, "workdir");
        double timeout = 30;
        if (options.TimeoutSeconds != null)
        {
            timeout = double.NaN;
            if (options.TimeoutSeconds is JsonValue tv)
            {
                if (tv.TryGetValue<double>(out var d)) timeout = d;
                else if (tv.TryGetValue<long>(out var l)) timeout = l;
                else if (tv.TryGetValue<int>(out var n)) timeout = n;
                else if (tv.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) timeout = d;
                else if (tv.TryGetValue<bool>(out var b)) timeout = b ? 1 : 0;
            }
        }
        if (!double.IsFinite(timeout) || timeout != Math.Floor(timeout) || timeout < 1 || timeout > 300)
            throw new DockerEngineException(400, "timeoutSeconds must be a whole number from 1 to 300");
        return new ExecInput(command, user, workdir, (int)timeout);
    }

    private static string Brief(string text) => text.Length > 200 ? $"{text[..200]}…" : text;

    /// <summary>Runs a command in a container and returns its output (each stream capped at 1 MB).</summary>
    public async Task<ExecResult> ExecAsync(string? hostName, string? reference, DockerExecOptions options, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var input = ValidateExec(options);
        var text = string.Join(' ', input.Command);
        const string evt = "docker.exec.run";
        await RefusingAsync(caller, hostName, evt, new Target("container", reference ?? ""), $"run in {reference}: {Brief(text)}", P(("container", reference), ("command", input.Command)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        var target = new Target("container", container.Name);
        await RefusingAsync(caller, h.Name, evt, target, $"run in {container.Name}: {Brief(text)}", P(("container", container.Name), ("command", input.Command)), () =>
        {
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        var props = P(("container", container.Name), ("command", input.Command));
        if (input.User != null) props["user"] = input.User;
        if (input.Workdir != null) props["workdir"] = input.Workdir;
        return await AuditedAsync(caller, h.Name, evt, target, $"run in {container.Name}: {Brief(text)}", props, async () =>
        {
            var created = await h.Client.JsonAsync("POST", $"/containers/{container.Id}/exec", new EngineRequestOptions
            {
                Body = new { AttachStdout = true, AttachStderr = true, Tty = false, Cmd = input.Command, User = input.User, WorkingDir = input.Workdir },
            }, ct).ConfigureAwait(false);
            var execId = Raw.Str(created?["Id"]);
            await using var stream = await h.Client.UpgradeAsync($"/exec/{execId}/start", new { Detach = false, Tty = false }, null, ct).ConfigureAwait(false);
            var (stdout, stderr, truncated) = await CollectExecAsync(stream, input.Timeout, h.Name, ct).ConfigureAwait(false);
            return new ExecResult(await ExecExitCodeAsync(h, execId, ct).ConfigureAwait(false), stdout, stderr, truncated);
        }, r => P(("exitCode", r.ExitCode))).ConfigureAwait(false);
    }

    private const int ExecExitCodePolls = 40;

    /// <summary>The exit code of an exec, read once the engine says it is no longer running (polled 40 times, 50 ms apart; 1 when it never stops). The budget is a number of polls, not a clock: a slow answer of the engine (or a stalled process) must not use it up and turn an exec that has stopped into exit code 1.</summary>
    private static async Task<int> ExecExitCodeAsync(DockerHostContext h, string execId, CancellationToken ct)
    {
        for (var poll = 1; ; poll++)
        {
            JsonNode? inspect;
            try
            {
                inspect = await h.Client.JsonAsync("GET", $"/exec/{execId}/json", null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return 1;
            }
            if (!Raw.IsTrue(inspect?["Running"])) return (int)Raw.Num(inspect?["ExitCode"]);
            if (poll >= ExecExitCodePolls) return 1;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private static async Task<(string Stdout, string Stderr, bool Truncated)> CollectExecAsync(Stream stream, int timeoutSeconds, string host, CancellationToken ct)
    {
        var chunks = new Dictionary<DockerStreamKind, MemoryStream> { [DockerStreamKind.Stdout] = new(), [DockerStreamKind.Stderr] = new() };
        var truncated = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var decoder = new DockerFrameDecoder();
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                foreach (var frame in decoder.Push(buffer.AsSpan(0, read)))
                {
                    var kind = frame.Kind == DockerStreamKind.Stderr ? DockerStreamKind.Stderr : DockerStreamKind.Stdout;
                    var target = chunks[kind];
                    var room = ExecOutputCap - (int)target.Length;
                    if (frame.Payload.Length > room) truncated = true;
                    if (room > 0) target.Write(frame.Payload, 0, Math.Min(room, frame.Payload.Length));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DockerEngineException(504, $"the command did not finish in {timeoutSeconds} s");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or HttpRequestException)
        {
            throw new DockerEngineException(502, $"cannot reach Docker at {host}: {ex.Message}", true);
        }
        return (Encoding.UTF8.GetString(chunks[DockerStreamKind.Stdout].ToArray()), Encoding.UTF8.GetString(chunks[DockerStreamKind.Stderr].ToArray()), truncated);
    }

    /// <summary>The rules an exec must pass (not read-only, a known host and container, not protected, running): the container, else the error.</summary>
    public async Task<(string Host, DockerContainer Container)> CheckExecAsync(string? hostName, string? reference, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.exec.session";
        await RefusingAsync(caller, hostName, evt, new Target("container", reference ?? ""), $"interactive session in {reference}", P(("container", reference)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        await RefusingAsync(caller, h.Name, evt, new Target("container", container.Name), $"interactive session in {container.Name}", P(("container", container.Name)), () =>
        {
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        if (container.State == "paused") throw new DockerEngineException(409, $"container {container.Name} is paused, unpause it before exec");
        if (container.State != "running") throw new DockerEngineException(409, $"container {container.Name} is not running");
        return (h.Name, container);
    }

    /// <summary>
    /// Prepares an interactive exec session (a TTY): the rules, the container and the exec created. The socket sends the
    /// refusal as a message, and starts the exec with <see cref="StartExecSessionAsync"/> once accepted.
    /// </summary>
    public async Task<DockerPreparedExec> PrepareExecSessionAsync(string? hostName, string? reference, IReadOnlyList<string>? command = null, string? user = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.exec.session";
        await RefusingAsync(caller, hostName, evt, new Target("container", reference ?? ""), $"interactive session in {reference}", P(("container", reference)), AssertWritable).ConfigureAwait(false);
        // the same cap as the REST route
        if (user is { Length: > MaxExecUser }) throw new DockerEngineException(400, "user must be a string");
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        await RefusingAsync(caller, h.Name, evt, new Target("container", container.Name), $"interactive session in {container.Name}", P(("container", container.Name)), () =>
        {
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        if (container.State == "paused") throw new DockerEngineException(409, $"container {container.Name} is paused, unpause it before exec");
        if (container.State != "running") throw new DockerEngineException(409, $"container {container.Name} is not running");
        IReadOnlyList<string> cmd = command is { Count: > 0 } ? command : DefaultShell;
        var created = await h.Client.JsonAsync("POST", $"/containers/{container.Id}/exec", new EngineRequestOptions
        {
            Body = new { AttachStdin = true, AttachStdout = true, AttachStderr = true, Tty = true, Cmd = cmd, Env = new[] { "TERM=xterm-256color" }, User = string.IsNullOrEmpty(user) ? null : user },
        }, ct).ConfigureAwait(false);
        return new DockerPreparedExec(h.Name, container, Raw.Str(created?["Id"]), cmd, string.IsNullOrEmpty(user) ? null : user);
    }

    /// <summary>Starts a prepared exec and hands over the raw TTY stream (plus a resize and the exit code).</summary>
    public async Task<DockerExecSession> StartExecSessionAsync(DockerPreparedExec prepared, int? cols = null, int? rows = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var h = Host(prepared.Host);
        async Task Resize(int c, int r)
        {
            try
            {
                await h.Client.RequestAsync("POST", $"/exec/{prepared.ExecId}/resize", new EngineRequestOptions { Query = Q(("h", r), ("w", c)) }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the exec may have ended
            }
        }
        var props = P(("container", prepared.Container.Name), ("command", prepared.Command));
        if (prepared.User != null) props["user"] = prepared.User;
        var stream = await AuditedAsync(caller, h.Name, "docker.exec.session", new Target("container", prepared.Container.Name),
            $"interactive session in {prepared.Container.Name}: {string.Join(' ', prepared.Command)}", props,
            () => h.Client.UpgradeAsync($"/exec/{prepared.ExecId}/start", new { Detach = false, Tty = true }, null, ct)).ConfigureAwait(false);
        if (cols is > 0 && rows is > 0) await Resize(cols.Value, rows.Value).ConfigureAwait(false);
        return new DockerExecSession(stream, Resize, () => ExecExitCodeAsync(h, prepared.ExecId, CancellationToken.None));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Images
    // ---------------------------------------------------------------------------------------------------------

    public async Task<ImagesResponse> ImagesAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var rawTask = h.Client.JsonAsync("GET", "/images/json", null, ct);
        var containersTask = RawContainersAsync(h, ct: ct);
        await Task.WhenAll(rawTask, containersTask).ConfigureAwait(false);
        var containers = containersTask.Result;
        var images = Arr(rawTask.Result).Select(i =>
        {
            var tags = Arr(i["RepoTags"]).Select(t => Raw.Str(t)).Where(t => t.Length > 0 && t != "<none>:<none>").ToList();
            var id = Raw.Str(i["Id"]);
            return new DockerImage
            {
                Id = id, ShortId = DockerShapes.ShortId(id), Tags = tags, SizeBytes = Raw.Num(i["Size"]), CreatedAt = DockerShapes.IsoSeconds(i["Created"]),
                Containers = containers.Count(c => Raw.Str(c["ImageID"]) == id), Dangling = tags.Count == 0,
            };
        }).ToList();
        images.Sort((a, b) =>
        {
            var byTime = string.CompareOrdinal(b.CreatedAt ?? "", a.CreatedAt ?? "");
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Id, b.Id);
        });
        return new ImagesResponse(h.Name, images);
    }

    public async Task<ImageRemoveResponse> RemoveImageAsync(string? hostName, string? id, bool force = false, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.image.remove";
        await RefusingAsync(caller, hostName, evt, new Target("image", id ?? ""), $"remove image {id}", P(("image", id)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        if (string.IsNullOrWhiteSpace(id)) throw new DockerEngineException(400, "an image is required");
        AssertPathName("image", id);
        return await AuditedAsync(caller, h.Name, evt, new Target("image", id), $"remove image {id}", P(("image", id), ("force", force)), async () =>
        {
            var items = Arr(await h.Client.JsonAsync("DELETE", $"/images/{Uri.EscapeDataString(id)}", new EngineRequestOptions { Query = Q(("force", force ? 1 : 0)) }, ct).ConfigureAwait(false));
            return new ImageRemoveResponse(true,
                items.Where(i => Raw.Truthy(i["Untagged"])).Select(i => Raw.Str(i["Untagged"])).ToList(),
                items.Where(i => Raw.Truthy(i["Deleted"])).Select(i => Raw.Str(i["Deleted"])).ToList());
        }).ConfigureAwait(false);
    }

    public async Task<PruneResult> PruneImagesAsync(string? hostName, bool all = false, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.images.prune";
        var target = new Target("images", all ? "unused" : "dangling");
        var details = all ? "prune every unused image" : "prune dangling images";
        await RefusingAsync(caller, hostName, evt, target, details, P(("all", all)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        return await AuditedAsync(caller, h.Name, evt, target, details, P(("all", all)), async () =>
        {
            var res = await h.Client.JsonAsync("POST", "/images/prune", new EngineRequestOptions { Query = Q(("filters", Filters("dangling", all ? "false" : "true"))), Timeout = TimeSpan.FromSeconds(120) }, ct).ConfigureAwait(false);
            var removed = Arr(res?["ImagesDeleted"]).Select(i => Raw.Str(i["Untagged"] ?? i["Deleted"])).ToList();
            return new PruneResult(removed, Raw.Num(res?["SpaceReclaimed"]));
        }, r => P(("removed", r.Removed.Count), ("reclaimedBytes", r.ReclaimedBytes))).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Operations (pulls)
    // ---------------------------------------------------------------------------------------------------------

    private sealed class OperationRecord(DockerOperation op, string? key, IReadOnlyList<string>? names = null)
    {
        public DockerOperation Op { get; } = op;

        /// <summary><c>&lt;host&gt;/&lt;stack&gt;</c> of a running <c>stack-up</c>: one per stack.</summary>
        public string? Key { get; } = key;

        /// <summary><c>&lt;host&gt;/&lt;container&gt;</c> names a running create or update holds: one operation per container name.</summary>
        public IReadOnlyList<string> Names { get; } = names ?? [];
        public object Lock { get; } = new();
        public Task Done { get; set; } = Task.CompletedTask;
        public long LastProgressEvent { get; set; }
    }

    /// <summary>Compose output can quote values (<c>.env</c>, interpolation): only <c>docker:admin</c> sees the log and message of a <c>stack-up</c>.</summary>
    private DockerOperation ShownTo(DockerOperation op, DockerCaller? caller)
    {
        // a caller who is not signed in is an admin only when the plugin is allowed to serve unprotected
        var admin = caller is { Admin: true } && (caller.SignedIn || Settings.AllowUnprotected);
        if (op.Kind != "stack-up" || admin) return op;
        op.Message = null;
        op.Log = [];
        return op;
    }

    /// <summary>The operation event as sockets without <c>docker:admin</c> may see it (the plugin's event personalizer uses it).</summary>
    public QdEvent PersonalizeOperationEvent(QdEvent e, QdPrincipal? principal)
    {
        // no principal (a server that is not protected): the full log only when allowUnprotected is on
        var admin = principal == null ? Settings.AllowUnprotected : principal.Can(DockerPermissions.Admin);
        return admin ? e : OperationEventForReaders(e);
    }

    public QdEvent OperationEventForReaders(QdEvent e)
    {
        if (!e.Data.TryGetValue("kind", out var kind) || kind as string != "stack-up") return e;
        var data = new Dictionary<string, object?>(e.Data) { ["log"] = Array.Empty<string>() };
        data.Remove("message");
        return new QdEvent { Type = e.Type, Timestamp = e.Timestamp, Data = data, Audience = e.Audience };
    }

    public OperationsResponse Operations(DockerCaller? caller = null)
    {
        lock (_operationsLock)
        {
            // every running operation, then the most recent finished ones up to MaxOperations in all (newest first)
            var snapshots = _operations.Select(r => (Record: r, Op: Snapshot(r))).ToList();
            var room = Math.Max(0, MaxOperations - snapshots.Count(x => x.Op.State == "running"));
            var kept = new HashSet<OperationRecord>();
            for (var i = snapshots.Count - 1; i >= 0; i--)
            {
                if (snapshots[i].Op.State == "running") kept.Add(snapshots[i].Record);
                else if (room > 0)
                {
                    kept.Add(snapshots[i].Record);
                    room--;
                }
            }
            var list = snapshots.Where(x => kept.Contains(x.Record)).Select(x => ShownTo(x.Op, caller)).ToList();
            list.Reverse();
            return new OperationsResponse(list);
        }
    }

    private static DockerOperation Snapshot(OperationRecord r)
    {
        lock (r.Lock) return r.Op.Copy();
    }

    private OperationRecord Find(string id)
    {
        lock (_operationsLock) return _operations.FirstOrDefault(r => r.Op.Id == id) ?? throw new DockerEngineException(404, $"no such operation: {id}");
    }

    public OperationResponse Operation(string id, DockerCaller? caller = null) => new(ShownTo(Snapshot(Find(id)), caller));

    /// <summary>Resolves when the operation ended (done or failed).</summary>
    public async Task<DockerOperation> WaitOperationAsync(string id)
    {
        var record = Find(id);
        await record.Done.ConfigureAwait(false);
        return Snapshot(record);
    }

    private DockerOperation StartOperation(string kind, string title, string host, DockerCaller caller, Func<Action<Action<DockerOperation>>, Task<string?>> run, string? key = null, IReadOnlyList<string>? names = null)
    {
        OperationRecord record;
        lock (_operationsLock)
        {
            if (_operations.Count(r => Snapshot(r).State == "running") >= MaxRunningOperations)
                throw new DockerEngineException(409, $"too many operations are running ({MaxRunningOperations} at most)");
            if (key != null && IsUpdatingLocked(key)) throw new DockerEngineException(409, $"stack {key[(key.IndexOf('/') + 1)..]} is already being updated");
            var busy = names?.FirstOrDefault(n => _operations.Any(r => r.Names.Contains(n) && Snapshot(r).State == "running"));
            if (busy != null) throw new DockerEngineException(409, $"container {busy[(busy.IndexOf('/') + 1)..]} is already being updated");
            record = new OperationRecord(new DockerOperation
            {
                Id = _newId(), Kind = kind, Title = title, State = "running", StartedAt = Iso(), Progress = null,
                User = string.IsNullOrEmpty(caller.Name) ? null : caller.Name, Host = host,
            }, key, names);
            _operations.Add(record);
            // only finished records go: a running one still holds its stack and counts toward the running cap
            if (_operations.Count > MaxOperations * 2)
            {
                var excess = _operations.Count - MaxOperations;
                for (var i = 0; i < _operations.Count && excess > 0;)
                {
                    if (Snapshot(_operations[i]).State == "running") i++;
                    else
                    {
                        _operations.RemoveAt(i);
                        excess--;
                    }
                }
            }
        }
        void Emit(bool force)
        {
            var now = Environment.TickCount64;
            DockerOperation copy;
            lock (record.Lock)
            {
                if (!force && now - record.LastProgressEvent < 1000) return;
                record.LastProgressEvent = now;
                copy = record.Op.Copy();
            }
            var bus = Services.GetService<IQdEventBus>().ForSource(DockerEvents.Source);
            if (bus == null) return;
            _ = bus.PublishAsync(OperationEvent, copy, QdEventAudience.WithPermission(DockerPermissions.Read)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        // The run starts on this thread and goes on until its first real wait; what it does by then is part of the
        // operation the caller gets back (as in Node). Changes made from other threads before that snapshot is taken are
        // queued (nobody waits) and applied, in order, right after it.
        var startThread = Environment.CurrentManagedThreadId;
        var gate = new object();
        var snapshotTaken = false;
        var queued = new List<(Action<DockerOperation> Patch, bool Force)>();
        void Change(Action<DockerOperation> patch, bool force)
        {
            lock (gate)
            {
                if (!snapshotTaken && Environment.CurrentManagedThreadId != startThread)
                {
                    queued.Add((patch, force));
                    return;
                }
            }
            lock (record.Lock) patch(record.Op);
            Emit(force);
        }
        void Update(Action<DockerOperation> patch) => Change(patch, false);
        Emit(true);
        async Task RunAsync()
        {
            try
            {
                var final = await run(Update).ConfigureAwait(false);
                Change(op =>
                {
                    op.State = "done";
                    op.FinishedAt = Iso();
                    if (!string.IsNullOrEmpty(final)) op.Message = final;
                }, true);
            }
            catch (Exception ex)
            {
                Change(op =>
                {
                    op.State = "failed";
                    op.FinishedAt = Iso();
                    op.Error = Message(ex);
                }, true);
            }
        }
        record.Done = RunAsync();
        DockerOperation initial;
        bool flush;
        lock (gate)
        {
            initial = Snapshot(record);
            snapshotTaken = true;
            flush = queued.Count > 0;
            foreach (var (patch, _) in queued)
                lock (record.Lock) patch(record.Op);
        }
        if (flush) Emit(queued.Any(q => q.Force));
        return initial;
    }

    /// <summary>Pulls one image (progress as bytes of the layers) and returns the last status line.</summary>
    private async Task<string?> PullIntoAsync(DockerHostContext h, string image, Action<Action<DockerOperation>> update)
    {
        var (name, tag, _) = DockerShapes.NormalizeImageRef(image);
        var query = tag.StartsWith('@') ? Q(("fromImage", $"{name}{tag}")) : Q(("fromImage", name), ("tag", tag));
        var layers = new Dictionary<string, (double Current, double Total)>();
        string? last = null;
        string? error = null;
        var silence = Options.PullSilence ?? TimeSpan.FromSeconds(120);
        using var cts = new CancellationTokenSource();
        void Line(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            JsonNode? item;
            try { item = JsonNode.Parse(text); }
            catch (JsonException) { return; }
            if (item == null) return;
            if (Raw.Truthy(item["error"])) error = Raw.Str(item["error"]);
            if (Raw.Truthy(item["status"])) last = Raw.Str(item["status"]);
            var d = item["progressDetail"];
            if (Raw.Truthy(item["id"]) && d != null && Raw.Num(d["total"]) > 0) layers[Raw.Str(item["id"])] = (Raw.Num(d["current"]), Raw.Num(d["total"]));
            var message = last;
            if (layers.Count > 0)
            {
                double current = 0, total = 0;
                foreach (var l in layers.Values)
                {
                    current += Math.Min(l.Current, l.Total);
                    total += l.Total;
                }
                update(o =>
                {
                    o.Progress = new OperationProgress(current, total);
                    if (message != null) o.Message = message;
                });
            }
            else if (message != null) update(o => o.Message = message);
        }
        var login = RegistryFor(name);
        await using var stream = await h.Client.StreamAsync("POST", "/images/create", new EngineRequestOptions
        {
            Query = query, Timeout = TimeSpan.FromSeconds(60),
            Headers = login == null ? null : new Dictionary<string, string> { ["X-Registry-Auth"] = DockerRegistries.AuthHeader(login) },
        }, cts.Token).ConfigureAwait(false);
        var splitter = new DockerLineSplitter(DockerStreams.MaxLine);
        var decoder = Encoding.UTF8.GetDecoder();
        var chunk = new byte[16 * 1024];
        var chars = new char[16 * 1024];
        try
        {
            while (true)
            {
                // An engine that goes silent fails the pull
                cts.CancelAfter(silence);
                var read = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                foreach (var line in splitter.Push(new string(chars, 0, decoder.GetChars(chunk, 0, read, chars, 0)))) Line(line);
            }
            if (splitter.Finish() is { } rest) Line(rest);
        }
        catch (OperationCanceledException)
        {
            throw new Exception($"the engine sent nothing for {(int)Math.Round(silence.TotalSeconds)} s");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
            // A connection that closes without the end of the stream ends without a result
            throw new Exception("the engine closed the connection before the pull ended");
        }
        if (error != null) throw new Exception(error);
        return last;
    }

    /// <summary>Starts a pull in the background; the operation (202).</summary>
    public async Task<DockerOperation> PullAsync(string? hostName, JsonNode? image, DockerCaller? caller = null)
    {
        caller ??= new DockerCaller();
        if (image is not JsonValue v || !v.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) || text.Length > 512 || Regex.IsMatch(text.Trim(), @"\s"))
            throw new DockerEngineException(400, "image must be an image name, for example nginx:1.27");
        var reference = DockerShapes.NormalizeImageRef(text).Ref;
        const string evt = "docker.image.pull";
        var target = new Target("image", reference);
        await RefusingAsync(caller, hostName, evt, target, $"pull image {reference}", P(("image", reference)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        return StartOperation("pull", $"Pull {reference}", h.Name, caller, update =>
            AuditedAsync(caller, h.Name, evt, target, $"pull image {reference}", P(("image", reference)), () => PullIntoAsync(h, reference, update)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stacks
    // ---------------------------------------------------------------------------------------------------------

    private DockerStack StackOf(DockerHostContext h, string name, List<DockerContainer> containers, string? composeFile)
    {
        var running = containers.Count(c => c.State == "running");
        var first = containers.FirstOrDefault(c => c.Labels.GetValueOrDefault(DockerShapes.ComposeWorkingDir, "").Length > 0 || c.Labels.GetValueOrDefault(DockerShapes.ComposeConfigFiles, "").Length > 0);
        return new DockerStack(
            name,
            running == 0 ? "stopped" : running == containers.Count ? "running" : "partial",
            containers.Count, running,
            containers.Select(c => c.Service).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList(),
            first?.Labels.GetValueOrDefault(DockerShapes.ComposeWorkingDir) ?? "",
            ShownConfigFiles(ComposeRootsFor(h), name, SplitFiles(first?.Labels.GetValueOrDefault(DockerShapes.ComposeConfigFiles))),
            composeFile);
    }

    private static DockerStack DownStack(string name, string file) =>
        new(name, "down", 0, 0, [], Path.GetDirectoryName(file) ?? "", [file], file, false);

    public async Task<StacksResponse> StacksAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var all = await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false);
        var unavailable = await ComposeUnavailableAsync(h).ConfigureAwait(false);
        var containers = Visible(all).Select(Map).ToList();
        var groups = containers.Where(c => !string.IsNullOrEmpty(c.Stack)).GroupBy(c => c.Stack!).ToList();
        var byProject = ByProject(all);
        var stacks = groups.Select(g => StackWithContainers(h, g.Key, g.ToList(), byProject.GetValueOrDefault(g.Key) ?? [], unavailable).Stack).ToList();
        // a folder of a root with a compose file is a stack even without containers; a project whose containers are all hidden is not, nor is a folder whose file runs as a project of another name
        var roots = ComposeRootsFor(h);
        foreach (var (name, _) in DockerCompose.Discover(roots))
        {
            var file = DownStackFile(name, roots, all);
            if (file != null && !ForbiddenFolder(Path.GetDirectoryName(file.Path)!)) stacks.Add(DownStackOf(name, file, unavailable));
        }
        return new StacksResponse(h.Name, SortBy(stacks, s => s.Name));
    }

    /// <summary>The compose projects that have containers at all, hidden ones included.</summary>
    private static HashSet<string> ProjectsOf(List<JsonNode> all) =>
        all.Select(c => DockerShapes.LabelsOf(c).GetValueOrDefault(DockerShapes.ComposeProject)).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToHashSet();

    /// <summary>
    /// The compose file of the down stack that a root's folder <paramref name="name"/> stands for, or null: a project of that name has containers (hidden ones too),
    /// no root has a compose file there, or the file is already the compose file of a project with containers under another name
    /// (<c>name:</c> in the file or <c>-p</c>), so the folder is not a second, down stack.
    /// </summary>
    private FoundComposeFile? DownStackFile(string name, List<string> roots, List<JsonNode> all)
    {
        if (ProjectsOf(all).Contains(name)) return null;
        var found = RootComposeFile(name, roots);
        if (found == null) return null;
        var claimed = all.Any(c =>
        {
            var labels = DockerShapes.LabelsOf(c);
            var project = labels.GetValueOrDefault(DockerShapes.ComposeProject);
            if (string.IsNullOrEmpty(project) || project == name) return false;
            var files = (labels.GetValueOrDefault(DockerShapes.ComposeConfigFiles) ?? "").Split(',').Select(f => f.Trim()).Where(f => f.Length > 0);
            return files.Any(f => f == found.Path || RealOrText(f) == found.Real);
        });
        return claimed ? null : found;
    }

    private async Task<List<DockerContainer>> StackContainersAsync(DockerHostContext h, string name, CancellationToken ct)
    {
        var containers = (await RawContainersAsync(h, ct: ct).ConfigureAwait(false)).Select(Map).Where(c => c.Stack == name).ToList();
        if (containers.Count == 0) throw new DockerEngineException(404, $"no such stack: {name}");
        return SortBy(containers, c => c.Name);
    }

    public async Task<StackDetailResponse> StackAsync(string? hostName, string name, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var all = await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false);
        var unavailable = await ComposeUnavailableAsync(h).ConfigureAwait(false);
        var containers = Visible(all).Select(Map).Where(c => c.Stack == name).ToList();
        var roots = ComposeRootsFor(h);
        DockerStack stack;
        string? real;
        if (containers.Count > 0)
        {
            containers = SortBy(containers, c => c.Name);
            var described = StackWithContainers(h, name, containers, ByProject(all).GetValueOrDefault(name) ?? [], unavailable);
            stack = described.Stack;
            real = described.Found?.Real;
        }
        else
        {
            // no containers at all: a down stack (a project whose containers are all hidden does not exist)
            var found = DownStackFile(name, roots, all);
            if (found == null) throw new DockerEngineException(404, $"no such stack: {name}");
            stack = DownStackOf(name, found, unavailable);
            real = found.Real;
        }
        var content = real != null ? DockerCompose.Read(real, roots, DockerCompose.FileCap) : null;
        return new StackDetailResponse(h.Name, stack, containers,
            stack.ComposeFile != null && content != null ? new ComposeFile(stack.ComposeFile, content) : null);
    }

    public async Task<StackActionResponse> StackActionAsync(string? hostName, string name, string action, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        if (action is not ("start" or "stop" or "restart")) throw new DockerEngineException(400, $"unknown action: {action}");
        var evt = $"docker.stack.{action}";
        var target = new Target("stack", name);
        await RefusingAsync(caller, hostName, evt, target, $"{action} stack {name}", P(("stack", name)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var containers = await StackContainersAsync(h, name, ct).ConfigureAwait(false);
        return await AuditedAsync(caller, h.Name, evt, target, $"{action} stack {name}", P(("stack", name), ("containers", containers.Count)), async () =>
        {
            var results = await Task.WhenAll(containers.Select(async c =>
            {
                if (c.Protected) return new StackActionResult { Container = c.Name, Ok = false, Error = $"container {c.Name} is protected" };
                if (IsLocked(h.Name, c.Id, c.Name)) return new StackActionResult { Container = c.Name, Ok = false, Error = $"container {c.Name} is being updated" };
                try
                {
                    await RunActionAsync(h, c.Id, action, ct).ConfigureAwait(false);
                    return new StackActionResult { Container = c.Name, Ok = true };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new StackActionResult { Container = c.Name, Ok = false, Error = Message(ex) };
                }
            })).ConfigureAwait(false);
            return new StackActionResponse(results.All(r => r.Ok), [.. results]);
        }, r => P(("failed", r.Results.Count(x => !x.Ok)))).ConfigureAwait(false);
    }

    public async Task<DockerOperation> StackPullAsync(string? hostName, string name, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.stack.pull";
        var target = new Target("stack", name);
        await RefusingAsync(caller, hostName, evt, target, $"pull the images of stack {name}", P(("stack", name)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var containers = await StackContainersAsync(h, name, ct).ConfigureAwait(false);
        var images = containers.Select(c => c.Image).Where(i => !string.IsNullOrEmpty(i) && !Regex.IsMatch(i, "^(sha256:)?[0-9a-f]{12,64}$")).Distinct().OrderBy(i => i, StringComparer.Ordinal).ToList();
        return StartOperation("stack-pull", $"Pull stack {name}", h.Name, caller, update =>
            AuditedAsync(caller, h.Name, evt, target, $"pull the images of stack {name}", P(("stack", name), ("images", images)), async () =>
            {
                update(o => o.Progress = new OperationProgress(0, images.Count));
                for (var i = 0; i < images.Count; i++)
                {
                    var index = i;
                    update(o => o.Message = $"pulling {images[index]} ({index + 1}/{images.Count})");
                    await PullIntoAsync(h, images[i], _ => { }).ConfigureAwait(false);
                    update(o => o.Progress = new OperationProgress(index + 1, images.Count));
                }
                return images.Count > 0 ? $"pulled {images.Count} image(s)" : "no image to pull";
            }));
    }

    public async Task<StackDownResponse> StackDownAsync(string? hostName, string name, DockerCaller? caller = null, CancellationToken ct = default, JsonNode? volumes = null)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.stack.down";
        var target = new Target("stack", name);
        await RefusingAsync(caller, hostName, evt, target, $"take down stack {name}", P(("stack", name)), AssertWritable).ConfigureAwait(false);
        if (volumes != null && !(volumes is JsonValue v && v.TryGetValue<bool>(out _))) throw new DockerEngineException(400, "volumes must be true or false");
        var h = Host(hostName);
        // a stack with a compose file goes down through the compose CLI (and `volumes` removes its volumes)
        if (ComposeRootsFor(h).Count > 0)
        {
            var visible = (await RawContainersAsync(h, ct: ct).ConfigureAwait(false)).Select(Map).Where(c => c.Stack == name).ToList();
            var file = ComposeFileOf(h, name, LabelFilesOf(visible.Select(c => c.Labels)));
            if (file != null) return await ComposeDownAsync(h, name, file, Raw.IsTrue(volumes), caller, ct).ConfigureAwait(false);
        }
        // the Engine API way has no volumes to remove
        if (Raw.IsTrue(volumes)) throw new DockerEngineException(400, "volumes needs a compose file");
        var containers = await StackContainersAsync(h, name, ct).ConfigureAwait(false);
        var blocked = containers.FirstOrDefault(c => c.Protected);
        await RefusingAsync(caller, h.Name, evt, target, $"take down stack {name}", P(("stack", name)), () =>
        {
            if (blocked != null) throw new DockerEngineException(409, $"container {blocked.Name} is protected");
            var busy = containers.FirstOrDefault(c => IsLocked(h.Name, c.Id, c.Name));
            if (busy != null) throw new DockerEngineException(409, $"container {busy.Name} is being updated");
        }).ConfigureAwait(false);
        // Hidden containers are not removed and cannot be told about: with some, the stack's networks stay too
        var hasHidden = (await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false))
            .Any(c => DockerShapes.LabelsOf(c).GetValueOrDefault(DockerShapes.ComposeProject) == name && IsHiddenRaw(c));
        return await AuditedAsync(caller, h.Name, evt, target, $"take down stack {name}", P(("stack", name), ("containers", containers.Count)), async () =>
        {
            var removedContainers = new List<string>();
            var removedNetworks = new List<string>();
            var errors = new List<string>();
            foreach (var c in containers)
            {
                try
                {
                    if (c.State is "running" or "paused" or "restarting")
                    {
                        if (c.State == "paused") await RunActionAsync(h, c.Id, "unpause", ct).ConfigureAwait(false);
                        await RunActionAsync(h, c.Id, "stop", ct).ConfigureAwait(false);
                    }
                    await h.Client.RequestAsync("DELETE", $"/containers/{c.Id}", new EngineRequestOptions { Query = Q(("force", 0), ("v", 0)) }, ct).ConfigureAwait(false);
                    removedContainers.Add(c.Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"container {c.Name}: {Message(ex)}");
                }
            }
            var networks = hasHidden
                ? []
                : Arr(await h.Client.JsonAsync("GET", "/networks", new EngineRequestOptions { Query = Q(("filters", Filters("label", $"{DockerShapes.ComposeProject}={name}"))) }, ct).ConfigureAwait(false));
            foreach (var n in SortBy(networks.Where(x => !DockerShapes.BuiltinNetworks.Contains(Raw.Str(x["Name"]))), x => Raw.Str(x["Name"])))
            {
                try
                {
                    await h.Client.RequestAsync("DELETE", $"/networks/{Raw.Str(n["Id"])}", null, ct).ConfigureAwait(false);
                    removedNetworks.Add(Raw.Str(n["Name"]));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"network {Raw.Str(n["Name"])}: {Message(ex)}");
                }
            }
            return new StackDownResponse(errors.Count == 0, removedContainers, removedNetworks, errors);
        }, r => P(("removedContainers", r.RemovedContainers.Count), ("removedNetworks", r.RemovedNetworks.Count), ("errors", r.Errors.Count))).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Volumes
    // ---------------------------------------------------------------------------------------------------------

    private static DockerVolume MapVolume(JsonNode raw, HashSet<string> inUse)
    {
        var labels = new Dictionary<string, string>();
        foreach (var (k, v) in Raw.Props(raw["Labels"]).OrderBy(p => p.Key, StringComparer.Ordinal)) labels[k] = Raw.Str(v);
        return new DockerVolume
        {
            Name = Raw.Str(raw["Name"]), Driver = Raw.Str(raw["Driver"]), Mountpoint = Raw.Str(raw["Mountpoint"]), CreatedAt = DockerShapes.IsoSeconds(raw["CreatedAt"]),
            Labels = labels, Stack = labels.GetValueOrDefault(DockerShapes.ComposeProject), InUse = inUse.Contains(Raw.Str(raw["Name"])),
        };
    }

    /// <summary>Volumes used by any container, hidden ones included (so a volume of a hidden container never looks unused).</summary>
    private async Task<HashSet<string>> VolumesInUseAsync(DockerHostContext h, CancellationToken ct)
    {
        var used = new HashSet<string>();
        foreach (var c in await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false))
            foreach (var m in Arr(c["Mounts"]))
                if (Raw.Str(m["Type"]) == "volume" && Raw.Truthy(m["Name"])) used.Add(Raw.Str(m["Name"]));
        return used;
    }

    public async Task<VolumesResponse> VolumesAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var resTask = h.Client.JsonAsync("GET", "/volumes", null, ct);
        var usedTask = VolumesInUseAsync(h, ct);
        await Task.WhenAll(resTask, usedTask).ConfigureAwait(false);
        return new VolumesResponse(h.Name, SortBy(Arr(resTask.Result?["Volumes"]).Select(v => MapVolume(v, usedTask.Result)), v => v.Name));
    }

    /// <summary>A name or id of <c>.</c> or <c>..</c> would be normalised away from the engine path (<c>/volumes/..</c> is <c>/</c>): never sent.</summary>
    private static void AssertPathName(string kind, string? name)
    {
        if (name is "." or "..") throw new DockerEngineException(404, $"no such {kind}: {name}");
    }

    public async Task<VolumeResponse> VolumeAsync(string? hostName, string name, CancellationToken ct = default)
    {
        var h = Host(hostName);
        AssertPathName("volume", name);
        var rawTask = h.Client.JsonAsync("GET", $"/volumes/{Uri.EscapeDataString(name)}", null, ct);
        var allTask = AllRawContainersAsync(h, ct: ct);
        await Task.WhenAll(rawTask, allTask).ConfigureAwait(false);
        var raw = rawTask.Result ?? new JsonObject();
        var all = allTask.Result;
        var used = new HashSet<string>();
        foreach (var c in all)
            foreach (var m in Arr(c["Mounts"]))
                if (Raw.Str(m["Type"]) == "volume" && Raw.Truthy(m["Name"])) used.Add(Raw.Str(m["Name"]));
        // the containers that mount it: visible ones only (a hidden container does not exist)
        var volumeName = Raw.Str(raw["Name"]);
        var users = Visible(all).Where(c => Arr(c["Mounts"]).Any(m => Raw.Str(m["Type"]) == "volume" && Raw.Str(m["Name"]) == volumeName)).ToList();
        return new VolumeResponse(h.Name, MapVolume(raw, used),
            SortBy(users.Select(c => new VolumeUser(Raw.Str(c["Id"]), DockerShapes.ContainerName(c))), c => c.Name));
    }

    private static readonly Regex ObjectName = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,254}\z", RegexOptions.CultureInvariant);

    private static string? StringField(JsonObject body, string key) => body[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static void CheckDriver(JsonObject body)
    {
        if (body["driver"] == null) return;
        var driver = StringField(body, "driver");
        if (driver == null || driver.Trim().Length == 0 || driver.Length > 64) throw new DockerEngineException(400, "driver must be a driver name");
    }

    public async Task<VolumeCreatedResponse> CreateVolumeAsync(string? hostName, JsonObject body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var name = StringField(body, "name");
        if (name == null || !ObjectName.IsMatch(name)) throw new DockerEngineException(400, "name must start with a letter or digit and contain only letters, digits, _ . -");
        CheckDriver(body);
        JsonObject? labels = null;
        if (body["labels"] != null)
        {
            if (body["labels"] is not JsonObject l || l.Any(p => p.Value is not JsonValue v || !v.TryGetValue<string>(out _)))
                throw new DockerEngineException(400, "labels must be an object of strings");
            labels = l;
        }
        var driver = StringField(body, "driver");
        const string evt = "docker.volume.create";
        var target = new Target("volume", name);
        await RefusingAsync(caller, hostName, evt, target, $"create volume {name}", P(("volume", name)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var props = P(("volume", name));
        if (!string.IsNullOrEmpty(driver)) props["driver"] = driver;
        var raw = await AuditedAsync(caller, h.Name, evt, target, $"create volume {name}", props, () =>
            h.Client.JsonAsync("POST", "/volumes/create", new EngineRequestOptions { Body = new { Name = name, Driver = string.IsNullOrEmpty(driver) ? null : driver, Labels = labels } }, ct)).ConfigureAwait(false);
        return new VolumeCreatedResponse(MapVolume(raw ?? new JsonObject(), []));
    }

    public async Task<OkResponse> RemoveVolumeAsync(string? hostName, string name, bool force = false, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.volume.remove";
        var target = new Target("volume", name);
        await RefusingAsync(caller, hostName, evt, target, $"remove volume {name}", P(("volume", name)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        AssertPathName("volume", name);
        await AuditedAsync<object?>(caller, h.Name, evt, target, $"remove volume {name}", P(("volume", name), ("force", force)), async () =>
        {
            await h.Client.RequestAsync("DELETE", $"/volumes/{Uri.EscapeDataString(name)}", new EngineRequestOptions { Query = Q(("force", force ? 1 : 0)) }, ct).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        return new OkResponse();
    }

    public async Task<PruneResult> PruneVolumesAsync(string? hostName = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.volumes.prune";
        var target = new Target("volumes", "unused");
        await RefusingAsync(caller, hostName, evt, target, "prune unused volumes", P(), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        return await AuditedAsync(caller, h.Name, evt, target, "prune unused volumes", P(), async () =>
        {
            JsonNode? res;
            try
            {
                res = await h.Client.JsonAsync("POST", "/volumes/prune", new EngineRequestOptions { Query = Q(("filters", Filters("all", "true"))), Timeout = TimeSpan.FromSeconds(120) }, ct).ConfigureAwait(false);
            }
            catch (DockerEngineException ex) when (ex.Status == 400)
            {
                // engines before API 1.42 do not know the `all` filter (they prune every unused volume anyway)
                res = await h.Client.JsonAsync("POST", "/volumes/prune", new EngineRequestOptions { Timeout = TimeSpan.FromSeconds(120) }, ct).ConfigureAwait(false);
            }
            return new PruneResult(Arr(res?["VolumesDeleted"]).Select(v => Raw.Str(v)).ToList(), Raw.Num(res?["SpaceReclaimed"]));
        }, r => P(("removed", r.Removed.Count), ("reclaimedBytes", r.ReclaimedBytes))).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Networks
    // ---------------------------------------------------------------------------------------------------------

    private static DockerNetwork MapNetwork(JsonNode raw, List<JsonNode> containers)
    {
        var labels = DockerShapes.LabelsOf(raw);
        var id = Raw.Str(raw["Id"]);
        var count = containers.Count(c => Raw.Props(c["NetworkSettings"]?["Networks"]).Any(n => Raw.Str(n.Value?["NetworkID"]) == id));
        var name = Raw.Str(raw["Name"]);
        return new DockerNetwork
        {
            Id = id, ShortId = id.Length > 12 ? id[..12] : id, Name = name, Driver = Raw.Str(raw["Driver"]), Scope = Raw.Str(raw["Scope"]),
            Internal = Raw.IsTrue(raw["Internal"]), CreatedAt = DockerShapes.IsoSeconds(raw["Created"]),
            Subnets = Arr(raw["IPAM"]?["Config"]).Select(c => Raw.Str(c["Subnet"])).Where(s => s.Length > 0).ToList(),
            Containers = count, Stack = labels.GetValueOrDefault(DockerShapes.ComposeProject), Builtin = DockerShapes.BuiltinNetworks.Contains(name),
        };
    }

    public async Task<NetworksResponse> NetworksAsync(string? hostName = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var rawTask = h.Client.JsonAsync("GET", "/networks", null, ct);
        var containersTask = RawContainersAsync(h, ct: ct);
        await Task.WhenAll(rawTask, containersTask).ConfigureAwait(false);
        return new NetworksResponse(h.Name, SortBy(Arr(rawTask.Result).Select(n => MapNetwork(n, containersTask.Result)), n => n.Name));
    }

    public async Task<NetworkDetailResponse> NetworkAsync(string? hostName, string id, CancellationToken ct = default)
    {
        var h = Host(hostName);
        AssertPathName("network", id);
        var rawTask = h.Client.JsonAsync("GET", $"/networks/{Uri.EscapeDataString(id)}", null, ct);
        var containersTask = RawContainersAsync(h, ct: ct);
        await Task.WhenAll(rawTask, containersTask).ConfigureAwait(false);
        var raw = rawTask.Result ?? new JsonObject();
        var containers = containersTask.Result;
        var byId = containers.ToDictionary(c => Raw.Str(c["Id"]), c => c, StringComparer.Ordinal);
        var attached = Raw.Props(raw["Containers"]).Where(p => byId.ContainsKey(p.Key))
            .Select(p => new NetworkAttachment(p.Key,
                Raw.Str(p.Value?["Name"] ?? JsonValue.Create(DockerShapes.ContainerName(byId[p.Key]))),
                Regex.Replace(Raw.Str(p.Value?["IPv4Address"]), @"/\d+\z", ""))).ToList();
        return new NetworkDetailResponse(h.Name, MapNetwork(raw, containers), SortBy(attached, c => c.Name));
    }

    public async Task<NetworkCreatedResponse> CreateNetworkAsync(string? hostName, JsonObject body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var name = StringField(body, "name");
        if (name == null || !ObjectName.IsMatch(name)) throw new DockerEngineException(400, "name must start with a letter or digit and contain only letters, digits, _ . -");
        CheckDriver(body);
        if (body["internal"] != null && !(body["internal"] is JsonValue iv && iv.TryGetValue<bool>(out _))) throw new DockerEngineException(400, "internal must be true or false");
        var subnet = StringField(body, "subnet");
        if (body["subnet"] != null && (subnet == null || !Regex.IsMatch(subnet, @"^[0-9a-fA-F:.]+/\d{1,3}\z"))) throw new DockerEngineException(400, "subnet must be a CIDR, for example 10.20.0.0/24");
        var driver = StringField(body, "driver") ?? "bridge";
        var isInternal = Raw.IsTrue(body["internal"]);
        const string evt = "docker.network.create";
        var target = new Target("network", name);
        await RefusingAsync(caller, hostName, evt, target, $"create network {name}", P(("network", name)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        var props = P(("network", name), ("driver", driver), ("internal", isInternal));
        if (!string.IsNullOrEmpty(subnet)) props["subnet"] = subnet;
        var created = await AuditedAsync(caller, h.Name, evt, target, $"create network {name}", props, () =>
            h.Client.JsonAsync("POST", "/networks/create", new EngineRequestOptions
            {
                Body = new { Name = name, Driver = driver, Internal = isInternal, IPAM = string.IsNullOrEmpty(subnet) ? null : new { Config = new[] { new { Subnet = subnet } } } },
            }, ct)).ConfigureAwait(false);
        return new NetworkCreatedResponse((await NetworkAsync(h.Name, Raw.Str(created?["Id"]), ct).ConfigureAwait(false)).Network);
    }

    public async Task<OkResponse> RemoveNetworkAsync(string? hostName, string id, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.network.remove";
        await RefusingAsync(caller, hostName, evt, new Target("network", id), $"remove network {id}", P(("network", id)), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        AssertPathName("network", id);
        var raw = await h.Client.JsonAsync("GET", $"/networks/{Uri.EscapeDataString(id)}", null, ct).ConfigureAwait(false) ?? new JsonObject();
        var name = Raw.Str(raw["Name"]);
        if (DockerShapes.BuiltinNetworks.Contains(name)) throw new DockerEngineException(409, $"{name} is a built-in network");
        await AuditedAsync<object?>(caller, h.Name, evt, new Target("network", name), $"remove network {name}", P(("network", name)), async () =>
        {
            await h.Client.RequestAsync("DELETE", $"/networks/{Raw.Str(raw["Id"])}", null, ct).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        return new OkResponse();
    }

    public async Task<NetworksPruneResult> PruneNetworksAsync(string? hostName = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.networks.prune";
        var target = new Target("networks", "unused");
        await RefusingAsync(caller, hostName, evt, target, "prune unused networks", P(), AssertWritable).ConfigureAwait(false);
        var h = Host(hostName);
        return await AuditedAsync(caller, h.Name, evt, target, "prune unused networks", P(), async () =>
        {
            // Not the engine's prune: it would remove the networks of hidden and protected containers too
            var networksTask = h.Client.JsonAsync("GET", "/networks", null, ct);
            var containersTask = AllRawContainersAsync(h, ct: ct);
            await Task.WhenAll(networksTask, containersTask).ConfigureAwait(false);
            var inUse = new HashSet<string>();
            var kept = new HashSet<string>();
            foreach (var c in containersTask.Result)
            {
                var networks = Raw.Props(c["NetworkSettings"]?["Networks"]).ToList();
                var keys = networks.Select(n => n.Key).ToList();
                if (Raw.Truthy(c["HostConfig"]?["NetworkMode"])) keys.Add(Raw.Str(c["HostConfig"]?["NetworkMode"]));
                keys.AddRange(networks.Select(n => Raw.Str(n.Value?["NetworkID"])));
                var guarded = IsHiddenRaw(c) || IsProtectedRaw(c);
                foreach (var k in keys)
                {
                    if (guarded) kept.Add(k);
                    if (IsLive(Raw.Str(c["State"]))) inUse.Add(k);
                }
            }
            var removed = new List<string>();
            foreach (var n in SortBy(Arr(networksTask.Result).Where(x => !DockerShapes.BuiltinNetworks.Contains(Raw.Str(x["Name"]))), x => Raw.Str(x["Name"])))
            {
                var name = Raw.Str(n["Name"]);
                var id = Raw.Str(n["Id"]);
                if (inUse.Contains(name) || inUse.Contains(id) || kept.Contains(name) || kept.Contains(id)) continue;
                try
                {
                    await h.Client.RequestAsync("DELETE", $"/networks/{id}", null, ct).ConfigureAwait(false);
                    removed.Add(name);
                }
                catch (DockerEngineException ex) when (ex.Status == 404)
                {
                    // gone already
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger?.LogWarning("docker: prune skipped network {Network}: {Message}", name, Message(ex));
                }
            }
            return new NetworksPruneResult(removed);
        }, r => P(("removed", r.Removed.Count))).ConfigureAwait(false);
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Helpers;

namespace Qodalis.Cli.Plugin.Docker;

// Compose (contract section 12, cli-server-node's compose part of service.ts): the compose CLI of the server's machine
// starts, stops and writes the stacks whose compose files lie under composeRoots.
public sealed partial class DockerService
{
    public const string ComposeNotFound = "the docker compose CLI was not found on this server";
    public const string ServerStopped = "the server stopped";
    public const string ComposeNoRoots = "no composeRoots are set";

    private const int ComposeDownSeconds = 120;
    private const int ComposeConfigSeconds = 60;
    private const long ComposeCheckCacheMs = 60_000;
    private const int MaxComposeProcesses = 5;

    /// <summary>The only names of the server's environment the compose CLI gets besides the ones <c>composeEnv</c> lists.</summary>
    private static readonly string[] ComposeBaseEnv = ["PATH", "HOME", "USER", "LANG", "TMPDIR"];

    private readonly ComposeProcesses _composeProcesses = new();
    private readonly SemaphoreSlim _composeSlots = new(MaxComposeProcesses);
    private readonly Dictionary<string, (long At, string? Version, string? Error)> _composeCheck = [];
    private readonly Dictionary<string, Task> _composeChecking = [];
    private readonly object _composeLock = new();

    /// <summary>Stops the stats sampler and kills the compose processes that are running (the server is stopping).</summary>
    public void Dispose()
    {
        StopSampler();
        _composeProcesses.KillAll();
    }

    // ---- where the files are ------------------------------------------------------------------------------------

    /// <summary>The roots that are absolute paths (the others are ignored).</summary>
    private List<string> ComposeRoots() =>
        (Settings.ComposeRoots ?? []).Select(r => (r ?? "").Trim()).Where(r => r.Length > 0 && Path.IsPathRooted(r)).ToList();

    /// <summary>
    /// The compose file of a stack: the first of the stack's <c>config_files</c> label (only on a unix socket host, and it
    /// must pass the checks of the roots) and <c>&lt;root&gt;/&lt;name&gt;/compose.yaml|compose.yml|docker-compose.yml|docker-compose.yaml</c>
    /// (the stack folder a real folder directly under the root). <c>Real</c> is the checked path the CLI is given.
    /// </summary>
    private FoundComposeFile? ComposeFileOf(DockerHostContext h, string name, IReadOnlyList<string> configFiles)
    {
        var roots = ComposeRootsFor(h);
        if (roots.Count == 0) return null;
        var label = configFiles.FirstOrDefault();
        if (!string.IsNullOrEmpty(label) && h.Client.IsUnixSocket)
        {
            var real = DockerCompose.CheckStack(label, roots);
            if (real != null && !ForbiddenFolder(Path.GetDirectoryName(label)!)) return new FoundComposeFile(label, real);
        }
        return RootComposeFile(name, roots);
    }

    /// <summary>The roots that apply to a host: the folders belong to the hosts of <c>composeHosts</c>; no root file or <c>down</c> stack is used for another host.</summary>
    internal List<string> ComposeRootsFor(DockerHostContext h) => ComposeHostNames().Contains(h.Name) ? ComposeRoots() : [];

    private static List<string> SplitFiles(string? label) =>
        (label ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    /// <summary>The config files label of the first container that has one.</summary>
    private static List<string> LabelFilesOf(IEnumerable<IReadOnlyDictionary<string, string>> labels) =>
        SplitFiles(labels.Select(l => l.GetValueOrDefault(DockerShapes.ComposeConfigFiles)).FirstOrDefault(v => !string.IsNullOrEmpty(v)));

    private static List<string> LabelFilesOfRaw(IEnumerable<JsonNode> raw) =>
        LabelFilesOf(raw.Select(c => (IReadOnlyDictionary<string, string>)DockerShapes.LabelsOf(c)));

    // ---- the CLI -------------------------------------------------------------------------------------------------

    private List<string> ComposeWords()
    {
        var words = CliValueHelpers.SplitShellWords(string.IsNullOrWhiteSpace(Settings.ComposeCommand) ? "docker compose" : Settings.ComposeCommand.Trim()).ToList();
        return words.Count > 0 ? words : ["docker", "compose"];
    }

    private List<string> ComposeHostNames() => Settings.ComposeHosts is { } hosts ? [.. hosts] : [LocalHost];

    /// <summary>409 for a host compose may not change (<c>composeHosts</c>, default only <c>local</c>).</summary>
    private void AssertComposeHost(string name)
    {
        if (!ComposeHostNames().Contains(name)) throw new DockerEngineException(409, $"compose is not enabled for host {name}");
    }

    private string? EnvironmentVariable(string name) =>
        Options.Environment != null ? Options.Environment(name) : System.Environment.GetEnvironmentVariable(name);

    /// <summary>At most 5 compose processes run at once besides the operations; more wait.</summary>
    private async Task<T> WithComposeSlotAsync<T>(Func<Task<T>> run)
    {
        await _composeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            return await run().ConfigureAwait(false);
        }
        finally
        {
            _composeSlots.Release();
        }
    }

    /// <summary>Whether the compose CLI answers (<c>version --short</c>, 5 s, cached for 60 s, one check at a time) and the roots it works under (<see cref="ComposeAsync"/> adds the container policy).</summary>
    private async Task<ComposeInfo> ComposeStatusAsync(string? hostName = null, CancellationToken ct = default)
    {
        var roots = ComposeRoots();
        if (roots.Count == 0) return new ComposeInfo(false, null, roots, ComposeNoRoots);
        var h = Host(hostName);
        if (!ComposeHostNames().Contains(h.Name)) return new ComposeInfo(false, null, roots, $"compose is not enabled for host {h.Name}");
        var key = JsonSerializer.Serialize(new object[] { ComposeWords(), h.Name });
        // About this machine's binary: the cache of this process (`cache.Local`, the namespace `docker`), one check at a time, for 60 seconds (contract 35.5)
        if (Services.GetService<ICliCache>()?.Namespace("docker").Local is { } kept)
        {
            var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key))).Replace('+', '-').Replace('/', '_')[..32];
            var check = await kept.GetOrCreateAsync($"compose-check:{hash}", () => RunComposeCheckAsync(h), new CliCacheOptions { Ttl = (int)(ComposeCheckCacheMs / 1000) }, ct).ConfigureAwait(false);
            return check.Error != null ? new ComposeInfo(false, null, roots, check.Error) : new ComposeInfo(true, check.Version, roots, null);
        }
        Task? pending = null;
        lock (_composeLock)
        {
            if (!_composeCheck.TryGetValue(key, out var cached) || Environment.TickCount64 - cached.At > ComposeCheckCacheMs)
            {
                if (!_composeChecking.TryGetValue(key, out pending))
                {
                    pending = Task.Run(() => CheckComposeAsync(h, key));
                    _composeChecking[key] = pending;
                }
            }
        }
        if (pending != null) await pending.ConfigureAwait(false);
        (long At, string? Version, string? Error) entry;
        lock (_composeLock)
        {
            if (!_composeCheck.TryGetValue(key, out entry)) return new ComposeInfo(false, null, roots, ComposeNotFound);
        }
        return entry.Error != null ? new ComposeInfo(false, null, roots, entry.Error) : new ComposeInfo(true, entry.Version, roots, null);
    }

    /// <summary>What a compose check found: the version, or why it is not available.</summary>
    public sealed record ComposeCheckEntry(string? Version, string? Error);

    private async Task CheckComposeAsync(DockerHostContext h, string key)
    {
        try
        {
            var entry = await RunComposeCheckAsync(h).ConfigureAwait(false);
            lock (_composeLock) _composeCheck[key] = (Environment.TickCount64, entry.Version, entry.Error);
        }
        finally
        {
            lock (_composeLock) _composeChecking.Remove(key);
        }
    }

    private async Task<ComposeCheckEntry> RunComposeCheckAsync(DockerHostContext h)
    {
        List<string> argv;
        Dictionary<string, string> env;
        try
        {
            (argv, env) = ComposeInvocation(h, ["version", "--short"]);
        }
        catch (DockerEngineException ex)
        {
            // a host the CLI cannot reach (docker-compose on a TLS host): not available, with the reason
            return new ComposeCheckEntry(null, ex.Message);
        }
        var res = await WithComposeSlotAsync(() => DockerCompose.RunAsync(new ComposeRunOptions
        {
            Argv = argv, Cwd = Directory.GetCurrentDirectory(), Env = env, Timeout = TimeSpan.FromSeconds(5), Registry = _composeProcesses, Redact = TlsPaths(h),
        })).ConfigureAwait(false);
        if (res.SpawnError != null || res.TimedOut || res.ExitCode != 0)
            return new ComposeCheckEntry(null, res.SpawnError != null || res.TimedOut ? ComposeNotFound : res.Lines.LastOrDefault() ?? ComposeNotFound);
        return new ComposeCheckEntry(res.Lines.LastOrDefault() ?? "", null);
    }

    private async Task AssertComposeAsync(string? hostName)
    {
        ComposeInvocation(Host(hostName), []); // a host the CLI cannot reach (docker-compose on a TLS host) is 400
        var info = await ComposeAsync(hostName).ConfigureAwait(false);
        if (!info.Available) throw new DockerEngineException(409, info.Error ?? ComposeNotFound);
    }

    /// <summary>The CLI's environment: a few names of the server's, the ones <c>composeEnv</c> lists (never <c>DOCKER_*</c> or <c>COMPOSE_*</c>) and the fixed ones.</summary>
    private Dictionary<string, string> ComposeEnvironment(IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>();
        var listed = (Settings.ComposeEnv ?? []).Where(n => n != null && System.Text.RegularExpressions.Regex.IsMatch(n, "^[A-Za-z_][A-Za-z0-9_]*$")
            && !System.Text.RegularExpressions.Regex.IsMatch(n, "^(DOCKER_|COMPOSE_)", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        foreach (var name in ComposeBaseEnv.Concat(listed))
            if (EnvironmentVariable(name) is { } value) env[name] = value;
        env["COMPOSE_INTERACTIVE_NO_CLI"] = "1";
        env["COMPOSE_MENU"] = "false";
        env["NO_COLOR"] = "1";
        if (extra != null) foreach (var (k, v) in extra) env[k] = v;
        return env;
    }

    /// <summary>
    /// The CLI's words and the host's connection as docker's global flags: always, the default socket included, so a docker
    /// context or <c>DOCKER_HOST</c> of the server can never pick another engine (<c>docker-compose</c> gets <c>DOCKER_HOST</c>).
    /// </summary>
    private (List<string> Argv, Dictionary<string, string> Env) ComposeInvocation(DockerHostContext h, IEnumerable<string> args, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var words = ComposeWords();
        var c = h.Client.Connection;
        var target = c.Tcp ?? $"unix://{c.UnixPath}";
        if (DockerCompose.IsLegacy(words))
        {
            // docker-compose has no global connection flags: DOCKER_HOST cannot carry separate TLS files
            if (c.Tls) throw new DockerEngineException(400, "compose on a TLS host needs \"docker compose\"");
            var legacy = new Dictionary<string, string> { ["DOCKER_HOST"] = target };
            if (extraEnv != null) foreach (var (k, v) in extraEnv) legacy[k] = v;
            return ([.. words, .. args], ComposeEnvironment(legacy));
        }
        var flags = new List<string> { "--host", target };
        if (c.Tls)
        {
            flags.Add(c.TlsVerify ? "--tlsverify" : "--tls");
            if (!string.IsNullOrEmpty(c.TlsCa)) flags.AddRange(["--tlscacert", c.TlsCa]);
            if (!string.IsNullOrEmpty(c.TlsCert)) flags.AddRange(["--tlscert", c.TlsCert]);
            if (!string.IsNullOrEmpty(c.TlsKey)) flags.AddRange(["--tlskey", c.TlsKey]);
        }
        // the global flags come right after the program (`docker --host x compose ...`)
        return ([words[0], .. flags, .. words.Skip(1), .. args], ComposeEnvironment(extraEnv));
    }

    /// <summary>The TLS file paths of a host: the compose CLI can quote them in its messages, which are shown and logged without them.</summary>
    private static List<string> TlsPaths(DockerHostContext h)
    {
        var c = h.Client.Connection;
        return new[] { c.TlsCa, c.TlsCert, c.TlsKey }.Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
    }

    private static void AssertStackName(string? name)
    {
        if (name == null || !DockerCompose.StackName().IsMatch(name)) throw new DockerEngineException(400, "invalid stack name");
    }

    private bool IsUpdatingLocked(string key) => _operations.Any(r => r.Key == key && Snapshot(r).State == "running");

    private readonly HashSet<string> _stackReservations = [];

    private sealed class Reservation(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>
    /// Reserves <c>&lt;host&gt;/&lt;stack&gt;</c> for a whole change (up, down, write, delete): 409 while another change holds it
    /// or an <c>up</c> of the stack still runs. Dispose the result when the change is over.
    /// </summary>
    private IDisposable ReserveStack(DockerHostContext h, string name)
    {
        var key = $"{h.Name}/{name}";
        lock (_operationsLock)
        {
            if (_stackReservations.Contains(key) || IsUpdatingLocked(key)) throw new DockerEngineException(409, $"stack {name} is already being updated");
            _stackReservations.Add(key);
        }
        return new Reservation(() =>
        {
            lock (_operationsLock) _stackReservations.Remove(key);
        });
    }

    /// <summary>The containers of a stack as the engine lists them, hidden ones included (they decide what may be changed).</summary>
    private async Task<List<JsonNode>> StackContainersUnfilteredAsync(DockerHostContext h, string name, CancellationToken ct = default) =>
        (await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false))
            .Where(c => DockerShapes.LabelsOf(c).GetValueOrDefault(DockerShapes.ComposeProject) == name).ToList();

    /// <summary>409 when a container of the stack is protected or hidden: compose would change it.</summary>
    private void AssertStackChangeable(string name, List<JsonNode> raw, string? host = null)
    {
        var protectedOne = raw.Select(Map).FirstOrDefault(c => c.Protected);
        if (protectedOne != null) throw new DockerEngineException(409, $"container {protectedOne.Name} is protected");
        if (raw.Any(IsHiddenRaw)) throw new DockerEngineException(409, $"stack {name} has containers this plugin may not change");
        var busy = host == null ? null : raw.FirstOrDefault(c => IsLocked(host, Raw.Str(c["Id"]), DockerShapes.ContainerName(c)));
        if (busy != null) throw new DockerEngineException(409, $"container {DockerShapes.ContainerName(busy)} is being updated");
    }

    private static string Seconds(TimeSpan span) => (span.TotalMilliseconds / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Runs <c>config --format json</c> (and the <paramref name="extra"/> flags) for a compose file and parses it; the refusals are the CLI's first line (400) or a missing CLI (409).</summary>
    private async Task<(string Text, JsonNode? Config)> ComposeConfigAsync(DockerHostContext h, string name, string file, string folder, string[]? globals = null, string[]? flags = null)
    {
        var (argv, env) = ComposeInvocation(h, [$"--project-name={name}", $"--file={file}", .. globals ?? [], "config", "--format", "json", .. flags ?? []]);
        var res = await WithComposeSlotAsync(() => DockerCompose.RunAsync(new ComposeRunOptions
        {
            Argv = argv, Cwd = folder, Env = env, Timeout = TimeSpan.FromSeconds(ComposeConfigSeconds), Registry = _composeProcesses, Redact = TlsPaths(h),
        })).ConfigureAwait(false);
        if (res.Stopped) throw new DockerEngineException(503, ServerStopped);
        if (res.SpawnError != null) throw new DockerEngineException(409, ComposeNotFound);
        if (res.TimedOut) throw new DockerEngineException(504, $"compose config did not finish in {ComposeConfigSeconds} s");
        if (res.ExitCode != 0)
        {
            var text = res.Text.Trim();
            if (text.Length == 0) text = $"compose exited with code {res.ExitCode}";
            throw new DockerEngineException(400, DockerComposeRules.FirstLine(text));
        }
        try
        {
            return (res.Stdout, JsonNode.Parse(res.Stdout));
        }
        catch (System.Text.Json.JsonException)
        {
            throw new DockerEngineException(400, "compose config did not answer JSON");
        }
    }

    /// <summary>
    /// Checks a compose file before it is written or deployed: runs <c>config --format json</c> and checks every key against the
    /// allow-lists (<see cref="DockerComposeRules"/>), <c>allowPrivileged</c>, <c>container:</c> modes, bind sources (<c>bindMounts</c> or
    /// the stack's own folder, real paths, no nesting), volumes of hidden and protected containers, <c>container_name</c> and labels
    /// against hide / protect, <c>volumes_from</c>, <c>build</c>; then a second <c>config --no-env-resolution</c> for the files compose
    /// reads from the server (<c>env_file</c>, <c>label_file</c>, <c>build.dockerfile</c>). Returns the JSON that passed: <c>up</c> runs exactly that.
    /// </summary>
    private async Task<string> CheckComposeRulesAsync(DockerHostContext h, string name, string file, string folder)
    {
        var status = await ComposeStatusAsync(h.Name).ConfigureAwait(false);
        if (DockerComposeRules.ComposeTooOld(status.Version))
            throw new DockerEngineException(409, $"compose {System.Text.RegularExpressions.Regex.Replace(status.Version!, "^v", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase)} is too old (2.24 or newer)");
        var ownFolder = ForbiddenFolder(folder) ? null : StackOwnFolder(name, folder);
        var raw = (await ComposeConfigAsync(h, name, file, folder, flags: ["--no-env-resolution"]).ConfigureAwait(false)).Config;
        CheckRawPaths(raw, ownFolder, folder);
        var privateDir = MakePrivateDir();
        string checkedText;
        JsonNode? config;
        try
        {
            var inlined = InlineFiles(raw, ownFolder, folder, privateDir);
            var resolvable = Path.Combine(privateDir, "stack.json");
            WritePrivateFile(resolvable, inlined.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            (checkedText, config) = await ComposeConfigAsync(h, name, resolvable, folder, [$"--project-directory={folder}", "--env-file=/dev/null"]).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(privateDir, true); }
            catch (Exception)
            {
                // already gone
            }
        }
        var allowPrivileged = Settings.AllowPrivileged;
        var bindMounts = BindMounts();
        // the stack's own folder is a bind source only when the file's real folder is exactly <root>/<name> and the host is local
        var bindFolder = h.Name == LocalHost ? ownFolder : null;
        var localDisk = h.Name == LocalHost;
        var all = await AllRawContainersAsync(h).ConfigureAwait(false);
        var visible = Visible(all);
        var volumeNames = config?["volumes"] as JsonObject ?? new JsonObject();
        HashSet<string>? hostIdsCache = null;
        async Task<HashSet<string>> HostNetworkIdsAsync()
        {
            if (hostIdsCache != null) return hostIdsCache;
            var ids = new HashSet<string>();
            foreach (var n in Arr(await h.Client.JsonAsync("GET", "/networks").ConfigureAwait(false)))
            {
                if (Raw.Str(n["Driver"]) != "host" && Raw.Str(n["Name"]) != "host") continue;
                ids.Add(Raw.Str(n["Name"]));
                ids.Add(Raw.Str(n["Id"]));
            }
            return hostIdsCache = ids;
        }
        var networkNames = config?["networks"] as JsonObject ?? new JsonObject();
        DockerComposeRules.CheckTopLevelKeys(config, allowPrivileged);
        var binds = new List<(string Service, string Source, bool ReadOnly)>();
        foreach (var (service, node) in Raw.Props(config?["services"]))
        {
            var def = node as JsonObject ?? new JsonObject();
            var at = $"service {service}: ";
            DockerEngineException Needs(string field) => new(400, $"{at}{field} needs the allowPrivileged setting");
            DockerComposeRules.CheckServiceKeys(service, def, allowPrivileged);
            DockerComposeRules.CheckBuildKeys(service, def["build"]);
            if (!allowPrivileged)
            {
                foreach (var field in new[] { "network_mode", "pid", "ipc" })
                    if (def[field] is JsonValue hv && hv.TryGetValue<string>(out var hostMode) && hostMode == "host") throw Needs(field);
                // a network named host (or the host network's id) is the host network
                var used = def["networks"] is JsonArray na ? na.Select(x => Raw.Str(x)).ToList()
                    : def["networks"] is JsonObject no ? no.Select(kv => kv.Key).ToList() : [];
                if (used.Count > 0)
                {
                    var hostIds = await HostNetworkIdsAsync().ConfigureAwait(false);
                    foreach (var key in used)
                    {
                        var named = networkNames[key] is JsonObject nobj ? nobj["name"] : null;
                        var actual = named != null ? Raw.Str(named) : key == "host" ? "host" : $"{name}_{key}";
                        if (actual == "host" || hostIds.Contains(actual)) throw Needs("network_mode");
                    }
                }
            }
            foreach (var field in new[] { "network_mode", "pid", "ipc" })
            {
                var reference = DockerContainers.ContainerModeRef(def[field] is JsonValue mv && mv.TryGetValue<string>(out var mode) ? mode : null);
                if (reference != null) await CheckContainerModeAsync(h, field, reference, at).ConfigureAwait(false);
            }
            foreach (var m in Raw.Items(def["volumes"]))
            {
                var type = m is JsonObject ? Raw.Str(m["type"]) : "";
                if (type == "bind")
                {
                    var source = m!["source"] == null ? "" : Raw.Str(m["source"]);
                    var verdict = localDisk ? DockerContainers.ComposeSourceVerdict(source, bindMounts, bindFolder) : DockerContainers.BindAllowed(source, bindMounts) ? "ok" : "outside";
                    if (verdict == "folder") throw new DockerEngineException(400, $"{at}bind mount {source} would expose the stack folder");
                    if (verdict != "ok") throw new DockerEngineException(400, $"{at}bind mount {source} is outside the allowed folders");
                    binds.Add((service, source, Raw.IsTrue(m["read_only"])));
                }
                else if (type == "volume" && Raw.Truthy(m!["source"]))
                {
                    var source = Raw.Str(m["source"]);
                    var named = volumeNames[source] is JsonObject vo ? vo["name"] : null;
                    var actual = named != null ? Raw.Str(named) : $"{name}_{source}";
                    CheckVolumeUse(all, actual, Raw.IsTrue(m["read_only"]));
                }
            }
            CheckComposeBuild(at, def["build"], ownFolder);
            var replicasRaw = def["scale"] ?? def["deploy"]?["replicas"];
            var replicas = 1;
            if (replicasRaw != null && Raw.Num(replicasRaw, double.NaN) is var rn && !double.IsNaN(rn) && Math.Floor(rn) is var rf && rf is not 0)
                replicas = (int)Math.Min(100, Math.Max(1, rf));
            var labels = def["labels"] is JsonObject lo ? lo.ToDictionary(kv => kv.Key, kv => Raw.Str(kv.Value)) : [];
            var containerNames = def["container_name"] is JsonValue cn && cn.TryGetValue<string>(out var given) && given.Length > 0
                ? [given]
                : Enumerable.Range(1, replicas).Select(n => $"{name}-{service}-{n}").ToList();
            foreach (var containerNameOf in containerNames)
            {
                if (IsHidden(containerNameOf, labels) || IsProtected(containerNameOf, labels))
                    throw new DockerEngineException(409, $"{at}container {containerNameOf} would be hidden or protected");
            }
            foreach (var entry in Raw.Items(def["volumes_from"]))
            {
                var reference = DockerContainers.ContainerModeRef(entry is JsonValue ev && ev.TryGetValue<string>(out var text) ? text : null);
                if (reference == null) continue;
                var shown = reference.Split(':')[0];
                var target = Map(ResolveIn(visible, shown));
                AssertNotProtected(target);
                if (allowPrivileged) continue;
                var inspect = await InspectAsync(h, target.Id, default).ConfigureAwait(false);
                var allowedBinds = bindFolder != null ? bindMounts.Append(bindFolder).ToList() : bindMounts.ToList();
                if (DockerContainers.HasGatedPowers(inspect) || DockerContainers.HasBindOutside(inspect, allowedBinds)) throw Needs($"volumes_from {shown}");
            }
        }
        // no bind of the stack lies inside the source of another read-write bind of it (a container could swap that folder)
        string RealOf(string source) => localDisk ? DockerCompose.RealPath(source) ?? DockerContainers.NormalizeHostPath(source) ?? source : source;
        foreach (var inner in binds)
        {
            var innerReal = RealOf(inner.Source);
            var outer = binds.FirstOrDefault(o => !o.ReadOnly && RealOf(o.Source) != innerReal && DockerContainers.IsUnder(innerReal, RealOf(o.Source)));
            if (outer.Source != null) throw new DockerEngineException(400, $"service {inner.Service}: bind mount {inner.Source} lies inside the read-write bind {outer.Source}");
        }
        // files read at up time (build contexts, secret and config files) must not lie inside a read-write bind of the stack either
        string? InsideBind(string path)
        {
            var here = localDisk ? RealOrText(path) : path;
            string Of(string source) => localDisk ? RealOrText(source) : source;
            var outer = binds.FirstOrDefault(o => !o.ReadOnly && Of(o.Source) != here && DockerContainers.IsUnder(here, Of(o.Source)));
            return outer.Source;
        }
        foreach (var (service, node) in Raw.Props(config?["services"]))
        {
            if (node?["build"] is not JsonObject build) continue;
            var extra = build["additional_contexts"];
            var extras = extra is JsonArray ea ? ea.Select(x => Raw.Str(x)).Select(x => { var i = x.IndexOf('='); return i < 0 ? "" : x[(i + 1)..]; }).ToList()
                : extra is JsonObject eo ? eo.Select(kv => kv.Value).ToList().Select(v => v is JsonValue sv && sv.TryGetValue<string>(out var t) ? t : null).ToList() : [];
            var contexts = new List<string?> { build["context"] is JsonValue cv && cv.TryGetValue<string>(out var ctx) ? ctx : null };
            contexts.AddRange(extras);
            foreach (var path in contexts)
            {
                if (path == null || !path.StartsWith('/')) continue;
                var outer = InsideBind(path);
                if (outer != null) throw new DockerEngineException(400, $"service {service}: build context {path} lies inside the read-write bind {outer}");
            }
        }
        foreach (var (kind, entries) in new[] { ("secret", config?["secrets"]), ("config", config?["configs"]) })
        {
            foreach (var (entry, def) in Raw.Props(entries))
            {
                if (def?["file"] is not JsonValue fv || !fv.TryGetValue<string>(out var path)) continue;
                var outer = InsideBind(path);
                if (outer != null) throw new DockerEngineException(400, $"{kind} {entry}: file {path} lies inside the read-write bind {outer}");
            }
        }
        // an external network of another driver than bridge or overlay (macvlan, ipvlan, plugins) reaches the physical network
        if (!allowPrivileged)
        {
            foreach (var (key, def) in Raw.Props(networkNames))
            {
                if (!(def is JsonObject nd && nd["external"] is JsonValue ev && ev.TryGetValue<bool>(out var ext) && ext)) continue;
                var external = nd["name"] != null ? Raw.Str(nd["name"]) : key;
                var driver = await NetworkDriverAsync(h, external).ConfigureAwait(false);
                if (driver != null) RefuseNetworkDriver(external, driver);
            }
        }
        DockerComposeRules.CheckVolumeEntries(config?["volumes"], allowPrivileged);
        DockerComposeRules.CheckNetworkEntries(config?["networks"], allowPrivileged);
        // secrets and configs with a file are bind mounts of the server's disk
        foreach (var (kind, entries) in new[] { ("secret", config?["secrets"]), ("config", config?["configs"]) })
        {
            foreach (var (entry, def) in Raw.Props(entries))
            {
                if (def?["file"] is JsonValue fv && fv.TryGetValue<string>(out var secretFile)
                    && !(localDisk ? DockerContainers.ComposeSourceAllowed(secretFile, bindMounts, bindFolder) : DockerContainers.BindAllowed(secretFile, bindMounts)))
                    throw new DockerEngineException(400, $"{kind} {entry}: file {secretFile} is outside the allowed folders");
            }
        }
        return checkedText;
    }

    private static void WritePrivateFile(string path, string content)
    {
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        stream.Write(new UTF8Encoding(false).GetBytes(content));
        stream.Flush();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private const int InlineCap = 1024 * 1024;

    /// <summary>The Dockerfile a <c>build</c> reads: <c>dockerfile</c> joined to the context (default <c>Dockerfile</c>), null with <c>dockerfile_inline</c> or without a build.</summary>
    private static string? DockerfilePathOf(JsonNode? build, string folder)
    {
        if (build is not JsonObject b || b.ContainsKey("dockerfile_inline")) return null;
        var dockerfile = b["dockerfile"] is JsonValue dv && dv.TryGetValue<string>(out var d) && d.Length > 0 ? d : "Dockerfile";
        if (dockerfile.StartsWith('/')) return dockerfile;
        var context = b["context"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : folder;
        return Path.GetFullPath(Path.Join(context, dockerfile));
    }

    /// <summary>
    /// The text of a file a stack names, read safely: a final symbolic link is refused (before opening, even when it points inside the
    /// stack folder), the file is opened with sharing, checked on the open handle (regular, 1 MB at most), its real path checked again
    /// under the stack folder and against the open handle (same device and inode, so a swap between the check and the read is caught),
    /// then read from that handle. A missing optional file is null.
    /// </summary>
    /// <remarks>
    /// The identity check uses libc <c>stat</c>/<c>fstat</c> (<see cref="DockerUnixStat"/>). Where those are unavailable (Windows, another
    /// platform, an old libc) it falls back to the length and modification time of the open handle against the real path's, which
    /// catches most swaps but not one that keeps both.
    /// </remarks>
    private static string? ReadSafe(string path, string key, string service, bool optional, string? ownFolder)
    {
        DockerEngineException Outside() => new(400, $"service {service}: {key} {path} is outside the stack folder");
        DockerEngineException NotFile() => new(400, $"service {service}: {key} {path} is not a file of 1 MB or less");
        try
        {
            // a final link is refused as the open without following it would be (a dangling one too)
            if (new FileInfo(path).LinkTarget != null) throw Outside();
        }
        catch (DockerEngineException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Outside();
        }
        if (Directory.Exists(path)) throw NotFile();
        if (!File.Exists(path))
        {
            if (optional && !DirectoryOfPathIsFile(path)) return null;
            throw Outside();
        }
        // a FIFO or device would block or never end: only regular files are opened
        if (DockerUnixStat.Stat(path) is { IsRegular: false }) throw NotFile();
        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && optional)
        {
            return null;
        }
        catch (Exception)
        {
            throw Outside();
        }
        using (stream)
        {
            var handle = DockerUnixStat.Fstat((int)stream.SafeFileHandle.DangerousGetHandle());
            if (handle is { IsRegular: false } || stream.Length > InlineCap) throw NotFile();
            var real = DockerCompose.RealPath(path);
            if (real == null || ownFolder == null || !DockerContainers.IsUnder(real, ownFolder)) throw Outside();
            bool same;
            if (handle is { } h && DockerUnixStat.Stat(real) is { } onDisk) same = onDisk.Device == h.Device && onDisk.Inode == h.Inode;
            else
            {
                var info = new FileInfo(real);
                same = info.Exists && info.Length == stream.Length && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == info.LastWriteTimeUtc;
            }
            if (!same) throw Outside();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), true, 4096, leaveOpen: true);
            return reader.ReadToEnd();
        }
    }

    /// <summary>Whether some parent of the path is a file (the path then cannot exist: not a plain "missing").</summary>
    private static bool DirectoryOfPathIsFile(string path)
    {
        for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            if (File.Exists(dir)) return true;
        return false;
    }

    /// <summary>Text that goes into the configuration that is resolved again: every <c>$</c> doubled, so compose does not interpolate it.</summary>
    private static string Literal(string text) => text.Replace("$", "$$", StringComparison.Ordinal);

    /// <summary>The files <c>up</c> would read on the server (<c>env_file</c>, <c>label_file</c>, <c>build.dockerfile</c>): each must resolve under the stack's own folder.</summary>
    private static void CheckRawPaths(JsonNode? raw, string? ownFolder, string folder)
    {
        foreach (var (service, node) in Raw.Props(raw?["services"]))
        {
            var def = node as JsonObject;
            void CheckPath(string key, string path, bool optional = false)
            {
                if (path.Length == 0) return;
                var real = DockerCompose.RealPath(path);
                if (real == null && optional) return;
                if (real == null || ownFolder == null || !DockerContainers.IsUnder(real, ownFolder)) throw new DockerEngineException(400, $"service {service}: {key} {path} is outside the stack folder");
            }
            foreach (var key in new[] { "env_file", "label_file" })
            {
                var list = def?[key];
                foreach (var entry in list is JsonArray la ? la.ToList() : list == null ? [] : new List<JsonNode?> { list })
                {
                    if (entry is JsonValue ev && ev.TryGetValue<string>(out var text)) CheckPath(key, text);
                    else if (entry is JsonObject eo && eo["path"] is JsonValue pv && pv.TryGetValue<string>(out var p))
                        CheckPath(key, p, eo["required"] is JsonValue rv && rv.TryGetValue<bool>(out var required) && !required);
                }
            }
            // the context first (a Dockerfile outside the stack is then reported as the context)
            CheckComposeBuild($"service {service}: ", def?["build"], ownFolder);
            var dockerfile = DockerfilePathOf(def?["build"], folder);
            if (dockerfile != null) CheckPath("build.dockerfile", dockerfile);
        }
    }

    /// <summary>What <c>up</c> would read again, put into the configuration that is resolved and run: each <c>label_file</c> merged into <c>labels</c> (the explicit labels win) and removed, the Dockerfile (real path, 1 MB at most) into <c>build.dockerfile_inline</c> with <c>dockerfile</c> removed.</summary>
    private static JsonNode InlineFiles(JsonNode? raw, string? ownFolder, string folder, string privateDir)
    {
        var config = raw?.DeepClone() ?? new JsonObject();
        foreach (var (service, node) in Raw.Props(config["services"]))
        {
            if (node is not JsonObject def) continue;
            // env files are read the same safe way and copied into the private folder: the second config reads nothing from the stack folder
            if (def.ContainsKey("env_file") && def["env_file"] is { } envFiles)
            {
                var copies = new JsonArray();
                var n = 0;
                foreach (var entry in envFiles is JsonArray ea ? ea.ToList() : [envFiles])
                {
                    var path = entry is JsonValue ev && ev.TryGetValue<string>(out var text) ? text : entry is JsonObject eo && eo["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
                    if (path == null) continue;
                    var required = entry is JsonObject ro && ro["required"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && !r;
                    var content = ReadSafe(path, "env_file", service, required, ownFolder);
                    if (content == null) continue;
                    var copy = Path.Combine(privateDir, $"env-{System.Text.RegularExpressions.Regex.Replace(service, "[^A-Za-z0-9_.-]", "_")}-{n++}");
                    WritePrivateFile(copy, content);
                    if (entry is JsonObject co)
                    {
                        var clone = (JsonObject)co.DeepClone();
                        clone["path"] = copy;
                        copies.Add(clone);
                    }
                    else copies.Add(new JsonObject { ["path"] = copy });
                }
                if (copies.Count > 0) def["env_file"] = copies;
                else def.Remove("env_file");
            }
            if (def.ContainsKey("label_file"))
            {
                var list = def["label_file"];
                var labels = new JsonObject();
                foreach (var entry in list is JsonArray la ? la.ToList() : list == null ? [] : new List<JsonNode?> { list })
                {
                    var path = entry is JsonValue ev && ev.TryGetValue<string>(out var text) ? text : entry is JsonObject eo && eo["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p : null;
                    if (path == null) continue;
                    var optional = entry is JsonObject ro && ro["required"] is JsonValue rv && rv.TryGetValue<bool>(out var required) && !required;
                    var content = ReadSafe(path, "label_file", service, optional, ownFolder);
                    foreach (var line in content == null ? [] : System.Text.RegularExpressions.Regex.Split(content, "\r?\n"))
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*([^#=\s][^=]*?)\s*=\s*(.*)$");
                        if (m.Success) labels[m.Groups[1].Value] = Literal(m.Groups[2].Value);
                    }
                }
                if (def["labels"] is JsonObject explicitLabels)
                    foreach (var (k, v) in explicitLabels) labels[k] = v?.DeepClone();
                def["labels"] = labels;
                def.Remove("label_file");
            }
            if (def["build"] is JsonObject build)
            {
                if (!build.ContainsKey("dockerfile_inline"))
                {
                    var path = DockerfilePathOf(build, folder);
                    if (path != null) build["dockerfile_inline"] = Literal(ReadSafe(path, "build.dockerfile", service, false, ownFolder) ?? "");
                }
                build.Remove("dockerfile");
            }
        }
        return config;
    }

    /// <summary>The real folder of the stack when it is exactly <c>&lt;root&gt;/&lt;name&gt;</c> (a root's real path), else null.</summary>
    private string? StackOwnFolder(string name, string folder)
    {
        var real = DockerCompose.RealPath(folder);
        if (real == null) return null;
        return ComposeRoots().Any(r => DockerCompose.RealPath(r) is { } rr && Path.Join(rr, name) == real) ? real : null;
    }

    /// <summary>Compose <c>build</c>: the context and <c>additional_contexts</c> under the stack's own folder; <c>ssh</c>, <c>secrets</c>, <c>entitlements</c>, <c>privileged</c> and <c>network: host</c> are refused.</summary>
    private static void CheckComposeBuild(string at, JsonNode? build, string? ownFolder)
    {
        if (build == null) return;
        var def = build is JsonObject o ? o : build is JsonValue bv && bv.TryGetValue<string>(out var contextText) ? new JsonObject { ["context"] = contextText } : new JsonObject();
        static bool Present(JsonNode? v) => v switch
        {
            JsonArray a => a.Count > 0,
            JsonObject obj => obj.Count > 0,
            JsonValue val => Raw.Truthy(val),
            _ => false,
        };
        foreach (var field in new[] { "ssh", "secrets", "entitlements" })
            if (Present(def[field])) throw new DockerEngineException(400, $"{at}build.{field} is not allowed");
        if (Raw.IsTrue(def["privileged"])) throw new DockerEngineException(400, $"{at}build.privileged is not allowed");
        if (def["network"] is JsonValue nv && nv.TryGetValue<string>(out var network) && network == "host") throw new DockerEngineException(400, $"{at}build.network is not allowed");
        bool Inside(string? path)
        {
            if (path == null || ownFolder == null) return false;
            var real = DockerCompose.RealPath(path);
            return real != null && DockerContainers.IsUnder(real, ownFolder);
        }
        // a context that is not a string cannot be a path
        string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        var paths = new List<(string? Path, string Shown)> { def["context"] == null ? (ownFolder, ownFolder ?? "undefined") : (Text(def["context"]), Raw.Str(def["context"])) };
        var extra = def["additional_contexts"];
        var extras = extra is JsonArray ea ? ea.Select(x => Raw.Str(x)).Select(x => { var i = x.IndexOf('='); return i < 0 ? "" : x[(i + 1)..]; }).ToList()
            : extra is JsonObject eo ? eo.Select(kv => Raw.Str(kv.Value)).ToList() : [];
        foreach (var x in extras.Where(x => !(x.StartsWith("service:", StringComparison.Ordinal) || x.StartsWith("docker-image://", StringComparison.Ordinal))))
            paths.Add((x, x));
        foreach (var (path, shown) in paths)
        {
            if (!Inside(path)) throw new DockerEngineException(400, $"{at}build context {shown} is outside the stack folder");
        }
    }

    /// <summary>Throws when a compose run failed: not started, over its time, or an exit code other than 0.</summary>
    private static void ComposeOutcome(ComposeRunResult res, string timeoutText)
    {
        if (res.Stopped) throw new Exception(ServerStopped);
        if (res.SpawnError != null) throw new Exception(ComposeNotFound);
        if (res.TimedOut) throw new Exception(timeoutText);
        if (res.ExitCode != 0) throw new Exception($"compose exited with code {res.ExitCode}");
    }

    // ---- up ---------------------------------------------------------------------------------------------------------

    /// <summary>Runs compose <c>up</c> of a stack in the background (kind <c>stack-up</c>); the operation (202).</summary>
    public async Task<DockerOperation> UpStackAsync(string? hostName, string name, JsonObject? body = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        body ??= [];
        const string evt = "docker.stack.up";
        var target = new Target("stack", name);
        var details = $"deploy stack {name}";
        await RefusingAsync(caller, hostName, evt, target, details, P(("stack", name)), AssertWritable).ConfigureAwait(false);
        AssertStackName(name);
        var pullNode = body["pull"];
        if (body.ContainsKey("pull") && !(pullNode is JsonValue pv && pv.TryGetValue<bool>(out _))) throw new DockerEngineException(400, "pull must be true or false");
        var fileNode = body["file"];
        if (body.ContainsKey("file") && !(fileNode is JsonValue fv && fv.TryGetValue<string>(out _))) throw new DockerEngineException(400, "file must be a path");
        var pull = Raw.IsTrue(pullNode);
        var h = Host(hostName);
        using var reservation = ReserveStack(h, name);
        AssertComposeHost(h.Name);
        await AssertComposeAsync(h.Name).ConfigureAwait(false);
        ComposeInvocation(h, []); // a host the CLI cannot reach (docker-compose on a TLS host) is 400 before anything runs
        var raw = await StackContainersUnfilteredAsync(h, name, ct).ConfigureAwait(false);
        await RefusingAsync(caller, h.Name, evt, target, details, P(("stack", name)), () => AssertStackChangeable(name, raw, h.Name)).ConfigureAwait(false);
        var found = ComposeFileOf(h, name, LabelFilesOfRaw(raw));
        var file = found?.Path;
        var real = found?.Real;
        if (file == null && body.ContainsKey("file"))
        {
            // `file` is only for a stack that has no file by the rule, and it must pass the same checks
            var given = fileNode!.GetValue<string>();
            real = DockerCompose.CheckStack(given, ComposeRoots());
            if (real != null && ForbiddenFolder(Path.GetDirectoryName(given)!)) real = null;
            if (real == null) throw new DockerEngineException(400, "file must be a compose file under composeRoots");
            file = given;
        }
        if (file == null || real == null) throw new DockerEngineException(400, $"stack {name} has no compose file under composeRoots");
        var checkedConfig = "";
        try
        {
            checkedConfig = await CheckComposeRulesAsync(h, name, real, Path.GetDirectoryName(real)!).ConfigureAwait(false);
        }
        catch (Exception err)
        {
            await RefusingAsync(caller, h.Name, evt, target, details, P(("stack", name)), () => throw err).ConfigureAwait(false);
            throw;
        }
        var limit = Options.ComposeTimeout ?? TimeSpan.FromSeconds(Math.Min(3600, Math.Max(10, Settings.ComposeTimeoutSeconds > 0 ? Settings.ComposeTimeoutSeconds : 900)));
        // `up` runs exactly the configuration that was checked: from a private temporary file outside the stack folder, with the
        // stack folder as project directory and no .env (a container could rewrite the compose file, .env or included files meanwhile)
        var privateDir = MakePrivateDir();
        void CleanPrivate()
        {
            try { Directory.Delete(privateDir, true); }
            catch (Exception)
            {
                // already gone
            }
        }
        var runFile = real;
        var shownFile = file;
        (List<string> Argv, Dictionary<string, string> Env) invocation;
        var secrets = new List<string>();
        try
        {
            var privateFile = Path.Combine(privateDir, "compose.json");
            WritePrivateFile(privateFile, checkedConfig);
            // the registry logins go to compose as a docker config folder inside the private folder (removed with it): the pulls and builds of `up` use them
            var dockerConfig = WriteDockerConfig(privateDir);
            secrets = dockerConfig?.Secrets ?? [];
            var args = new List<string>
            {
                $"--project-name={name}", $"--file={privateFile}", $"--project-directory={Path.GetDirectoryName(runFile)}", "--env-file=/dev/null",
                "up", "-d", "--remove-orphans",
            };
            if (pull) args.AddRange(["--pull", "always"]);
            invocation = ComposeInvocation(h, args, dockerConfig == null ? null : new Dictionary<string, string> { ["DOCKER_CONFIG"] = dockerConfig.Folder });
        }
        catch
        {
            CleanPrivate();
            throw;
        }
        try
        {
            return StartOperation("stack-up", $"Deploy stack {name}", h.Name, caller, update =>
                AuditedAsync(caller, h.Name, evt, target, details, P(("stack", name), ("file", shownFile), ("pull", pull)), async () =>
                {
                    var res = await DockerCompose.RunAsync(new ComposeRunOptions
                    {
                        Argv = invocation.Argv,
                        Cwd = Path.GetDirectoryName(runFile)!,
                        Env = invocation.Env,
                        Timeout = limit,
                        Registry = _composeProcesses,
                        Redact = TlsPaths(h),
                        Secrets = secrets,
                        OnLines = lines => update(o =>
                        {
                            o.Log = lines;
                            if (lines.Count > 0) o.Message = lines[^1];
                        }),
                    }).ConfigureAwait(false);
                    update(o => o.Log = res.Lines);
                    ComposeOutcome(res, $"compose did not finish in {Seconds(limit)} s");
                    return res.Lines.LastOrDefault();
                }).ContinueWith(t =>
                {
                    CleanPrivate();
                    return t.GetAwaiter().GetResult();
                }, TaskScheduler.Default), $"{h.Name}/{name}");
        }
        catch
        {
            CleanPrivate();
            throw;
        }
    }

    // ---- write --------------------------------------------------------------------------------------------------------

    private static int ModeOf(string path) => (int)File.GetUnixFileMode(path) & 0x1FF;

    /// <summary>Writes the compose file of a stack (the existing one, or <c>&lt;first usable root&gt;/&lt;name&gt;/compose.yaml</c>) after <c>config --quiet</c> accepted it.</summary>
    public async Task<StackWriteResponse> WriteStackComposeAsync(string? hostName, string name, JsonObject? body = null, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        body ??= [];
        const string evt = "docker.stack.compose.write";
        var target = new Target("stack", name);
        var details = $"write the compose file of stack {name}";
        await RefusingAsync(caller, hostName, evt, target, details, P(("stack", name)), AssertWritable).ConfigureAwait(false);
        AssertStackName(name);
        if (body["content"] is not JsonValue cv || !cv.TryGetValue<string>(out var content) || content.Trim().Length == 0)
            throw new DockerEngineException(400, "content must be the compose file as text");
        if (Encoding.UTF8.GetByteCount(content) > DockerCompose.FileCap) throw new DockerEngineException(400, "the compose file is too large (256 KB at most)");
        var h = Host(hostName);
        using var reservation = ReserveStack(h, name);
        AssertComposeHost(h.Name);
        await AssertComposeAsync(h.Name).ConfigureAwait(false);
        var roots = ComposeRoots();
        // refused like `up`: a protected container, or hidden ones, of the stack (a write would change what the next `up` does to them)
        var unfiltered = await StackContainersUnfilteredAsync(h, name, ct).ConfigureAwait(false);
        await RefusingAsync(caller, h.Name, evt, target, details, P(("stack", name)), () => AssertStackChangeable(name, unfiltered, h.Name)).ConfigureAwait(false);
        var visible = (await RawContainersAsync(h, ct: ct).ConfigureAwait(false)).Select(Map).Where(c => c.Stack == name).ToList();
        var existing = ComposeFileOf(h, name, LabelFilesOf(visible.Select(c => (IReadOnlyDictionary<string, string>)c.Labels)));
        // a new stack goes under the first root that exists
        var root = existing != null ? null : roots.FirstOrDefault(Directory.Exists);
        if (existing == null && root == null) throw new DockerEngineException(409, ComposeNoRoots);
        var targetPath = existing != null ? existing.Path : Path.Combine(root!, name, "compose.yaml");
        var shown = targetPath;
        var folder = Path.GetDirectoryName(targetPath)!;
        await AuditedAsync(caller, h.Name, evt, target, details, P(("stack", name), ("file", shown)), async () =>
        {
            var created = false;
            string? temp = null;
            void Cleanup()
            {
                if (temp != null)
                {
                    try { File.Delete(temp); }
                    catch (Exception)
                    {
                        // already gone
                    }
                }
                // a folder this call made goes again when anything after it failed
                if (created)
                {
                    try { Directory.Delete(folder); }
                    catch (Exception)
                    {
                        // not empty
                    }
                }
            }
            try
            {
                if (existing == null && !Directory.Exists(folder) && !File.Exists(folder) && new DirectoryInfo(folder).LinkTarget == null)
                {
                    try
                    {
                        Directory.CreateDirectory(folder);
                        created = true;
                    }
                    catch (Exception)
                    {
                        throw new DockerEngineException(500, $"cannot create the folder of stack {name}");
                    }
                }
                // the folder and the target are never links, and the folder's real path is under a root
                if (!DockerCompose.IsPlainFolderUnderRoot(folder, roots) || ForbiddenFolder(folder)) throw new DockerEngineException(400, "the folder of the compose file is not a plain folder under composeRoots");
                var mode = Convert.ToInt32("644", 8);
                var info = new FileInfo(targetPath);
                if (info.LinkTarget != null) throw new DockerEngineException(400, "the compose file is a symbolic link");
                if (info.Exists && !OperatingSystem.IsWindows()) mode = ModeOf(targetPath); // a replaced file keeps its permissions
                // the CLI is given the real path of the folder it works in
                var realFolder = DockerCompose.RealPath(folder)!;
                var id = new string(_newId().Where(char.IsAsciiLetterOrDigit).ToArray());
                temp = Path.Combine(realFolder, $".qcli-{name}-{id[..Math.Min(12, id.Length)]}.yaml");
                using (var stream = new FileStream(temp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = OperatingSystem.IsWindows() ? null : (UnixFileMode)mode,
                }))
                {
                    stream.Write(new UTF8Encoding(false).GetBytes(content));
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, (UnixFileMode)mode);
                var (argv, env) = ComposeInvocation(h, [$"--project-name={name}", $"--file={temp}", "config", "--quiet"]);
                var tempFile = temp;
                var res = await WithComposeSlotAsync(() => DockerCompose.RunAsync(new ComposeRunOptions
                {
                    Argv = argv, Cwd = realFolder, Env = env, Timeout = TimeSpan.FromSeconds(ComposeConfigSeconds), Registry = _composeProcesses, Redact = TlsPaths(h),
                })).ConfigureAwait(false);
                if (res.Stopped) throw new DockerEngineException(503, ServerStopped);
                if (res.SpawnError != null) throw new DockerEngineException(409, ComposeNotFound);
                if (res.TimedOut) throw new DockerEngineException(504, $"compose config did not finish in {ComposeConfigSeconds} s");
                if (res.ExitCode != 0)
                {
                    // the caller sees compose's message; the audit log only the exit code (the message can quote values)
                    var temps = new[] { tempFile, Path.Combine(folder, Path.GetFileName(tempFile)), Path.Combine(realFolder, Path.GetFileName(tempFile)) }.Distinct();
                    var message = temps.Aggregate(res.Text.Trim(), (t, x) => t.Replace(x, "compose.yaml"));
                    if (message.Length == 0) message = $"compose exited with code {res.ExitCode}";
                    throw new DockerEngineException(400, DockerComposeRules.FirstLine(message)) { AuditText = $"compose exited with code {res.ExitCode}" };
                }
                await CheckComposeRulesAsync(h, name, tempFile, realFolder).ConfigureAwait(false);
                File.Move(tempFile, Path.Combine(realFolder, Path.GetFileName(targetPath)), overwrite: true);
                temp = null;
                return true;
            }
            catch
            {
                Cleanup();
                throw;
            }
        }).ConfigureAwait(false);
        var result = await StackAsync(hostName, name, ct).ConfigureAwait(false);
        return new StackWriteResponse(result.Stack, result.ComposeFile ?? new ComposeFile(shown, content));
    }

    // ---- delete -------------------------------------------------------------------------------------------------------

    /// <summary>Removes the compose file (not the folder) of a stack that has no containers.</summary>
    public async Task<OkResponse> DeleteStackComposeAsync(string? hostName, string name, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.stack.compose.remove";
        var target = new Target("stack", name);
        var details = $"remove the compose file of stack {name}";
        await RefusingAsync(caller, hostName, evt, target, details, P(("stack", name)), AssertWritable).ConfigureAwait(false);
        AssertStackName(name);
        var h = Host(hostName);
        using var reservation = ReserveStack(h, name);
        AssertComposeHost(h.Name);
        await AssertComposeAsync(h.Name).ConfigureAwait(false);
        var raw = await StackContainersUnfilteredAsync(h, name, ct).ConfigureAwait(false);
        await RefusingAsync(caller, h.Name, evt, target, details, P(("stack", name)), () => AssertStackChangeable(name, raw, h.Name)).ConfigureAwait(false);
        if (raw.Count > 0) throw new DockerEngineException(409, $"stack {name} still has containers");
        var file = RootComposeFile(name, ComposeRoots()) ?? throw new DockerEngineException(404, $"stack {name} has no compose file under composeRoots");
        await AuditedAsync(caller, h.Name, evt, target, details, P(("stack", name), ("file", file.Path)), () =>
        {
            File.Delete(file.Path);
            return Task.FromResult(true);
        }).ConfigureAwait(false);
        return new OkResponse();
    }

    // ---- down ---------------------------------------------------------------------------------------------------------

    /// <summary><c>compose down</c> of a stack with a file; the answer lists what the engine no longer has (containers and networks of the project, before and after).</summary>
    private async Task<StackDownResponse> ComposeDownAsync(DockerHostContext h, string name, FoundComposeFile file, bool volumes, DockerCaller caller, CancellationToken ct)
    {
        const string evt = "docker.stack.down";
        var target = new Target("stack", name);
        var details = $"take down stack {name}";
        AssertStackName(name);
        using var reservation = ReserveStack(h, name);
        AssertComposeHost(h.Name);
        await AssertComposeAsync(h.Name).ConfigureAwait(false);
        var raw = await StackContainersUnfilteredAsync(h, name, ct).ConfigureAwait(false);
        await RefusingAsync(caller, h.Name, evt, target, details, P(("stack", name)), () => AssertStackChangeable(name, raw, h.Name)).ConfigureAwait(false);
        var args = new List<string> { $"--project-name={name}", $"--file={file.Real}", "down" };
        if (volumes) args.Add("--volumes");
        var (argv, env) = ComposeInvocation(h, args);
        async Task<(List<string> Containers, List<string> Networks)> Lists()
        {
            var containers = (await StackContainersUnfilteredAsync(h, name, ct).ConfigureAwait(false)).Select(DockerShapes.ContainerName).ToList();
            var networks = Arr(await h.Client.JsonAsync("GET", "/networks", new EngineRequestOptions { Query = Q(("filters", Filters("label", $"{DockerShapes.ComposeProject}={name}"))) }, ct).ConfigureAwait(false))
                .Select(n => Raw.Str(n["Name"])).Where(n => !DockerShapes.BuiltinNetworks.Contains(n)).ToList();
            return (containers, networks);
        }
        return await AuditedAsync(caller, h.Name, evt, target, details, P(("stack", name), ("containers", raw.Count), ("compose", true), ("volumes", volumes)), async () =>
        {
            var before = await Lists().ConfigureAwait(false);
            var limit = Options.ComposeDownTimeout ?? TimeSpan.FromSeconds(ComposeDownSeconds);
            var res = await WithComposeSlotAsync(() => DockerCompose.RunAsync(new ComposeRunOptions
            {
                Argv = argv, Cwd = Path.GetDirectoryName(file.Real)!, Env = env, Timeout = limit, Registry = _composeProcesses, Redact = TlsPaths(h),
            })).ConfigureAwait(false);
            if (res.Stopped) throw new DockerEngineException(503, ServerStopped);
            if (res.SpawnError != null) throw new DockerEngineException(409, ComposeNotFound);
            if (res.TimedOut) throw new DockerEngineException(504, $"compose down did not finish in {Seconds(limit)} s");
            var after = await Lists().ConfigureAwait(false);
            var errors = res.ExitCode == 0 ? [] : new List<string> { $"compose exited with code {res.ExitCode}" };
            return new StackDownResponse(errors.Count == 0,
                SortBy(before.Containers.Where(c => !after.Containers.Contains(c)), c => c),
                SortBy(before.Networks.Where(n => !after.Networks.Contains(n)), n => n), errors);
        }, r => P(("removedContainers", r.RemovedContainers.Count), ("removedNetworks", r.RemovedNetworks.Count), ("errors", r.Errors.Count))).ConfigureAwait(false);
    }
}

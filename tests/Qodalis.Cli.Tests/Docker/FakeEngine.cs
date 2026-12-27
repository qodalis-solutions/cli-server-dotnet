using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// A fake Docker Engine API for the Docker plugin's tests (the port of cli-server-node's <c>fake-engine.ts</c>): an HTTP
/// server on a loopback port (or a unix socket) that answers the routes the plugin calls from the JSON files of the
/// fixtures' <c>engine</c> folder (see the README there: which request maps to which file). Everything is deterministic:
/// fixed ids, times and sizes. The only state it keeps is what a test creates (volumes, networks) and removes, and the
/// requests it received. It is a small HTTP/1.1 server of its own on a raw socket (so the hijacked exec stream behaves as
/// the engine's does).
/// </summary>
public sealed class FakeEngine : IAsyncDisposable
{
    /// <summary>The fixtures (a copy of <c>cli-server-node/plugins/docker/fixtures</c>, copied to the test output).</summary>
    public static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "docker-fixtures");

    public static readonly string EngineFixtures = Path.Combine(FixturesDir, "engine");

    /// <summary>The clock of the tests (the fixtures' "now").</summary>
    public static readonly DateTimeOffset FixtureNow = new(2026, 12, 4, 10, 15, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static JsonNode Json(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(EngineFixtures, name)))!;

    private static bool Exists(string name) => File.Exists(Path.Combine(EngineFixtures, name));

    private static string S(JsonNode? node, string key) => node?[key]?.ToString() ?? "";

    private static byte[] Frame(string stream, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + payload.Length];
        frame[0] = (byte)(stream == "stderr" ? 2 : 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    /// <param name="RegistryAuth">The decoded <c>X-Registry-Auth</c> header of the request (a test reads it; the plugin's answers never carry it).</param>
    public sealed record RecordedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, JsonNode? Body, JsonNode? RegistryAuth = null);

    public sealed record ResizeRequest(string Exec, string? H, string? W);

    public sealed class Options
    {
        /// <summary>Listen on this unix socket instead of a loopback TCP port.</summary>
        public string? SocketPath { get; init; }

        /// <summary>Requests whose path matches never get an answer (timeouts).</summary>
        public Regex? Hang { get; init; }

        /// <summary>An engine before API 1.42: <c>POST /volumes/prune</c> rejects the <c>all</c> filter with 400.</summary>
        public bool OldVolumePrune { get; init; }

        /// <summary>Serve the <c>/srv/</c> paths of the compose files named by the labels as <c>&lt;ComposeRoot&gt;/</c>: a real folder the tests set up.</summary>
        public string? ComposeRoot { get; init; }

        /// <summary>Serve this as the compose files label of every container (a label is written by whoever made the container).</summary>
        public string? ConfigFilesLabel { get; init; }

        /// <summary>Fields to set on containers by name (<c>scheduler</c> to <c>State = exited</c>), in the container list.</summary>
        public Dictionary<string, Dictionary<string, object?>>? ContainerOverrides { get; init; }

        /// <summary>The first n <c>GET /exec/&lt;id&gt;/json</c> answers say <c>Running: true</c>.</summary>
        public int ExecRunningPolls { get; init; }

        /// <summary>The answer to <c>POST /exec/&lt;id&gt;/start</c> comes after this many ms.</summary>
        public int ExecStartDelayMs { get; init; }

        /// <summary>The answer to <c>POST /exec/&lt;id&gt;/start</c> waits for this task (a test lets it go when it wants, not after a time a busy machine can outlast).</summary>
        public Task? ExecStartGate { get; init; }

        /// <summary>A pull whose connection drops after its first lines (no end of stream).</summary>
        public bool PullDrops { get; init; }

        /// <summary>A pull that sends its first lines and then nothing, ever.</summary>
        public bool PullSilent { get; init; }

        /// <summary>Extra log line of <c>web</c> of this many characters.</summary>
        public int LongLogLine { get; init; }

        /// <summary>n more running containers (<c>clone-1</c> ... copies of <c>toolbox</c>, with its stats).</summary>
        public int CloneRunning { get; init; }

        /// <summary>Each stats answer waits this many ms (<see cref="StatsPeak"/> counts how many wait at once).</summary>
        public int StatsDelayMs { get; init; }

        /// <summary>A file the fake compose CLI writes a project name to on <c>down</c>: that project's containers and networks are no longer listed.</summary>
        public string? ComposeDownMarker { get; init; }

        /// <summary>Containers made by <c>POST /containers/create</c> fail to start (500, a port that is already allocated).</summary>
        public bool FailCreatedStart { get; init; }

        /// <summary>Requests that fail with a status (default 500) and message instead of being served.</summary>
        public IReadOnlyList<FailRequest>? FailRequests { get; init; }
    }

    /// <summary>A request the fake fails: matched by method, path and (optionally) query parameters.</summary>
    public sealed class FailRequest
    {
        public required string Method { get; init; }

        public required Regex Path { get; init; }

        /// <summary>Also match these query parameters.</summary>
        public Dictionary<string, Regex>? Query { get; init; }

        public int Status { get; init; } = 500;

        public required string Message { get; init; }
    }

    /// <summary>A container made by <c>POST /containers/create</c> (kept in memory for the run).</summary>
    private sealed class CreatedContainer
    {
        public string Id = "";
        public string Name = "";
        public string Image = "";
        public string ImageId = "";
        public string State = "created";
        public JsonObject Config = new();
        public JsonObject HostConfig = new();
        public JsonObject Networks = new();
        public JsonArray Mounts = new();
        public int Number;
    }

    private int _statsWaiting;

    /// <summary>The most stats answers that waited at once (see <see cref="Options.StatsDelayMs"/>).</summary>
    public int StatsPeak { get; set; }

    private sealed record ExecRecord(string Container, string[] Cmd, string? User, string? Workdir, bool Tty);

    private readonly Options _options;
    private readonly object _lock = new();
    private readonly List<RecordedRequest> _requests = [];
    private readonly List<ResizeRequest> _resizes = [];
    private int _execSocketsClosed;
    private readonly List<string> _stdin = [];
    private readonly ConcurrentDictionary<Stream, byte> _connections = new();
    private readonly Dictionary<string, int> _statsCalls = [];
    private readonly Dictionary<string, ExecRecord> _execs = [];
    private readonly Dictionary<string, int> _execPolls = [];
    private int _execCount;
    private readonly List<JsonNode> _createdVolumes = [];
    private readonly HashSet<string> _removedVolumes = [];
    private readonly List<JsonNode> _createdNetworks = [];
    private readonly HashSet<string> _removedNetworks = [];
    private readonly HashSet<string> _removedContainers = [];
    private readonly List<CreatedContainer> _created = [];
    private readonly Dictionary<string, string> _renames = [];
    private readonly HashSet<string> _pulled = [];
    private int _createCount;
    private readonly HashSet<string> _stoppedContainers = [];
    private readonly List<(string Container, Res Response)> _followers = [];
    private readonly List<Res> _eventFollowers = [];
    private readonly CancellationTokenSource _closed = new();
    private TaskCompletionSource _pullGate = Completed();
    private TaskCompletionSource _holdGate = Completed();
    private Func<bool>? _holdWhen;
    private Socket? _listener;
    private Task? _accepting;

    public FakeEngine(Options? options = null)
    {
        _options = options ?? new Options();
        _configFilesLabel = _options.ConfigFilesLabel;
    }

    private string? _configFilesLabel;

    /// <summary>From now on the compose files label of every container is this (a test points it into the plugin's private folder).</summary>
    public void SetConfigFilesLabel(string? label) => Volatile.Write(ref _configFilesLabel, label);

    public int Port { get; private set; }

    /// <summary><c>tcp://127.0.0.1:&lt;port&gt;</c>, or <c>unix://&lt;path&gt;</c>.</summary>
    public string Endpoint => _options.SocketPath != null ? $"unix://{_options.SocketPath}" : $"tcp://127.0.0.1:{Port}";

    /// <summary>The requests received, in order (a snapshot).</summary>
    public IReadOnlyList<RecordedRequest> Requests { get { lock (_lock) return _requests.ToArray(); } }

    /// <summary>How many interactive exec streams ended (the client closed its side, or the session ran its course).</summary>
    public int ExecSocketsClosed => Volatile.Read(ref _execSocketsClosed);

    public IReadOnlyList<ResizeRequest> Resizes { get { lock (_lock) return _resizes.ToArray(); } }

    /// <summary>What the interactive exec sessions received as input (one entry per read).</summary>
    public IReadOnlyList<string> Stdin { get { lock (_lock) return _stdin.ToArray(); } }

    private static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    public async Task<FakeEngine> ListenAsync()
    {
        if (_options.SocketPath != null)
        {
            if (File.Exists(_options.SocketPath)) File.Delete(_options.SocketPath);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_options.SocketPath));
        }
        else
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        }
        _listener.Listen(64);
        _accepting = AcceptLoopAsync();
        await Task.CompletedTask;
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        ReleasePulls();
        ReleaseHeld();
        _closed.Cancel();
        foreach (var s in _connections.Keys) s.Dispose();
        _listener?.Dispose();
        if (_accepting != null) await _accepting.ConfigureAwait(false);
        if (_options.SocketPath != null && File.Exists(_options.SocketPath)) File.Delete(_options.SocketPath);
    }

    /// <summary>Pulls wait (after their first lines) until <see cref="ReleasePulls"/>.</summary>
    public void HoldPulls() => _pullGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleasePulls() => _pullGate.TrySetResult();

    /// <summary>
    /// From now on every request that arrives while <paramref name="when"/> is true waits (before any answer) until
    /// <see cref="ReleaseHeld"/>: a test holds what an operation asks of the engine until it has read the answer that started
    /// the operation. Without it a fast engine lets the whole operation finish before that answer is written.
    /// </summary>
    public void HoldWhen(Func<bool> when)
    {
        _holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _holdWhen, when);
    }

    /// <summary>Lets the requests held by <see cref="HoldWhen"/> go, and every later one.</summary>
    public void ReleaseHeld()
    {
        Volatile.Write(ref _holdWhen, null);
        _holdGate.TrySetResult();
    }

    /// <summary>A log line for the followers of a container (<c>logs --follow</c>).</summary>
    public void PushLog(string container, string stream, string text, string time = "2026-12-04T10:16:00.000000000Z")
    {
        List<Res> targets;
        lock (_lock) targets = _followers.Where(f => f.Container == container).Select(f => f.Response).ToList();
        foreach (var res in targets) res.Write(LogChunk([(stream, time, text)], true));
    }

    /// <summary>An event for the followers of <c>/events</c>.</summary>
    public void PushEvent(object @event)
    {
        List<Res> targets;
        lock (_lock) targets = [.. _eventFollowers];
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(@event, JsonOut) + "\n");
        foreach (var res in targets) res.Write(line);
    }

    /// <summary>The requests of <paramref name="method"/> whose path starts with <paramref name="prefix"/>.</summary>
    public IReadOnlyList<RecordedRequest> Calls(string method, string prefix) => Requests.Where(r => r.Method == method && r.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    // ---- state ----------------------------------------------------------------------------------------------------

    private List<JsonNode> Containers()
    {
        var overrides = _options.ContainerOverrides ?? [];
        var all = Json("containers.json").AsArray().Select(n => n!).ToList();
        var toolbox = all.First(c => c["Names"]![0]!.ToString() == "/toolbox");
        for (var i = 1; i <= _options.CloneRunning; i++)
        {
            var clone = toolbox.DeepClone();
            clone["Id"] = Sha($"clone:{i}");
            clone["Names"] = new JsonArray($"/clone-{i}");
            all.Add(clone);
        }
        var gone = GoneProject();
        if (gone.Length > 0) all = all.Where(c => c["Labels"]?["com.docker.compose.project"]?.ToString() != gone).ToList();
        lock (_lock)
        {
            // a removed container stays listed (the fake is stateless), unless it was renamed: a recreate removes its old one
            all = all.Where(c => !(_removedContainers.Contains(S(c, "Id")) && _renames.ContainsKey(S(c, "Id")))).ToList();
            foreach (var c in all)
            {
                if (overrides.TryGetValue(NameOf(c), out var fields))
                    foreach (var (k, v) in fields) c[k] = v == null ? null : JsonValue.Create(v);
                if (_renames.TryGetValue(S(c, "Id"), out var renamed)) c["Names"] = new JsonArray($"/{renamed}");
            }
            all.AddRange(_created.Select(CreatedItem));
        }
        return all;
    }

    /// <summary>The file name of a fixture container: its name in <c>containers.json</c>, whatever it was renamed to.</summary>
    private static string BaseName(JsonNode c) =>
        (Json("containers.json").AsArray().FirstOrDefault(b => S(b, "Id") == S(c, "Id"))?["Names"]?[0]?.ToString() ?? c["Names"]![0]!.ToString())[1..];

    private static List<string> Strs(JsonNode? node) => node is JsonArray a ? a.Select(x => x?.ToString() ?? "").ToList() : [];

    private static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonValue v when v.TryGetValue<string>(out var str) => str.Length > 0,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        _ => true,
    };

    private static JsonNode? Clone(JsonNode? n) => n?.DeepClone();

    private static JsonNode CreatedItem(CreatedContainer c)
    {
        var running = c.State is "running" or "paused";
        var ports = new JsonArray();
        if (running && c.HostConfig["PortBindings"] is JsonObject bindings)
        {
            var k = 0;
            foreach (var (key, list) in bindings)
            {
                var i = 0;
                foreach (var b in list?.AsArray() ?? [])
                {
                    var parts = key.Split('/');
                    var hostIp = S(b, "HostIp");
                    double.TryParse(S(b, "HostPort"), System.Globalization.CultureInfo.InvariantCulture, out var hostPort);
                    ports.Add(new JsonObject
                    {
                        ["IP"] = hostIp.Length > 0 ? hostIp : "0.0.0.0",
                        ["PrivatePort"] = double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
                        ["PublicPort"] = hostPort != 0 ? (int)hostPort : 32768 + k * 10 + i,
                        ["Type"] = parts.Length > 1 ? parts[1] : "tcp",
                    });
                    i++;
                }
                k++;
            }
        }
        var status = c.State switch
        {
            "created" => "Created", "running" => "Up Less than a second", "paused" => "Up Less than a second (Paused)", _ => "Exited (0) Less than a second ago",
        };
        var command = string.Join(' ', Strs(c.Config["Entrypoint"]).Concat(Strs(c.Config["Cmd"])));
        return new JsonObject
        {
            ["Id"] = c.Id, ["Names"] = new JsonArray($"/{c.Name}"), ["Image"] = c.Image, ["ImageID"] = c.ImageId, ["Command"] = command, ["Created"] = 1796379300,
            ["Ports"] = ports, ["Labels"] = Clone(c.Config["Labels"]) ?? new JsonObject(), ["State"] = c.State, ["Status"] = status,
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = S(c.HostConfig, "NetworkMode") is { Length: > 0 } nm ? nm : "default" },
            ["NetworkSettings"] = new JsonObject { ["Networks"] = c.Networks.DeepClone() }, ["Mounts"] = c.Mounts.DeepClone(),
        };
    }

    private static JsonNode CreatedInspect(CreatedContainer c)
    {
        var running = c.State is "running" or "paused";
        var entrypoint = Strs(c.Config["Entrypoint"]);
        var cmd = Strs(c.Config["Cmd"]);
        var path = c.Config["Entrypoint"] is JsonArray ? (entrypoint.Count > 0 ? entrypoint[0] : "") : (cmd.Count > 0 || c.Config["Cmd"] is JsonArray ? (cmd.Count > 0 ? cmd[0] : "") : "");
        var args = entrypoint.Count > 0 ? cmd : cmd.Skip(1).ToList();
        return new JsonObject
        {
            ["Id"] = c.Id, ["Created"] = "2026-12-04T10:15:00.000000000Z", ["Path"] = path, ["Args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
            ["State"] = new JsonObject
            {
                ["Status"] = c.State, ["Running"] = running, ["Paused"] = c.State == "paused", ["Restarting"] = false, ["OOMKilled"] = false, ["Dead"] = false,
                ["Pid"] = running ? 5000 + c.Number : 0, ["ExitCode"] = 0, ["Error"] = "",
                ["StartedAt"] = running ? "2026-12-04T10:15:00.000000000Z" : "0001-01-01T00:00:00Z", ["FinishedAt"] = "0001-01-01T00:00:00Z",
            },
            ["Image"] = c.ImageId, ["Name"] = $"/{c.Name}", ["RestartCount"] = 0, ["Driver"] = "overlayfs", ["Platform"] = "linux",
            ["HostConfig"] = c.HostConfig.DeepClone(), ["Mounts"] = c.Mounts.DeepClone(), ["Config"] = c.Config.DeepClone(),
            ["NetworkSettings"] = new JsonObject { ["Networks"] = c.Networks.DeepClone() },
        };
    }

    // ---- images the plugin inspects (defaults of a container's image) ----

    private JsonNode? FindImage(string reference)
    {
        var normalized = Regex.IsMatch(reference, "(:[^:/]*)$") || reference.Contains('@') ? reference : $"{reference}:latest";
        var found = Json("images.json").AsArray().Select(i => i!).FirstOrDefault(i =>
            S(i, "Id") == reference || S(i, "Id") == $"sha256:{reference}" || (reference.Length >= 6 && S(i, "Id").StartsWith($"sha256:{reference}", StringComparison.Ordinal))
            || (i["RepoTags"]?.AsArray().Any(t => t!.ToString() == normalized) ?? false));
        if (found != null) return found;
        bool pulled;
        lock (_lock) pulled = _pulled.Contains(normalized);
        return pulled ? new JsonObject { ["Id"] = $"sha256:{Sha($"image:{normalized}")}", ["RepoTags"] = new JsonArray(normalized) } : null;
    }

    private static JsonObject ImageConfig(JsonNode image, string reference)
    {
        var repo = Regex.Replace(image["RepoTags"]?[0]?.ToString() ?? reference, "(:[^:/]*)$", "");
        return (Json("image-config.json")[repo] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
    }

    /// <summary>An endpoint of a network as the engine reports it (addresses are counted per created container).</summary>
    private static JsonObject NetworkEndpoint(JsonNode network, int number, JsonNode? config)
    {
        var endpoint = new JsonObject
        {
            ["NetworkID"] = S(network, "Id"), ["EndpointID"] = Sha($"endpoint:{S(network, "Name")}:{number}"), ["Gateway"] = "172.30.0.1",
            ["IPAddress"] = config?["IPAMConfig"]?["IPv4Address"]?.ToString() ?? $"172.30.0.{number + 1}", ["MacAddress"] = $"02:42:ac:1e:00:0{number}",
        };
        if (Truthy(config?["Aliases"])) endpoint["Aliases"] = Clone(config!["Aliases"]);
        if (Truthy(config?["IPAMConfig"])) endpoint["IPAMConfig"] = Clone(config!["IPAMConfig"]);
        return endpoint;
    }

    /// <summary><c>POST /containers/create</c>: keeps the container in memory with the image's defaults merged into its configuration (as the engine does).</summary>
    private void Create(Dictionary<string, string> query, JsonNode? body, Res res)
    {
        var b = body as JsonObject ?? new JsonObject();
        var reference = b["Image"]?.ToString() ?? "";
        var image = FindImage(reference);
        if (image == null) { Fail(res, 404, $"No such image: {reference}"); return; }
        int number;
        lock (_lock) number = ++_createCount;
        var id = Sha($"created:{number}");
        var name = query.TryGetValue("name", out var qn) ? qn : $"fake_{number}";
        var clash = Containers().FirstOrDefault(c => c["Names"]![0]!.ToString() == $"/{name}");
        if (clash != null) { Fail(res, 409, $"Conflict. The container name \"/{name}\" is already in use by container \"{S(clash, "Id")}\". You have to remove (or rename) that container to be able to reuse that name."); return; }
        var defaults = ImageConfig(image, reference);
        var config = new JsonObject();
        foreach (var (k, v) in b)
            if (k is not ("HostConfig" or "NetworkingConfig")) config[k] = Clone(v);
        var envKeys = new List<string>();
        var env = new Dictionary<string, string>();
        foreach (var e in Strs(defaults["Env"]).Concat(Strs(b["Env"])))
        {
            var eq = e.IndexOf('=');
            var key = eq >= 0 ? e[..eq] : e[..Math.Max(0, e.Length - 1)];
            if (!env.ContainsKey(key)) envKeys.Add(key);
            env[key] = e;
        }
        var ownEntrypoint = b.ContainsKey("Entrypoint");
        var entrypoint = ownEntrypoint ? Strs(b["Entrypoint"]).Where(x => x != "").ToList() : Strs(defaults["Entrypoint"]);
        config["Hostname"] = b["Hostname"]?.DeepClone() ?? id[..12];
        config["Env"] = new JsonArray(envKeys.Select(k => (JsonNode?)JsonValue.Create(env[k])).ToArray());
        config["Cmd"] = Clone(b["Cmd"]) ?? (ownEntrypoint ? null : Clone(defaults["Cmd"]));
        config["Entrypoint"] = entrypoint.Count > 0 ? new JsonArray(entrypoint.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
        config["WorkingDir"] = Clone(b["WorkingDir"]) ?? Clone(defaults["WorkingDir"]) ?? "";
        config["User"] = Clone(b["User"]) ?? Clone(defaults["User"]) ?? "";
        var labels = new JsonObject();
        foreach (var (k, v) in defaults["Labels"] as JsonObject ?? new JsonObject()) labels[k] = Clone(v);
        foreach (var (k, v) in b["Labels"] as JsonObject ?? new JsonObject()) labels[k] = Clone(v);
        config["Labels"] = labels;
        var healthcheck = b["Healthcheck"] ?? defaults["Healthcheck"];
        if (Truthy(healthcheck)) config["Healthcheck"] = Clone(healthcheck);
        var stopSignal = b["StopSignal"] ?? defaults["StopSignal"];
        if (Truthy(stopSignal)) config["StopSignal"] = Clone(stopSignal);
        var hostConfig = new JsonObject
        {
            ["NetworkMode"] = "default",
            ["RestartPolicy"] = new JsonObject { ["Name"] = "no", ["MaximumRetryCount"] = 0 },
        };
        foreach (var (k, v) in b["HostConfig"] as JsonObject ?? new JsonObject()) hostConfig[k] = Clone(v);
        var mounts = new JsonArray();
        foreach (var m in hostConfig["Mounts"] as JsonArray ?? [])
        {
            var named = S(m, "Type") == "volume" ? (Truthy(m!["Source"]) ? S(m, "Source") : Sha($"volume:anonymous:{id}:{S(m, "Target")}")) : null;
            var mount = new JsonObject { ["Type"] = Clone(m!["Type"]) };
            if (named != null) mount["Name"] = named;
            mount["Source"] = named != null ? $"/var/lib/docker/volumes/{named}/_data" : (m["Source"]?.ToString() ?? "");
            mount["Destination"] = Clone(m["Target"]);
            mount["Mode"] = "";
            mount["RW"] = m["ReadOnly"] is not JsonValue ro || !(ro.TryGetValue<bool>(out var roValue) && roValue);
            mount["Propagation"] = "";
            mounts.Add(mount);
        }
        var networks = new JsonObject();
        var mode = hostConfig["NetworkMode"]?.ToString() ?? "";
        var endpoints = b["NetworkingConfig"]?["EndpointsConfig"] as JsonObject;
        var attach = endpoints?.Select(p => p.Key).ToList() ?? [];
        var names = attach.Count > 0 ? attach : mode is "host" or "none" || mode.StartsWith("container:", StringComparison.Ordinal) ? new List<string>() : new List<string> { mode == "default" ? "bridge" : mode };
        foreach (var n in names)
        {
            var network = Networks().FirstOrDefault(x => S(x, "Name") == n);
            if (network == null) { Fail(res, 404, $"network {n} not found"); return; }
            networks[n] = NetworkEndpoint(network, number, endpoints?[n]);
        }
        lock (_lock) _created.Add(new CreatedContainer { Id = id, Name = name, Image = reference, ImageId = S(image, "Id"), State = "created", Config = config, HostConfig = hostConfig, Networks = networks, Mounts = mounts, Number = number });
        Send(res, 201, new JsonObject { ["Id"] = id, ["Warnings"] = new JsonArray() });
    }

    private void ActionCreated(CreatedContainer made, string action, Res res)
    {
        string state;
        lock (_lock) state = made.State;
        switch (action)
        {
            case "start":
                if (_options.FailCreatedStart) { Fail(res, 500, $"driver failed programming external connectivity on endpoint {made.Name}: Bind for 0.0.0.0:8080 failed: port is already allocated"); return; }
                lock (_lock) made.State = "running";
                Send(res, state == "running" ? 304 : 204);
                break;
            case "stop":
                lock (_lock) made.State = "exited";
                Send(res, state is "exited" or "created" ? 304 : 204);
                break;
            case "restart":
                lock (_lock) made.State = "running";
                Send(res, 204);
                break;
            case "kill":
                if (state is not ("running" or "paused")) { Fail(res, 409, $"Cannot kill container: {made.Name}: Container {made.Id} is not running"); return; }
                lock (_lock) made.State = "exited";
                Send(res, 204);
                break;
            case "pause":
                if (state != "running") { Fail(res, 409, $"Container {made.Id} is not running"); return; }
                lock (_lock) made.State = "paused";
                Send(res, 204);
                break;
            case "unpause":
                if (state != "paused") { Fail(res, 409, $"Container {made.Id} is not paused"); return; }
                lock (_lock) made.State = "running";
                Send(res, 204);
                break;
        }
    }

    private CreatedContainer? MadeBy(JsonNode c)
    {
        lock (_lock) return _created.FirstOrDefault(x => x.Id == S(c, "Id"));
    }

    /// <summary>The project the fake compose CLI took down (see <see cref="Options.ComposeDownMarker"/>).</summary>
    private string GoneProject() =>
        _options.ComposeDownMarker is { } marker && File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";

    private JsonNode? FindContainer(string reference)
    {
        var list = Containers();
        return list.FirstOrDefault(c => c["Names"]![0]!.ToString() == $"/{reference}" || S(c, "Id") == reference)
            ?? (reference.Length >= 3 ? list.FirstOrDefault(c => S(c, "Id").StartsWith(reference, StringComparison.Ordinal)) : null);
    }

    private static string NameOf(JsonNode c) => c["Names"]![0]!.ToString()[1..];

    private List<JsonNode> Networks()
    {
        var gone = GoneProject();
        lock (_lock)
            return Json("networks.json").AsArray().Select(n => n!).Concat(_createdNetworks)
                .Where(n => !_removedNetworks.Contains(S(n, "Name")) && (gone.Length == 0 || n["Labels"]?["com.docker.compose.project"]?.ToString() != gone))
                .Select(n =>
                {
                    // a running container made by a test has an endpoint on each network it is on
                    var joined = _created.Where(c => c.State is "running" or "paused" && c.Networks.ContainsKey(S(n, "Name"))).ToList();
                    if (joined.Count == 0) return n;
                    var copy = (JsonObject)n.DeepClone();
                    var containers = copy["Containers"] is JsonObject existing ? existing : new JsonObject();
                    foreach (var c in joined)
                    {
                        var endpoint = c.Networks[S(n, "Name")]!;
                        containers[c.Id] = new JsonObject
                        {
                            ["Name"] = c.Name, ["EndpointID"] = S(endpoint, "EndpointID"), ["MacAddress"] = S(endpoint, "MacAddress"),
                            ["IPv4Address"] = $"{S(endpoint, "IPAddress")}/16", ["IPv6Address"] = "",
                        };
                    }
                    copy["Containers"] = containers;
                    return (JsonNode)copy;
                }).ToList();
    }

    private List<JsonNode> Volumes()
    {
        lock (_lock) return Json("volumes.json")["Volumes"]!.AsArray().Select(n => n!).Concat(_createdVolumes).Where(v => !_removedVolumes.Contains(S(v, "Name"))).ToList();
    }

    private static byte[] LogChunk(IEnumerable<(string Stream, string Time, string Text)> entries, bool timestamps, bool tty = false)
    {
        string Text((string Stream, string Time, string Text) e) => $"{(timestamps ? $"{e.Time} " : "")}{e.Text}\n";
        var list = entries.ToList();
        if (tty) return Encoding.UTF8.GetBytes(string.Concat(list.Select(Text)));
        return list.SelectMany(e => Frame(e.Stream, Text(e))).ToArray();
    }

    // ---- a minimal HTTP/1.1 server --------------------------------------------------------------------------------

    private sealed class Conn(Stream stream)
    {
        private byte[] _buf = new byte[16 * 1024];
        private int _pos, _len;

        public Stream Stream => stream;

        public async Task<string?> ReadHeaderAsync(CancellationToken ct)
        {
            while (true)
            {
                var span = _buf.AsSpan(_pos, _len - _pos);
                var end = span.IndexOf("\r\n\r\n"u8);
                if (end >= 0)
                {
                    var text = Encoding.ASCII.GetString(span[..end]);
                    _pos += end + 4;
                    return text;
                }
                if (_pos > 0)
                {
                    Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos);
                    _len -= _pos;
                    _pos = 0;
                }
                if (_len == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
                var read = await stream.ReadAsync(_buf.AsMemory(_len), ct).ConfigureAwait(false);
                if (read == 0) return null;
                _len += read;
            }
        }

        /// <summary>Reads up to <paramref name="buffer"/>'s length: what is buffered first.</summary>
        public async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
        {
            if (_pos < _len)
            {
                var n = Math.Min(buffer.Length, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, buffer, 0, n);
                _pos += n;
                return n;
            }
            return await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        public async Task<byte[]> ReadBodyAsync(int count, CancellationToken ct)
        {
            var body = new byte[count];
            var got = 0;
            var chunk = new byte[count];
            while (got < count)
            {
                var n = await ReadAsync(chunk, ct).ConfigureAwait(false);
                if (n == 0) throw new IOException("closed");
                Buffer.BlockCopy(chunk, 0, body, got, Math.Min(n, count - got));
                if (n > count - got) throw new IOException("unexpected data after the body");
                got += n;
            }
            return body;
        }
    }

    /// <summary>A response: whole (a length) or streamed (chunked, followed by the close of the connection).</summary>
    private sealed class Res(Stream stream)
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _chunked;

        public bool Streaming => _chunked;
        public Task Closed => _closed.Task;

        private static string Reason(int status) => status switch
        {
            200 => "OK", 201 => "Created", 204 => "No Content", 304 => "Not Modified", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found",
            409 => "Conflict", 500 => "Internal Server Error", _ => "Status",
        };

        private void Raw(byte[] data)
        {
            lock (_gate)
            {
                try
                {
                    stream.Write(data);
                    stream.Flush();
                }
                catch
                {
                    _closed.TrySetResult();
                }
            }
        }

        public void Whole(int status, byte[]? body)
        {
            var head = new StringBuilder($"HTTP/1.1 {status} {Reason(status)}\r\n");
            if (body != null) head.Append("Content-Type: application/json\r\n");
            if (status is not (204 or 304)) head.Append($"Content-Length: {body?.Length ?? 0}\r\n");
            head.Append("\r\n");
            Raw([.. Encoding.ASCII.GetBytes(head.ToString()), .. body ?? []]);
        }

        public void StartStream(int status, string contentType)
        {
            _chunked = true;
            Raw(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: {contentType}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"));
            // The request is complete: a read that ends tells the client left
            _ = Task.Run(async () =>
            {
                try
                {
                    var one = new byte[1];
                    while (await stream.ReadAsync(one).ConfigureAwait(false) > 0) { }
                }
                catch
                {
                    // gone
                }
                _closed.TrySetResult();
            });
        }

        public void Write(byte[] data)
        {
            if (data.Length == 0) return;
            Raw([.. Encoding.ASCII.GetBytes($"{data.Length:x}\r\n"), .. data, .. "\r\n"u8.ToArray()]);
        }

        public void End(byte[]? last = null)
        {
            if (last != null) Write(last);
            Raw("0\r\n\r\n"u8.ToArray());
            _closed.TrySetResult();
        }

        public void Close() => _closed.TrySetResult();

        /// <summary>Drops the connection without the end of the chunked body.</summary>
        public void Abort()
        {
            _closed.TrySetResult();
            try { stream.Dispose(); } catch { /* gone */ }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_closed.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener!.AcceptAsync(_closed.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            if (socket.AddressFamily != AddressFamily.Unix) socket.NoDelay = true;
            _ = ServeAsync(new NetworkStream(socket, true));
        }
    }

    private async Task ServeAsync(Stream stream)
    {
        _connections[stream] = 0;
        try
        {
            var conn = new Conn(stream);
            while (!_closed.IsCancellationRequested)
            {
                var header = await conn.ReadHeaderAsync(_closed.Token).ConfigureAwait(false);
                if (header == null) break;
                var lines = header.Split("\r\n");
                var request = lines[0].Split(' ');
                var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim().ToLowerInvariant(), p => p[1].Trim());
                var length = headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0;
                var body = length > 0 ? await conn.ReadBodyAsync(length, _closed.Token).ConfigureAwait(false) : [];
                if (headers.TryGetValue("connection", out var connection) && connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleUpgradeAsync(conn, request[0], request[1]).ConfigureAwait(false);
                    break;
                }
                var res = new Res(stream);
                await HandleAsync(request[0], request[1], body, res, headers).ConfigureAwait(false);
                if (res.Streaming) break;
            }
        }
        catch
        {
            // the client left, or the fake closed
        }
        finally
        {
            _connections.TryRemove(stream, out _);
            stream.Dispose();
        }
    }

    private static (string Path, Dictionary<string, string> Query) Split(string target)
    {
        var q = target.IndexOf('?');
        var path = Regex.Replace(q < 0 ? target : target[..q], @"^/v\d+\.\d+", "");
        var query = new Dictionary<string, string>();
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                query[Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '))] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        return (path, query);
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value);

    private void Send(Res res, int status, object? body = null)
    {
        if (body == null)
        {
            res.Whole(status, null);
            return;
        }
        var text = body is JsonNode node ? node.ToJsonString(JsonOut) : JsonSerializer.Serialize(body, JsonOut);
        // only the compose files named by the labels move; every other /srv path stays as the fixtures have it
        if (_options.ComposeRoot is { } root)
            text = Regex.Replace(text, "(\"com\\.docker\\.compose\\.project\\.config_files\":\")([^\"]*)(\")",
                m => m.Groups[1].Value + (Volatile.Read(ref _configFilesLabel) is { } label ? JsonEncodedText.Encode(label, JsonOut.Encoder).ToString() : m.Groups[2].Value.Replace("/srv/", root + "/")) + m.Groups[3].Value);
        res.Whole(status, Encoding.UTF8.GetBytes(text));
    }

    private void Fail(Res res, int status, string message) => Send(res, status, new { message });

    /// <summary>The <c>X-Registry-Auth</c> header decoded (base64url JSON), or null.</summary>
    private static JsonNode? RegistryAuthOf(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers == null || !headers.TryGetValue("x-registry-auth", out var header)) return null;
        try
        {
            var padded = header.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary><c>https://Registry.Example.com/v1/</c> -&gt; <c>registry.example.com</c>; Docker Hub is <c>docker.io</c>.</summary>
    private static string RegistryHost(string server)
    {
        var host = Regex.Replace(server.ToLowerInvariant(), "^[a-z][a-z0-9+.-]*://", "").Split('/')[0];
        return host is "docker.io" or "index.docker.io" or "registry-1.docker.io" ? "docker.io" : host;
    }

    private static string RegistryEndpoint(string server) => server == "docker.io" ? "registry-1.docker.io" : server;

    /// <summary><c>POST /auth</c>: one fixture user per registry (<c>registries.json</c>); any other login is the engine's 401 text.</summary>
    private void Auth(JsonNode? body, Res res)
    {
        var server = RegistryHost(S(body, "serveraddress"));
        var user = Json("registries.json")[server];
        if (user != null && S(user, "username") == S(body, "username") && S(user, "password") == S(body, "password"))
        {
            Send(res, 200, new JsonObject { ["IdentityToken"] = "", ["Status"] = "Login Succeeded" });
            return;
        }
        Fail(res, 401, $"Get \"https://{RegistryEndpoint(server)}/v2/\": unauthorized: incorrect username or password");
    }

    private async Task HandleAsync(string method, string target, byte[] raw, Res res, IReadOnlyDictionary<string, string>? headers = null)
    {
        var (path, query) = Split(target);
        JsonNode? body = null;
        if ((method is "POST" or "DELETE") && raw.Length > 0)
        {
            try { body = JsonNode.Parse(raw); }
            catch (JsonException) { body = null; }
        }
        var registryAuth = RegistryAuthOf(headers);
        lock (_lock) _requests.Add(new RecordedRequest(method, path, query, body, registryAuth));
        if (Volatile.Read(ref _holdWhen) is { } hold && hold())
        {
            try { await _holdGate.Task.WaitAsync(_closed.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        if (_options.Hang?.IsMatch(path) == true)
        {
            await Task.Delay(Timeout.Infinite, _closed.Token).ConfigureAwait(false);
            return;
        }
        var failing = _options.FailRequests?.FirstOrDefault(f => f.Method == method && f.Path.IsMatch(path)
            && (f.Query ?? []).All(p => p.Value.IsMatch(query.GetValueOrDefault(p.Key, ""))));
        if (failing != null) { Fail(res, failing.Status, failing.Message); return; }
        try
        {
            await RouteAsync(method, path, query, body, res, registryAuth).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Fail(res, 500, $"fake engine: {ex.Message}");
        }
    }

    private async Task RouteAsync(string method, string path, Dictionary<string, string> query, JsonNode? body, Res res, JsonNode? registryAuth = null)
    {
        Match m;
        string Q(string key) => query.GetValueOrDefault(key, "");
        if (method == "GET" && path == "/version") { Send(res, 200, Json("version.json")); return; }
        if (method == "GET" && path == "/info") { Send(res, 200, Json("info.json")); return; }
        if (method == "GET" && path == "/system/df") { Send(res, 200, Json("df.json")); return; }
        if (method == "GET" && path == "/events") { await EventsAsync(query, res).ConfigureAwait(false); return; }
        if (method == "GET" && path == "/containers/json")
        {
            var list = Containers();
            if (Q("all") != "1" && Q("all") != "true") list = list.Where(c => S(c, "State") is "running" or "paused" or "restarting").ToList();
            if (query.TryGetValue("filters", out var filtersText))
            {
                var ids = JsonNode.Parse(filtersText)?["id"]?.AsArray().Select(i => i!.ToString()).ToList();
                if (ids != null) list = list.Where(c => ids.Any(id => S(c, "Id").StartsWith(id, StringComparison.Ordinal))).ToList();
            }
            Send(res, 200, list);
            return;
        }
        if (method == "GET" && (m = Regex.Match(path, @"^/containers/([^/]+)/json$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            var made = MadeBy(c);
            if (made != null) { Send(res, 200, CreatedInspect(made)); return; }
            var inspect = Json($"container-{BaseName(c)}.json");
            lock (_lock) if (_renames.TryGetValue(S(c, "Id"), out var renamed)) inspect["Name"] = $"/{renamed}";
            Send(res, 200, inspect);
            return;
        }
        if (method == "GET" && (m = Regex.Match(path, @"^/containers/([^/]+)/logs$")).Success) { await LogsAsync(Decode(m.Groups[1].Value), query, res).ConfigureAwait(false); return; }
        if (method == "GET" && (m = Regex.Match(path, @"^/containers/([^/]+)/stats$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            var name = BaseName(c);
            var file = $"stats-{(name.StartsWith("clone-") ? "toolbox" : name)}.json";
            if (!Exists(file)) { Fail(res, 409, $"container {S(c, "Id")} is not running"); return; }
            if (_options.StatsDelayMs > 0)
            {
                lock (_lock) StatsPeak = Math.Max(StatsPeak, ++_statsWaiting);
                await Task.Delay(_options.StatsDelayMs).ConfigureAwait(false);
                lock (_lock) _statsWaiting--;
            }
            var samples = Json(file).AsArray();
            int n;
            lock (_lock)
            {
                n = _statsCalls.GetValueOrDefault(name);
                _statsCalls[name] = n + 1;
            }
            Send(res, 200, samples[n % samples.Count]);
            return;
        }
        if (method == "POST" && (m = Regex.Match(path, @"^/containers/([^/]+)/(start|stop|restart|kill|pause|unpause)$")).Success) { Action(Decode(m.Groups[1].Value), m.Groups[2].Value, res); return; }
        if (method == "POST" && (m = Regex.Match(path, @"^/containers/([^/]+)/exec$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            if (S(c, "State") == "paused") { Fail(res, 409, $"Container {S(c, "Id")} is paused, unpause the container before exec"); return; }
            if (S(c, "State") != "running") { Fail(res, 409, $"container {S(c, "Id")} is not running"); return; }
            string id;
            lock (_lock)
            {
                id = Sha($"exec:{++_execCount}");
                _execs[id] = new ExecRecord(NameOf(c), body?["Cmd"]?.AsArray().Select(x => x!.ToString()).ToArray() ?? [], body?["User"]?.ToString(), body?["WorkingDir"]?.ToString(), body?["Tty"]?.GetValue<bool>() == true);
            }
            Send(res, 201, new { Id = id });
            return;
        }
        if (method == "GET" && (m = Regex.Match(path, @"^/exec/([^/]+)/json$")).Success)
        {
            ExecRecord? e;
            int poll;
            lock (_lock)
            {
                _execs.TryGetValue(m.Groups[1].Value, out e);
                poll = _execPolls[m.Groups[1].Value] = _execPolls.GetValueOrDefault(m.Groups[1].Value) + 1;
            }
            if (e == null) { Fail(res, 404, $"No such exec instance: {m.Groups[1].Value}"); return; }
            var fixture = ExecFixture(e);
            // Running for the first ExecRunningPolls polls, as the engine reports an exec that has just finished
            var running = poll <= _options.ExecRunningPolls;
            Send(res, 200, new { ID = m.Groups[1].Value, Running = running, ExitCode = running ? (int?)null : fixture["exitCode"]?.GetValue<int>() ?? 0, ContainerID = e.Container });
            return;
        }
        if (method == "POST" && (m = Regex.Match(path, @"^/exec/([^/]+)/resize$")).Success)
        {
            lock (_lock) _resizes.Add(new ResizeRequest(m.Groups[1].Value, query.GetValueOrDefault("h"), query.GetValueOrDefault("w")));
            Send(res, 200);
            return;
        }
        if (method == "POST" && path == "/containers/create") { Create(query, body, res); return; }
        if (method == "POST" && (m = Regex.Match(path, @"^/containers/([^/]+)/rename$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            var clash = Containers().FirstOrDefault(x => x["Names"]![0]!.ToString() == $"/{Q("name")}" && S(x, "Id") != S(c, "Id"));
            if (clash != null) { Fail(res, 409, $"Conflict. The container name \"/{Q("name")}\" is already in use by container \"{S(clash, "Id")}\". You have to remove (or rename) that container to be able to reuse that name."); return; }
            var made = MadeBy(c);
            lock (_lock)
            {
                if (made != null) made.Name = Q("name");
                else _renames[S(c, "Id")] = Q("name");
            }
            Send(res, 204);
            return;
        }
        if (method == "POST" && (m = Regex.Match(path, @"^/containers/([^/]+)/update$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            var made = MadeBy(c);
            if (made != null && body is JsonObject update) lock (_lock) foreach (var (k, v) in update) made.HostConfig[k] = Clone(v);
            Send(res, 200, new JsonObject { ["Warnings"] = new JsonArray() });
            return;
        }
        if (method == "POST" && (m = Regex.Match(path, @"^/networks/([^/]+)/disconnect$")).Success)
        {
            var reference = Decode(m.Groups[1].Value);
            var network = Networks().FirstOrDefault(n => S(n, "Name") == reference || S(n, "Id") == reference);
            if (network == null) { Fail(res, 404, $"network {reference} not found"); return; }
            var c = FindContainer(body?["Container"]?.ToString() ?? "");
            if (c == null) { Fail(res, 404, $"No such container: {body?["Container"]}"); return; }
            var made = MadeBy(c);
            if (made != null)
            {
                lock (_lock)
                {
                    if (!made.Networks.ContainsKey(S(network, "Name"))) { Fail(res, 400, $"container {made.Id} is not connected to network {S(network, "Name")}"); return; }
                    made.Networks.Remove(S(network, "Name"));
                }
            }
            Send(res, 200);
            return;
        }
        if (method == "POST" && (m = Regex.Match(path, @"^/networks/([^/]+)/connect$")).Success)
        {
            var reference = Decode(m.Groups[1].Value);
            var network = Networks().FirstOrDefault(n => S(n, "Name") == reference || S(n, "Id") == reference);
            if (network == null) { Fail(res, 404, $"network {reference} not found"); return; }
            var c = FindContainer(body?["Container"]?.ToString() ?? "");
            if (c == null) { Fail(res, 404, $"No such container: {body?["Container"]}"); return; }
            var made = MadeBy(c);
            if (made != null) lock (_lock) made.Networks[S(network, "Name")] = NetworkEndpoint(network, made.Number, body?["EndpointConfig"]);
            Send(res, 200);
            return;
        }
        if (method == "GET" && (m = Regex.Match(path, @"^/images/(.+)/json$")).Success)
        {
            var reference = Decode(m.Groups[1].Value);
            var image = FindImage(reference);
            if (image == null) { Fail(res, 404, $"No such image: {reference}"); return; }
            var answer = new JsonObject { ["Id"] = S(image, "Id") };
            if (image["RepoTags"] != null) answer["RepoTags"] = Clone(image["RepoTags"]);
            answer["Config"] = ImageConfig(image, reference);
            Send(res, 200, answer);
            return;
        }
        if (method == "DELETE" && (m = Regex.Match(path, @"^/containers/([^/]+)$")).Success)
        {
            var c = FindContainer(Decode(m.Groups[1].Value));
            if (c == null) { Fail(res, 404, $"No such container: {m.Groups[1].Value}"); return; }
            var madeContainer = MadeBy(c);
            if (madeContainer != null)
            {
                if (madeContainer.State is "running" or "paused" && Q("force") != "1")
                {
                    Fail(res, 409, $"You cannot remove a running container {S(c, "Id")}. Stop the container before attempting removal or force remove");
                    return;
                }
                lock (_lock) _created.Remove(madeContainer);
                Send(res, 204);
                return;
            }
            bool stopped;
            lock (_lock) stopped = _stoppedContainers.Contains(S(c, "Id"));
            if (S(c, "State") != "exited" && !stopped && Q("force") != "1")
            {
                Fail(res, 409, $"You cannot remove a running container {S(c, "Id")}. Stop the container before attempting removal or force remove");
                return;
            }
            lock (_lock) _removedContainers.Add(S(c, "Id"));
            Send(res, 204);
            return;
        }
        // images
        if (method == "GET" && path == "/images/json") { Send(res, 200, Json("images.json")); return; }
        if (method == "POST" && path == "/auth") { Auth(body, res); return; }
        if (method == "POST" && path == "/images/create") { await PullAsync(query, res, registryAuth).ConfigureAwait(false); return; }
        if (method == "POST" && path == "/images/prune") { Send(res, 200, Json("images-prune.json")); return; }
        if (method == "DELETE" && (m = Regex.Match(path, @"^/images/(.+)$")).Success)
        {
            var reference = Decode(m.Groups[1].Value);
            var image = Json("images.json").AsArray().Select(i => i!).FirstOrDefault(i =>
                S(i, "Id") == reference || S(i, "Id") == $"sha256:{reference}" || S(i, "Id").StartsWith($"sha256:{reference}", StringComparison.Ordinal)
                || (i["RepoTags"]?.AsArray().Any(t => t!.ToString() == reference) ?? false));
            if (image == null) { Fail(res, 404, $"No such image: {reference}"); return; }
            var user = Containers().FirstOrDefault(c => S(c, "ImageID") == S(image, "Id"));
            if (user != null && Q("force") != "1")
            {
                Fail(res, 409, $"conflict: unable to delete {S(image, "Id")[7..19]} (must be forced) - image is being used by {(S(user, "State") == "running" ? "running" : "stopped")} container {S(user, "Id")[..12]}");
                return;
            }
            Send(res, 200, Json("image-delete.json"));
            return;
        }
        // volumes
        if (method == "GET" && path == "/volumes") { Send(res, 200, new { Volumes = Volumes(), Warnings = (object?)null }); return; }
        if (method == "POST" && path == "/volumes/prune")
        {
            if (_options.OldVolumePrune && query.TryGetValue("filters", out var f) && JsonNode.Parse(f)?["all"] != null) { Fail(res, 400, "invalid filter 'all'"); return; }
            Send(res, 200, Json("volumes-prune.json"));
            return;
        }
        if (method == "POST" && path == "/volumes/create")
        {
            var name = body?["Name"]?.ToString();
            var volume = new JsonObject
            {
                ["CreatedAt"] = "2026-12-04T10:15:00Z",
                ["Driver"] = body?["Driver"]?.ToString() ?? "local",
                ["Labels"] = body?["Labels"]?.DeepClone() ?? new JsonObject(),
                ["Mountpoint"] = $"/var/lib/docker/volumes/{name}/_data",
                ["Name"] = name,
                ["Options"] = null,
                ["Scope"] = "local",
            };
            if (!Volumes().Any(v => S(v, "Name") == name)) lock (_lock) _createdVolumes.Add(volume);
            if (name != null) lock (_lock) _removedVolumes.Remove(name);
            Send(res, 201, volume);
            return;
        }
        if ((m = Regex.Match(path, @"^/volumes/(.+)$")).Success && method is "GET" or "DELETE" && m.Success)
        {
            var name = Decode(m.Groups[1].Value);
            var volume = Volumes().FirstOrDefault(v => S(v, "Name") == name);
            if (volume == null) { Fail(res, 404, $"get {name}: no such volume"); return; }
            if (method == "GET") { Send(res, 200, volume); return; }
            var users = Containers().Where(c => c["Mounts"]?.AsArray().Any(x => S(x, "Name") == name) ?? false).ToList();
            if (users.Count > 0) { Fail(res, 409, $"remove {name}: volume is in use - [{string.Join(", ", users.Select(c => S(c, "Id")))}]"); return; }
            lock (_lock) _removedVolumes.Add(name);
            Send(res, 204);
            return;
        }
        // networks
        if (method == "GET" && path == "/networks")
        {
            var list = Networks();
            if (query.TryGetValue("filters", out var f))
            {
                var labels = JsonNode.Parse(f)?["label"]?.AsArray().Select(l => l!.ToString()).ToList() ?? [];
                list = list.Where(n => labels.All(l => n["Labels"]?[l.Split('=')[0]]?.ToString() == (l.Contains('=') ? l.Split('=', 2)[1] : null))).ToList();
            }
            Send(res, 200, list);
            return;
        }
        // the plugin removes the unused networks itself: the engine's prune would take those of hidden and protected containers
        if (method == "POST" && path == "/networks/prune") { Fail(res, 500, "fake engine: the plugin must not call the engine's network prune"); return; }
        if (method == "POST" && path == "/networks/create")
        {
            var name = body?["Name"]?.ToString();
            if (Networks().Any(n => S(n, "Name") == name)) { Fail(res, 409, $"network with name {name} already exists"); return; }
            var id = Sha($"network:{name}");
            lock (_lock)
            {
                _createdNetworks.Add(new JsonObject
                {
                    ["Name"] = name, ["Id"] = id, ["Created"] = "2026-12-04T10:15:00.000000000Z", ["Scope"] = "local",
                    ["Driver"] = body?["Driver"]?.ToString() ?? "bridge", ["EnableIPv6"] = false,
                    ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Options"] = null, ["Config"] = body?["IPAM"]?["Config"]?.DeepClone() ?? new JsonArray() },
                    ["Internal"] = body?["Internal"]?.GetValue<bool>() == true, ["Attachable"] = false, ["Ingress"] = false,
                    ["Containers"] = new JsonObject(), ["Options"] = new JsonObject(), ["Labels"] = new JsonObject(),
                });
                if (name != null) _removedNetworks.Remove(name);
            }
            Send(res, 201, new { Id = id, Warning = "" });
            return;
        }
        if ((m = Regex.Match(path, @"^/networks/([^/]+)$")).Success && method is "GET" or "DELETE" && m.Success)
        {
            var reference = Decode(m.Groups[1].Value);
            var network = Networks().FirstOrDefault(n => S(n, "Name") == reference || S(n, "Id") == reference || (reference.Length >= 3 && S(n, "Id").StartsWith(reference, StringComparison.Ordinal)));
            if (network == null) { Fail(res, 404, $"network {reference} not found"); return; }
            if (method == "GET") { Send(res, 200, network); return; }
            if (S(network, "Name") is "bridge" or "host" or "none") { Fail(res, 403, $"{S(network, "Name")} is a pre-defined network and cannot be removed"); return; }
            bool active;
            // only running containers have an endpoint on a network
            bool Live(string id) => Containers().FirstOrDefault(c => S(c, "Id") == id) is not { } c || S(c, "State") is "running" or "paused" or "restarting";
            lock (_lock) active = network["Containers"] is JsonObject attached && attached.Any(p => !_removedContainers.Contains(p.Key) && Live(p.Key));
            if (active) { Fail(res, 403, $"error while removing network: network {S(network, "Name")} id {S(network, "Id")} has active endpoints"); return; }
            lock (_lock) _removedNetworks.Add(S(network, "Name"));
            Send(res, 204);
            return;
        }
        Fail(res, 404, "page not found");
    }

    private async Task EventsAsync(Dictionary<string, string> query, Res res)
    {
        var since = double.Parse(query.GetValueOrDefault("since", "0"), System.Globalization.CultureInfo.InvariantCulture);
        double? until = query.TryGetValue("until", out var u) ? double.Parse(u, System.Globalization.CultureInfo.InvariantCulture) : null;
        var items = Json("events.json").AsArray().Where(e => e!["time"]!.GetValue<double>() >= since && (until == null || e["time"]!.GetValue<double>() <= until)).ToList();
        res.StartStream(200, "application/json");
        if (items.Count > 0) res.Write(Encoding.UTF8.GetBytes(string.Join("\n", items.Select(e => e!.ToJsonString(JsonOut))) + "\n"));
        if (until != null)
        {
            res.End();
            return;
        }
        lock (_lock) _eventFollowers.Add(res);
        res.Closed.ContinueWith(_ => { lock (_lock) _eventFollowers.Remove(res); });
        await WaitClosedAsync(res).ConfigureAwait(false);
    }

    /// <summary>Holds a followed response (and its connection) until the client leaves or the fake closes.</summary>
    private async Task WaitClosedAsync(Res res)
    {
        try { await res.Closed.WaitAsync(_closed.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task LogsAsync(string reference, Dictionary<string, string> query, Res res)
    {
        var c = FindContainer(reference);
        if (c == null) { Fail(res, 404, $"No such container: {reference}"); return; }
        var name = BaseName(c);
        var tty = Json($"container-{name}.json")["Config"]?["Tty"]?.GetValue<bool>() == true;
        var entries = Json($"logs-{name}.json").AsArray().Select(e => (Stream: S(e, "stream"), Time: S(e, "time"), Text: S(e, "text"))).ToList();
        if (name == "web" && _options.LongLogLine > 0) entries.Add(("stdout", "2026-12-04T10:14:59.000000000Z", new string('x', _options.LongLogLine)));
        if (query.TryGetValue("since", out var since) && since.Length > 0)
        {
            var threshold = double.Parse(since, System.Globalization.CultureInfo.InvariantCulture);
            entries = entries.Where(e => DateTimeOffset.Parse(Regex.Replace(e.Time, @"\.\d+Z$", "Z"), System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds() >= threshold).ToList();
        }
        if (query.TryGetValue("tail", out var tail) && tail.Length > 0 && tail != "all")
        {
            var n = (int)double.Parse(tail, System.Globalization.CultureInfo.InvariantCulture);
            // slice(-n): the last n (all when n is 0)
            if (n > 0) entries = entries.Skip(Math.Max(0, entries.Count - n)).ToList();
        }
        var timestamps = Regex.IsMatch(query.GetValueOrDefault("timestamps", ""), "^(1|true)$");
        var follow = Regex.IsMatch(query.GetValueOrDefault("follow", ""), "^(1|true)$");
        res.StartStream(200, tty ? "application/vnd.docker.raw-stream" : "application/vnd.docker.multiplexed-stream");
        res.Write(LogChunk(entries, timestamps, tty));
        if (!follow)
        {
            res.End();
            return;
        }
        lock (_lock) _followers.Add((name, res));
        res.Closed.ContinueWith(_ => { lock (_lock) _followers.RemoveAll(f => f.Response == res); });
        await WaitClosedAsync(res).ConfigureAwait(false);
    }

    private void Action(string reference, string action, Res res)
    {
        var c = FindContainer(reference);
        if (c == null) { Fail(res, 404, $"No such container: {reference}"); return; }
        var made = MadeBy(c);
        if (made != null) { ActionCreated(made, action, res); return; }
        var state = S(c, "State");
        var id = S(c, "Id");
        switch (action)
        {
            case "start":
                lock (_lock) _stoppedContainers.Remove(id);
                if (state == "running") Send(res, 304);
                else if (state == "paused") Fail(res, 409, $"Container {id} is paused");
                else Send(res, 204);
                break;
            case "stop":
                lock (_lock) _stoppedContainers.Add(id);
                Send(res, state == "exited" ? 304 : 204);
                break;
            case "restart":
                Send(res, 204);
                break;
            case "kill":
                if (state is "running" or "paused") Send(res, 204);
                else Fail(res, 409, $"Cannot kill container: {NameOf(c)}: Container {id} is not running");
                break;
            case "pause":
                if (state == "paused") Fail(res, 409, $"Container {id} is already paused");
                else if (state == "running") Send(res, 204);
                else Fail(res, 409, $"Container {id} is not running");
                break;
            case "unpause":
                if (state == "paused") Send(res, 204);
                else Fail(res, 409, $"Container {id} is not paused");
                break;
        }
    }

    private async Task PullAsync(Dictionary<string, string> query, Res res, JsonNode? registryAuth)
    {
        var repo = Regex.Replace(query.GetValueOrDefault("fromImage", ""), "@.*$", "");
        // the engine pulls with the login of the X-Registry-Auth header: without the right one the registry says no
        var first = repo.Split('/')[0];
        var registries = Json("registries.json");
        var server = repo.Contains('/') && (first.Contains('.') || first.Contains(':') || first == "localhost") ? RegistryHost(first) : "docker.io";
        var isPrivate = server == "docker.io" ? (registries["docker.io"]?["privateRepos"]?.AsArray().Any(r => r?.ToString() == repo) ?? false) : registries[server] != null;
        if (isPrivate)
        {
            var user = registries[server];
            if (user == null || S(registryAuth, "username") != S(user, "username") || S(registryAuth, "password") != S(user, "password"))
            {
                var path = server == "docker.io" ? repo : repo[(repo.IndexOf('/') + 1)..];
                Fail(res, 401, $"Head \"https://{RegistryEndpoint(server)}/v2/{path}/manifests/{query.GetValueOrDefault("tag", "latest")}\": unauthorized: authentication required");
                return;
            }
        }
        var file = $"pull-{repo.Replace('/', '_')}.json";
        if (!Exists(file)) { Fail(res, 404, $"pull access denied for {repo}, repository does not exist or may require 'docker login'"); return; }
        var fromImage = query.GetValueOrDefault("fromImage", "");
        lock (_lock) _pulled.Add(query.TryGetValue("tag", out var tag) && tag.Length > 0 ? $"{fromImage}:{tag}" : fromImage.Contains('@') ? fromImage : $"{fromImage}:latest");
        res.StartStream(200, "application/json");
        var lines = Json(file).AsArray().Select(l => l!.ToJsonString(JsonOut)).ToList();
        res.Write(Encoding.UTF8.GetBytes(string.Join("\r\n", lines.Take(4)) + "\r\n"));
        if (_options.PullDrops)
        {
            await Task.Delay(30).ConfigureAwait(false); // the first lines are out
            res.Abort();
            return;
        }
        try
        {
            if (_options.PullSilent) await Task.Delay(Timeout.Infinite, _closed.Token).ConfigureAwait(false);
            await _pullGate.Task.WaitAsync(_closed.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        res.End(Encoding.UTF8.GetBytes(string.Join("\r\n", lines.Skip(4)) + "\r\n"));
    }

    private static JsonNode ExecFixture(ExecRecord e)
    {
        var fixtures = Json("exec.json");
        return fixtures["commands"]?[string.Join(' ', e.Cmd)] ?? fixtures["default"]!;
    }

    private async Task HandleUpgradeAsync(Conn conn, string method, string target)
    {
        var (path, _) = Split(target);
        var m = Regex.Match(path, @"^/exec/([^/]+)/start$");
        ExecRecord? exec = null;
        if (m.Success) lock (_lock) _execs.TryGetValue(m.Groups[1].Value, out exec);
        lock (_lock) _requests.Add(new RecordedRequest(method, path, new Dictionary<string, string>(), null));
        var stream = conn.Stream;
        if (!m.Success || exec == null)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: 0\r\n\r\n")).ConfigureAwait(false);
            return;
        }
        if (_options.Hang?.IsMatch(path) == true)
        {
            await Task.Delay(Timeout.Infinite, _closed.Token).ConfigureAwait(false);
            return;
        }
        try
        {
        if (_options.ExecStartDelayMs > 0) await Task.Delay(_options.ExecStartDelayMs).ConfigureAwait(false);
        if (_options.ExecStartGate != null) await _options.ExecStartGate.ConfigureAwait(false);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n")).ConfigureAwait(false);
        var fixture = ExecFixture(exec);
        if (!exec.Tty)
        {
            if (fixture["hang"]?.GetValue<bool>() == true)
            {
                await Task.Delay(Timeout.Infinite, _closed.Token).ConfigureAwait(false);
                return;
            }
            if (fixture["bigOutput"]?.GetValue<bool>() == true)
            {
                var chunk = string.Concat(Enumerable.Repeat("y\n", 512 * 1024));
                await stream.WriteAsync(Frame("stdout", chunk)).ConfigureAwait(false);
                await stream.WriteAsync(Frame("stdout", chunk)).ConfigureAwait(false);
                await stream.WriteAsync(Frame("stderr", "z\n")).ConfigureAwait(false);
            }
            foreach (var f in fixture["frames"]?.AsArray() ?? [])
                await stream.WriteAsync(Frame(S(f, "stream"), S(f, "text"))).ConfigureAwait(false);
            return;
        }
        // interactive: a greeting, then every input echoed back, until the exit input (what the HTTP parser read
        // after the start request's body is input too)
        var script = Json("exec.json")["interactive"]!;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(S(script, "greeting"))).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await conn.ReadAsync(buffer, _closed.Token).ConfigureAwait(false);
            if (read == 0) return;
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            lock (_lock) _stdin.Add(text);
            if (text == S(script, "exitOn"))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(S(script, "exitMessage"))).ConfigureAwait(false);
                return;
            }
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"{S(script, "echoPrefix")}{text}")).ConfigureAwait(false);
        }
        }
        finally
        {
            if (exec.Tty) Interlocked.Increment(ref _execSocketsClosed);
        }
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>A host's connection settings (the default host's <c>endpoint</c>/<c>tls*</c> settings, or an entry of <c>hosts</c>).</summary>
public sealed record DockerHostConfig
{
    public string Endpoint { get; init; } = "";
    public string? TlsCa { get; init; }
    public string? TlsCert { get; init; }
    public string? TlsKey { get; init; }
    public bool TlsVerify { get; init; } = true;
}

/// <summary>The settings of the plugin, read on every call (contract section 2).</summary>
public sealed record DockerSettings
{
    public string Endpoint { get; init; } = "";
    public string? TlsCa { get; init; }
    public string? TlsCert { get; init; }
    public string? TlsKey { get; init; }
    public bool TlsVerify { get; init; } = true;

    /// <summary>More hosts by name; an entry that is null or has no endpoint is dropped and logged.</summary>
    public IReadOnlyDictionary<string, DockerHostConfig?> Hosts { get; init; } = new Dictionary<string, DockerHostConfig?>();

    public bool ReadOnly { get; init; }
    public IReadOnlyList<string> Hide { get; init; } = [];
    public IReadOnlyList<string> Protect { get; init; } = [];
    public double TimeoutSeconds { get; init; } = 15;

    /// <summary>Seconds between two samples of the running containers (0-3600, default 30; 0 turns the sampler off, 1-4 are used as 5).</summary>
    public double StatsIntervalSeconds { get; init; } = 30;

    /// <summary>Hours of samples and event counts kept in memory (1-168, default 24).</summary>
    public double StatsHistoryHours { get; init; } = 24;

    /// <summary>Folders whose compose files may be shown; empty: no compose file is ever read.</summary>
    public IReadOnlyList<string> ComposeRoots { get; init; } = [];

    /// <summary>Serve callers that are not signed in (a server that is not protected).</summary>
    public bool AllowUnprotected { get; init; }

    /// <summary>Host folders a created or edited container may bind-mount (absolute paths; empty: no bind mounts).</summary>
    public IReadOnlyList<string> BindMounts { get; init; } = [];

    /// <summary>Allow the settings that give a container power over the host (privileged, capAdd, devices, host namespaces, ...).</summary>
    public bool AllowPrivileged { get; init; }

    /// <summary>The compose CLI, words split like a shell line and run without a shell (default <c>docker compose</c>).</summary>
    public string ComposeCommand { get; init; } = "docker compose";

    /// <summary>Time limit of one compose <c>up</c> in seconds (10-3600, default 900).</summary>
    public double ComposeTimeoutSeconds { get; init; } = 900;

    /// <summary>The hosts compose may change (default only <c>local</c>).</summary>
    public IReadOnlyList<string> ComposeHosts { get; init; } = ["local"];

    /// <summary>Names of the server's environment variables the compose CLI may see.</summary>
    public IReadOnlyList<string> ComposeEnv { get; init; } = [];
}

/// <summary>The settings definitions of the plugin (config provider <c>docker</c>, section <c>settings</c>) and their reader.</summary>
public static class DockerSettingsReader
{
    public static IReadOnlyList<CliConfigSettingDefinition> Definitions =>
    [
        new()
        {
            Key = "endpoint", Group = "Engine", Placeholder = "unix:///var/run/docker.sock", Label = "Endpoint", Type = CliConfigEntryTypes.String, Required = true,
            Description = "The default host: unix:///var/run/docker.sock, tcp://host:2375, tcp://host:2376 (TLS) or https://host:2376. The socket is root-equivalent, so there is no default.",
            Validation = new CliConfigValidation { Max = 500 },
        },
        new() { Key = "tlsCa", Group = "TLS", VisibleWhen = new CliConfigVisibleWhen { Key = "endpoint", NotEmpty = true, StartsWith = ["tcp://", "https://"] }, Placeholder = "/etc/docker/certs/ca.pem", Label = "TLS CA file", Description = "Path of the PEM file of the CA of the default host", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 } },
        new() { Key = "tlsCert", Group = "TLS", VisibleWhen = new CliConfigVisibleWhen { Key = "endpoint", NotEmpty = true, StartsWith = ["tcp://", "https://"] }, Placeholder = "/etc/docker/certs/cert.pem", Label = "TLS certificate file", Description = "Path of the PEM client certificate of the default host", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 } },
        new() { Key = "tlsKey", Group = "TLS", VisibleWhen = new CliConfigVisibleWhen { Key = "endpoint", NotEmpty = true, StartsWith = ["tcp://", "https://"] }, Placeholder = "/etc/docker/certs/key.pem", Label = "TLS key file", Description = "Path of the PEM client key of the default host", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 } },
        new() { Key = "tlsVerify", Group = "TLS", VisibleWhen = new CliConfigVisibleWhen { Key = "endpoint", NotEmpty = true, StartsWith = ["tcp://", "https://"] }, Label = "Verify the certificate", Description = "Verify the certificate of the engine", Type = CliConfigEntryTypes.Boolean, Default = true },
        new()
        {
            Key = "hosts", Group = "Engine",
            Items = new CliConfigItems
            {
                KeyField = "name",
                Fields =
                [
                    new() { Key = "name", Label = "Name", Type = CliConfigEntryTypes.String, Required = true, Validation = new CliConfigValidation { Pattern = "^[a-z0-9][a-z0-9-]{0,31}$" }, Placeholder = "staging" },
                    new() { Key = "endpoint", Label = "Endpoint", Type = CliConfigEntryTypes.String, Required = true, Validation = new CliConfigValidation { Max = 500 }, Placeholder = "tcp://10.0.0.5:2376" },
                    new() { Key = "tlsCa", Label = "TLS CA file", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 }, Placeholder = "/etc/docker/certs/ca.pem" },
                    new() { Key = "tlsCert", Label = "TLS certificate file", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 }, Placeholder = "/etc/docker/certs/cert.pem" },
                    new() { Key = "tlsKey", Label = "TLS key file", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 500 }, Placeholder = "/etc/docker/certs/key.pem" },
                    new() { Key = "tlsVerify", Label = "Verify the certificate", Type = CliConfigEntryTypes.Boolean, Default = JsonValue.Create(true) },
                ],
            }, Label = "More hosts", Type = CliConfigEntryTypes.Json, Default = new JsonObject(),
            Description = "Other hosts as JSON: { \"<name>\": { \"endpoint\": \"...\", \"tlsCa\": \"...\", \"tlsCert\": \"...\", \"tlsKey\": \"...\", \"tlsVerify\": true } }; names are a-z, 0-9 and -, up to 32 characters, and local is the default host",
        },
        new() { Key = "readOnly", Group = "Safety", Label = "Read only", Description = "Refuse every change (actions, pulls, exec, removals)", Type = CliConfigEntryTypes.Boolean, Default = false },
        new()
        {
            Key = "hide", Group = "Safety", Choices = new CliConfigChoicesDeclaration { Provider = "docker.containers", AllowCustom = true }, Placeholder = "postgres*", Label = "Hidden containers", Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
            Description = "Containers nobody sees: names with * wildcards (postgres*) or label:<key>[=<value>]",
        },
        new()
        {
            Key = "protect", Group = "Safety", Choices = new CliConfigChoicesDeclaration { Provider = "docker.containers", AllowCustom = true }, Placeholder = "label:protected", Label = "Protected containers", Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
            Description = "Containers that can be read but not changed: names with * wildcards or label:<key>[=<value>]",
        },
        new()
        {
            Key = "composeRoots", Group = "Compose", Placeholder = "/srv/stacks", Label = "Compose folders", Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
            Description = "Folders whose compose files may be shown on the stack pages (absolute paths); empty: no compose file is ever read",
        },
        new()
        {
            Key = "allowUnprotected", Group = "Safety", Label = "Serve unprotected callers", Type = CliConfigEntryTypes.Boolean, Default = false,
            Description = "Serve callers that are not signed in (a server without the users plugin's protection). The Docker socket is root-equivalent: leave it off unless the server is otherwise protected",
        },
        new()
        {
            Key = "bindMounts", Group = "Safety", Placeholder = "/srv/data", Label = "Bind-mountable folders", Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
            Description = "Host folders a created or edited container may bind-mount (absolute paths); a bind source must be one of them or lie under one. The folders are on the engine's machine, so list only folders whose content the admins control. Empty: bind mounts are refused",
        },
        new()
        {
            Key = "allowPrivileged", Group = "Safety", Label = "Allow privileged containers", Type = CliConfigEntryTypes.Boolean, Default = false,
            Description = "Allow a created or edited container to ask for power over the host: privileged, capAdd, devices, securityOpt and the host network, pid, ipc, userns and cgroupns modes. An edit keeps what the container already has",
        },
        new()
        {
            Key = "composeCommand", Group = "Compose", Placeholder = "docker compose", Label = "Compose command", Type = CliConfigEntryTypes.String, Default = "docker compose",
            Description = "The compose CLI, words split like a shell line and run without a shell: docker compose (default) or docker-compose. It must be installed on the machine the server runs on",
            Validation = new CliConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "composeHosts", Group = "Compose", Choices = new CliConfigChoicesDeclaration { Provider = "docker.hosts" }, Label = "Compose hosts", Type = CliConfigEntryTypes.StringList, Default = new JsonArray("local"),
            Description = "The hosts compose may change (default: local only). Compose reads env_file, build contexts, file secrets and includes from the server's disk and sends them to the engine, so other hosts are off unless listed",
        },
        new()
        {
            Key = "composeEnv", Group = "Compose", Placeholder = "TZ", Label = "Compose environment", Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
            Description = "Names of the server's environment variables the compose CLI may see (for ${VAR} in compose files); nothing else of the server's environment is passed, and names starting with DOCKER_ or COMPOSE_ are ignored",
        },
        new()
        {
            Key = "composeTimeoutSeconds", Group = "Compose", Unit = "seconds", Label = "Compose time limit (seconds)", Type = CliConfigEntryTypes.Number, Default = 900,
            Description = "Time limit of one compose up (down has 120 s)", Validation = new CliConfigValidation { Min = 10, Max = 3600 },
        },
        new()
        {
            Key = "statsIntervalSeconds", Group = "Stats", Advanced = true, Unit = "seconds", Label = "Stats sampling interval (seconds)", Type = CliConfigEntryTypes.Number, Default = 30,
            Description = "Seconds between two samples of the running containers (the Overview charts); 0 turns the sampler off, 1-4 are used as 5", Validation = new CliConfigValidation { Min = 0, Max = 3600 },
        },
        new()
        {
            Key = "statsHistoryHours", Group = "Stats", Advanced = true, Unit = "hours", Label = "Stats history (hours)", Type = CliConfigEntryTypes.Number, Default = 24,
            Description = "How long samples and event counts are kept in memory", Validation = new CliConfigValidation { Min = 1, Max = 168 },
        },
        new()
        {
            Key = "timeoutSeconds", Group = "Engine", Unit = "seconds", Label = "Timeout (seconds)", Type = CliConfigEntryTypes.Number, Default = 15,
            Description = "Timeout of one Engine API call (not of streams, pulls or exec)", Validation = new CliConfigValidation { Min = 1, Max = 120 },
        },
    ];

    private static string Text(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    private static List<string> List(JsonNode? value) =>
        value is JsonArray a
            ? a.Select(i => i is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()).Trim() : (i?.ToJsonString() ?? "null")).Where(s => s.Length > 0).ToList()
            : [];

    private static bool? Bool(JsonNode? value) => value is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>The plugin's settings from a provider's <c>value(key)</c> of section <c>settings</c>, read on every call.</summary>
    public static DockerSettings Read(Func<string, JsonNode?> value)
    {
        var raw = value("hosts");
        if (raw is JsonValue text && text.TryGetValue<string>(out var json))
        {
            try { raw = JsonNode.Parse(json); }
            catch (JsonException) { raw = null; }
        }
        var hosts = new Dictionary<string, DockerHostConfig?>();
        if (raw is JsonObject obj)
        {
            foreach (var (name, entry) in obj)
            {
                hosts[name] = entry is JsonObject e && e["endpoint"] is JsonValue ev && ev.TryGetValue<string>(out var endpoint)
                    ? new DockerHostConfig
                    {
                        Endpoint = endpoint,
                        TlsCa = NullIfEmpty(Text(e["tlsCa"])),
                        TlsCert = NullIfEmpty(Text(e["tlsCert"])),
                        TlsKey = NullIfEmpty(Text(e["tlsKey"])),
                        TlsVerify = Bool(e["tlsVerify"]) != false,
                    }
                    : null;
            }
        }
        var timeout = value("timeoutSeconds") is { } t && double.TryParse(t.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
        var composeTimeout = value("composeTimeoutSeconds") is { } ct && double.TryParse(ct.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cn) ? cn : 0;
        return new DockerSettings
        {
            StatsIntervalSeconds = Clamped(value("statsIntervalSeconds"), 30, 0, 3600),
            StatsHistoryHours = Clamped(value("statsHistoryHours"), 24, 1, 168),
            Endpoint = Text(value("endpoint")),
            TlsCa = NullIfEmpty(Text(value("tlsCa"))),
            TlsCert = NullIfEmpty(Text(value("tlsCert"))),
            TlsKey = NullIfEmpty(Text(value("tlsKey"))),
            TlsVerify = Bool(value("tlsVerify")) != false,
            Hosts = hosts,
            ReadOnly = Bool(value("readOnly")) == true,
            Hide = List(value("hide")),
            Protect = List(value("protect")),
            TimeoutSeconds = double.IsFinite(timeout) && timeout >= 1 ? Math.Min(120, timeout) : 15,
            ComposeRoots = List(value("composeRoots")),
            AllowUnprotected = Bool(value("allowUnprotected")) == true,
            ComposeCommand = Text(value("composeCommand")) is { Length: > 0 } command ? command : "docker compose",
            ComposeHosts = value("composeHosts") == null ? ["local"] : List(value("composeHosts")),
            ComposeEnv = List(value("composeEnv")),
            BindMounts = List(value("bindMounts")),
            AllowPrivileged = Bool(value("allowPrivileged")) == true,
            ComposeTimeoutSeconds = double.IsFinite(composeTimeout) && composeTimeout >= 10 ? Math.Min(3600, composeTimeout) : 900,
        };
    }

    /// <summary>A whole number clamped to its range; an absent, empty or invalid value is the default (0 is a value).</summary>
    private static double Clamped(JsonNode? raw, double fallback, double min, double max)
    {
        if (raw == null || !double.TryParse(raw.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n)) return fallback;
        return Math.Min(max, Math.Max(min, Math.Floor(n)));
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}

/// <summary>A host as the service uses it: its name and its engine connection.</summary>
public sealed record DockerHostContext(string Name, IDockerEngine Client);

/// <summary>
/// The hosts of the settings (contract section 2): <c>local</c> (the default host) first, then the valid entries of
/// <c>hosts</c> by name. Invalid entries are dropped and logged once. Connections are kept per host while its
/// configuration is unchanged.
/// </summary>
public sealed partial class DockerHosts(Func<DockerSettings> settings, ILogger? logger = null, Func<string, DockerHostConfig, TimeSpan, IDockerEngine>? factory = null,
    Qodalis.Cli.Abstractions.Health.ICliServiceHealth? health = null)
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex NamePattern();

    public const string Local = "local";

    private readonly ConcurrentDictionary<string, (string Key, IDockerEngine Client)> _clients = new();
    private readonly ConcurrentDictionary<string, byte> _warned = new();
    private readonly Func<string, DockerHostConfig, TimeSpan, IDockerEngine> _factory = factory ?? ((name, config, timeout) => new DockerEngine(name, config, timeout));

    public static bool IsValidName(string name) => NamePattern().IsMatch(name);

    private void WarnOnce(string key, string text)
    {
        if (_warned.TryAdd(key, 0)) logger?.LogWarning("{Message}", text);
    }

    /// <summary>The configured hosts by name, <c>local</c> first.</summary>
    public IReadOnlyDictionary<string, DockerHostConfig> Configs()
    {
        var result = ReadConfigs();
        // A host that left the settings leaves the health list at this read, whoever reads them (contract 38)
        if (health != null) lock (_clientsLock) Prune(result);
        return result;
    }

    private IReadOnlyDictionary<string, DockerHostConfig> ReadConfigs()
    {
        var s = settings();
        var result = new Dictionary<string, DockerHostConfig>();
        if (!string.IsNullOrWhiteSpace(s.Endpoint))
            result[Local] = new DockerHostConfig { Endpoint = s.Endpoint.Trim(), TlsCa = Empty(s.TlsCa), TlsCert = Empty(s.TlsCert), TlsKey = Empty(s.TlsKey), TlsVerify = s.TlsVerify };
        foreach (var name in (s.Hosts ?? new Dictionary<string, DockerHostConfig?>()).Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var entry = s.Hosts![name];
            if (!NamePattern().IsMatch(name) || name == Local)
            {
                WarnOnce($"name:{name}", $"docker: ignoring the host \"{name}\": invalid or reserved name");
                continue;
            }
            if (entry == null || string.IsNullOrWhiteSpace(entry.Endpoint))
            {
                WarnOnce($"entry:{name}", $"docker: ignoring the host \"{name}\": it needs an endpoint");
                continue;
            }
            result[name] = entry with { Endpoint = entry.Endpoint.Trim(), TlsCa = Empty(entry.TlsCa), TlsCert = Empty(entry.TlsCert), TlsKey = Empty(entry.TlsKey) };
        }
        return result;
    }

    private static string? Empty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private readonly object _clientsLock = new();

    /// <summary>How long a replaced connection lives on for the calls that still use it (streams, pulls) before it is disposed.</summary>
    public TimeSpan RetireDelay { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The connection of a host; null (and logged once) when its endpoint is invalid. A changed configuration swaps it atomically; the old one is disposed after <see cref="RetireDelay"/>, not under a call that is using it.</summary>
    public IDockerEngine? Client(string name, DockerHostConfig config)
    {
        var timeout = TimeSpan.FromSeconds(Math.Min(120, Math.Max(1, settings().TimeoutSeconds is var t && t > 0 ? t : 15)));
        var key = JsonSerializer.Serialize(new object[] { config, timeout.TotalMilliseconds });
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(name, out var cached) && cached.Key == key) return cached.Client;
            IDockerEngine client;
            try
            {
                client = _factory(name, config, timeout);
            }
            catch (Exception ex)
            {
                WarnOnce($"endpoint:{name}:{key}", $"docker: ignoring the host \"{name}\": {ex.Message}");
                return null;
            }
            if (_clients.TryGetValue(name, out var old)) Retire(old.Client);
            _clients[name] = (key, client);
            Watch(name, client);
            return client;
        }
    }

    // ---- the health list (contract 37): docker:<host> ----

    private readonly Dictionary<string, Qodalis.Cli.Abstractions.Health.CliPluginHealthHandle> _handles = new(StringComparer.Ordinal);

    /// <summary>Lists every configured host as <c>docker:&lt;host&gt;</c>, <c>unknown</c> until the engine was asked once (called when the plugin starts).</summary>
    public void ListInHealth()
    {
        foreach (var (name, config) in Configs()) Client(name, config);
    }

    /// <summary>Called under the clients lock with a host's new connection: a changed host registers again, a host that left the settings leaves the list.</summary>
    private void Watch(string name, IDockerEngine client)
    {
        if (health == null) return;
        if (_handles.TryGetValue(name, out var previous)) previous.Unregister();
        var handle = Qodalis.Cli.Abstractions.Health.CliPluginHealth.Register(health, $"docker:{name}", $"Docker: {name}", client.Display);
        _handles[name] = handle;
        if (client is DockerEngine engine) engine.Reach = handle;
        Configs(); // reading the settings prunes the entries of hosts that left
    }

    /// <summary>A host that left the settings leaves the list (called under the clients lock).</summary>
    private void Prune(IReadOnlyDictionary<string, DockerHostConfig> wanted)
    {
        foreach (var other in _handles.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
        {
            _handles[other].Unregister();
            _handles.Remove(other);
        }
    }

    /// <summary>Takes the entries out of the health list (the plugin stops).</summary>
    public void ClearHealth()
    {
        lock (_clientsLock)
        {
            foreach (var handle in _handles.Values) handle.Unregister();
            _handles.Clear();
        }
    }

    private void Retire(IDockerEngine client) =>
        _ = Task.Delay(RetireDelay).ContinueWith(_ =>
        {
            try { client.Dispose(); }
            catch (Exception)
            {
                // already gone
            }
        }, TaskScheduler.Default);

    /// <summary>The host called <paramref name="name"/> (default <c>local</c>); 404 when unknown.</summary>
    public DockerHostContext Host(string? name)
    {
        var wanted = string.IsNullOrWhiteSpace(name) ? Local : name.Trim();
        var configs = Configs();
        var client = configs.TryGetValue(wanted, out var config) ? Client(wanted, config) : null;
        if (client == null) throw new DockerEngineException(404, $"unknown Docker host: {wanted}");
        return new DockerHostContext(wanted, client);
    }
}

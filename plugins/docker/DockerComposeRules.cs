using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>
/// The compose allow-lists (third review): a list of forbidden compose fields never ends, so a file is checked against the keys
/// that are allowed; anything else needs <c>allowPrivileged</c>. These checks read the JSON <c>compose config --format json</c>
/// printed and need no engine; the rules that need the engine (container modes, volumes, names) stay in the service.
/// Port of cli-server-node's <c>compose-rules.ts</c>.
/// </summary>
internal static class DockerComposeRules
{
    public static readonly HashSet<string> TopLevelKeys = ["name", "services", "networks", "volumes", "secrets", "configs"];

    public static readonly HashSet<string> ServiceKeys =
    [
        "annotations", "attach", "build", "blkio_config", "cap_drop", "command", "configs", "container_name", "cpu_count", "cpu_percent", "cpu_period", "cpu_quota",
        "cpu_rt_period", "cpu_rt_runtime", "cpu_shares", "cpus", "cpuset", "depends_on", "deploy", "dns", "dns_opt", "dns_search", "domainname", "entrypoint",
        "environment", "expose", "external_links", "extra_hosts", "healthcheck", "hostname", "image", "init", "ipc", "labels", "links", "logging",
        "mac_address", "mem_limit", "mem_reservation", "mem_swappiness", "memswap_limit", "network_mode", "networks", "oom_score_adj", "pid", "pids_limit", "platform",
        "ports", "post_start", "pre_stop", "pull_policy", "read_only", "restart", "scale", "secrets", "shm_size", "stdin_open", "stop_grace_period", "stop_signal",
        "sysctls", "tmpfs", "tty", "ulimits", "user", "volumes", "volumes_from", "working_dir", "profiles", "env_file", "label_file",
    ];

    /// <summary>The log drivers that are free: their options are free too.</summary>
    public static readonly HashSet<string> LogDrivers = ["json-file", "local", "journald", "none"];

    public static readonly HashSet<string> DeployKeys = ["resources", "replicas", "restart_policy", "labels", "mode", "update_config", "rollback_config", "placement"];

    public static readonly HashSet<string> BuildKeys =
        ["context", "dockerfile", "dockerfile_inline", "args", "target", "labels", "tags", "shm_size", "extra_hosts", "platforms", "pull", "no_cache", "additional_contexts"];

    private static readonly HashSet<string> NetworkKeys = ["name", "external", "labels", "attachable", "internal", "enable_ipv6", "ipam", "driver"];
    private static readonly HashSet<string> IpamConfigKeys = ["subnet", "gateway", "ip_range"];
    private static readonly HashSet<string> VolumeKeys = ["name", "external", "labels", "driver"];

    /// <summary><c>x-…</c> entries are compose's own extension fields: they are inert, so they are not checked.</summary>
    private static bool Extension(string key) => key.StartsWith("x-", StringComparison.Ordinal);

    /// <summary>An absent value: compose prints <c>null</c> for fields it has no value for.</summary>
    private static bool Absent(JsonNode? value) => value == null;

    /// <summary>JavaScript's <c>Object.keys(value).length</c> for the values a compose file can hold.</summary>
    private static int KeyCount(JsonNode? value) => value switch
    {
        JsonObject o => o.Count,
        JsonArray a => a.Count,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length,
        _ => 0,
    };

    private static string? StringOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The first line of a compose message, at most 300 characters (a parse error quotes as little of a file as possible).</summary>
    public static string FirstLine(string text, int max = 300)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length > max ? line[..max] : line;
    }

    /// <summary><c>2.23.3</c> / <c>v5.7.1</c> / <c>Docker Compose version v2.24.0</c> to (major, minor); null when it has no version.</summary>
    public static (int Major, int Minor)? ComposeVersionOf(string? text)
    {
        var m = Regex.Match(text ?? "", @"(\d+)\.(\d+)");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    /// <summary>Whether a compose version is older than 2.24 (the first with <c>config --no-env-resolution</c>); an unknown version is not.</summary>
    public static bool ComposeTooOld(string? text) =>
        ComposeVersionOf(text) is { } v && (v.Major < 2 || (v.Major == 2 && v.Minor < 24));

    private static DockerEngineException Needs(string at, string key) => new(400, $"{at}{key} needs the allowPrivileged setting");

    /// <summary>The top-level keys of the file: anything but <c>name</c>, <c>services</c>, <c>networks</c>, <c>volumes</c>, <c>secrets</c> and <c>configs</c> is 400 <c>&lt;key&gt; is not supported</c>.</summary>
    public static void CheckTopLevelKeys(JsonNode? config, bool allowPrivileged)
    {
        if (allowPrivileged || config is not JsonObject o) return;
        foreach (var (key, _) in o)
        {
            if (!TopLevelKeys.Contains(key) && !Extension(key)) throw new DockerEngineException(400, $"{key} is not supported");
        }
    }

    /// <summary>The keys of one service (and of its <c>deploy</c> and hooks): every key outside the allowed ones is 400 <c>service &lt;s&gt;: &lt;key&gt; needs the allowPrivileged setting</c>.</summary>
    public static void CheckServiceKeys(string service, JsonNode? definition, bool allowPrivileged)
    {
        if (allowPrivileged) return;
        var at = $"service {service}: ";
        var def = definition as JsonObject ?? new JsonObject();
        foreach (var (key, value) in def)
        {
            if (Extension(key)) continue;
            if (!ServiceKeys.Contains(key))
            {
                if (Absent(value)) continue;
                throw Needs(at, key);
            }
        }
        if (def["deploy"] is JsonObject deploy)
        {
            foreach (var (key, value) in deploy)
            {
                if (!DeployKeys.Contains(key) && !Absent(value) && !Extension(key)) throw Needs(at, $"deploy.{key}");
            }
            var mode = deploy["mode"];
            if (mode != null && StringOf(mode) is not ("replicated" or "global")) throw Needs(at, "deploy.mode");
            if (deploy["resources"] is JsonObject resources)
            {
                foreach (var (key, value) in resources)
                    if (key != "limits" && key != "reservations" && !Absent(value)) throw Needs(at, $"deploy.resources.{key}");
                if ((resources["reservations"] as JsonObject)?["devices"] is JsonArray { Count: > 0 }) throw Needs(at, "deploy.resources.reservations.devices");
            }
        }
        if (def["logging"] is JsonObject logging && StringOf(logging["driver"]) is { Length: > 0 } driver && !LogDrivers.Contains(driver))
            throw new DockerEngineException(400, $"{at}logging driver {driver} needs the allowPrivileged setting");
        var annotations = def["annotations"];
        var annotationKeys = annotations is JsonArray aa ? aa.Select(a => (a is JsonValue av && av.TryGetValue<string>(out var at2) ? at2 : a?.ToString() ?? "").Split('=')[0]).ToList()
            : annotations is JsonObject ao ? ao.Select(kv => kv.Key).ToList() : [];
        var risky = annotationKeys.FirstOrDefault(k => k.StartsWith("run.oci.", StringComparison.Ordinal) || k.StartsWith("io.containerd.", StringComparison.Ordinal));
        if (risky != null) throw new DockerEngineException(400, $"{at}annotation {risky} needs the allowPrivileged setting");
        foreach (var hook in new[] { "post_start", "pre_stop" })
        {
            if (def[hook] is JsonArray list && list.Any(h => h is JsonObject ho && ho["privileged"] is JsonValue pv && pv.TryGetValue<bool>(out var priv) && priv))
                throw Needs(at, hook);
        }
    }

    private static bool RegistryCache(JsonNode? entry)
    {
        if (StringOf(entry) is { } text)
        {
            var type = Regex.Match(text, "(?:^|,)type=([^,]+)");
            return !type.Success || type.Groups[1].Value == "registry";
        }
        if (entry is JsonObject o)
        {
            if (!o.TryGetPropertyValue("type", out var t)) return true;
            return StringOf(t) == "registry";
        }
        return false;
    }

    /// <summary><c>build</c>: only the allowed keys (<c>cache_from</c> and <c>cache_to</c> only of the registry type); the rest is 400 <c>service &lt;s&gt;: build.&lt;key&gt; is not allowed</c>.</summary>
    public static void CheckBuildKeys(string service, JsonNode? build)
    {
        if (build is not JsonObject o) return;
        var at = $"service {service}: ";
        DockerEngineException Refuse(string key) => new(400, $"{at}build.{key} is not allowed");
        foreach (var (key, value) in o)
        {
            if (key is "cache_from" or "cache_to")
            {
                var entries = value is JsonArray a ? a.ToList() : value == null ? [] : new List<JsonNode?> { value };
                if (!entries.All(RegistryCache)) throw Refuse(key);
                continue;
            }
            if (!BuildKeys.Contains(key) && !Absent(value) && !Extension(key)) throw Refuse(key);
        }
    }

    /// <summary>Top-level <c>networks</c>: the allowed keys; <c>driver_opts</c> or a driver other than <c>bridge</c> is 400 <c>network &lt;name&gt;: driver options need the allowPrivileged setting</c>.</summary>
    public static void CheckNetworkEntries(JsonNode? networks, bool allowPrivileged)
    {
        if (allowPrivileged || networks is not JsonObject all) return;
        foreach (var (name, node) in all)
        {
            if (node is not JsonObject def) continue;
            DockerEngineException Drivers() => new(400, $"network {name}: driver options need the allowPrivileged setting");
            if (def["driver_opts"] != null && KeyCount(def["driver_opts"]) > 0) throw Drivers();
            if (StringOf(def["driver"]) is { Length: > 0 } driver && driver != "bridge") throw Drivers();
            foreach (var (key, value) in def)
            {
                if (key == "driver_opts" || NetworkKeys.Contains(key) || Absent(value) || Extension(key)) continue;
                throw new DockerEngineException(400, $"network {name}: {key} needs the allowPrivileged setting");
            }
            if (def["ipam"] is JsonObject ipam)
            {
                foreach (var (key, value) in ipam)
                {
                    if (key == "config" || Absent(value) || (value is JsonObject or JsonArray && KeyCount(value) == 0)) continue;
                    throw new DockerEngineException(400, $"network {name}: ipam needs the allowPrivileged setting");
                }
                foreach (var entry in ipam["config"] is JsonArray configs ? configs : [])
                {
                    if (entry is not JsonObject eo) continue;
                    foreach (var (key, value) in eo)
                        if (!IpamConfigKeys.Contains(key) && !Absent(value)) throw new DockerEngineException(400, $"network {name}: ipam needs the allowPrivileged setting");
                }
            }
        }
    }

    /// <summary>Top-level <c>volumes</c>: <c>name</c>, <c>external</c>, <c>labels</c> and <c>driver</c> local without <c>driver_opts</c> (anything else needs <c>allowPrivileged</c>).</summary>
    public static void CheckVolumeEntries(JsonNode? volumes, bool allowPrivileged)
    {
        if (allowPrivileged || volumes is not JsonObject all) return;
        foreach (var (name, node) in all)
        {
            if (node is not JsonObject def) continue;
            var opts = def["driver_opts"];
            if ((opts is JsonObject or JsonArray && KeyCount(opts) > 0) || (StringOf(def["driver"]) is { Length: > 0 } driver && driver != "local"))
                throw new DockerEngineException(400, $"volume {name}: driver options need the allowPrivileged setting");
            foreach (var (key, value) in def)
            {
                if (key == "driver_opts" || VolumeKeys.Contains(key) || Absent(value) || Extension(key)) continue;
                throw new DockerEngineException(400, $"volume {name}: {key} needs the allowPrivileged setting");
            }
        }
    }
}

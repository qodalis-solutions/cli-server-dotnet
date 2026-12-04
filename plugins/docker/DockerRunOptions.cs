using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

// The options of `docker run`, `docker create` and `docker update` (section 13), read from the raw command line as the
// Docker CLI spells them (cli-server-node's run-options.ts). Pure: it turns words into a (not yet validated) spec as JSON;
// the service validates it.

/// <summary>What the words after the sub-command say.</summary>
public sealed class ParsedLine
{
    public string? Host { get; init; }

    /// <summary>The spec as typed (not validated), keys in the order the options came.</summary>
    public JsonObject Spec { get; init; } = [];

    public string? Pull { get; init; }

    /// <summary>Words that are not options: for <c>run</c> and <c>create</c> the image and the command; for <c>update</c> the containers.</summary>
    public List<string> Positionals { get; init; } = [];

    /// <summary>How many options were given.</summary>
    public int Options { get; init; }
}

public static class DockerRunOptions
{
    private static DockerEngineException Bad(string text) => new(400, text);

    private static readonly Regex SizePattern = new(@"^(\d+(?:\.\d+)?)([bkmg]?)b?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CountPattern = new(@"^-?\d+\z", RegexOptions.CultureInvariant);

    private static double ParseNumber(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary><c>512m</c>, <c>1g</c>, <c>100k</c>, <c>2048</c> -&gt; bytes (1024-based, units b k m g); <c>-1</c> is allowed where the caller says so.</summary>
    public static double ParseSize(string text, bool allowUnlimited = false)
    {
        if (allowUnlimited && text == "-1") return -1;
        var m = SizePattern.Match(text.Trim());
        if (!m.Success) throw Bad($"invalid size {text} (use b, k, m or g, for example 512m)");
        var factor = m.Groups[2].Value.ToLowerInvariant() switch { "k" => 1024.0, "m" => 1048576.0, "g" => 1073741824.0, _ => 1.0 };
        return Math.Floor(ParseNumber(m.Groups[1].Value) * factor + 0.5);
    }

    private static readonly Regex DurationPart = new(@"\G([0-9]+(?:[.][0-9]+)?)(ms|s|m|h)", RegexOptions.CultureInvariant);

    /// <summary><c>500ms</c>, <c>30s</c>, <c>5m</c>, <c>1h</c> and Go's compound form (<c>1m30s</c>, <c>1h2m</c>) -&gt; seconds.</summary>
    public static double ParseDuration(string text)
    {
        var value = text.Trim();
        if (value == "0") return 0;
        var total = 0.0;
        var at = 0;
        while (at < value.Length)
        {
            var m = DurationPart.Match(value, at);
            if (!m.Success) throw Bad($"invalid duration {text} (use ms, s, m or h, for example 30s or 1m30s)");
            var factor = m.Groups[2].Value switch { "ms" => 0.001, "s" => 1.0, "m" => 60.0, _ => 3600.0 };
            total += ParseNumber(m.Groups[1].Value) * factor;
            at += m.Length;
        }
        return value.Length > 0 ? total : throw Bad($"invalid duration {text} (use ms, s, m or h, for example 30s or 1m30s)");
    }

    private static double Count(string text, string name) =>
        CountPattern.IsMatch(text.Trim()) ? ParseNumber(text.Trim()) : throw Bad($"{name} must be a whole number");

    private static double Decimal(string text, string name)
    {
        if (text.Trim().Length == 0 || !double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n)) throw Bad($"{name} must be a number");
        return n;
    }

    /// <summary><c>[ip:][public:]private[/proto]</c>, the ip of IPv6 in brackets.</summary>
    public static JsonObject ParsePublish(string text)
    {
        var rest = text;
        string? type = null;
        var slash = rest.LastIndexOf('/');
        if (slash >= 0)
        {
            type = rest[(slash + 1)..];
            rest = rest[..slash];
        }
        string? ip = null;
        if (rest.StartsWith('['))
        {
            var end = rest.IndexOf(']');
            if (end < 0 || end + 1 >= rest.Length || rest[end + 1] != ':') throw Bad($"invalid publish {text}");
            ip = rest[1..end];
            rest = rest[(end + 2)..];
        }
        var parts = rest.Split(':').ToList();
        if (parts.Count > 3 || (ip != null && parts.Count > 2) || (ip == null && parts.Count == 3 && parts[0].Length == 0)) throw Bad($"invalid publish {text}");
        if (ip == null && parts.Count == 3)
        {
            ip = parts[0];
            parts.RemoveAt(0);
        }
        double Port(string s) => s.Length > 0 && s.All(c => c is >= '0' and <= '9') ? ParseNumber(s) : throw Bad($"invalid publish {text}");
        var result = new JsonObject { ["private"] = Port(parts[^1]) };
        if (parts.Count == 2 && parts[0].Length > 0) result["public"] = Port(parts[0]);
        if (!string.IsNullOrEmpty(ip)) result["ip"] = ip;
        if (!string.IsNullOrEmpty(type)) result["type"] = type;
        return result;
    }

    /// <summary><c>source:destination[:ro]</c> (a source starting with <c>/</c> is a bind, else a volume name) or just <c>destination</c> (anonymous volume).</summary>
    public static JsonObject ParseVolume(string text)
    {
        var parts = text.Split(':');
        if (parts.Length > 3) throw Bad($"invalid volume {text}");
        if (parts.Length == 1) return new JsonObject { ["type"] = "volume", ["destination"] = parts[0] };
        var source = parts[0];
        if (source.Length == 0) throw Bad($"invalid volume {text}");
        var mount = new JsonObject { ["type"] = source.StartsWith('/') ? "bind" : "volume", ["source"] = source, ["destination"] = parts[1] };
        foreach (var o in parts.Length > 2 && parts[2].Length > 0 ? parts[2].Split(',') : [])
        {
            if (o == "ro") mount["readOnly"] = true;
            else if (o != "rw") throw Bad($"unknown volume option {o}");
        }
        return mount;
    }

    /// <summary><c>type=bind,source=/a,target=/b,readonly</c></summary>
    public static JsonObject ParseMount(string text)
    {
        var mount = new JsonObject { ["type"] = "volume" };
        foreach (var part in text.Split(','))
        {
            var eq = part.IndexOf('=');
            var key = eq < 0 ? part : part[..eq];
            string? value = eq < 0 ? null : part[(eq + 1)..];
            switch (key)
            {
                case "type": mount["type"] = value; break;
                case "source" or "src": mount["source"] = value; break;
                case "target" or "destination" or "dst": mount["destination"] = value; break;
                case "readonly" or "ro": mount["readOnly"] = value == null || value == "true" || value == "1"; break;
                case "tmpfs-size": mount["tmpfsSizeBytes"] = ParseSize(value ?? ""); break;
                default: throw Bad($"unknown mount option {key}");
            }
        }
        return mount;
    }

    /// <summary><c>restart</c> value: <c>no</c>, <c>always</c>, <c>unless-stopped</c>, <c>on-failure[:n]</c>.</summary>
    public static (string Policy, double? MaxRetries) ParseRestart(string text)
    {
        var parts = text.Split(':');
        var name = parts[0];
        var retries = parts.Length > 1 ? parts[1] : null;
        if (name is not ("no" or "always" or "unless-stopped" or "on-failure") || parts.Length > 2) throw Bad($"invalid restart policy {text}");
        if (retries != null && name != "on-failure") throw Bad("a retry count only applies to the on-failure restart policy");
        return (name, retries != null ? Count(retries, "the restart retry count") : null);
    }

    private static (string Key, string Value) KeyValue(string text, string what)
    {
        var eq = text.IndexOf('=');
        if (eq < 0) return (text, "");
        if (eq == 0) throw Bad($"invalid {what} {text}");
        return (text[..eq], text[(eq + 1)..]);
    }

    private sealed class State
    {
        public JsonObject Spec = [];
        public List<string> Networks = [];
        public List<string> Aliases = [];
        public string? Ipv4, Ipv6;
        public string? HealthCmd;
        public bool HealthNone;
        public double? HealthInterval, HealthTimeout, HealthStartPeriod, HealthRetries;
        public string? Pull;
        public string? Host;
    }

    private sealed record OptionDef(string Name, string? Short, bool IsBool, bool Run, Action<State, string> Apply);

    private static JsonArray Push(State s, string key)
    {
        if (s.Spec[key] is not JsonArray a) s.Spec[key] = a = new JsonArray();
        return a;
    }

    private static JsonObject Map(State s, string key)
    {
        if (s.Spec[key] is not JsonObject o) s.Spec[key] = o = new JsonObject();
        return o;
    }

    private static Action<State, string> Set(string key) => (s, v) => s.Spec[key] = v;
    private static Action<State, string> SetNumber(string key, Func<string, double> f) => (s, v) => s.Spec[key] = f(v);
    private static Action<State, string> Flag(string key) => (s, _) => s.Spec[key] = true;
    private static Action<State, string> Add(string key) => (s, v) => Push(s, key).Add(JsonValue.Create(v));
    private static Action<State, string> AddNode(string key, Func<string, JsonNode> f) => (s, v) => Push(s, key).Add(f(v));

    private static OptionDef Opt(string name, bool run, Action<State, string> apply, string? shortName = null, bool isBool = false) => new(name, shortName, isBool, run, apply);

    private static readonly List<OptionDef> Options =
    [
        Opt("host", false, (s, v) => s.Host = v),
        Opt("name", true, Set("name")),
        Opt("publish", true, AddNode("ports", v => ParsePublish(v)), "p"),
        Opt("publish-all", true, Flag("publishAll"), "P", true),
        Opt("env", true, Add("env"), "e"),
        Opt("env-file", true, (_, _) => throw Bad("--env-file is not supported")),
        Opt("label", true, (s, v) =>
        {
            var (key, value) = KeyValue(v, "label");
            Map(s, "labels")[key] = value;
        }, "l"),
        Opt("volume", true, AddNode("mounts", v => ParseVolume(v)), "v"),
        Opt("mount", true, AddNode("mounts", v => ParseMount(v))),
        Opt("tmpfs", true, (s, v) =>
        {
            var colon = v.IndexOf(':');
            var mount = new JsonObject { ["type"] = "tmpfs", ["destination"] = colon < 0 ? v : v[..colon] };
            foreach (var o in colon < 0 ? [] : v[(colon + 1)..].Split(','))
            {
                var (key, value) = KeyValue(o, "tmpfs option");
                if (key != "size") throw Bad($"unknown tmpfs option {key}");
                mount["tmpfsSizeBytes"] = ParseSize(value);
            }
            Push(s, "mounts").Add(mount);
        }),
        Opt("network", true, (s, v) => s.Networks.Add(v)),
        Opt("network-alias", true, (s, v) => s.Aliases.Add(v)),
        Opt("ip", true, (s, v) => s.Ipv4 = v),
        Opt("ip6", true, (s, v) => s.Ipv6 = v),
        Opt("dns", true, Add("dns")),
        Opt("dns-search", true, Add("dnsSearch")),
        Opt("dns-option", true, Add("dnsOptions")),
        Opt("add-host", true, Add("extraHosts")),
        Opt("restart", false, (s, v) =>
        {
            var (policy, retries) = ParseRestart(v);
            s.Spec["restartPolicy"] = policy;
            if (retries != null) s.Spec["maxRetries"] = retries;
        }),
        Opt("memory", false, SetNumber("memoryBytes", v => ParseSize(v)), "m"),
        Opt("memory-reservation", false, SetNumber("memoryReservationBytes", v => ParseSize(v))),
        Opt("memory-swap", false, SetNumber("memorySwapBytes", v => ParseSize(v, true))),
        Opt("cpus", false, SetNumber("cpus", v => Decimal(v, "--cpus"))),
        Opt("cpu-shares", false, SetNumber("cpuShares", v => Count(v, "--cpu-shares"))),
        Opt("cpuset-cpus", false, Set("cpusetCpus")),
        Opt("pids-limit", false, SetNumber("pidsLimit", v => Count(v, "--pids-limit"))),
        Opt("shm-size", true, SetNumber("shmSizeBytes", v => ParseSize(v))),
        Opt("ulimit", true, (s, v) =>
        {
            var (name, limit) = KeyValue(v, "ulimit");
            var parts = limit.Split(':');
            var soft = parts[0];
            var hard = parts.Length > 1 ? parts[1] : soft;
            Push(s, "ulimits").Add(new JsonObject { ["name"] = name, ["soft"] = Count(soft, "--ulimit"), ["hard"] = Count(hard, "--ulimit") });
        }),
        Opt("health-cmd", true, (s, v) => s.HealthCmd = v),
        Opt("health-interval", true, (s, v) => s.HealthInterval = ParseDuration(v)),
        Opt("health-timeout", true, (s, v) => s.HealthTimeout = ParseDuration(v)),
        Opt("health-start-period", true, (s, v) => s.HealthStartPeriod = ParseDuration(v)),
        Opt("health-retries", true, (s, v) => s.HealthRetries = Count(v, "--health-retries")),
        Opt("no-healthcheck", true, (s, _) => s.HealthNone = true, null, true),
        Opt("stop-signal", true, Set("stopSignal")),
        Opt("stop-timeout", true, SetNumber("stopTimeoutSeconds", v => Count(v, "--stop-timeout"))),
        Opt("init", true, Flag("init"), null, true),
        Opt("read-only", true, Flag("readOnlyRootfs"), null, true),
        Opt("rm", true, Flag("autoRemove"), null, true),
        Opt("log-driver", true, Set("logDriver")),
        Opt("log-opt", true, (s, v) =>
        {
            var (key, value) = KeyValue(v, "log option");
            Map(s, "logOptions")[key] = value;
        }),
        Opt("sysctl", true, (s, v) =>
        {
            var (key, value) = KeyValue(v, "sysctl");
            Map(s, "sysctls")[key] = value;
        }),
        Opt("cap-add", true, Add("capAdd")),
        Opt("cap-drop", true, Add("capDrop")),
        Opt("privileged", true, Flag("privileged"), null, true),
        Opt("device", true, (s, v) =>
        {
            var parts = v.Split(':');
            var host = parts[0];
            var container = parts.Length > 1 ? parts[1] : null;
            var permissions = parts.Length > 2 ? parts[2] : null;
            if (host.Length == 0 || parts.Length > 3) throw Bad($"invalid device {v}");
            var device = new JsonObject { ["host"] = host };
            if (!string.IsNullOrEmpty(container)) device["container"] = container;
            if (!string.IsNullOrEmpty(permissions)) device["permissions"] = permissions;
            Push(s, "devices").Add(device);
        }),
        Opt("security-opt", true, Add("securityOpt")),
        Opt("pid", true, Set("pidMode")),
        Opt("ipc", true, Set("ipcMode")),
        Opt("userns", true, Set("usernsMode")),
        Opt("cgroupns", true, Set("cgroupnsMode")),
        Opt("platform", true, Set("platform")),
        Opt("workdir", true, Set("workdir"), "w"),
        Opt("user", true, Set("user"), "u"),
        Opt("hostname", true, Set("hostname"), "h"),
        Opt("domainname", true, Set("domainname")),
        Opt("entrypoint", true, (s, v) => s.Spec["entrypoint"] = new JsonArray(JsonValue.Create(v))),
        Opt("tty", true, Flag("tty"), "t", true),
        Opt("interactive", true, Flag("openStdin"), "i", true),
        Opt("detach", true, (_, _) => { }, "d", true),
        Opt("pull", true, (s, v) =>
        {
            if (v is not ("missing" or "always" or "never")) throw Bad("--pull must be missing, always or never");
            s.Pull = v;
        }),
    ];

    /// <summary>The options of <c>docker run</c> and <c>docker create</c> (for the command's parameter list).</summary>
    public static readonly IReadOnlyList<(string Name, string? Short, bool IsBool)> RunOptionNames =
        Options.Where(o => o.Run || o.Name is "host" or "restart" or "memory").Select(o => (o.Name, o.Short, o.IsBool)).ToList();

    private static readonly Dictionary<string, OptionDef> ByLong = Options.ToDictionary(o => o.Name);
    private static readonly Dictionary<string, OptionDef> ByShort = Options.Where(o => o.Short != null).ToDictionary(o => o.Short!);

    /// <summary>
    /// Reads the words after the sub-command. <c>run</c> and <c>create</c> stop reading options at the first word that is not one
    /// (the image: everything after it is the command, as in Docker); <c>update</c> reads options anywhere and returns the other
    /// words (<paramref name="update"/>: it has a few options).
    /// </summary>
    public static ParsedLine Parse(IReadOnlyList<string> words, bool update)
    {
        var s = new State();
        var positionals = new List<string>();
        var options = 0;
        OptionDef Usable(OptionDef? o, string typed) => o == null || (update && o.Run) ? throw Bad($"unknown option {typed}") : o;
        var i = 0;
        for (; i < words.Count; i++)
        {
            var w = words[i];
            if (w == "--")
            {
                i++;
                break;
            }
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = w.IndexOf('=');
                var typed = eq < 0 ? w : w[..eq];
                var def = Usable(ByLong.GetValueOrDefault(typed[2..]), typed);
                string value;
                if (def.IsBool)
                {
                    var given = eq < 0 ? "true" : w[(eq + 1)..];
                    if (given == "false") continue;
                    if (given != "true") throw Bad($"option {typed} takes no value");
                    value = "";
                }
                else if (eq >= 0)
                {
                    value = w[(eq + 1)..];
                }
                else
                {
                    if (i + 1 >= words.Count) throw Bad($"option {typed} needs a value");
                    value = words[++i];
                }
                def.Apply(s, value);
                options++;
                continue;
            }
            if (w.StartsWith('-') && w.Length > 1)
            {
                for (var k = 1; k < w.Length; k++)
                {
                    var typed = $"-{w[k]}";
                    var def = Usable(ByShort.GetValueOrDefault(w[k].ToString()), typed);
                    if (def.IsBool)
                    {
                        def.Apply(s, "");
                        options++;
                        continue;
                    }
                    var value = w[(k + 1)..];
                    if (value.StartsWith('=')) value = value[1..];
                    if (value.Length == 0)
                    {
                        if (i + 1 >= words.Count) throw Bad($"option {typed} needs a value");
                        value = words[++i];
                    }
                    def.Apply(s, value);
                    options++;
                    break;
                }
                continue;
            }
            if (!update) break; // the image
            positionals.Add(w);
        }
        var rest = words.Skip(i).ToList();
        var all = update ? [.. positionals, .. rest] : rest;
        var spec = s.Spec;

        // networks: the first one is the mode or the first network
        if (s.Networks.Count > 0)
        {
            var first = s.Networks[0];
            if (first is "host" or "none" || first.StartsWith("container:", StringComparison.Ordinal))
            {
                spec["networkMode"] = first;
                if (s.Networks.Count > 1) spec["networks"] = NetworkList(s.Networks.Skip(1)); // refused by the spec check
            }
            else if (s.Networks.Count == 1 && first is "bridge" or "default")
            {
                spec["networkMode"] = first;
            }
            else
            {
                spec["networks"] = NetworkList(s.Networks);
            }
        }
        if (s.Aliases.Count > 0 || !string.IsNullOrEmpty(s.Ipv4) || !string.IsNullOrEmpty(s.Ipv6))
        {
            var first = (spec["networks"] as JsonArray)?.FirstOrDefault() as JsonObject;
            if (first == null) throw Bad("--network-alias, --ip and --ip6 need a network (--network <name>)");
            if (s.Aliases.Count > 0) first["aliases"] = DockerContainers.Arr(s.Aliases);
            if (!string.IsNullOrEmpty(s.Ipv4)) first["ipv4Address"] = s.Ipv4;
            if (!string.IsNullOrEmpty(s.Ipv6)) first["ipv6Address"] = s.Ipv6;
        }
        // health check
        var anyHealth = s.HealthCmd != null || s.HealthInterval != null || s.HealthTimeout != null || s.HealthStartPeriod != null || s.HealthRetries != null;
        if (s.HealthNone)
        {
            if (anyHealth) throw Bad("--no-healthcheck cannot be combined with the other --health options");
            spec["healthcheck"] = new JsonObject { ["test"] = DockerContainers.Arr(["NONE"]) };
        }
        else if (anyHealth)
        {
            if (s.HealthCmd == null) throw Bad("the --health options need --health-cmd");
            var hc = new JsonObject { ["test"] = DockerContainers.Arr(["CMD-SHELL", s.HealthCmd]) };
            if (s.HealthInterval != null) hc["intervalSeconds"] = s.HealthInterval;
            if (s.HealthTimeout != null) hc["timeoutSeconds"] = s.HealthTimeout;
            if (s.HealthStartPeriod != null) hc["startPeriodSeconds"] = s.HealthStartPeriod;
            if (s.HealthRetries != null) hc["retries"] = s.HealthRetries;
            spec["healthcheck"] = hc;
        }
        return new ParsedLine { Host = string.IsNullOrEmpty(s.Host) ? null : s.Host, Spec = spec, Pull = s.Pull, Positionals = all, Options = options };
    }

    private static JsonArray NetworkList(IEnumerable<string> names)
    {
        var a = new JsonArray();
        foreach (var n in names) a.Add(new JsonObject { ["name"] = n });
        return a;
    }

    /// <summary>
    /// The words after <c>docker [--host x] &lt;verb&gt;</c> of a raw command line, plus the host given before the verb. Without
    /// the verb in the line the whole list is returned as it is.
    /// </summary>
    public static (string? Host, List<string> Words) WordsAfterVerb(IReadOnlyList<string> tokens, string verb)
    {
        string? host = null;
        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t == verb) return (host, tokens.Skip(i + 1).ToList());
            var m = Regex.Match(t, @"^--host(?:=(.*))?\z", RegexOptions.Singleline);
            if (m.Success)
            {
                host = m.Groups[1].Success ? m.Groups[1].Value : i + 1 < tokens.Count ? tokens[i + 1] : null;
                if (!m.Groups[1].Success) i++;
            }
        }
        return (host, tokens.Skip(1).ToList());
    }
}

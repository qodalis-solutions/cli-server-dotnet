using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

// Creating and editing containers (contract section 13), as cli-server-node's containers.ts: the ContainerSpec a person
// writes, its validation, the rules of the bindMounts and allowPrivileged settings, the mapping to the Engine API's
// create body, the spec of an existing container (image defaults left out, secrets masked) and the comparison that tells
// an edit the engine can do in place from one that recreates the container. Pure functions: the service does the engine calls.

public sealed class PortSpec
{
    public int Private { get; set; }
    public int? Public { get; set; }
    public string? Ip { get; set; }
    public string? Type { get; set; }
}

public sealed class MountSpec
{
    public string Type { get; set; } = "volume";
    public string? Source { get; set; }
    public string Destination { get; set; } = "";
    public bool? ReadOnly { get; set; }
    public long? TmpfsSizeBytes { get; set; }
}

public sealed class NetworkSpec
{
    public string Name { get; set; } = "";
    public List<string>? Aliases { get; set; }
    public string? Ipv4Address { get; set; }
    public string? Ipv6Address { get; set; }
}

public sealed class UlimitSpec
{
    public string Name { get; set; } = "";
    public long Soft { get; set; }
    public long Hard { get; set; }
}

public sealed class HealthcheckSpec
{
    public List<string> Test { get; set; } = [];
    public double? IntervalSeconds { get; set; }
    public double? TimeoutSeconds { get; set; }
    public double? StartPeriodSeconds { get; set; }
    public long? Retries { get; set; }
}

public sealed class DeviceSpec
{
    public string Host { get; set; } = "";
    public string? Container { get; set; }
    public string? Permissions { get; set; }
}

/// <summary>The configuration a person writes (section 13). Every field but <see cref="Image"/> is optional (null: not set).</summary>
public sealed class ContainerSpec
{
    public string? Name { get; set; }
    public string Image { get; set; } = "";
    public List<string>? Command { get; set; }
    public List<string>? Entrypoint { get; set; }
    public string? Workdir { get; set; }
    public string? User { get; set; }
    public string? Hostname { get; set; }
    public string? Domainname { get; set; }
    public List<string>? Env { get; set; }
    public Dictionary<string, string>? Labels { get; set; }
    public bool? Tty { get; set; }
    public bool? OpenStdin { get; set; }
    public List<PortSpec>? Ports { get; set; }
    public bool? PublishAll { get; set; }
    public List<MountSpec>? Mounts { get; set; }
    public string? NetworkMode { get; set; }
    public List<NetworkSpec>? Networks { get; set; }
    public List<string>? Dns { get; set; }
    public List<string>? DnsSearch { get; set; }
    public List<string>? DnsOptions { get; set; }
    public List<string>? ExtraHosts { get; set; }
    public string? RestartPolicy { get; set; }
    public long? MaxRetries { get; set; }
    public long? MemoryBytes { get; set; }
    public long? MemoryReservationBytes { get; set; }
    public long? MemorySwapBytes { get; set; }
    public double? Cpus { get; set; }
    public long? CpuShares { get; set; }
    public string? CpusetCpus { get; set; }
    public long? PidsLimit { get; set; }
    public long? ShmSizeBytes { get; set; }
    public List<UlimitSpec>? Ulimits { get; set; }
    public HealthcheckSpec? Healthcheck { get; set; }
    public string? StopSignal { get; set; }
    public long? StopTimeoutSeconds { get; set; }
    public bool? Init { get; set; }
    public bool? ReadOnlyRootfs { get; set; }
    public bool? AutoRemove { get; set; }
    public string? LogDriver { get; set; }
    public Dictionary<string, string>? LogOptions { get; set; }
    public Dictionary<string, string>? Sysctls { get; set; }
    public List<string>? CapAdd { get; set; }
    public List<string>? CapDrop { get; set; }
    public bool? Privileged { get; set; }
    public List<DeviceSpec>? Devices { get; set; }
    public List<string>? SecurityOpt { get; set; }
    public string? PidMode { get; set; }
    public string? IpcMode { get; set; }
    public string? UsernsMode { get; set; }
    public string? CgroupnsMode { get; set; }
    public string? Platform { get; set; }

    public ContainerSpec Clone() => (ContainerSpec)MemberwiseClone();

    /// <summary>The spec as JSON: the fields in the order of the contract, only those that are set.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        void Put(string key, JsonNode? value)
        {
            if (value != null) o[key] = value;
        }
        static JsonNode? S(string? v) => v == null ? null : JsonValue.Create(v);
        static JsonNode? B(bool? v) => v == null ? null : JsonValue.Create(v.Value);
        static JsonNode? L(long? v) => v == null ? null : JsonValue.Create(v.Value);
        static JsonNode? D(double? v) => v == null ? null : JsonValue.Create(v.Value);
        static JsonNode? A(IEnumerable<string>? v) => v == null ? null : DockerContainers.Arr(v);
        static JsonNode? M(Dictionary<string, string>? v)
        {
            if (v == null) return null;
            var m = new JsonObject();
            foreach (var (k, x) in v) m[k] = x;
            return m;
        }
        Put("name", S(Name));
        o["image"] = Image;
        Put("command", A(Command));
        Put("entrypoint", A(Entrypoint));
        Put("workdir", S(Workdir));
        Put("user", S(User));
        Put("hostname", S(Hostname));
        Put("domainname", S(Domainname));
        Put("env", A(Env));
        Put("labels", M(Labels));
        Put("tty", B(Tty));
        Put("openStdin", B(OpenStdin));
        if (Ports != null)
        {
            var a = new JsonArray();
            foreach (var p in Ports)
            {
                var j = new JsonObject { ["private"] = p.Private };
                if (p.Public != null) j["public"] = p.Public;
                if (p.Ip != null) j["ip"] = p.Ip;
                if (p.Type != null) j["type"] = p.Type;
                a.Add(j);
            }
            o["ports"] = a;
        }
        Put("publishAll", B(PublishAll));
        if (Mounts != null)
        {
            var a = new JsonArray();
            foreach (var m in Mounts)
            {
                var j = new JsonObject { ["type"] = m.Type };
                if (m.Source != null) j["source"] = m.Source;
                j["destination"] = m.Destination;
                if (m.ReadOnly != null) j["readOnly"] = m.ReadOnly;
                if (m.TmpfsSizeBytes != null) j["tmpfsSizeBytes"] = m.TmpfsSizeBytes;
                a.Add(j);
            }
            o["mounts"] = a;
        }
        Put("networkMode", S(NetworkMode));
        if (Networks != null)
        {
            var a = new JsonArray();
            foreach (var n in Networks)
            {
                var j = new JsonObject { ["name"] = n.Name };
                if (n.Aliases != null) j["aliases"] = DockerContainers.Arr(n.Aliases);
                if (n.Ipv4Address != null) j["ipv4Address"] = n.Ipv4Address;
                if (n.Ipv6Address != null) j["ipv6Address"] = n.Ipv6Address;
                a.Add(j);
            }
            o["networks"] = a;
        }
        Put("dns", A(Dns));
        Put("dnsSearch", A(DnsSearch));
        Put("dnsOptions", A(DnsOptions));
        Put("extraHosts", A(ExtraHosts));
        Put("restartPolicy", S(RestartPolicy));
        Put("maxRetries", L(MaxRetries));
        Put("memoryBytes", L(MemoryBytes));
        Put("memoryReservationBytes", L(MemoryReservationBytes));
        Put("memorySwapBytes", L(MemorySwapBytes));
        Put("cpus", D(Cpus));
        Put("cpuShares", L(CpuShares));
        Put("cpusetCpus", S(CpusetCpus));
        Put("pidsLimit", L(PidsLimit));
        Put("shmSizeBytes", L(ShmSizeBytes));
        if (Ulimits != null)
        {
            var a = new JsonArray();
            foreach (var u in Ulimits) a.Add(new JsonObject { ["name"] = u.Name, ["soft"] = u.Soft, ["hard"] = u.Hard });
            o["ulimits"] = a;
        }
        if (Healthcheck != null)
        {
            var h = Healthcheck;
            var j = new JsonObject { ["test"] = DockerContainers.Arr(h.Test) };
            if (h.IntervalSeconds != null) j["intervalSeconds"] = h.IntervalSeconds;
            if (h.TimeoutSeconds != null) j["timeoutSeconds"] = h.TimeoutSeconds;
            if (h.StartPeriodSeconds != null) j["startPeriodSeconds"] = h.StartPeriodSeconds;
            if (h.Retries != null) j["retries"] = h.Retries;
            o["healthcheck"] = j;
        }
        Put("stopSignal", S(StopSignal));
        Put("stopTimeoutSeconds", L(StopTimeoutSeconds));
        Put("init", B(Init));
        Put("readOnlyRootfs", B(ReadOnlyRootfs));
        Put("autoRemove", B(AutoRemove));
        Put("logDriver", S(LogDriver));
        Put("logOptions", M(LogOptions));
        Put("sysctls", M(Sysctls));
        Put("capAdd", A(CapAdd));
        Put("capDrop", A(CapDrop));
        Put("privileged", B(Privileged));
        if (Devices != null)
        {
            var a = new JsonArray();
            foreach (var d in Devices)
            {
                var j = new JsonObject { ["host"] = d.Host };
                if (d.Container != null) j["container"] = d.Container;
                if (d.Permissions != null) j["permissions"] = d.Permissions;
                a.Add(j);
            }
            o["devices"] = a;
        }
        Put("securityOpt", A(SecurityOpt));
        Put("pidMode", S(PidMode));
        Put("ipcMode", S(IpcMode));
        Put("usernsMode", S(UsernsMode));
        Put("cgroupnsMode", S(CgroupnsMode));
        Put("platform", S(Platform));
        return o;
    }
}

/// <summary>The Engine API's create call as a spec maps to it.</summary>
public sealed class EngineCreate
{
    public string? Name { get; init; }
    public string? Platform { get; init; }
    public JsonObject Config { get; init; } = [];
    public JsonObject HostConfig { get; init; } = [];

    /// <summary><c>NetworkingConfig</c> for the first network.</summary>
    public JsonObject? Networking { get; init; }

    /// <summary>The networks connected after the create, before the start.</summary>
    public List<NetworkSpec> ExtraNetworks { get; init; } = [];
}

public static partial class DockerContainers
{
    /// <summary>The fields an edit can apply in place with the engine's update call (everything else recreates the container).</summary>
    public static readonly IReadOnlySet<string> InPlaceFields = new HashSet<string>
    {
        "restartPolicy", "maxRetries", "memoryBytes", "memoryReservationBytes", "memorySwapBytes", "cpus", "cpuShares", "cpusetCpus", "pidsLimit",
    };

    public const long MinMemoryBytes = 6291456;
    public const long MaxSafeInteger = 9007199254740991;
    private const string ComposeLabelPrefix = "com.docker.compose.";

    /// <summary>Dropped when a stack's container is recreated by hand: the next <c>docker compose up</c> then recreates it from its file.</summary>
    private const string ComposeConfigHash = "com.docker.compose.config-hash";
    private const long DefaultShm = 67108864;

    private static readonly Regex SpecName = new(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NetworkName = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,254}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VolumeName = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,254}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex UserPattern = new(@"^[A-Za-z0-9_.$-]+(:[A-Za-z0-9_.$-]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex HostnamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9.-]{0,254}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ContainerMode = new(@"^container:[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex AliasPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,254}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CpusetPattern = new(@"^[0-9]+([,-][0-9]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex UlimitName = new(@"^[a-z]{2,16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex StopSignalPattern = new(@"^([0-9]{1,3}|(SIG)?[A-Z0-9+-]{1,32})\z", RegexOptions.CultureInvariant);
    private static readonly Regex LogDriverPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CapPattern = new(@"^[A-Za-z_]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PermissionsPattern = new(@"^[rwm]{1,3}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PlatformPattern = new(@"^[a-z0-9]+(/[a-z0-9_.-]+){1,2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s", RegexOptions.CultureInvariant);

    private static readonly string[] BuiltinModes = ["bridge", "default", "none", "host"];

    /// <summary>The fields, in the order of the contract: the order of the spec read and of the checks.</summary>
    public static readonly string[] FieldNames =
    [
        "name", "image", "command", "entrypoint", "workdir", "user", "hostname", "domainname", "env", "labels", "tty", "openStdin", "ports", "publishAll",
        "mounts", "networkMode", "networks", "dns", "dnsSearch", "dnsOptions", "extraHosts", "restartPolicy", "maxRetries", "memoryBytes",
        "memoryReservationBytes", "memorySwapBytes", "cpus", "cpuShares", "cpusetCpus", "pidsLimit", "shmSizeBytes", "ulimits", "healthcheck", "stopSignal",
        "stopTimeoutSeconds", "init", "readOnlyRootfs", "autoRemove", "logDriver", "logOptions", "sysctls", "capAdd", "capDrop", "privileged", "devices",
        "securityOpt", "pidMode", "ipcMode", "usernsMode", "cgroupnsMode", "platform",
    ];

    public static JsonArray Arr(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var i in items) a.Add(JsonValue.Create(i));
        return a;
    }

    private static DockerEngineException Bad(string text) => new(400, text);

    // ---- reading JSON values as JavaScript typeof sees them -------------------------------------------------------

    private static bool IsString(JsonNode? v, out string s)
    {
        if (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            s = jv.GetValue<string>();
            return true;
        }
        s = "";
        return false;
    }

    private static bool IsNumber(JsonNode? v, out double d)
    {
        // parsed values convert between number types, values made from CLR numbers do not: read the text
        if (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number && double.TryParse(jv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return true;
        d = 0;
        return false;
    }

    private static string Text(JsonNode? v, string field, int max = 4096)
    {
        if (!IsString(v, out var s)) throw Bad($"{field} must be a string");
        if (s.Length > max) throw Bad($"{field} is too long ({max} characters at most)");
        return s;
    }

    private static bool Flag(JsonNode? v, string field)
    {
        if (v is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return jv.GetValue<bool>();
        throw Bad($"{field} must be true or false");
    }

    private static long Whole(JsonNode? v, string field, long min, long max)
    {
        if (!IsNumber(v, out var d) || d != Math.Floor(d) || double.IsInfinity(d) || d < min || d > max)
            throw Bad($"{field} must be a whole number from {min} to {max}");
        return (long)d;
    }

    private static List<string> StringList(JsonNode? v, string field, int max, Func<JsonNode?, string, string>? item = null)
    {
        if (v is not JsonArray a) throw Bad($"{field} must be an array of strings");
        if (a.Count > max) throw Bad($"{field} has too many entries ({max} at most)");
        item ??= (x, at) => Text(x, at, 4096);
        var result = new List<string>();
        for (var i = 0; i < a.Count; i++) result.Add(item(a[i], $"{field}[{i}]"));
        return result;
    }

    private static List<JsonObject> Objects(JsonNode? v, string field, int max)
    {
        if (v is not JsonArray a) throw Bad($"{field} must be an array");
        if (a.Count > max) throw Bad($"{field} has too many entries ({max} at most)");
        var result = new List<JsonObject>();
        for (var i = 0; i < a.Count; i++) result.Add(a[i] as JsonObject ?? throw Bad($"{field}[{i}] must be an object"));
        return result;
    }

    private static void Only(JsonObject o, string[] allowed, string at)
    {
        foreach (var (k, _) in o)
            if (!allowed.Contains(k)) throw Bad($"unknown field {at}.{k}");
    }

    private static Dictionary<string, string> StringMap(JsonNode? v, string field, int max)
    {
        if (v is not JsonObject o) throw Bad($"{field} must be an object of strings");
        if (o.Count > max) throw Bad($"{field} has too many entries ({max} at most)");
        var result = new Dictionary<string, string>();
        foreach (var (k, value) in o)
        {
            if (k.Length == 0 || k.Length > 255) throw Bad($"{field} has an invalid key");
            if (!IsString(value, out _)) throw Bad($"{field} must be an object of strings");
            result[k] = Text(value, $"{field}.{k}", 4096);
        }
        return result;
    }

    internal static bool IsIPv4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        foreach (var p in parts)
        {
            if (p.Length == 0 || p.Length > 3 || !p.All(c => c is >= '0' and <= '9')) return false;
            if (p.Length > 1 && p[0] == '0') return false;
            if (int.Parse(p, CultureInfo.InvariantCulture) > 255) return false;
        }
        return true;
    }

    internal static bool IsIPv6(string s) =>
        s.Contains(':') && !s.Contains('[') && IPAddress.TryParse(s, out var a) && a.AddressFamily == AddressFamily.InterNetworkV6;

    private static string Ip(JsonNode? v, string field)
    {
        var value = Text(v, field, 64);
        return IsIPv4(value) || IsIPv6(value) ? value : throw Bad($"{field} must be an IP address");
    }

    /// <summary>Whether a network mode names no network the container is attached to (<c>host</c>, <c>none</c>, <c>container:&lt;x&gt;</c>).</summary>
    public static bool IsSpecialMode(string? mode) => mode == "host" || mode == "none" || (mode?.StartsWith("container:", StringComparison.Ordinal) ?? false);

    // ---- validation -----------------------------------------------------------------------------------------------

    /// <summary>Checks a spec; returns it with only the fields it sets (<c>null</c> counts as missing). 400 with the text of the first problem.</summary>
    public static ContainerSpec Validate(JsonNode? raw)
    {
        if (raw is not JsonObject o) throw Bad("spec must be an object");
        foreach (var (key, _) in o)
            if (!FieldNames.Contains(key)) throw Bad($"unknown field {key}");
        if (o["image"] == null) throw Bad("image is required");
        var spec = new ContainerSpec();
        foreach (var key in FieldNames)
        {
            var value = o[key];
            if (value == null) continue;
            Apply(spec, key, value);
        }
        if (spec.MaxRetries != null && spec.RestartPolicy != "on-failure") throw Bad("maxRetries only applies to restartPolicy on-failure");
        if (spec.Networks is { Count: > 0 })
        {
            if (IsSpecialMode(spec.NetworkMode)) throw Bad($"networks cannot be set with network mode {spec.NetworkMode}");
            var mode = spec.NetworkMode;
            if (!string.IsNullOrEmpty(mode) && !BuiltinModes.Contains(mode) && !spec.Networks.Any(n => n.Name == mode)) throw Bad($"networkMode {mode} must be one of the networks");
        }
        return spec;
    }

    private static void Apply(ContainerSpec spec, string key, JsonNode v)
    {
        switch (key)
        {
            case "name":
                spec.Name = IsString(v, out var name) && SpecName.IsMatch(name) ? name : throw Bad("name must start with a letter or digit and contain only letters, digits, _ . - (128 characters at most)");
                break;
            case "image":
                spec.Image = IsString(v, out var image) && image.Length >= 1 && image.Length <= 255 && !Whitespace.IsMatch(image) ? image : throw Bad("image must be an image name without spaces (1 to 255 characters), for example nginx:1.27");
                break;
            case "command":
                spec.Command = StringList(v, "command", 256, (x, at) => Text(x, at, 65536));
                break;
            case "entrypoint":
                spec.Entrypoint = StringList(v, "entrypoint", 256, (x, at) => Text(x, at, 65536));
                break;
            case "workdir":
            {
                var value = Text(v, "workdir");
                spec.Workdir = value.StartsWith('/') ? value : throw Bad("workdir must be an absolute path");
                break;
            }
            case "user":
                spec.User = IsString(v, out var user) && UserPattern.IsMatch(user) && user.Length <= 128 ? user : throw Bad("user must be user or user:group");
                break;
            case "hostname":
                spec.Hostname = IsString(v, out var host) && HostnamePattern.IsMatch(host) ? host : throw Bad("hostname must be a host name");
                break;
            case "domainname":
                spec.Domainname = IsString(v, out var domain) && HostnamePattern.IsMatch(domain) ? domain : throw Bad("domainname must be a domain name");
                break;
            case "env":
                spec.Env = StringList(v, "env", 200, (x, at) =>
                {
                    var entry = Text(x, at, 65536);
                    var eq = entry.IndexOf('=');
                    if (eq < 1) throw Bad($"{at} must be NAME=value");
                    if (!EnvName.IsMatch(entry[..eq])) throw Bad($"env name {entry[..eq]} is invalid");
                    return entry;
                });
                break;
            case "labels":
            {
                var labels = StringMap(v, "labels", 100);
                if (labels.Keys.Any(k => k.StartsWith(ComposeLabelPrefix, StringComparison.Ordinal))) throw Bad("labels com.docker.compose.* are reserved");
                spec.Labels = labels;
                break;
            }
            case "tty": spec.Tty = Flag(v, "tty"); break;
            case "openStdin": spec.OpenStdin = Flag(v, "openStdin"); break;
            case "ports": spec.Ports = Ports(v); break;
            case "publishAll": spec.PublishAll = Flag(v, "publishAll"); break;
            case "mounts": spec.Mounts = Mounts(v); break;
            case "networkMode":
            {
                var mode = Text(v, "networkMode", 300);
                if (BuiltinModes.Contains(mode) || NetworkName.IsMatch(mode) || ContainerMode.IsMatch(mode)) spec.NetworkMode = mode;
                else throw Bad("networkMode must be bridge, none, host, container:<container> or a network name");
                break;
            }
            case "networks": spec.Networks = Networks(v); break;
            case "dns": spec.Dns = StringList(v, "dns", 20, (x, at) => Ip(x, at)); break;
            case "dnsSearch": spec.DnsSearch = StringList(v, "dnsSearch", 20, (x, at) => Text(x, at, 255)); break;
            case "dnsOptions": spec.DnsOptions = StringList(v, "dnsOptions", 20, (x, at) => Text(x, at, 255)); break;
            case "extraHosts":
                spec.ExtraHosts = StringList(v, "extraHosts", 100, (x, at) =>
                {
                    var entry = Text(x, at, 512);
                    var colon = entry.IndexOf(':');
                    return colon > 0 && colon < entry.Length - 1 && !Whitespace.IsMatch(entry) ? entry : throw Bad($"{at} must be host:ip");
                });
                break;
            case "restartPolicy":
                spec.RestartPolicy = IsString(v, out var policy) && policy is "no" or "always" or "unless-stopped" or "on-failure" ? policy : throw Bad("restartPolicy must be no, always, unless-stopped or on-failure");
                break;
            case "maxRetries": spec.MaxRetries = Whole(v, "maxRetries", 0, 100); break;
            case "memoryBytes":
            {
                var n = Whole(v, "memoryBytes", 0, MaxSafeInteger);
                spec.MemoryBytes = n != 0 && n < MinMemoryBytes ? throw Bad("memory must be at least 6 MB") : n;
                break;
            }
            case "memoryReservationBytes": spec.MemoryReservationBytes = Whole(v, "memoryReservationBytes", 0, MaxSafeInteger); break;
            case "memorySwapBytes": spec.MemorySwapBytes = Whole(v, "memorySwapBytes", -1, MaxSafeInteger); break;
            case "cpus":
                spec.Cpus = IsNumber(v, out var cpus) && double.IsFinite(cpus) && (cpus == 0 || (cpus >= 0.01 && cpus <= 1024)) ? cpus : throw Bad("cpus must be 0 (no limit) or a number from 0.01 to 1024");
                break;
            case "cpuShares": spec.CpuShares = Whole(v, "cpuShares", 0, 262144); break;
            case "cpusetCpus":
                spec.CpusetCpus = IsString(v, out var cpuset) && CpusetPattern.IsMatch(cpuset) ? cpuset : throw Bad("cpusetCpus must be a list of CPUs such as 0-2 or 0,3");
                break;
            case "pidsLimit": spec.PidsLimit = Whole(v, "pidsLimit", -1, MaxSafeInteger); break;
            case "shmSizeBytes": spec.ShmSizeBytes = Whole(v, "shmSizeBytes", 0, MaxSafeInteger); break;
            case "ulimits":
                spec.Ulimits = Objects(v, "ulimits", 50).Select((u, i) =>
                {
                    var at = $"ulimits[{i}]";
                    Only(u, ["name", "soft", "hard"], at);
                    if (!IsString(u["name"], out var uname) || !UlimitName.IsMatch(uname)) throw Bad($"{at}.name must be a ulimit name such as nofile");
                    var soft = Whole(u["soft"], $"{at}.soft", -1, MaxSafeInteger);
                    var hard = Whole(u["hard"], $"{at}.hard", -1, MaxSafeInteger);
                    return new UlimitSpec { Name = uname, Soft = soft, Hard = hard };
                }).ToList();
                break;
            case "healthcheck": spec.Healthcheck = Healthcheck(v); break;
            case "stopSignal":
                spec.StopSignal = IsString(v, out var signal) && StopSignalPattern.IsMatch(signal) ? signal : throw Bad("stopSignal must be a signal name such as SIGTERM or a number");
                break;
            case "stopTimeoutSeconds": spec.StopTimeoutSeconds = Whole(v, "stopTimeoutSeconds", 0, 2147483647); break;
            case "init": spec.Init = Flag(v, "init"); break;
            case "readOnlyRootfs": spec.ReadOnlyRootfs = Flag(v, "readOnlyRootfs"); break;
            case "autoRemove": spec.AutoRemove = Flag(v, "autoRemove"); break;
            case "logDriver":
                spec.LogDriver = IsString(v, out var driver) && LogDriverPattern.IsMatch(driver) ? driver : throw Bad("logDriver must be a log driver name");
                break;
            case "logOptions": spec.LogOptions = StringMap(v, "logOptions", 50); break;
            case "sysctls": spec.Sysctls = StringMap(v, "sysctls", 50); break;
            case "capAdd":
                spec.CapAdd = StringList(v, "capAdd", 64, (x, at) => IsString(x, out var c) && CapPattern.IsMatch(c) ? c : throw Bad($"{at} must be a capability name such as NET_ADMIN"));
                break;
            case "capDrop":
                spec.CapDrop = StringList(v, "capDrop", 64, (x, at) => IsString(x, out var c) && CapPattern.IsMatch(c) ? c : throw Bad($"{at} must be a capability name such as NET_ADMIN"));
                break;
            case "privileged": spec.Privileged = Flag(v, "privileged"); break;
            case "devices": spec.Devices = Devices(v); break;
            case "securityOpt": spec.SecurityOpt = StringList(v, "securityOpt", 50, (x, at) => Text(x, at, 1024)); break;
            case "pidMode": spec.PidMode = Text(v, "pidMode", 255); break;
            case "ipcMode": spec.IpcMode = Text(v, "ipcMode", 255); break;
            case "usernsMode": spec.UsernsMode = Text(v, "usernsMode", 255); break;
            case "cgroupnsMode": spec.CgroupnsMode = Text(v, "cgroupnsMode", 255); break;
            case "platform":
                spec.Platform = IsString(v, out var platform) && PlatformPattern.IsMatch(platform) ? platform : throw Bad("platform must be like linux/arm64");
                break;
        }
    }

    private static List<PortSpec> Ports(JsonNode? v) =>
        Objects(v, "ports", 100).Select((p, i) =>
        {
            var at = $"ports[{i}]";
            Only(p, ["private", "public", "ip", "type"], at);
            if (!p.ContainsKey("private")) throw Bad($"{at}.private is required");
            var port = new PortSpec { Private = (int)Whole(p["private"], $"{at}.private", 1, 65535) };
            if (p["public"] != null) port.Public = (int)Whole(p["public"], $"{at}.public", 0, 65535);
            if (p["ip"] != null) port.Ip = Ip(p["ip"], $"{at}.ip");
            if (p["type"] != null) port.Type = IsString(p["type"], out var t) && t is "tcp" or "udp" or "sctp" ? t : throw Bad($"{at}.type must be tcp, udp or sctp");
            return port;
        }).ToList();

    private static List<MountSpec> Mounts(JsonNode? v)
    {
        var mounts = Objects(v, "mounts", 50).Select((m, i) =>
        {
            var at = $"mounts[{i}]";
            Only(m, ["type", "source", "destination", "readOnly", "tmpfsSizeBytes"], at);
            if (!IsString(m["type"], out var type) || type is not ("volume" or "bind" or "tmpfs")) throw Bad($"{at}.type must be volume, bind or tmpfs");
            var mount = new MountSpec { Type = type, Destination = Text(m["destination"], $"{at}.destination") };
            if (!mount.Destination.StartsWith('/')) throw Bad($"{at}.destination must be an absolute path");
            var hasSource = m["source"] != null;
            if (type == "tmpfs" && hasSource) throw Bad($"{at}: tmpfs mounts take no source");
            if (type == "bind")
            {
                if (!hasSource) throw Bad($"{at}.source is required for a bind mount");
                mount.Source = Text(m["source"], $"{at}.source");
                if (!mount.Source.StartsWith('/')) throw Bad($"{at}.source must be an absolute path");
            }
            if (type == "volume" && hasSource)
            {
                mount.Source = Text(m["source"], $"{at}.source", 255);
                if (!VolumeName.IsMatch(mount.Source)) throw Bad($"{at}.source must be a volume name");
            }
            if (m["readOnly"] != null) mount.ReadOnly = Flag(m["readOnly"], $"{at}.readOnly");
            if (m["tmpfsSizeBytes"] != null)
            {
                if (type != "tmpfs") throw Bad($"{at}.tmpfsSizeBytes only applies to tmpfs mounts");
                mount.TmpfsSizeBytes = Whole(m["tmpfsSizeBytes"], $"{at}.tmpfsSizeBytes", 0, MaxSafeInteger);
            }
            return mount;
        }).ToList();
        var seen = new HashSet<string>();
        foreach (var m in mounts)
        {
            if (!seen.Add(m.Destination)) throw Bad($"more than one mount has destination {m.Destination}");
        }
        return mounts;
    }

    private static List<NetworkSpec> Networks(JsonNode? v)
    {
        var networks = Objects(v, "networks", 20).Select((n, i) =>
        {
            var at = $"networks[{i}]";
            Only(n, ["name", "aliases", "ipv4Address", "ipv6Address"], at);
            if (!IsString(n["name"], out var name) || !NetworkName.IsMatch(name)) throw Bad($"{at}.name must be a network name");
            var net = new NetworkSpec { Name = name };
            if (n["aliases"] != null)
                net.Aliases = StringList(n["aliases"], $"{at}.aliases", 50, (x, a) => IsString(x, out var alias) && AliasPattern.IsMatch(alias) ? alias : throw Bad($"{a} must be a network alias"));
            if (n["ipv4Address"] != null)
            {
                var value = Text(n["ipv4Address"], $"{at}.ipv4Address", 64);
                net.Ipv4Address = IsIPv4(value) ? value : throw Bad($"{at}.ipv4Address must be an IPv4 address");
            }
            if (n["ipv6Address"] != null)
            {
                var value = Text(n["ipv6Address"], $"{at}.ipv6Address", 64);
                net.Ipv6Address = IsIPv6(value) ? value : throw Bad($"{at}.ipv6Address must be an IPv6 address");
            }
            return net;
        }).ToList();
        var names = new HashSet<string>();
        foreach (var n in networks)
        {
            if (!names.Add(n.Name)) throw Bad($"network {n.Name} is listed twice");
        }
        return networks;
    }

    private static HealthcheckSpec Healthcheck(JsonNode? v)
    {
        if (v is not JsonObject o) throw Bad("healthcheck must be an object");
        Only(o, ["test", "intervalSeconds", "timeoutSeconds", "startPeriodSeconds", "retries"], "healthcheck");
        var test = StringList(o["test"], "healthcheck.test", 256, (x, at) => Text(x, at, 65536));
        var kind = test.Count > 0 ? test[0] : null;
        if (kind != "NONE" && kind != "CMD" && kind != "CMD-SHELL") throw Bad("healthcheck.test must start with NONE, CMD or CMD-SHELL");
        if (kind == "NONE" && test.Count != 1) throw Bad("healthcheck.test NONE takes no arguments");
        if (kind == "CMD" && test.Count < 2) throw Bad("healthcheck.test CMD needs a command");
        if (kind == "CMD-SHELL" && test.Count != 2) throw Bad("healthcheck.test CMD-SHELL takes one command line");
        var h = new HealthcheckSpec { Test = test };
        foreach (var key in new[] { "intervalSeconds", "timeoutSeconds", "startPeriodSeconds" })
        {
            if (o[key] == null) continue;
            if (!IsNumber(o[key], out var n) || !double.IsFinite(n) || n < 0 || n > 86400) throw Bad($"healthcheck.{key} must be a number of seconds from 0 to 86400");
            switch (key)
            {
                case "intervalSeconds": h.IntervalSeconds = n; break;
                case "timeoutSeconds": h.TimeoutSeconds = n; break;
                default: h.StartPeriodSeconds = n; break;
            }
        }
        if (o["retries"] != null) h.Retries = Whole(o["retries"], "healthcheck.retries", 0, 1000);
        return h;
    }

    private static List<DeviceSpec> Devices(JsonNode? v) =>
        Objects(v, "devices", 50).Select((d, i) =>
        {
            var at = $"devices[{i}]";
            Only(d, ["host", "container", "permissions"], at);
            var device = new DeviceSpec { Host = Text(d["host"], $"{at}.host") };
            if (!device.Host.StartsWith('/')) throw Bad($"{at}.host must be an absolute path");
            if (d["container"] != null)
            {
                device.Container = Text(d["container"], $"{at}.container");
                if (!device.Container.StartsWith('/')) throw Bad($"{at}.container must be an absolute path");
            }
            if (d["permissions"] != null) device.Permissions = IsString(d["permissions"], out var p) && PermissionsPattern.IsMatch(p) ? p : throw Bad($"{at}.permissions must be some of r, w and m");
            return device;
        }).ToList();

    // ---- the rules of the settings --------------------------------------------------------------------------------

    /// <summary><c>/a/./b//c/</c> -&gt; <c>/a/b/c</c>, <c>..</c> resolved; null for a path that is not absolute or climbs above the root.</summary>
    public static string? NormalizeHostPath(string path)
    {
        if (!path.StartsWith('/')) return null;
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    public static bool IsUnder(string path, string root) => root == "/" || path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    /// <summary>Whether a bind source is one of the allowed folders or lies under one (compared as text after normalizing).</summary>
    public static bool BindAllowed(string source, IEnumerable<string> allowed)
    {
        var path = NormalizeHostPath(source);
        if (path == null) return false;
        return allowed.Any(root =>
        {
            var r = NormalizeHostPath(root.Trim());
            return r != null && IsUnder(path, r);
        });
    }

    /// <summary>
    /// Compose bind sources and files, on the server's disk: the stack's own folder (when <paramref name="ownFolder"/> is given) and
    /// <c>bindMounts</c> are the allowed roots. An existing source is resolved with its real path (links followed) and must still lie
    /// under one; a source that does not exist is allowed only under <c>bindMounts</c> (as text), never under the stack folder. The
    /// stack folder itself is never a source (<c>folder</c>) unless a <c>bindMounts</c> root covers it.
    /// </summary>
    public static string ComposeSourceVerdict(string source, IEnumerable<string> bindMounts, string? ownFolder = null)
    {
        var text = NormalizeHostPath(source);
        if (text == null) return "outside";
        var roots = bindMounts.Select(r => NormalizeHostPath(r.Trim())).OfType<string>().ToList();
        var real = DockerCompose.RealPath(source);
        if (real == null) return roots.Any(r => IsUnder(text, r)) ? "ok" : "outside";
        var realRoots = roots.SelectMany(r => new[] { r, DockerCompose.RealPath(r) }).OfType<string>().ToList();
        var byMounts = realRoots.Any(r => IsUnder(real, r));
        if (ownFolder != null && IsUnder(text, ownFolder) && IsUnder(real, ownFolder)) return real == ownFolder && !byMounts ? "folder" : "ok";
        return byMounts ? "ok" : "outside";
    }

    public static bool ComposeSourceAllowed(string source, IEnumerable<string> bindMounts, string? ownFolder = null) =>
        ComposeSourceVerdict(source, bindMounts, ownFolder) == "ok";

    /// <summary>The first bind of a list that lies strictly inside a read-write bind of the same list, as (inner, outer).</summary>
    public static (string Inner, string Outer)? NestedBind(IReadOnlyList<(string Source, bool ReadOnly)> binds)
    {
        var paths = binds.Select(b => (b.Source, b.ReadOnly, Path: NormalizeHostPath(b.Source) ?? b.Source)).ToList();
        foreach (var inner in paths)
        {
            var outer = paths.FirstOrDefault(o => !o.ReadOnly && o.Path != inner.Path && IsUnder(inner.Path, o.Path));
            if (outer.Source != null) return (inner.Source, outer.Source);
        }
        return null;
    }

    private static string BindKey(MountSpec m) => $"{NormalizeHostPath(m.Source ?? "") ?? m.Source}\u0000{m.Destination}";

    /// <summary>
    /// The <c>bindMounts</c> rule. A bind mount the container already has (same source and destination, not widened from
    /// read-only to read-write) is kept without the setting.
    /// </summary>
    public static void CheckBindMounts(ContainerSpec spec, IReadOnlyList<string> allowed, ContainerSpec? current = null)
    {
        var had = new Dictionary<string, MountSpec>();
        foreach (var m in (current?.Mounts ?? []).Where(m => m.Type == "bind")) had[BindKey(m)] = m;
        foreach (var m in spec.Mounts ?? [])
        {
            if (m.Type != "bind") continue;
            if (had.TryGetValue(BindKey(m), out var existing) && (m.ReadOnly == true || existing.ReadOnly != true)) continue;
            if (!allowed.Any(a => a.Trim().Length > 0)) throw Bad("bind mounts are not allowed (see the bindMounts setting)");
            if (!BindAllowed(m.Source!, allowed)) throw Bad($"bind mount {m.Source} is outside the allowed folders");
        }
        // no bind lies inside the source of a read-write bind of the same container (it could swap that folder)
        var nested = NestedBind((spec.Mounts ?? []).Where(m => m.Type == "bind").Select(m => (m.Source!, m.ReadOnly == true)).ToList());
        if (nested is { } n) throw Bad($"bind mount {n.Inner} lies inside the read-write bind {n.Outer}");
    }

    /// <summary>The fields of a spec that <c>allowPrivileged</c> gates, as set (an empty list when it sets none).</summary>
    public static List<string> PrivilegedFields(ContainerSpec spec)
    {
        var fields = new List<string>();
        if (spec.Privileged == true) fields.Add("privileged");
        if (spec.CapAdd?.Count > 0) fields.Add("capAdd");
        if (spec.Devices?.Count > 0) fields.Add("devices");
        if (spec.SecurityOpt?.Count > 0) fields.Add("securityOpt");
        if (HostNetworkNamed(spec)) fields.Add("networkMode");
        if (spec.PidMode == "host") fields.Add("pidMode");
        if (spec.IpcMode == "host") fields.Add("ipcMode");
        if (spec.UsernsMode == "host") fields.Add("usernsMode");
        if (spec.CgroupnsMode == "host") fields.Add("cgroupnsMode");
        return fields;
    }

    /// <summary>Whether the spec puts the container on the host network: <c>networkMode</c> host, or a network named <c>host</c> (the engine makes that the mode).</summary>
    public static bool HostNetworkNamed(ContainerSpec? spec) => spec?.NetworkMode == "host" || (spec?.Networks ?? []).Any(n => n.Name == "host");

    /// <summary>Whether a container (its inspect answer) is privileged or uses a host network, pid, ipc, userns or cgroupns mode.</summary>
    public static bool UsesHostPower(JsonNode? inspect)
    {
        var h = inspect?["HostConfig"];
        return (h?["Privileged"] is JsonValue p && p.TryGetValue<bool>(out var priv) && priv)
            || new[] { "NetworkMode", "PidMode", "IpcMode", "UsernsMode", "CgroupnsMode" }.Any(k => h?[k] is JsonValue v && v.TryGetValue<string>(out var s) && s == "host");
    }

    /// <summary>Whether a container (its inspect answer) has any power <c>allowPrivileged</c> gates: privileged, added capabilities, devices, security options or a host namespace.</summary>
    public static bool HasGatedPowers(JsonNode? inspect)
    {
        var h = inspect?["HostConfig"];
        static bool Filled(JsonNode? v) => v is JsonArray { Count: > 0 };
        return UsesHostPower(inspect) || Filled(h?["CapAdd"]) || Filled(h?["Devices"]) || Filled(h?["SecurityOpt"])
            // what a spec cannot express
            || Filled(h?["DeviceCgroupRules"]) || Filled(h?["DeviceRequests"]) || Filled(h?["GroupAdd"])
            || (h?["UTSMode"] is JsonValue u && u.TryGetValue<string>(out var uts) && uts == "host")
            || (h?["Runtime"] is JsonValue r && r.TryGetValue<string>(out var runtime) && runtime != "" && runtime != "runc")
            || (h?["CgroupParent"] is JsonValue c && c.TryGetValue<string>(out var parent) && parent != "");
    }

    /// <summary>Whether a container has a bind mount (its inspect answer) that <c>bindMounts</c> would not allow.</summary>
    public static bool HasBindOutside(JsonNode? inspect, IEnumerable<string> allowed)
    {
        var list = allowed.ToList();
        return Raw.Items(inspect?["Mounts"]).Any(m => m is JsonObject && Raw.Str(m["Type"]) == "bind" && !BindAllowed(m["Source"] == null ? "" : Raw.Str(m["Source"]), list));
    }

    /// <summary><c>container:&lt;x&gt;</c> to <c>&lt;x&gt;</c>; null for any other mode.</summary>
    public static string? ContainerModeRef(string? mode) =>
        mode != null && mode.StartsWith("container:", StringComparison.Ordinal) ? mode["container:".Length..] : null;

    private static string DevKey(DeviceSpec d) => $"{d.Host}\u0000{d.Container ?? d.Host}\u0000{d.Permissions ?? "rwm"}";

    /// <summary>
    /// The <c>allowPrivileged</c> rule: the fields that give the container power over the host. An edit keeps a value the
    /// container already has; only what it adds is checked.
    /// </summary>
    public static void CheckPrivileged(ContainerSpec spec, bool allowed, ContainerSpec? current = null)
    {
        if (allowed) return;
        static DockerEngineException Refuse(string field) => Bad($"{field} needs the allowPrivileged setting");
        if (spec.Privileged == true && current?.Privileged != true) throw Refuse("privileged");
        var currentCaps = (current?.CapAdd ?? []).Select(x => x.ToUpperInvariant()).ToList();
        if (spec.CapAdd?.Any(c => !currentCaps.Contains(c.ToUpperInvariant())) == true) throw Refuse("capAdd");
        var currentDevices = (current?.Devices ?? []).Select(DevKey).ToList();
        if (spec.Devices?.Any(d => !currentDevices.Contains(DevKey(d))) == true) throw Refuse("devices");
        if (spec.SecurityOpt?.Any(o => !(current?.SecurityOpt ?? []).Contains(o)) == true) throw Refuse("securityOpt");
        // a log driver other than the built-in local ones sends the container's output to a plugin or a remote endpoint
        if (!string.IsNullOrEmpty(spec.LogDriver) && !DockerComposeRules.LogDrivers.Contains(spec.LogDriver) && spec.LogDriver != current?.LogDriver)
            throw Bad($"logDriver {spec.LogDriver} needs the allowPrivileged setting");
        if (HostNetworkNamed(spec) && !HostNetworkNamed(current)) throw Refuse("networkMode");
        if (spec.PidMode == "host" && current?.PidMode != "host") throw Refuse("pidMode");
        if (spec.IpcMode == "host" && current?.IpcMode != "host") throw Refuse("ipcMode");
        if (spec.UsernsMode == "host" && current?.UsernsMode != "host") throw Refuse("usernsMode");
        if (spec.CgroupnsMode == "host" && current?.CgroupnsMode != "host") throw Refuse("cgroupnsMode");
    }

    // ---- the mapping to the Engine API ----------------------------------------------------------------------------

    /// <summary>The keys of the engine's <c>Config</c> a spec expresses (a recreate replaces them, the rest is kept).</summary>
    public static readonly string[] ConfigKeys =
        ["Image", "Cmd", "Entrypoint", "WorkingDir", "User", "Hostname", "Domainname", "Env", "Labels", "Tty", "OpenStdin", "AttachStdin", "ExposedPorts", "Healthcheck", "StopSignal", "StopTimeout"];

    /// <summary>The keys of the engine's <c>HostConfig</c> a spec expresses.</summary>
    public static readonly string[] HostConfigKeys =
    [
        "PortBindings", "PublishAllPorts", "Mounts", "Binds", "Tmpfs", "NetworkMode", "Dns", "DnsSearch", "DnsOptions", "ExtraHosts", "RestartPolicy", "Memory", "MemoryReservation", "MemorySwap", "NanoCpus", "CpuShares", "CpusetCpus",
        "PidsLimit", "ShmSize", "Ulimits", "Init", "ReadonlyRootfs", "AutoRemove", "LogConfig", "Sysctls", "CapAdd", "CapDrop", "Privileged", "Devices", "SecurityOpt", "PidMode", "IpcMode", "UsernsMode", "CgroupnsMode",
    ];

    /// <summary>Seconds (fractions allowed) as nanoseconds, rounded down (the product is trimmed first: 0.29 * 1e9 is 289999999.99999994).</summary>
    private static long Ns(double seconds) =>
        (long)Math.Floor(double.Parse((seconds * 1e9).ToString("F3", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));

    private static long RoundHalfUp(double x) => (long)Math.Floor(x + 0.5);

    /// <summary>The network a container is created on and the ones connected after: the mode when it names a network, else the first.</summary>
    public static (string? Mode, NetworkSpec? First, List<NetworkSpec> Extra) NetworkPlan(ContainerSpec spec)
    {
        var networks = spec.Networks ?? [];
        if (networks.Count == 0) return (spec.NetworkMode, null, []);
        var named = !string.IsNullOrEmpty(spec.NetworkMode) && !BuiltinModes.Contains(spec.NetworkMode) ? networks.FirstOrDefault(n => n.Name == spec.NetworkMode) : null;
        var first = named ?? networks[0];
        return (first.Name, first, networks.Where(n => !ReferenceEquals(n, first)).ToList());
    }

    private static JsonObject Endpoint(NetworkSpec n)
    {
        var e = new JsonObject();
        if (n.Aliases is { Count: > 0 }) e["Aliases"] = Arr(n.Aliases);
        if (!string.IsNullOrEmpty(n.Ipv4Address) || !string.IsNullOrEmpty(n.Ipv6Address))
        {
            var ipam = new JsonObject();
            if (!string.IsNullOrEmpty(n.Ipv4Address)) ipam["IPv4Address"] = n.Ipv4Address;
            if (!string.IsNullOrEmpty(n.Ipv6Address)) ipam["IPv6Address"] = n.Ipv6Address;
            e["IPAMConfig"] = ipam;
        }
        return e;
    }

    /// <summary>The body of the connect call of an extra network.</summary>
    public static JsonObject ConnectBody(string containerId, NetworkSpec n) => new() { ["Container"] = containerId, ["EndpointConfig"] = Endpoint(n) };

    /// <summary><c>0</c>, <c>""</c>, <c>false</c>, <c>[]</c> and <c>{}</c> mean what leaving the field out means (a pids limit of 0 or -1, a swap of 0 too): they are dropped.</summary>
    internal static ContainerSpec WithoutDefaults(ContainerSpec given)
    {
        var s = given.Clone();
        static string? Str(string? v) => string.IsNullOrEmpty(v) ? null : v;
        static bool? Bool(bool? v) => v == true ? true : null;
        static long? Num(long? v) => v == null || v == 0 ? null : v;
        static List<T>? Lst<T>(List<T>? v) => v == null || v.Count == 0 ? null : v;
        static Dictionary<string, string>? Map(Dictionary<string, string>? v) => v == null || v.Count == 0 ? null : v;
        s.Name = Str(s.Name);
        s.Command = Lst(s.Command);
        s.Entrypoint = Lst(s.Entrypoint);
        s.Workdir = Str(s.Workdir);
        s.User = Str(s.User);
        s.Hostname = Str(s.Hostname);
        s.Domainname = Str(s.Domainname);
        s.Env = Lst(s.Env);
        s.Labels = Map(s.Labels);
        s.Tty = Bool(s.Tty);
        s.OpenStdin = Bool(s.OpenStdin);
        s.Ports = Lst(s.Ports);
        s.PublishAll = Bool(s.PublishAll);
        s.Mounts = Lst(s.Mounts);
        s.NetworkMode = Str(s.NetworkMode);
        s.Networks = Lst(s.Networks);
        s.Dns = Lst(s.Dns);
        s.DnsSearch = Lst(s.DnsSearch);
        s.DnsOptions = Lst(s.DnsOptions);
        s.ExtraHosts = Lst(s.ExtraHosts);
        s.RestartPolicy = Str(s.RestartPolicy);
        s.MaxRetries = Num(s.MaxRetries);
        s.MemoryBytes = Num(s.MemoryBytes);
        s.MemoryReservationBytes = Num(s.MemoryReservationBytes);
        s.MemorySwapBytes = Num(s.MemorySwapBytes);
        s.Cpus = s.Cpus == 0 ? null : s.Cpus;
        s.CpuShares = Num(s.CpuShares);
        s.CpusetCpus = Str(s.CpusetCpus);
        s.PidsLimit = s.PidsLimit == 0 || s.PidsLimit == -1 ? null : s.PidsLimit;
        s.ShmSizeBytes = Num(s.ShmSizeBytes);
        s.Ulimits = Lst(s.Ulimits);
        s.StopSignal = Str(s.StopSignal);
        s.StopTimeoutSeconds = Num(s.StopTimeoutSeconds);
        s.Init = Bool(s.Init);
        s.ReadOnlyRootfs = Bool(s.ReadOnlyRootfs);
        s.AutoRemove = Bool(s.AutoRemove);
        s.LogDriver = Str(s.LogDriver);
        s.LogOptions = Map(s.LogOptions);
        s.Sysctls = Map(s.Sysctls);
        s.CapAdd = Lst(s.CapAdd);
        s.CapDrop = Lst(s.CapDrop);
        s.Privileged = Bool(s.Privileged);
        s.Devices = Lst(s.Devices);
        s.SecurityOpt = Lst(s.SecurityOpt);
        s.PidMode = Str(s.PidMode);
        s.IpcMode = Str(s.IpcMode);
        s.UsernsMode = Str(s.UsernsMode);
        s.CgroupnsMode = Str(s.CgroupnsMode);
        s.Platform = Str(s.Platform);
        return s;
    }

    private static JsonObject StringObject(Dictionary<string, string> map)
    {
        var o = new JsonObject();
        foreach (var (k, v) in map) o[k] = v;
        return o;
    }

    /// <summary>A spec as the engine's create call takes it (section 13, "Engine mapping"): only the fields the spec sets are sent.</summary>
    public static EngineCreate MapSpec(ContainerSpec given)
    {
        var spec = WithoutDefaults(given);
        var config = new JsonObject { ["Image"] = DockerShapes.NormalizeImageRef(spec.Image).Ref };
        if (spec.Command != null) config["Cmd"] = Arr(spec.Command);
        if (spec.Entrypoint != null) config["Entrypoint"] = Arr(spec.Entrypoint);
        if (spec.Workdir != null) config["WorkingDir"] = spec.Workdir;
        if (spec.User != null) config["User"] = spec.User;
        if (spec.Hostname != null) config["Hostname"] = spec.Hostname;
        if (spec.Domainname != null) config["Domainname"] = spec.Domainname;
        if (spec.Env != null) config["Env"] = Arr(spec.Env);
        if (spec.Labels != null) config["Labels"] = StringObject(spec.Labels);
        if (spec.Tty != null) config["Tty"] = spec.Tty;
        if (spec.OpenStdin != null) config["OpenStdin"] = spec.OpenStdin;
        config["AttachStdin"] = false;
        if (spec.Ports is { Count: > 0 })
        {
            var exposed = new JsonObject();
            foreach (var p in spec.Ports) exposed[$"{p.Private}/{p.Type ?? "tcp"}"] = new JsonObject();
            config["ExposedPorts"] = exposed;
        }
        if (spec.Healthcheck is { } h)
        {
            var hc = new JsonObject { ["Test"] = Arr(h.Test) };
            if (h.IntervalSeconds != null) hc["Interval"] = Ns(h.IntervalSeconds.Value);
            if (h.TimeoutSeconds != null) hc["Timeout"] = Ns(h.TimeoutSeconds.Value);
            if (h.StartPeriodSeconds != null) hc["StartPeriod"] = Ns(h.StartPeriodSeconds.Value);
            if (h.Retries != null) hc["Retries"] = h.Retries;
            config["Healthcheck"] = hc;
        }
        if (spec.StopSignal != null) config["StopSignal"] = spec.StopSignal;
        if (spec.StopTimeoutSeconds != null) config["StopTimeout"] = spec.StopTimeoutSeconds;

        var host = new JsonObject();
        if (spec.Ports is { Count: > 0 })
        {
            var bindings = new JsonObject();
            foreach (var p in spec.Ports)
            {
                var key = $"{p.Private}/{p.Type ?? "tcp"}";
                if (bindings[key] is not JsonArray list) bindings[key] = list = new JsonArray();
                list.Add(new JsonObject { ["HostIp"] = p.Ip ?? "", ["HostPort"] = p.Public is > 0 ? p.Public.Value.ToString(CultureInfo.InvariantCulture) : "" });
            }
            host["PortBindings"] = bindings;
        }
        if (spec.PublishAll != null) host["PublishAllPorts"] = spec.PublishAll;
        if (spec.Mounts is { Count: > 0 })
        {
            var mounts = new JsonArray();
            foreach (var m in spec.Mounts)
            {
                var j = new JsonObject { ["Type"] = m.Type };
                if (m.Type == "bind") j["Source"] = NormalizeHostPath(m.Source!) ?? m.Source;
                else if (!string.IsNullOrEmpty(m.Source)) j["Source"] = m.Source;
                j["Target"] = m.Destination;
                if (m.ReadOnly != null) j["ReadOnly"] = m.ReadOnly;
                if (m.Type == "tmpfs" && m.TmpfsSizeBytes != null) j["TmpfsOptions"] = new JsonObject { ["SizeBytes"] = m.TmpfsSizeBytes };
                mounts.Add(j);
            }
            host["Mounts"] = mounts;
        }
        var plan = NetworkPlan(spec);
        if (plan.Mode != null) host["NetworkMode"] = plan.Mode;
        if (spec.Dns != null) host["Dns"] = Arr(spec.Dns);
        if (spec.DnsSearch != null) host["DnsSearch"] = Arr(spec.DnsSearch);
        if (spec.DnsOptions != null) host["DnsOptions"] = Arr(spec.DnsOptions);
        if (spec.ExtraHosts != null) host["ExtraHosts"] = Arr(spec.ExtraHosts);
        if (spec.RestartPolicy != null)
        {
            var policy = new JsonObject { ["Name"] = spec.RestartPolicy };
            if (spec.RestartPolicy == "on-failure") policy["MaximumRetryCount"] = spec.MaxRetries ?? 0;
            host["RestartPolicy"] = policy;
        }
        if (spec.MemoryBytes != null) host["Memory"] = spec.MemoryBytes;
        if (spec.MemoryReservationBytes != null) host["MemoryReservation"] = spec.MemoryReservationBytes;
        if (spec.MemorySwapBytes != null) host["MemorySwap"] = spec.MemorySwapBytes;
        if (spec.Cpus != null) host["NanoCpus"] = RoundHalfUp(spec.Cpus.Value * 1e9);
        if (spec.CpuShares != null) host["CpuShares"] = spec.CpuShares;
        if (spec.CpusetCpus != null) host["CpusetCpus"] = spec.CpusetCpus;
        if (spec.PidsLimit != null) host["PidsLimit"] = spec.PidsLimit;
        if (spec.ShmSizeBytes != null) host["ShmSize"] = spec.ShmSizeBytes;
        if (spec.Ulimits != null)
        {
            var ulimits = new JsonArray();
            foreach (var u in spec.Ulimits) ulimits.Add(new JsonObject { ["Name"] = u.Name, ["Soft"] = u.Soft, ["Hard"] = u.Hard });
            host["Ulimits"] = ulimits;
        }
        if (spec.Init != null) host["Init"] = spec.Init;
        if (spec.ReadOnlyRootfs != null) host["ReadonlyRootfs"] = spec.ReadOnlyRootfs;
        if (spec.AutoRemove != null) host["AutoRemove"] = spec.AutoRemove;
        if (spec.LogDriver != null || spec.LogOptions != null)
            host["LogConfig"] = new JsonObject { ["Type"] = spec.LogDriver ?? "json-file", ["Config"] = StringObject(spec.LogOptions ?? []) };
        if (spec.Sysctls != null) host["Sysctls"] = StringObject(spec.Sysctls);
        if (spec.CapAdd != null) host["CapAdd"] = Arr(spec.CapAdd);
        if (spec.CapDrop != null) host["CapDrop"] = Arr(spec.CapDrop);
        if (spec.Privileged != null) host["Privileged"] = spec.Privileged;
        if (spec.Devices != null)
        {
            var devices = new JsonArray();
            foreach (var d in spec.Devices) devices.Add(new JsonObject { ["PathOnHost"] = d.Host, ["PathInContainer"] = d.Container ?? d.Host, ["CgroupPermissions"] = d.Permissions ?? "rwm" });
            host["Devices"] = devices;
        }
        if (spec.SecurityOpt != null) host["SecurityOpt"] = Arr(spec.SecurityOpt);
        if (spec.PidMode != null) host["PidMode"] = spec.PidMode;
        if (spec.IpcMode != null) host["IpcMode"] = spec.IpcMode;
        if (spec.UsernsMode != null) host["UsernsMode"] = spec.UsernsMode;
        if (spec.CgroupnsMode != null) host["CgroupnsMode"] = spec.CgroupnsMode;

        return new EngineCreate
        {
            Name = spec.Name,
            Platform = spec.Platform,
            Config = config,
            HostConfig = host,
            Networking = plan.First != null ? new JsonObject { ["EndpointsConfig"] = new JsonObject { [plan.First.Name] = Endpoint(plan.First) } } : null,
            ExtraNetworks = plan.Extra,
        };
    }

    private static JsonObject Drop(JsonNode? source, string[] keys)
    {
        var o = new JsonObject();
        if (source is JsonObject src)
            foreach (var (k, v) in src)
                if (!keys.Contains(k)) o[k] = v?.DeepClone();
        return o;
    }

    /// <summary>The create body of a recreate: the container's own configuration with the fields the spec expresses replaced.</summary>
    public static JsonObject RecreateBody(JsonNode? inspect, EngineCreate mapped)
    {
        var body = Drop(inspect?["Config"], ConfigKeys);
        foreach (var (k, v) in mapped.Config) body[k] = v?.DeepClone();
        // the compose labels of the old container stay (they are reserved in the spec, so the spec never carries them): a stack still knows its container; not the config hash
        var kept = new JsonObject();
        if (inspect?["Config"]?["Labels"] is JsonObject oldLabels)
            foreach (var (k, v) in oldLabels)
                if (k.StartsWith(ComposeLabelPrefix, StringComparison.Ordinal) && k != ComposeConfigHash) kept[k] = v?.DeepClone();
        if (kept.Count > 0)
        {
            var labels = new JsonObject();
            if (mapped.Config["Labels"] is JsonObject given)
                foreach (var (k, v) in given) labels[k] = v?.DeepClone();
            foreach (var (k, v) in kept) labels[k] = v?.DeepClone();
            body["Labels"] = labels;
        }
        var hostConfig = Drop(inspect?["HostConfig"], HostConfigKeys);
        foreach (var (k, v) in mapped.HostConfig) hostConfig[k] = v?.DeepClone();
        body["HostConfig"] = hostConfig;
        if (mapped.Networking != null) body["NetworkingConfig"] = mapped.Networking.DeepClone();
        return body;
    }

    /// <summary>The create body of a new container.</summary>
    public static JsonObject CreateBody(EngineCreate mapped)
    {
        var body = new JsonObject();
        foreach (var (k, v) in mapped.Config) body[k] = v?.DeepClone();
        body["HostConfig"] = mapped.HostConfig.DeepClone();
        if (mapped.Networking != null) body["NetworkingConfig"] = mapped.Networking.DeepClone();
        return body;
    }

    // ---- the spec of an existing container ------------------------------------------------------------------------

    private static readonly Regex SizeOption = new(@"(?:^|,)size=(\d+)([kmg]?)b?(?:,|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static double? SizeOf(string? option)
    {
        var m = SizeOption.Match(option ?? "");
        if (!m.Success) return null;
        var factor = m.Groups[2].Value.ToLowerInvariant() switch { "k" => 1024.0, "m" => 1048576.0, "g" => 1073741824.0, _ => 1.0 };
        return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * factor;
    }

    private static List<string> StrArr(JsonNode? node) => node is JsonArray a ? a.Select(x => Raw.Str(x)).ToList() : [];

    private static List<string>? NonEmptyStrArr(JsonNode? node) => node is JsonArray { Count: > 0 } a ? a.Select(x => Raw.Str(x)).ToList() : null;

    /// <summary>
    /// The configuration of a container (<c>GET /containers/{id}/json</c>) as a spec: only the fields that differ from the
    /// image's defaults (<paramref name="imageConfig"/>, from <c>GET /images/{id}/json</c>) or the engine's defaults, the way
    /// a person would have written it. Env values are the container's own (use <see cref="MaskSpec"/> for what is shown).
    /// </summary>
    public static ContainerSpec SpecFromInspect(JsonNode? inspect, JsonNode? imageConfig = null)
    {
        var c = inspect?["Config"] as JsonObject ?? new JsonObject();
        var h = inspect?["HostConfig"] as JsonObject ?? new JsonObject();
        var img = imageConfig as JsonObject ?? new JsonObject();
        var spec = new ContainerSpec();
        var name = Raw.Str(inspect?["Name"]);
        if (name.StartsWith('/')) name = name[1..];
        if (name.Length > 0) spec.Name = name;
        spec.Image = Raw.Str(c["Image"]);
        var cmd = StrArr(c["Cmd"]);
        if (!cmd.SequenceEqual(StrArr(img["Cmd"]))) spec.Command = cmd;
        var entry = StrArr(c["Entrypoint"]);
        if (!entry.SequenceEqual(StrArr(img["Entrypoint"]))) spec.Entrypoint = entry.Count > 0 ? entry : [""];
        if (Raw.Truthy(c["WorkingDir"]) && Raw.Str(c["WorkingDir"]) != Raw.Str(img["WorkingDir"])) spec.Workdir = Raw.Str(c["WorkingDir"]);
        if (Raw.Truthy(c["User"]) && Raw.Str(c["User"]) != Raw.Str(img["User"])) spec.User = Raw.Str(c["User"]);
        var id = Raw.Str(inspect?["Id"]);
        var shortId = id.Length > 12 ? id[..12] : id;
        // the engine refuses a host name together with the host's or another container's network
        var sharedMode = Raw.Str(h["NetworkMode"]);
        var sharedNet = IsSpecialMode(sharedMode) && sharedMode != "none";
        if (Raw.Truthy(c["Hostname"]) && Raw.Str(c["Hostname"]) != shortId && !sharedNet) spec.Hostname = Raw.Str(c["Hostname"]);
        if (Raw.Truthy(c["Domainname"]) && !sharedNet) spec.Domainname = Raw.Str(c["Domainname"]);
        var imageEnv = StrArr(img["Env"]).ToHashSet();
        var env = StrArr(c["Env"]).Where(e => !imageEnv.Contains(e)).ToList();
        if (env.Count > 0) spec.Env = env;
        var imageLabels = img["Labels"] as JsonObject;
        var labels = Raw.Props(c["Labels"])
            .Where(kv => !kv.Key.StartsWith(ComposeLabelPrefix, StringComparison.Ordinal) && !(imageLabels?[kv.Key] != null && Raw.Str(imageLabels[kv.Key]) == Raw.Str(kv.Value)))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        if (labels.Count > 0)
        {
            spec.Labels = new Dictionary<string, string>();
            foreach (var (k, v) in labels) spec.Labels[k] = Raw.Str(v);
        }
        if (Raw.IsTrue(c["Tty"])) spec.Tty = true;
        if (Raw.IsTrue(c["OpenStdin"])) spec.OpenStdin = true;

        var ports = new List<PortSpec>();
        foreach (var (key, bindings) in Raw.Props(h["PortBindings"]))
        {
            var parts = key.Split('/');
            var port = parts[0];
            var type = parts.Length > 1 ? parts[1] : "tcp";
            var list = bindings is JsonArray ba ? ba.ToList() : [new JsonObject()];
            foreach (var b in list)
            {
                var publicPort = Raw.Num(b?["HostPort"]);
                var hostIp = Raw.Str(b?["HostIp"]);
                ports.Add(new PortSpec
                {
                    Private = double.TryParse(port, NumberStyles.Float, CultureInfo.InvariantCulture, out var pp) ? (int)pp : 0,
                    Public = publicPort > 0 ? (int)publicPort : null,
                    Ip = hostIp.Length > 0 && hostIp != "0.0.0.0" ? hostIp : null,
                    Type = type != "tcp" ? type : null,
                });
            }
        }
        if (ports.Count > 0) spec.Ports = ports.OrderBy(p => p.Private).ThenBy(p => p.Public ?? 0).ThenBy(p => p.Ip ?? "", StringComparer.Ordinal).ToList();
        if (Raw.IsTrue(h["PublishAllPorts"])) spec.PublishAll = true;

        var tmpfsSizes = new Dictionary<string, double?>();
        foreach (var m in Raw.Items(h["Mounts"]))
            if (Raw.Str(m?["Type"]) == "tmpfs") tmpfsSizes[Raw.Str(m?["Target"])] = m?["TmpfsOptions"]?["SizeBytes"] != null ? Raw.Num(m["TmpfsOptions"]!["SizeBytes"]) : null;
        foreach (var (dest, options) in Raw.Props(h["Tmpfs"]))
            if (!tmpfsSizes.ContainsKey(dest)) tmpfsSizes[dest] = SizeOf(Raw.Str(options));
        var mounts = Raw.Items(inspect?["Mounts"]).Select(m =>
        {
            var rawType = Raw.Str(m?["Type"]);
            var type = rawType is "bind" or "tmpfs" ? rawType : "volume";
            var mount = new MountSpec { Type = type, Destination = Raw.Str(m?["Destination"]) };
            if (type == "volume" && Raw.Truthy(m?["Name"])) mount.Source = Raw.Str(m?["Name"]);
            else if (type == "bind") mount.Source = Raw.Str(m?["Source"]);
            if (m?["RW"] is JsonValue rw && rw.TryGetValue<bool>(out var rwb) && !rwb) mount.ReadOnly = true;
            if (type == "tmpfs" && tmpfsSizes.GetValueOrDefault(mount.Destination) is { } size && size != 0) mount.TmpfsSizeBytes = (long)size;
            return mount;
        }).OrderBy(m => m.Destination, StringComparer.Ordinal).ToList();
        if (mounts.Count > 0) spec.Mounts = mounts;

        var mode = Raw.Str(h["NetworkMode"]);
        if (mode.Length > 0 && mode != "default" && mode != "bridge") spec.NetworkMode = mode;
        if (!IsSpecialMode(mode))
        {
            var nets = Raw.Props(inspect?["NetworkSettings"]?["Networks"]).Select(kv =>
            {
                var e = kv.Value;
                var aliases = Raw.Items(e?["Aliases"]).Select(a => Raw.Str(a)).Where(a => a != shortId).ToList();
                var net = new NetworkSpec { Name = kv.Key };
                if (aliases.Count > 0) net.Aliases = aliases;
                if (Raw.Truthy(e?["IPAMConfig"]?["IPv4Address"])) net.Ipv4Address = Raw.Str(e!["IPAMConfig"]!["IPv4Address"]);
                if (Raw.Truthy(e?["IPAMConfig"]?["IPv6Address"])) net.Ipv6Address = Raw.Str(e!["IPAMConfig"]!["IPv6Address"]);
                return net;
            }).ToList();
            var first = mode.Length > 0 && mode != "default" ? mode : "bridge";
            nets = nets.OrderBy(n => n.Name == first ? 0 : 1).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
            var plain = nets.Count == 1 && nets[0].Name == first && nets[0].Aliases == null && nets[0].Ipv4Address == null && nets[0].Ipv6Address == null;
            if (nets.Count > 0 && !plain) spec.Networks = nets;
        }
        spec.Dns = NonEmptyStrArr(h["Dns"]);
        spec.DnsSearch = NonEmptyStrArr(h["DnsSearch"]);
        spec.DnsOptions = NonEmptyStrArr(h["DnsOptions"]);
        spec.ExtraHosts = NonEmptyStrArr(h["ExtraHosts"]);

        var policy = h["RestartPolicy"];
        var policyName = Raw.Str(policy?["Name"]);
        if (policyName.Length > 0 && policyName != "no")
        {
            spec.RestartPolicy = policyName;
            if (policyName == "on-failure" && Raw.Num(policy?["MaximumRetryCount"]) > 0) spec.MaxRetries = (long)Raw.Num(policy?["MaximumRetryCount"]);
        }
        if (Raw.Num(h["Memory"]) > 0) spec.MemoryBytes = (long)Raw.Num(h["Memory"]);
        if (Raw.Num(h["MemoryReservation"]) > 0) spec.MemoryReservationBytes = (long)Raw.Num(h["MemoryReservation"]);
        // an unset swap limit is reported as twice the memory (or 0): not something a person wrote
        if (h["MemorySwap"] != null && Raw.Num(h["MemorySwap"]) != 0 && Raw.Num(h["MemorySwap"]) != Raw.Num(h["Memory"]) * 2) spec.MemorySwapBytes = (long)Raw.Num(h["MemorySwap"]);
        if (Raw.Num(h["NanoCpus"]) > 0) spec.Cpus = Raw.Num(h["NanoCpus"]) / 1e9;
        if (Raw.Num(h["CpuShares"]) > 0) spec.CpuShares = (long)Raw.Num(h["CpuShares"]);
        if (Raw.Truthy(h["CpusetCpus"])) spec.CpusetCpus = Raw.Str(h["CpusetCpus"]);
        if (Raw.Num(h["PidsLimit"]) > 0) spec.PidsLimit = (long)Raw.Num(h["PidsLimit"]);
        if (Raw.Num(h["ShmSize"]) > 0 && Raw.Num(h["ShmSize"]) != DefaultShm) spec.ShmSizeBytes = (long)Raw.Num(h["ShmSize"]);
        if (h["Ulimits"] is JsonArray { Count: > 0 } ulimits)
            spec.Ulimits = ulimits.Select(u => new UlimitSpec { Name = Raw.Str(u?["Name"]), Soft = (long)Raw.Num(u?["Soft"]), Hard = (long)Raw.Num(u?["Hard"]) }).ToList();

        var hc = c["Healthcheck"];
        if (hc != null && hc.ToJsonString() != (img["Healthcheck"]?.ToJsonString() ?? "null"))
        {
            static double? Sec(JsonNode? v) => Raw.Num(v) > 0 ? Raw.Num(v) / 1e9 : null;
            spec.Healthcheck = new HealthcheckSpec
            {
                Test = StrArr(hc["Test"]),
                IntervalSeconds = Sec(hc["Interval"]),
                TimeoutSeconds = Sec(hc["Timeout"]),
                StartPeriodSeconds = Sec(hc["StartPeriod"]),
                Retries = Raw.Num(hc["Retries"]) > 0 ? (long)Raw.Num(hc["Retries"]) : null,
            };
        }
        if (Raw.Truthy(c["StopSignal"]) && Raw.Str(c["StopSignal"]) != Raw.Str(img["StopSignal"])) spec.StopSignal = Raw.Str(c["StopSignal"]);
        if (c["StopTimeout"] != null) spec.StopTimeoutSeconds = (long)Raw.Num(c["StopTimeout"]);
        if (Raw.IsTrue(h["Init"])) spec.Init = true;
        if (Raw.IsTrue(h["ReadonlyRootfs"])) spec.ReadOnlyRootfs = true;
        if (Raw.IsTrue(h["AutoRemove"])) spec.AutoRemove = true;
        var log = h["LogConfig"];
        var logConfig = log?["Config"] as JsonObject;
        if (Raw.Truthy(log?["Type"]) && (Raw.Str(log?["Type"]) != "json-file" || (logConfig?.Count ?? 0) > 0))
        {
            spec.LogDriver = Raw.Str(log?["Type"]);
            if ((logConfig?.Count ?? 0) > 0)
            {
                spec.LogOptions = new Dictionary<string, string>();
                foreach (var (k, v) in logConfig!) spec.LogOptions[k] = Raw.Str(v);
            }
        }
        if (h["Sysctls"] is JsonObject { Count: > 0 } sysctls)
        {
            spec.Sysctls = new Dictionary<string, string>();
            foreach (var (k, v) in sysctls) spec.Sysctls[k] = Raw.Str(v);
        }
        spec.CapAdd = NonEmptyStrArr(h["CapAdd"]);
        spec.CapDrop = NonEmptyStrArr(h["CapDrop"]);
        if (Raw.IsTrue(h["Privileged"])) spec.Privileged = true;
        if (h["Devices"] is JsonArray { Count: > 0 } devices)
        {
            spec.Devices = devices.Select(d =>
            {
                var onHost = Raw.Str(d?["PathOnHost"]);
                var device = new DeviceSpec { Host = onHost };
                if (Raw.Truthy(d?["PathInContainer"]) && Raw.Str(d?["PathInContainer"]) != onHost) device.Container = Raw.Str(d?["PathInContainer"]);
                if (Raw.Truthy(d?["CgroupPermissions"]) && Raw.Str(d?["CgroupPermissions"]) != "rwm") device.Permissions = Raw.Str(d?["CgroupPermissions"]);
                return device;
            }).ToList();
        }
        spec.SecurityOpt = NonEmptyStrArr(h["SecurityOpt"]);
        if (Raw.Truthy(h["PidMode"])) spec.PidMode = Raw.Str(h["PidMode"]);
        if (Raw.Truthy(h["IpcMode"]) && Raw.Str(h["IpcMode"]) is not ("private" or "shareable")) spec.IpcMode = Raw.Str(h["IpcMode"]);
        if (Raw.Truthy(h["UsernsMode"])) spec.UsernsMode = Raw.Str(h["UsernsMode"]);
        if (Raw.Truthy(h["CgroupnsMode"]) && Raw.Str(h["CgroupnsMode"]) != "private") spec.CgroupnsMode = Raw.Str(h["CgroupnsMode"]);
        return spec;
    }

    /// <summary>The spec as shown: secret-like env values replaced by the mask.</summary>
    public static ContainerSpec MaskSpec(ContainerSpec spec)
    {
        if (spec.Env == null) return spec;
        var masked = spec.Clone();
        masked.Env = spec.Env.Select(DockerShapes.MaskEnv).ToList();
        return masked;
    }

    /// <summary><c>NAME=••••••</c> sent back keeps the container's value; a name the container does not have is 400. Returns the spec with the real values.</summary>
    public static ContainerSpec ResolveMasked(ContainerSpec spec, IReadOnlyList<string> currentEnv)
    {
        if (spec.Env == null) return spec;
        var resolved = spec.Clone();
        resolved.Env = spec.Env.Select(entry =>
        {
            var eq = entry.IndexOf('=');
            if (eq < 1 || entry[(eq + 1)..] != DockerShapes.Mask) return entry;
            var name = entry[..eq];
            return currentEnv.FirstOrDefault(e => e.StartsWith($"{name}=", StringComparison.Ordinal)) ?? throw Bad($"env {name} has no value to keep");
        }).ToList();
        return resolved;
    }

    // ---- comparing specs ------------------------------------------------------------------------------------------

    /// <summary>JSON with the keys of objects sorted (a missing value is <c>null</c>, not "null").</summary>
    private static string Stable(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return "\u0000undefined";
            case JsonObject o:
                return "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{JsonSerializer.Serialize(p.Key)}:{Stable(p.Value)}")) + "}";
            case JsonArray a:
                return "[" + string.Join(",", a.Select(Stable)) + "]";
            default:
                return value.ToJsonString();
        }
    }

    private static bool IsEmpty(JsonNode? v) =>
        v == null || (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.False) || v is JsonArray { Count: 0 } || v is JsonObject { Count: 0 };

    private static bool Falsy(JsonNode? v) =>
        v == null || (v is JsonValue jv && (jv.GetValueKind() is JsonValueKind.False or JsonValueKind.Null || (jv.GetValueKind() == JsonValueKind.String && jv.GetValue<string>().Length == 0) ||
            (IsNumber(jv, out var d) && d == 0)));

    private static JsonArray SortedStrings(IEnumerable<string> items) => Arr(items.OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>The spec in a form where two ways of writing the same configuration are equal (defaults dropped, set-like lists sorted).</summary>
    public static JsonObject CanonicalSpec(ContainerSpec spec)
    {
        var s = spec.ToJson();
        s["image"] = DockerShapes.NormalizeImageRef(spec.Image).Ref;
        s.Remove("platform");
        if (spec.NetworkMode is "bridge" or "default") s.Remove("networkMode");
        if (spec.RestartPolicy == "no") s.Remove("restartPolicy");
        if (spec.MaxRetries == 0) s.Remove("maxRetries");
        foreach (var key in new[] { "memoryBytes", "memoryReservationBytes", "memorySwapBytes", "cpus", "cpuShares", "pidsLimit", "shmSizeBytes" })
        {
            if (Falsy(s[key]) || (key == "pidsLimit" && IsNumber(s[key], out var n) && n < 0)) s.Remove(key);
        }
        if (spec.ShmSizeBytes == DefaultShm) s.Remove("shmSizeBytes");
        if (spec.CpusetCpus == "") s.Remove("cpusetCpus");
        if (spec.Env != null) s["env"] = SortedStrings(spec.Env);
        foreach (var key in new[] { "dns", "dnsSearch", "dnsOptions", "extraHosts", "securityOpt" })
        {
            if (s[key] is JsonArray arr) s[key] = SortedStrings(arr.Select(x => Raw.Str(x)));
        }
        if (spec.CapAdd != null) s["capAdd"] = SortedStrings(spec.CapAdd.Select(c => c.ToUpperInvariant()));
        if (spec.CapDrop != null) s["capDrop"] = SortedStrings(spec.CapDrop.Select(c => c.ToUpperInvariant()));
        if (spec.Ports != null)
        {
            var ports = spec.Ports.Select(p =>
            {
                var j = new JsonObject { ["private"] = p.Private };
                if (p.Public is > 0) j["public"] = p.Public;
                if (!string.IsNullOrEmpty(p.Ip) && p.Ip != "0.0.0.0") j["ip"] = p.Ip;
                if (!string.IsNullOrEmpty(p.Type) && p.Type != "tcp") j["type"] = p.Type;
                return j;
            }).OrderBy(j => Stable(j), StringComparer.Ordinal);
            s["ports"] = new JsonArray(ports.Select(j => (JsonNode?)j).ToArray());
        }
        if (spec.Mounts != null)
        {
            var mounts = spec.Mounts.Select(m =>
            {
                var j = new JsonObject { ["type"] = m.Type };
                if (!string.IsNullOrEmpty(m.Source)) j["source"] = m.Type == "bind" ? NormalizeHostPath(m.Source) ?? m.Source : m.Source;
                j["destination"] = m.Destination;
                if (m.ReadOnly == true) j["readOnly"] = true;
                if (m.TmpfsSizeBytes is > 0) j["tmpfsSizeBytes"] = m.TmpfsSizeBytes;
                return (m.Destination, Json: j);
            }).OrderBy(x => x.Destination, StringComparer.Ordinal);
            s["mounts"] = new JsonArray(mounts.Select(x => (JsonNode?)x.Json).ToArray());
        }
        if (spec.Networks is { Count: > 0 })
        {
            var plan = NetworkPlan(spec);
            var nets = spec.Networks.Select(n =>
            {
                var j = new JsonObject { ["name"] = n.Name };
                if (n.Aliases is { Count: > 0 }) j["aliases"] = SortedStrings(n.Aliases);
                if (!string.IsNullOrEmpty(n.Ipv4Address)) j["ipv4Address"] = n.Ipv4Address;
                if (!string.IsNullOrEmpty(n.Ipv6Address)) j["ipv6Address"] = n.Ipv6Address;
                return (n.Name, Json: j);
            }).OrderBy(x => x.Name == plan.First?.Name ? 0 : 1).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
            // one plain network is what the network mode says; the first network is the mode
            var plain = nets.Count == 1 && nets[0].Json.Count == 1;
            if (plan.Mode == "bridge") s.Remove("networkMode");
            else s["networkMode"] = plan.Mode;
            if (plain) s.Remove("networks");
            else s["networks"] = new JsonArray(nets.Select(x => (JsonNode?)x.Json).ToArray());
        }
        if (spec.Ulimits != null)
        {
            var ulimits = spec.Ulimits.OrderBy(u => u.Name, StringComparer.Ordinal).Select(u => (JsonNode?)new JsonObject { ["name"] = u.Name, ["soft"] = u.Soft, ["hard"] = u.Hard });
            s["ulimits"] = new JsonArray(ulimits.ToArray());
        }
        if (spec.Devices != null)
        {
            var devices = spec.Devices.OrderBy(d => d.Host, StringComparer.Ordinal)
                .Select(d => (JsonNode?)new JsonObject { ["host"] = d.Host, ["container"] = d.Container ?? d.Host, ["permissions"] = d.Permissions ?? "rwm" });
            s["devices"] = new JsonArray(devices.ToArray());
        }
        if (spec.LogDriver == "json-file" && (spec.LogOptions?.Count ?? 0) == 0)
        {
            s.Remove("logDriver");
            s.Remove("logOptions");
        }
        var result = new JsonObject();
        foreach (var (key, value) in s.ToList())
        {
            if (IsEmpty(value) || (key == "cpus" && IsNumber(value, out var cpus) && cpus == 0)) continue;
            result[key] = value?.DeepClone();
        }
        return result;
    }

    /// <summary>The names of the fields whose value differs between two specs.</summary>
    public static List<string> ChangedFields(ContainerSpec next, ContainerSpec current)
    {
        var a = CanonicalSpec(next);
        var b = CanonicalSpec(current);
        return a.Select(p => p.Key).Concat(b.Select(p => p.Key)).Distinct()
            .Where(k => Stable(a[k]) != Stable(b[k])).OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether an edit that changes only <see cref="InPlaceFields"/> cannot be applied in place because it removes a limit: the
    /// engine's update reads 0 and "" as "unchanged" (only a pids limit has -1 and a restart policy a name for "none").
    /// </summary>
    public static bool RemovesLimit(ContainerSpec next, ContainerSpec current)
    {
        static bool Set(long? v) => v != null && v != 0;
        if (Set(current.MemoryBytes) && !Set(next.MemoryBytes)) return true;
        if (Set(current.MemoryReservationBytes) && !Set(next.MemoryReservationBytes)) return true;
        if (Set(current.MemorySwapBytes) && !Set(next.MemorySwapBytes)) return true;
        if (current.Cpus is { } cc && cc != 0 && !(next.Cpus is { } nc && nc != 0)) return true;
        if (Set(current.CpuShares) && !Set(next.CpuShares)) return true;
        if (!string.IsNullOrEmpty(current.CpusetCpus) && string.IsNullOrEmpty(next.CpusetCpus)) return true;
        return false;
    }

    /// <summary>The body of the engine's update call for the in-place fields that differ.</summary>
    public static JsonObject UpdateBody(ContainerSpec next, ContainerSpec current)
    {
        var changed = ChangedFields(next, current).ToHashSet();
        var body = new JsonObject();
        if (changed.Contains("restartPolicy") || changed.Contains("maxRetries"))
        {
            var policy = next.RestartPolicy ?? "no";
            body["RestartPolicy"] = new JsonObject { ["Name"] = policy, ["MaximumRetryCount"] = policy == "on-failure" ? next.MaxRetries ?? 0 : 0 };
        }
        if (changed.Contains("memoryBytes")) body["Memory"] = next.MemoryBytes ?? 0;
        if (changed.Contains("memoryReservationBytes")) body["MemoryReservation"] = next.MemoryReservationBytes ?? 0;
        if (changed.Contains("memorySwapBytes")) body["MemorySwap"] = next.MemorySwapBytes ?? 0;
        if (changed.Contains("cpus")) body["NanoCpus"] = RoundHalfUp((next.Cpus ?? 0) * 1e9);
        if (changed.Contains("cpuShares")) body["CpuShares"] = next.CpuShares ?? 0;
        if (changed.Contains("cpusetCpus")) body["CpusetCpus"] = next.CpusetCpus ?? "";
        if (changed.Contains("pidsLimit")) body["PidsLimit"] = next.PidsLimit is > 0 ? next.PidsLimit : -1;
        return body;
    }
}

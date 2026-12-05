using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

// The shapes the Docker plugin answers with (contract section 4) and the mapping from the Engine API's JSON, as
// cli-server-node's shapes.ts. Property order is the order of declaration (no inheritance: System.Text.Json would put
// the derived class first); a value that is "undefined" in the Node shape is omitted when null, one that is `null`
// there is always written.

/// <summary>The serializer options of every answer of the plugin (REST, commands' <c>--json</c>, MCP): camelCase, no escaping of non-ASCII.</summary>
public static class DockerJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Indented by 2, as <c>JSON.stringify(value, null, 2)</c>.</summary>
    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true, NewLine = "\n" };

    /// <summary>The Engine API's own request bodies: names as written, nulls left out.</summary>
    public static readonly JsonSerializerOptions Engine = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

public sealed class PortMapping
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Ip { get; init; }
    public int Private { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Public { get; init; }
    public string Type { get; init; } = "tcp";
}

public sealed class DockerContainer
{
    public string Id { get; init; } = "";
    public string ShortId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Image { get; init; } = "";
    public string ImageId { get; init; } = "";
    public string State { get; init; } = "";
    public string Status { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Health { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? CreatedAt { get; init; }
    public List<PortMapping> Ports { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Stack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Service { get; init; }
    public Dictionary<string, string> Labels { get; init; } = [];
    public bool Protected { get; init; }
}

public sealed record DockerMount(string Type, string Source, string Destination, bool Rw);

public sealed record DockerContainerNetwork(string Name, string Ip, string Gateway, string Mac);

/// <summary>A container plus its detail (the base's properties first).</summary>
public sealed class DockerContainerDetail
{
    public string Id { get; init; } = "";
    public string ShortId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Image { get; init; } = "";
    public string ImageId { get; init; } = "";
    public string State { get; init; } = "";
    public string Status { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Health { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? CreatedAt { get; init; }
    public List<PortMapping> Ports { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Stack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Service { get; init; }
    public Dictionary<string, string> Labels { get; init; } = [];
    public bool Protected { get; init; }
    public List<string> Command { get; init; } = [];
    public List<string> Env { get; init; } = [];
    public List<DockerMount> Mounts { get; init; } = [];
    public List<DockerContainerNetwork> Networks { get; init; } = [];
    public string RestartPolicy { get; init; } = "no";
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? StartedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? FinishedAt { get; init; }
    public double ExitCode { get; init; }
    public double RestartCount { get; init; }
    public string Platform { get; init; } = "";
}

public sealed class DockerLogLine
{
    public string Stream { get; init; } = "stdout";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Time { get; init; }
    public string Text { get; init; } = "";
}

public sealed record DockerStats(string Id, string Name, double CpuPercent, double MemoryBytes, double MemoryLimitBytes, double MemoryPercent,
    double NetRxBytes, double NetTxBytes, double BlockReadBytes, double BlockWriteBytes, double Pids);

public sealed class DockerImage
{
    public string Id { get; init; } = "";
    public string ShortId { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public double SizeBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? CreatedAt { get; init; }
    public double Containers { get; init; }
    public bool Dangling { get; init; }
}

/// <param name="State"><c>running</c>, <c>partial</c>, <c>stopped</c>, or <c>down</c> (a compose file without containers).</param>
/// <param name="ComposeFile">The compose file found by the rule (a label under the composeRoots, else a file of a root's sub-folder), or null.</param>
public sealed record DockerStack(string Name, string State, int Containers, int Running, List<string> Services, string WorkingDir, List<string> ConfigFiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ComposeFile = null,
    bool Editable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// <summary>A line of the merged logs of a stack (<c>GET /stacks/:name/logs</c>).</summary>
public sealed record DockerStackLogLine(string Container, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Service, string Stream,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Time, string Text);

public sealed record StackLogsResponse(string Host, List<DockerStackLogLine> Lines);

/// <summary>A visible container that uses a volume.</summary>
public sealed record VolumeUser(string Id, string Name);

/// <summary>A registry login without its password (section 14.1).</summary>
public sealed record DockerRegistry(string Server, string Username, string AddedBy, string AddedAt, string UpdatedAt);
public sealed record RegistriesResponse(List<DockerRegistry> Registries);
public sealed record RegistryResponse(DockerRegistry Registry);
public sealed record RegistryTestResponse(bool Ok, string Message);

public sealed class DockerVolume
{
    public string Name { get; init; } = "";
    public string Driver { get; init; } = "";
    public string Mountpoint { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? CreatedAt { get; init; }
    public Dictionary<string, string> Labels { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Stack { get; init; }
    public bool InUse { get; init; }
}

public sealed class DockerNetwork
{
    public string Id { get; init; } = "";
    public string ShortId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Driver { get; init; } = "";
    public string Scope { get; init; } = "";
    public bool Internal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? CreatedAt { get; init; }
    public List<string> Subnets { get; init; } = [];
    public int Containers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Stack { get; init; }
    public bool Builtin { get; init; }
}

public sealed record OperationProgress(double Current, double Total);

/// <summary>The <c>result</c> of a container operation.</summary>
public sealed record OperationResult(DockerContainer Container);

public sealed class DockerOperation
{
    public string Id { get; set; } = "";
    /// <summary><c>pull</c>, <c>stack-pull</c>, <c>stack-up</c>, <c>container-create</c> or <c>container-update</c>.</summary>
    public string Kind { get; set; } = "pull";
    public string Title { get; set; } = "";
    /// <summary><c>running</c>, <c>done</c> or <c>failed</c>.</summary>
    public string State { get; set; } = "running";
    public string StartedAt { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FinishedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public OperationProgress? Progress { get; set; }
    /// <summary>The last 200 lines of the CLI's output of a <c>stack-up</c> (empty for the other kinds).</summary>
    public List<string> Log { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Message { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? User { get; set; }
    public string Host { get; set; } = "";
    /// <summary>The container a <c>container-create</c> / <c>container-update</c> ends with (also after a failed start or a restored edit).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public OperationResult? Result { get; set; }

    public DockerOperation Copy()
    {
        var copy = (DockerOperation)MemberwiseClone();
        copy.Log = [.. Log];
        return copy;
    }
}

public sealed class DockerEvent
{
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Time { get; init; }
    public string Type { get; init; } = "";
    public string Action { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Attributes { get; init; } = [];
}

public sealed class DockerHostInfo
{
    public string Name { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public bool Default { get; init; }
    public bool Reachable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Containers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Running { get; init; }
}

// ---- the response envelopes -------------------------------------------------------------------------------------

public sealed record HostsResponse(List<DockerHostInfo> Hosts, bool ReadOnly);
public sealed record ContainerCounts(int Total, int Running, int Paused, int Stopped);
public sealed record InfoResponse(string Host, string Version, string ApiVersion, string Os, string Kernel, string Arch, double Cpus, double MemoryBytes,
    string Name, string StorageDriver, string RootDir, ContainerCounts Containers, double Images);
public sealed record DfUsage(int Count, double SizeBytes, double ReclaimableBytes);
public sealed record DfResponse(string Host, DfUsage Images, DfUsage Containers, DfUsage Volumes, DfUsage BuildCache);
public sealed record EventsResponse(string Host, List<DockerEvent> Events);
public sealed record ContainersResponse(string Host, List<DockerContainer> Containers);
public sealed record ContainerResponse(string Host, DockerContainerDetail Container);
public sealed record LogsResponse(string Host, List<DockerLogLine> Lines);
public sealed record StatsResponse(string Host, string At, List<DockerStats> Stats);
public sealed record ImagesResponse(string Host, List<DockerImage> Images);
public sealed record StacksResponse(string Host, List<DockerStack> Stacks);
public sealed record ComposeFile(string Path, string Content);
public sealed record ComposeInfo(bool Available, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version, List<string> Roots,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error, List<string>? BindMounts = null, bool AllowPrivileged = false);

/// <summary><c>GET /admin/containers/:id/spec</c>: the container's configuration as a spec (secret-like env values masked).</summary>
public sealed record ContainerSpecResponse(string Host, JsonObject Spec, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Stack,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StackEditable, bool Editable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Warning = null);
public sealed record StackWriteResponse(DockerStack Stack, ComposeFile ComposeFile);
public sealed record StackDetailResponse(string Host, DockerStack Stack, List<DockerContainer> Containers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ComposeFile? ComposeFile);
public sealed record VolumesResponse(string Host, List<DockerVolume> Volumes);
public sealed record VolumeResponse(string Host, DockerVolume Volume, List<VolumeUser> Containers);
public sealed record NetworksResponse(string Host, List<DockerNetwork> Networks);
public sealed record NetworkAttachment(string Id, string Name, string Ip);
public sealed record NetworkDetailResponse(string Host, DockerNetwork Network, List<NetworkAttachment> Containers);
public sealed record OperationsResponse(List<DockerOperation> Operations);
public sealed record OperationResponse(DockerOperation Operation);
/// <summary><c>{ ok: true, container }</c> of a container action.</summary>
public sealed record ActionResponse(bool Ok, DockerContainer Container);
public sealed record OkResponse(bool Ok = true);
public sealed class StackActionResult
{
    public string Container { get; init; } = "";
    public bool Ok { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; init; }
}
public sealed record StackActionResponse(bool Ok, List<StackActionResult> Results);
public sealed record StackDownResponse(bool Ok, List<string> RemovedContainers, List<string> RemovedNetworks, List<string> Errors);
public sealed record ImageRemoveResponse(bool Ok, List<string> Untagged, List<string> Deleted);
public sealed record PruneResult(List<string> Removed, double ReclaimedBytes);
public sealed record NetworksPruneResult(List<string> Removed);
public sealed record VolumeCreatedResponse(DockerVolume Volume);
public sealed record NetworkCreatedResponse(DockerNetwork Network);
public sealed record ExecResult(double ExitCode, string Stdout, string Stderr, bool Truncated);
public sealed record ErrorResponse(string Error);

// ---- mapping ------------------------------------------------------------------------------------------------------

/// <summary>Reads of the engine's raw JSON with the semantics of the JavaScript code (<c>String(x ?? '')</c>, <c>Number(x ?? 0)</c>).</summary>
public static class Raw
{
    public static string Str(JsonNode? node, string fallback = "")
    {
        if (node == null) return fallback;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            return v.ToJsonString();
        }
        return node.ToJsonString();
    }

    public static double Num(JsonNode? node, double fallback = 0)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        }
        return fallback;
    }

    public static bool IsTrue(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>JS truthiness of a value that is a string or a number.</summary>
    public static bool Truthy(JsonNode? node) =>
        node is JsonValue v && (v.TryGetValue<string>(out var s) ? s.Length > 0 : v.TryGetValue<double>(out var d) ? d != 0 : v.TryGetValue<bool>(out var b) && b);

    public static IEnumerable<JsonNode?> Items(JsonNode? node) => node is JsonArray a ? a : [];

    public static IEnumerable<KeyValuePair<string, JsonNode?>> Props(JsonNode? node) => node is JsonObject o ? o : [];

    public static JsonObject? Obj(JsonNode? node) => node as JsonObject;
}

public static class DockerShapes
{
    public const string Mask = "••••••";
    public const string ComposeProject = "com.docker.compose.project";
    public const string ComposeService = "com.docker.compose.service";
    public const string ComposeConfigFiles = "com.docker.compose.project.config_files";
    public const string ComposeWorkingDir = "com.docker.compose.project.working_dir";
    public static readonly IReadOnlySet<string> BuiltinNetworks = new HashSet<string> { "bridge", "host", "none" };

    /// <summary>A log line longer than this is cut and ends with an ellipsis.</summary>
    public const int MaxLogLineLength = 16 * 1024;

    private static readonly Regex SecretName = new("password|passwd|secret|token|key|credential|auth", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FractionDigits = new(@"(\.\d{1,7})\d*", RegexOptions.CultureInvariant);

    /// <summary>ISO 8601 UTC in whole seconds from the engine's unix seconds or RFC 3339 text; null for its zero time.</summary>
    public static string? IsoSeconds(JsonNode? value)
    {
        if (value is not JsonValue v) return null;
        DateTimeOffset date;
        if (v.TryGetValue<string>(out var text))
        {
            if (text.Length == 0 || text.StartsWith("0001-01-01", StringComparison.Ordinal)) return null;
            if (!DateTimeOffset.TryParse(FractionDigits.Replace(text, "$1"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date)) return null;
        }
        else if (v.TryGetValue<double>(out var seconds))
        {
            if (!double.IsFinite(seconds) || Math.Abs(seconds) > 1e11) return null;
            date = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(seconds * 1000));
        }
        else return null;
        return IsoSeconds(date);
    }

    public static string? IsoSeconds(DateTimeOffset date) =>
        date.ToUnixTimeMilliseconds() <= 0 ? null : date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string ShortId(string? id)
    {
        var s = id ?? "";
        if (s.StartsWith("sha256:", StringComparison.Ordinal)) s = s[7..];
        return s.Length > 12 ? s[..12] : s;
    }

    /// <summary><c>NAME=value</c> with the value masked when the name looks secret.</summary>
    public static string MaskEnv(string entry)
    {
        var index = entry.IndexOf('=');
        if (index < 0) return SecretName.IsMatch(entry) ? $"{entry}={Mask}" : entry;
        var name = entry[..index];
        return SecretName.IsMatch(name) ? $"{name}={Mask}" : entry;
    }

    /// <summary>A pattern of <c>hide</c> / <c>protect</c>: a name with <c>*</c> wildcards, or <c>label:&lt;key&gt;[=&lt;value&gt;]</c>.</summary>
    public static bool MatchesPattern(string pattern, string name, IReadOnlyDictionary<string, string> labels)
    {
        if (pattern.StartsWith("label:", StringComparison.Ordinal))
        {
            var spec = pattern["label:".Length..];
            var eq = spec.IndexOf('=');
            var key = eq < 0 ? spec : spec[..eq];
            if (key.Length == 0 || !labels.TryGetValue(key, out var actual)) return false;
            return eq < 0 || actual == spec[(eq + 1)..];
        }
        if (pattern.Length == 0) return false;
        var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "\\z";
        return Regex.IsMatch(name, regex, RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    public static string ContainerName(JsonNode? raw)
    {
        // Among Names the entry with a single slash (legacy links add aliases such as /other/alias)
        var list = raw?["Names"] is JsonArray names ? names.Select(n => Raw.Str(n)).ToList() : [];
        var own = list.FirstOrDefault(n => Regex.IsMatch(n, @"^/[^/]+\z")) ?? list.FirstOrDefault();
        var s = own ?? Raw.Str(raw?["Name"]);
        return s.StartsWith('/') ? s[1..] : s;
    }

    private static string? HealthOfStatus(string status)
    {
        var m = Regex.Match(status, @"\((healthy|unhealthy|health: starting)\)");
        if (!m.Success) return null;
        return m.Groups[1].Value == "health: starting" ? "starting" : m.Groups[1].Value;
    }

    public static Dictionary<string, string> LabelsOf(JsonNode? raw)
    {
        var labels = new Dictionary<string, string>();
        foreach (var (k, v) in Raw.Props(raw?["Labels"]).OrderBy(p => p.Key, StringComparer.Ordinal)) labels[k] = Raw.Str(v);
        return labels;
    }

    /// <summary>An item of <c>GET /containers/json</c>.</summary>
    public static DockerContainer MapContainer(JsonNode raw, bool isProtected)
    {
        var labels = LabelsOf(raw);
        var status = Raw.Str(raw["Status"]);
        var id = Raw.Str(raw["Id"]);
        return new DockerContainer
        {
            Id = id,
            ShortId = id.Length > 12 ? id[..12] : id,
            Name = ContainerName(raw),
            Image = Raw.Str(raw["Image"]),
            ImageId = Raw.Str(raw["ImageID"]),
            State = Raw.Str(raw["State"]),
            Status = status,
            Health = HealthOfStatus(status),
            CreatedAt = IsoSeconds(raw["Created"]),
            Ports = Raw.Items(raw["Ports"]).Select(p => new PortMapping
            {
                Ip = Raw.Truthy(p?["IP"]) ? Raw.Str(p?["IP"]) : null,
                Private = (int)Raw.Num(p?["PrivatePort"]),
                Public = Raw.Truthy(p?["PublicPort"]) ? (int)Raw.Num(p?["PublicPort"]) : null,
                Type = Raw.Str(p?["Type"], "tcp") is { Length: > 0 } t ? t : "tcp",
            }).ToList(),
            Stack = labels.GetValueOrDefault(ComposeProject),
            Service = labels.GetValueOrDefault(ComposeService),
            Labels = labels,
            Protected = isProtected,
        };
    }

    /// <summary>A container's detail, from <c>GET /containers/{id}/json</c>.</summary>
    public static DockerContainerDetail MapDetail(DockerContainer b, JsonNode raw)
    {
        var state = raw["State"];
        var policy = raw["HostConfig"]?["RestartPolicy"];
        var policyName = Raw.Str(policy?["Name"]) is { Length: > 0 } pn ? pn : "no";
        var retries = Raw.Num(policy?["MaximumRetryCount"]);
        var command = new List<string>();
        if (raw["Path"] != null) command.Add(Raw.Str(raw["Path"]));
        command.AddRange(Raw.Items(raw["Args"]).Where(a => a != null).Select(a => Raw.Str(a)));
        return new DockerContainerDetail
        {
            Id = b.Id, ShortId = b.ShortId, Name = b.Name, Image = b.Image, ImageId = b.ImageId, State = b.State, Status = b.Status,
            Health = b.Health, CreatedAt = b.CreatedAt, Ports = b.Ports, Stack = b.Stack, Service = b.Service, Labels = b.Labels, Protected = b.Protected,
            Command = command,
            Env = Raw.Items(raw["Config"]?["Env"]).Select(e => MaskEnv(Raw.Str(e))).ToList(),
            Mounts = Raw.Items(raw["Mounts"]).Select(m => new DockerMount(
                Raw.Str(m?["Type"]),
                Raw.Str(m?["Type"]) == "volume" && Raw.Truthy(m?["Name"]) ? Raw.Str(m?["Name"]) : Raw.Str(m?["Source"]),
                Raw.Str(m?["Destination"]),
                !(m?["RW"] is JsonValue rw && rw.TryGetValue<bool>(out var rwb) && !rwb))).ToList(),
            Networks = Raw.Props(raw["NetworkSettings"]?["Networks"]).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new DockerContainerNetwork(p.Key, Raw.Str(p.Value?["IPAddress"]), Raw.Str(p.Value?["Gateway"]), Raw.Str(p.Value?["MacAddress"]))).ToList(),
            RestartPolicy = retries > 0 ? $"{policyName}:{retries.ToString(CultureInfo.InvariantCulture)}" : policyName,
            StartedAt = IsoSeconds(state?["StartedAt"]),
            FinishedAt = IsoSeconds(state?["FinishedAt"]),
            ExitCode = Raw.Num(state?["ExitCode"]),
            RestartCount = Raw.Num(raw["RestartCount"]),
            Platform = Raw.Str(raw["Platform"]),
        };
    }

    /// <summary>Splits a multiplexed stdout/stderr stream (or a TTY's raw one) into log lines.</summary>
    public static List<DockerLogLine> ParseLogs(byte[] body, bool tty, bool timestamps)
    {
        var assembler = new DockerLogAssembler(tty, timestamps);
        var lines = assembler.Push(body);
        lines.AddRange(assembler.Finish());
        return lines;
    }

    private static readonly Regex LogTimestamp = new(@"^\d{4}-\d{2}-\d{2}T", RegexOptions.CultureInvariant);

    /// <summary>One log line (timestamp split off when asked); text longer than 16 KB is cut and ends with an ellipsis.</summary>
    public static DockerLogLine LogLine(string stream, string line, bool timestamps)
    {
        string? time = null;
        var text = line;
        if (timestamps)
        {
            var space = line.IndexOf(' ');
            if (space > 0 && LogTimestamp.IsMatch(line))
            {
                time = line[..space];
                text = line[(space + 1)..];
            }
        }
        if (text.Length > MaxLogLineLength) text = text[..MaxLogLineLength] + "…";
        return new DockerLogLine { Stream = stream, Time = time, Text = text };
    }

    private static double Round2(double n) => Math.Round(n * 100, MidpointRounding.AwayFromZero) / 100;

    /// <summary>Stats from two engine samples (<c>stream=false</c>): CPU over the gap between them, memory without the page cache.</summary>
    public static DockerStats MapStats(string id, string name, JsonNode first, JsonNode second)
    {
        var cpuDelta = Raw.Num(second["cpu_stats"]?["cpu_usage"]?["total_usage"]) - Raw.Num(first["cpu_stats"]?["cpu_usage"]?["total_usage"]);
        var sysDelta = Raw.Num(second["cpu_stats"]?["system_cpu_usage"]) - Raw.Num(first["cpu_stats"]?["system_cpu_usage"]);
        var cpus = second["cpu_stats"]?["online_cpus"] != null ? Raw.Num(second["cpu_stats"]?["online_cpus"])
            : second["cpu_stats"]?["cpu_usage"]?["percpu_usage"] is JsonArray pc ? pc.Count : 1;
        if (cpus == 0) cpus = 1;
        var cpuPercent = cpuDelta > 0 && sysDelta > 0 ? Round2(cpuDelta / sysDelta * cpus * 100) : 0;
        var mem = second["memory_stats"];
        var memStats = mem?["stats"];
        var cache = Raw.Num(memStats?["inactive_file"] ?? memStats?["total_inactive_file"] ?? memStats?["cache"]);
        var memoryBytes = Math.Max(0, Raw.Num(mem?["usage"]) - cache);
        var memoryLimit = Raw.Num(mem?["limit"]);
        double rx = 0, tx = 0, read = 0, write = 0;
        foreach (var (_, n) in Raw.Props(second["networks"]))
        {
            rx += Raw.Num(n?["rx_bytes"]);
            tx += Raw.Num(n?["tx_bytes"]);
        }
        foreach (var e in Raw.Items(second["blkio_stats"]?["io_service_bytes_recursive"]))
        {
            var op = Raw.Str(e?["op"]).ToLowerInvariant();
            if (op == "read") read += Raw.Num(e?["value"]);
            else if (op == "write") write += Raw.Num(e?["value"]);
        }
        return new DockerStats(id, name, cpuPercent, memoryBytes, memoryLimit, memoryLimit > 0 ? Round2(memoryBytes / memoryLimit * 100) : 0,
            rx, tx, read, write, Raw.Num(second["pids_stats"]?["current"]));
    }

    /// <summary><c>nginx</c> -&gt; <c>nginx:latest</c>; a registry port or a digest is not a tag.</summary>
    public static (string Name, string Tag, string Ref) NormalizeImageRef(string image)
    {
        var value = image.Trim();
        var at = value.IndexOf('@');
        if (at > 0) return (value[..at], value[at..], value);
        var slash = value.LastIndexOf('/');
        var colon = value.LastIndexOf(':');
        if (colon > slash) return (value[..colon], value[(colon + 1)..], value);
        return (value, "latest", $"{value}:latest");
    }
}

/// <summary>
/// Turns the chunks of a log stream (multiplexed frames, or a TTY's raw bytes) into lines as they come: a line that is
/// not finished waits for the next chunk, and one that never ends is cut at 16 KB (plus room for its timestamp) and the
/// rest of it dropped, so a hostile or odd stream cannot grow the buffer.
/// </summary>
public sealed class DockerLogAssembler(bool tty, bool timestamps)
{
    private const int MaxPartial = DockerShapes.MaxLogLineLength + 64;

    private readonly DockerFrameDecoder _frames = new();
    private readonly Dictionary<string, StringBuilder> _pending = new() { ["stdout"] = new(), ["stderr"] = new() };
    private readonly Dictionary<string, bool> _dropping = new() { ["stdout"] = false, ["stderr"] = false };
    private readonly Dictionary<string, Decoder> _decoders = new() { ["stdout"] = Encoding.UTF8.GetDecoder(), ["stderr"] = Encoding.UTF8.GetDecoder() };

    public List<DockerLogLine> Push(ReadOnlySpan<byte> chunk)
    {
        var lines = new List<DockerLogLine>();
        if (tty) Text(lines, "stdout", chunk);
        else foreach (var frame in _frames.Push(chunk)) Text(lines, frame.Kind == DockerStreamKind.Stderr ? "stderr" : "stdout", frame.Payload);
        return lines;
    }

    /// <summary>The lines still waiting for their end when the stream ended.</summary>
    public List<DockerLogLine> Finish()
    {
        var lines = new List<DockerLogLine>();
        if (!tty && _frames.Flush() is { } rest) Text(lines, rest.Kind == DockerStreamKind.Stderr ? "stderr" : "stdout", rest.Payload);
        foreach (var stream in new[] { "stdout", "stderr" })
        {
            if (_pending[stream].Length > 0 && !_dropping[stream]) lines.Add(DockerShapes.LogLine(stream, _pending[stream].ToString(), timestamps));
            _pending[stream].Clear();
        }
        return lines;
    }

    private void Text(List<DockerLogLine> lines, string stream, ReadOnlySpan<byte> bytes)
    {
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var text = new string(chars, 0, _decoders[stream].GetChars(bytes, chars, false));
        var pending = _pending[stream];
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            if (!_dropping[stream]) pending.Append(text, start, end - start);
            if (pending.Length > MaxPartial)
            {
                // keep what shows, drop the rest of the line
                pending.Length = MaxPartial;
                _dropping[stream] = true;
            }
            if (nl < 0) break;
            var line = pending.ToString();
            lines.Add(DockerShapes.LogLine(stream, line.EndsWith('\r') ? line[..^1] : line, timestamps));
            pending.Clear();
            _dropping[stream] = false;
            start = nl + 1;
        }
    }
}

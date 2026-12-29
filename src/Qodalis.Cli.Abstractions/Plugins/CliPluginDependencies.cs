using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.Plugins;

// Plugin dependencies: what a server plugin needs from the others (the same contract on Node, Python and .NET).
//
// A plugin declares four fields, on its entry (ICliPluginEntry.Requires, Optional, RequiresCapability, Provides):
//
//     public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["contacts"] = ">=1.2", ["users"] = "before:*" };
//     public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["search"] = "*" };
//     public IReadOnlyList<string>? RequiresCapability => ["messaging.email"];
//     public IReadOnlyList<string>? Provides => ["store"];
//
// - Requires: hard; the plugin does not load without them. "before:<range>" (or { "range": "*", "order": "before" } in
//   JSON) when the plugin extends the other one and loads before it (users-efcore gives users its stores).
// - Optional: loaded first when present and compatible; never blocks.
// - RequiresCapability: hard; any plugin that provides it satisfies it.
// - Provides: capabilities; a plugin always provides its own id.
//
// This file is pure (no I/O): versions, ranges, declarations and the resolution of the load order, ported as is from
// the Node server; the shared test vectors (plugin-dependencies-vectors.json) check all three servers.

/// <summary>A version's parts: <c>1.0.0-beta.35</c> -&gt; <c>[1, 0, 0]</c> and <c>["beta", "35"]</c>.</summary>
public sealed record CliPluginVersion(long Major, long Minor, long Patch, IReadOnlyList<string> Prerelease);

/// <summary>One test of a range: <c>&gt;=1.2.0</c>. With a prerelease tag it compares by semver precedence, else the release only.</summary>
public sealed record CliPluginVersionBound(string Op, CliPluginVersion Version);

/// <summary>A parsed range: every bound must hold (<see cref="Any"/>: every version).</summary>
public sealed record CliPluginVersionRange(bool Any, IReadOnlyList<CliPluginVersionBound> Bounds, IReadOnlyList<CliPluginVersionRange>? Or = null);

/// <summary>The four fields as a package or an entry declares them; null: not declared (an earlier source's value stays).</summary>
public sealed class CliPluginDependencyDeclaration
{
    /// <summary>Plugin id -&gt; range, <c>before:&lt;range&gt;</c> for the before form.</summary>
    public IReadOnlyDictionary<string, string>? Requires { get; init; }

    public IReadOnlyDictionary<string, string>? Optional { get; init; }

    public IReadOnlyList<string>? RequiresCapability { get; init; }

    public IReadOnlyList<string>? Provides { get; init; }
}

/// <summary>The four fields normalized: <c>Requires</c> values are strings (<c>before:&lt;range&gt;</c> for the before form).</summary>
public sealed class CliPluginDependencies
{
    public Dictionary<string, string> Requires { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Optional { get; init; } = new(StringComparer.Ordinal);
    public List<string> RequiresCapability { get; init; } = [];
    public List<string> Provides { get; init; } = [];

    /// <summary>As a declaration (every field present).</summary>
    public CliPluginDependencyDeclaration ToDeclaration() => new()
    {
        Requires = Requires, Optional = Optional, RequiresCapability = RequiresCapability, Provides = Provides,
    };
}

/// <summary>One declared dependency, parsed.</summary>
public sealed record CliPluginDependencyEntry(string Kind, string Id, string Range, string? Order, string? Invalid);

/// <summary>The kinds of a dependency.</summary>
public static class CliPluginDependencyKinds
{
    public const string Requires = "requires";
    public const string Optional = "optional";
    public const string Capability = "capability";
}

/// <summary>How a dependency of a plugin is doing.</summary>
public static class CliPluginDependencyStatuses
{
    public const string Ok = "ok";
    public const string Missing = "missing";
    public const string Incompatible = "incompatible";
    public const string NotLoaded = "not-loaded";
    public const string Cycle = "cycle";
    public const string Invalid = "invalid";
}

/// <summary>A dependency of a plugin and how it is doing (<c>CliServerPluginState.Dependencies</c>, <c>CliInstalledPlugin.Dependencies</c>).</summary>
public sealed class CliPluginDependencyState
{
    /// <summary><c>requires</c>, <c>optional</c> or <c>capability</c>.</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    /// <summary>The plugin id or the capability.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Without the <c>before:</c> prefix (absent for a capability).</summary>
    [JsonPropertyName("range")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Range { get; init; }

    /// <summary><c>before</c> for the before form.</summary>
    [JsonPropertyName("order")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Order { get; init; }

    /// <summary><see cref="CliPluginDependencyStatuses"/>.</summary>
    [JsonPropertyName("status")] public required string Status { get; init; }

    /// <summary>The version found.</summary>
    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    /// <summary>A capability: the ids of the plugins that provide it.</summary>
    [JsonPropertyName("providedBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ProvidedBy { get; init; }

    /// <summary>One line for people.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>A copy with another status and message.</summary>
    public CliPluginDependencyState With(string status, string? message) => new()
    {
        Kind = Kind, Id = Id, Range = Range, Order = Order, Status = status, Version = Version, ProvidedBy = ProvidedBy?.ToList(), Message = message,
    };

    /// <summary>A copy.</summary>
    public CliPluginDependencyState Clone() => With(Status, Message);
}

/// <summary>A plugin about to load, for <see cref="CliPluginDependencyResolver.Resolve"/>.</summary>
public sealed class CliPluginGraphNode
{
    public required string Id { get; init; }

    /// <summary>Null when unknown (satisfies only <c>*</c>).</summary>
    public string? Version { get; init; }

    /// <summary>Its own load order (default 50).</summary>
    public int? Order { get; init; }

    /// <summary><c>code</c> (default) loads before <c>marketplace</c> on a tie.</summary>
    public string? Source { get; init; }

    /// <summary>Its declarations (null: none).</summary>
    public CliPluginDependencyDeclaration? Dependencies { get; init; }
}

/// <summary>A package the host installed without an entry: a loaded plugin that provides only its id.</summary>
public sealed record CliPluginGraphHost(string Id, string? Version = null);

/// <summary>What <see cref="CliPluginDependencyResolver.Resolve"/> found for one plugin (by its index in the input).</summary>
public sealed class CliPluginResolved
{
    public required string Id { get; init; }

    /// <summary>The minimum of its own order and the effective order of what must load after it.</summary>
    public int EffectiveOrder { get; init; }

    /// <summary>Not attempted: a hard dependency is not <c>ok</c> (<c>needs-dependencies</c>).</summary>
    public bool Blocked { get; init; }

    /// <summary>Every declared dependency with its static status.</summary>
    public required IReadOnlyList<CliPluginDependencyState> Dependencies { get; init; }

    /// <summary>Ids of the plugins that hard-require it (by id or through a capability it provides).</summary>
    public required IReadOnlyList<string> Dependents { get; init; }
}

/// <summary>The load order and the static status of every dependency.</summary>
public sealed class CliPluginResolution
{
    /// <summary>Ids in load order (only the plugins attempted).</summary>
    public required IReadOnlyList<string> Order { get; init; }

    /// <summary>The same, as indexes into the input (ids may repeat).</summary>
    public required IReadOnlyList<int> Indexes { get; init; }

    /// <summary>Per input index.</summary>
    public required IReadOnlyList<CliPluginResolved> Plugins { get; init; }

    /// <summary>Id -&gt; effective order.</summary>
    public required IReadOnlyDictionary<string, int> EffectiveOrder { get; init; }

    /// <summary>Id -&gt; its hard dependencies that are not <c>ok</c> (the plugins not attempted).</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<CliPluginDependencyState>> Blocked { get; init; }
}

/// <summary>Versions, ranges, declarations and the load order of plugins with dependencies (pure; the Node server's module as is).</summary>
public static partial class CliPluginDependencyResolver
{
    /// <summary>The default load order.</summary>
    public const int DefaultOrder = 50;

    /// <summary>The value kept for a declaration that cannot be read (it resolves as <c>invalid</c>).</summary>
    public const string InvalidValue = "invalid";

    /// <summary>The prefix of the before form: <c>before:*</c>.</summary>
    public const string BeforePrefix = "before:";

    // ------------------------------------------------------------------------ versions

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}\z")]
    private static partial Regex PluginIdPattern();

    /// <summary>True for a plugin id or capability name (<c>users</c>, <c>data-explorer-postgres</c>, <c>messaging.email</c>).</summary>
    public static bool IsValidPluginId(string? value) => value != null && PluginIdPattern().IsMatch(value);

    [GeneratedRegex(@"^[vV][0-9]")]
    private static partial Regex LeadingV();

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)*)(a|b|rc)([0-9]+)\z")]
    private static partial Regex PythonVersion();

    [GeneratedRegex(@"^([0-9]+)\.([0-9]+)\.([0-9]+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^(>=|<=|>|<|=|\^|~)?([0-9]+)(?:\.([0-9]+)(?:\.([0-9]+))?)?(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z")]
    private static partial Regex ComparatorPattern();

    [GeneratedRegex(@"^[0-9]+\z")]
    private static partial Regex Numeric();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>
    /// A version as every platform writes it, in npm's form: Python's <c>1.0.0b35</c> -&gt; <c>1.0.0-beta.35</c> (<c>a</c>
    /// alpha, <c>b</c> beta, <c>rc</c> rc), a leading <c>v</c> dropped, build metadata (<c>+…</c>) dropped. Anything
    /// else is returned trimmed.
    /// </summary>
    public static string NormalizeVersion(string? version)
    {
        var v = (version ?? string.Empty).Trim();
        if (LeadingV().IsMatch(v)) v = v[1..];
        var plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        var python = PythonVersion().Match(v);
        if (python.Success)
        {
            var word = python.Groups[2].Value switch { "a" => "alpha", "b" => "beta", _ => "rc" };
            v = $"{python.Groups[1].Value}-{word}.{python.Groups[3].Value}";
        }
        return v;
    }

    /// <summary>The parts of a version (normalized first); null when it is not <c>N.N.N[-prerelease]</c>.</summary>
    public static CliPluginVersion? ParseVersion(string? version)
    {
        if (version == null) return null;
        var m = VersionPattern().Match(NormalizeVersion(version));
        if (!m.Success) return null;
        if (!long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch)) return null;
        return new CliPluginVersion(major, minor, patch, m.Groups[4].Success ? m.Groups[4].Value.Split('.') : []);
    }

    private static int CompareRelease(CliPluginVersion a, CliPluginVersion b)
    {
        if (a.Major != b.Major) return a.Major < b.Major ? -1 : 1;
        if (a.Minor != b.Minor) return a.Minor < b.Minor ? -1 : 1;
        if (a.Patch != b.Patch) return a.Patch < b.Patch ? -1 : 1;
        return 0;
    }

    private static int ComparePrerelease(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        // A release is higher than its prereleases
        if (a.Count == 0 || b.Count == 0) return a.Count == b.Count ? 0 : a.Count == 0 ? 1 : -1;
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            if (i >= a.Count) return -1;
            if (i >= b.Count) return 1;
            var x = a[i];
            var y = b[i];
            if (x == y) continue;
            var xn = Numeric().IsMatch(x);
            var yn = Numeric().IsMatch(y);
            if (xn && yn) return double.Parse(x, CultureInfo.InvariantCulture) < double.Parse(y, CultureInfo.InvariantCulture) ? -1 : 1;
            if (xn != yn) return xn ? -1 : 1;
            return string.CompareOrdinal(x, y) < 0 ? -1 : 1;
        }
        return 0;
    }

    private static int CompareParsed(CliPluginVersion a, CliPluginVersion b)
    {
        var release = CompareRelease(a, b);
        return release != 0 ? release : ComparePrerelease(a.Prerelease, b.Prerelease);
    }

    /// <summary>Semver precedence of two versions (-1, 0, 1); an unparsable version is lower than any other.</summary>
    public static int CompareVersions(string? a, string? b)
    {
        var x = ParseVersion(a);
        var y = ParseVersion(b);
        if (x == null || y == null) return x != null ? 1 : y != null ? -1 : 0;
        return CompareParsed(x, y);
    }

    // ------------------------------------------------------------------------ ranges

    /// <summary>
    /// A range: <c>*</c> or empty (anything), else comparators separated by spaces (all must hold): <c>&gt;=1.2</c>,
    /// <c>&lt;2</c>, <c>^1.2</c>, <c>~1.2</c>, <c>1.2.3</c> (exact), <c>1.2</c> (a prefix: <c>&gt;=1.2.0 &lt;1.3.0</c>).
    /// Alternatives are separated by <c>||</c> (any one may hold: <c>^1.0.0-beta.30 || ^3.0.0</c>; an empty alternative is
    /// not a range). Null when it cannot be read (<c>&gt;=1.x</c>, <c>&gt;=1.0 ||</c>).
    /// </summary>
    public static CliPluginVersionRange? ParseRange(string? range)
    {
        if (range == null) return null;
        if (!range.Contains("||", StringComparison.Ordinal)) return ParseAlternative(range);
        var parts = new List<CliPluginVersionRange>();
        foreach (var part in range.Split("||"))
        {
            if (part.Trim().Length == 0) return null;
            var parsed = ParseAlternative(part);
            if (parsed == null) return null;
            parts.Add(parsed);
        }
        return new CliPluginVersionRange(parts.Any(p => p.Any), parts[0].Bounds, parts.Skip(1).ToList());
    }

    private static CliPluginVersionRange? ParseAlternative(string range)
    {
        var text = range.Trim();
        if (text.Length == 0 || text == "*") return new CliPluginVersionRange(true, []);
        var bounds = new List<CliPluginVersionBound>();
        foreach (var token in Spaces().Split(text))
        {
            var m = ComparatorPattern().Match(token);
            if (!m.Success) return null;
            var op = m.Groups[1].Success ? m.Groups[1].Value : string.Empty;
            var parts = m.Groups[4].Success ? 3 : m.Groups[3].Success ? 2 : 1;
            if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return null;
            long minor = 0, patch = 0;
            if (m.Groups[3].Success && !long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return null;
            if (m.Groups[4].Success && !long.TryParse(m.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out patch)) return null;
            IReadOnlyList<string> prerelease = m.Groups[5].Success ? m.Groups[5].Value.Split('.') : [];
            var low = new CliPluginVersion(major, minor, patch, prerelease);
            static CliPluginVersionBound Upper(long a, long b, long c) => new("<", new CliPluginVersion(a, b, c, []));
            if (op == "^")
            {
                bounds.Add(new CliPluginVersionBound(">=", low));
                if (major > 0 || parts == 1) bounds.Add(Upper(major + 1, 0, 0));
                else if (minor > 0 || parts == 2) bounds.Add(Upper(0, minor + 1, 0));
                else bounds.Add(Upper(0, 0, patch + 1));
            }
            else if (op == "~")
            {
                bounds.Add(new CliPluginVersionBound(">=", low));
                bounds.Add(parts == 1 ? Upper(major + 1, 0, 0) : Upper(major, minor + 1, 0));
            }
            else if (op.Length == 0 && parts < 3 && prerelease.Count == 0)
            {
                // A partial without an operator is a prefix
                bounds.Add(new CliPluginVersionBound(">=", low));
                bounds.Add(parts == 1 ? Upper(major + 1, 0, 0) : Upper(major, minor + 1, 0));
            }
            else
            {
                bounds.Add(new CliPluginVersionBound(op.Length == 0 ? "=" : op, low));
            }
        }
        return new CliPluginVersionRange(false, bounds);
    }

    /// <summary>True when the range can be read (<see cref="ParseRange"/>).</summary>
    public static bool IsValidRange(string? range) => ParseRange(range) != null;

    private static bool Holds(CliPluginVersionBound bound, CliPluginVersion version)
    {
        // Without a prerelease tag a bound compares the release only: 1.0.0-beta.35 satisfies >=1.0
        var c = bound.Version.Prerelease.Count > 0 ? CompareParsed(version, bound.Version) : CompareRelease(version, bound.Version);
        return bound.Op switch
        {
            ">=" => c >= 0,
            ">" => c > 0,
            "<=" => c <= 0,
            "<" => c < 0,
            _ => c == 0,
        };
    }

    /// <summary>
    /// True when <paramref name="version"/> is in <paramref name="range"/> (both normalized: <c>1.0.0b35</c> satisfies
    /// <c>&gt;=1.0</c>). An unparsable version satisfies only <c>*</c> (and an empty range); a range that cannot be read
    /// accepts nothing.
    /// </summary>
    public static bool Satisfies(string? version, string? range) => Satisfies(version, ParseRange(range));

    /// <summary>True when <paramref name="version"/> is in the parsed <paramref name="range"/>.</summary>
    public static bool Satisfies(string? version, CliPluginVersionRange? range)
    {
        if (range == null) return false;
        if (range.Any) return true;
        var v = ParseVersion(version);
        if (v == null) return false;
        return range.Bounds.All(b => Holds(b, v)) || (range.Or ?? []).Any(alternative => Satisfies(version, alternative));
    }

    // ------------------------------------------------------------------------ declarations

    private static string RequirementText(JsonNode? value)
    {
        if (value is JsonValue s && s.GetValueKind() == JsonValueKind.String) return s.GetValue<string>().Trim();
        if (value is JsonObject o)
        {
            var range = o["range"];
            var order = o["order"];
            var hasRange = o.ContainsKey("range");
            var hasOrder = o.ContainsKey("order");
            string? rangeText = range is JsonValue rv && rv.GetValueKind() == JsonValueKind.String ? rv.GetValue<string>() : null;
            string? orderText = order is JsonValue ov && ov.GetValueKind() == JsonValueKind.String ? ov.GetValue<string>() : null;
            if (hasRange && rangeText == null) return InvalidValue;
            if (hasOrder && orderText is not ("before" or "after")) return InvalidValue;
            var r = rangeText != null ? (rangeText.Trim() is { Length: > 0 } t ? t : "*") : "*";
            return orderText == "before" ? BeforePrefix + r : r;
        }
        return InvalidValue;
    }

    private static Dictionary<string, string>? RecordOf(JsonObject source, string key, Func<JsonNode?, string> text)
    {
        if (!source.TryGetPropertyValue(key, out var value)) return null;
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        if (value is not JsonObject map) return output;
        foreach (var (k, v) in map) output[k] = text(v);
        return output;
    }

    private static List<string>? ListOf(JsonObject source, string key)
    {
        if (!source.TryGetPropertyValue(key, out var value)) return null;
        if (value is not JsonArray list) return [];
        return list.Select(v => v is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>().Trim() : InvalidValue).ToList();
    }

    /// <summary>
    /// The declaration in a JSON object (a record of <c>installed.json</c>, a marketplace version, an entry's JSON form):
    /// the <c>requires</c> object form becomes <c>before:&lt;range&gt;</c>; values that cannot be read are kept as
    /// <c>invalid</c>. A field present with the wrong type is an empty one. Null for anything but an object.
    /// </summary>
    public static CliPluginDependencyDeclaration? DeclarationOf(JsonNode? source)
    {
        if (source is not JsonObject o) return null;
        return new CliPluginDependencyDeclaration
        {
            Requires = RecordOf(o, "requires", RequirementText),
            Optional = RecordOf(o, "optional", v => v is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>().Trim() : InvalidValue),
            RequiresCapability = ListOf(o, "requiresCapability"),
            Provides = ListOf(o, "provides"),
        };
    }

    /// <summary>
    /// The four fields normalized (never throws). Several sources merge field by field, a later one winning (the
    /// record's fields, then the entry's). Values that cannot be read are kept as <c>invalid</c> so they show as an
    /// <c>invalid</c> dependency; <c>Provides</c> keeps valid names only.
    /// </summary>
    public static CliPluginDependencies Normalize(params CliPluginDependencyDeclaration?[] sources)
    {
        IReadOnlyDictionary<string, string>? requires = null, optional = null;
        IReadOnlyList<string>? capabilities = null, provides = null;
        foreach (var s in sources)
        {
            if (s == null) continue;
            if (s.Requires != null) requires = s.Requires;
            if (s.Optional != null) optional = s.Optional;
            if (s.RequiresCapability != null) capabilities = s.RequiresCapability;
            if (s.Provides != null) provides = s.Provides;
        }
        static Dictionary<string, string> Map(IReadOnlyDictionary<string, string>? map)
        {
            var output = new Dictionary<string, string>(StringComparer.Ordinal);
            if (map != null) foreach (var (k, v) in map) output[k] = v?.Trim() ?? InvalidValue;
            return output;
        }
        static List<string> List(IReadOnlyList<string>? list) =>
            list == null ? [] : list.Select(v => v?.Trim() ?? InvalidValue).Distinct(StringComparer.Ordinal).ToList();
        return new CliPluginDependencies
        {
            Requires = Map(requires),
            Optional = Map(optional),
            RequiresCapability = List(capabilities),
            Provides = List(provides).Where(IsValidPluginId).ToList(),
        };
    }

    /// <summary>True when a plugin declares anything.</summary>
    public static bool HasDependencies(CliPluginDependencies? d) =>
        d != null && (d.Requires.Count > 0 || d.Optional.Count > 0 || d.RequiresCapability.Count > 0 || d.Provides.Count > 0);

    /// <summary>The dependencies of a plugin, in declaration order: requires, then capabilities, then optional.</summary>
    public static List<CliPluginDependencyEntry> Entries(string selfId, CliPluginDependencies d)
    {
        var output = new List<CliPluginDependencyEntry>();
        void Plugin(string kind, string id, string value)
        {
            var before = kind == CliPluginDependencyKinds.Requires && value.StartsWith(BeforePrefix, StringComparison.Ordinal);
            var range = (before ? value[BeforePrefix.Length..] : value).Trim() is { Length: > 0 } r ? r : "*";
            string? invalid = null;
            if (!IsValidPluginId(id)) invalid = $"invalid plugin id: {id}";
            else if (id == selfId) invalid = "a plugin cannot require itself";
            else if (value == InvalidValue || !IsValidRange(range)) invalid = $"invalid range: {value}";
            output.Add(new CliPluginDependencyEntry(kind, id, range, before ? "before" : null, invalid));
        }
        foreach (var (id, value) in d.Requires) Plugin(CliPluginDependencyKinds.Requires, id, value);
        foreach (var cap in d.RequiresCapability)
            output.Add(new CliPluginDependencyEntry(CliPluginDependencyKinds.Capability, cap, "*", null, IsValidPluginId(cap) ? null : $"invalid capability: {cap}"));
        foreach (var (id, value) in d.Optional) Plugin(CliPluginDependencyKinds.Optional, id, value);
        return output;
    }

    /// <summary>
    /// The id a host package counts as (a package the host installed without an entry: <c>AddModule</c>, an extension
    /// method): the name without its scope and the <c>cli-server-plugin-</c> / <c>qodalis-cli-server-plugin-</c> /
    /// <c>Qodalis.Cli.Plugin.</c> prefix, lower-cased, dots to dashes (<c>Qodalis.Cli.Plugin.Users.EfCore</c> -&gt;
    /// <c>users-efcore</c>).
    /// </summary>
    public static string PluginIdOfPackage(string package)
    {
        var name = package.Contains('/') ? package[(package.LastIndexOf('/') + 1)..] : package;
        foreach (var prefix in new[] { "qodalis-cli-server-plugin-", "cli-server-plugin-", "qodalis.cli.plugin." })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length)
            {
                name = name[prefix.Length..];
                break;
            }
        }
        return name.ToLowerInvariant().Replace('.', '-');
    }

    // ------------------------------------------------------------------------ resolution

    /// <summary><c>contacts &gt;=1.2</c> (no range for <c>*</c>).</summary>
    private static string Named(string id, string? range) => !string.IsNullOrEmpty(range) && range != "*" ? $"{id} {range}" : id;

    /// <summary>The one line for people of a dependency that is not ok.</summary>
    public static string Message(CliPluginDependencyState d)
    {
        var what = d.Kind == CliPluginDependencyKinds.Capability ? $"a plugin that provides {d.Id}" : Named(d.Id, d.Range);
        return d.Status switch
        {
            CliPluginDependencyStatuses.Missing => d.Kind == CliPluginDependencyKinds.Capability ? $"needs {what}: none is installed" : $"needs {what}: not installed",
            CliPluginDependencyStatuses.Incompatible => $"needs {what}: {d.Version ?? "an unknown version"} is installed",
            CliPluginDependencyStatuses.Cycle => $"needs {what}, which needs it too (a cycle)",
            CliPluginDependencyStatuses.NotLoaded => $"needs {what}: it did not load",
            CliPluginDependencyStatuses.Invalid => $"invalid dependency: {d.Id}",
            _ => $"{what}: ok",
        };
    }

    /// <summary>The dependencies that block a plugin: its hard ones (requires, capabilities) that are not <c>ok</c>; never an optional one.</summary>
    public static List<CliPluginDependencyState> Blocking(IEnumerable<CliPluginDependencyState> dependencies) =>
        dependencies.Where(d => d.Kind != CliPluginDependencyKinds.Optional && d.Status != CliPluginDependencyStatuses.Ok).ToList();

    /// <summary>
    /// <c>contacts (missing), messaging &gt;=1.2 (found 1.1.0)</c>: the problems that block a plugin in one line (logs,
    /// the command); optional dependencies are never listed.
    /// </summary>
    public static string Problems(IEnumerable<CliPluginDependencyState> dependencies) => string.Join(", ", Blocking(dependencies)
        .Select(d => $"{Named(d.Id, d.Range)} ({(d.Status == CliPluginDependencyStatuses.Incompatible ? $"found {d.Version ?? "unknown"}" : d.Status)})"));

    private static CliPluginDependencyState State(CliPluginDependencyEntry entry, string status, string? version = null, IReadOnlyList<string>? providedBy = null)
    {
        var d = new CliPluginDependencyState
        {
            Kind = entry.Kind,
            Id = entry.Id,
            Range = entry.Kind != CliPluginDependencyKinds.Capability ? entry.Range : null,
            Order = entry.Order,
            Status = status,
            Version = version,
            ProvidedBy = providedBy,
        };
        if (status == CliPluginDependencyStatuses.Ok) return d;
        return d.With(status, status == CliPluginDependencyStatuses.Invalid && entry.Invalid != null ? entry.Invalid : Message(d));
    }

    private sealed record HardEdge(int From, int To, int Dep);

    /// <summary>
    /// The load order of plugins with their dependencies (section 3 of the design):
    /// 1. index the plugins and the host's packages (id -&gt; plugin, capability -&gt; providers);
    /// 2. check every dependency statically: <c>missing</c>, <c>incompatible</c>, <c>invalid</c> (a hard one blocks the plugin);
    /// 3. cycles over the hard edges: every member is blocked with <c>cycle</c>; an optional edge that would close one is ignored;
    /// 4. effective order: the minimum of a plugin's own order and the effective order of what must load after it;
    /// 5. a stable topological sort: by effective order, code before marketplace, then input order, repeatedly taking
    ///    the first plugin whose predecessors are placed. Without declarations this is exactly the order by order.
    /// A plugin that requires a blocked one is not blocked here: it becomes <c>not-loaded</c> at load time (<see cref="AtLoad"/>).
    /// </summary>
    public static CliPluginResolution Resolve(IReadOnlyList<CliPluginGraphNode> plugins, IReadOnlyList<CliPluginGraphHost>? host = null)
    {
        host ??= [];
        var n = plugins.Count;
        var ids = plugins.Select(p => p.Id).ToList();
        var orders = plugins.Select(p => p.Order ?? DefaultOrder).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++) index.TryAdd(ids[i], i);
        var hostById = new Dictionary<string, CliPluginGraphHost>(StringComparer.Ordinal);
        var hostOrder = new List<string>();
        foreach (var h in host)
        {
            if (index.ContainsKey(h.Id) || hostById.ContainsKey(h.Id)) continue;
            hostById[h.Id] = h;
            hostOrder.Add(h.Id);
        }
        var declared = plugins.Select(p => Normalize(p.Dependencies)).ToList();
        // capability -> provider ids (plugins in input order, then host packages)
        var providers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Provide(string cap, string id)
        {
            if (!providers.TryGetValue(cap, out var list)) providers[cap] = list = [];
            if (!list.Contains(id)) list.Add(id);
        }
        for (var i = 0; i < n; i++)
        {
            Provide(plugins[i].Id, plugins[i].Id);
            foreach (var cap in declared[i].Provides) Provide(cap, plugins[i].Id);
        }
        foreach (var id in hostOrder) Provide(id, id);

        // 2. Static check; the hard edges (from -> to: from loads first) between plugins (the host's are loaded already)
        var deps = new List<List<CliPluginDependencyState>>();
        var hard = plugins.Select(_ => new List<HardEdge>()).ToList();
        var optionalEdges = new List<(int From, int To)>();
        for (var i = 0; i < n; i++)
        {
            var list = new List<CliPluginDependencyState>();
            var entries = Entries(plugins[i].Id, declared[i]);
            for (var k = 0; k < entries.Count; k++)
            {
                var e = entries[k];
                if (e.Invalid != null)
                {
                    list.Add(State(e, CliPluginDependencyStatuses.Invalid));
                    continue;
                }
                if (e.Kind == CliPluginDependencyKinds.Capability)
                {
                    var by = (providers.GetValueOrDefault(e.Id) ?? []).Where(id => id != ids[i]).ToList();
                    if (by.Count == 0)
                    {
                        list.Add(State(e, CliPluginDependencyStatuses.Missing));
                        continue;
                    }
                    list.Add(State(e, CliPluginDependencyStatuses.Ok, providedBy: by));
                    foreach (var id in by)
                        if (index.TryGetValue(id, out var p)) hard[i].Add(new HardEdge(p, i, k));
                    continue;
                }
                var inPlugins = index.TryGetValue(e.Id, out var j);
                if (!inPlugins && !hostById.ContainsKey(e.Id))
                {
                    list.Add(State(e, CliPluginDependencyStatuses.Missing));
                    continue;
                }
                var found = inPlugins ? plugins[j].Version : hostById[e.Id].Version;
                var version = found != null ? NormalizeVersion(found) : null;
                if (!Satisfies(found, e.Range))
                {
                    list.Add(State(e, CliPluginDependencyStatuses.Incompatible, version));
                    continue;
                }
                list.Add(State(e, CliPluginDependencyStatuses.Ok, version));
                if (!inPlugins) continue;
                if (e.Kind == CliPluginDependencyKinds.Optional) optionalEdges.Add((j, i));
                else if (e.Order == "before") hard[i].Add(new HardEdge(i, j, k));
                else hard[i].Add(new HardEdge(j, i, k));
            }
            deps.Add(list);
        }

        // 3. Cycles (strongly connected components of the hard edges)
        var succ = plugins.Select(_ => new List<int>()).ToList();
        foreach (var list in hard)
            foreach (var e in list)
                if (!succ[e.From].Contains(e.To)) succ[e.From].Add(e.To);
        var component = StronglyConnected(n, succ);
        for (var i = 0; i < n; i++)
        {
            foreach (var e in hard[i])
            {
                var other = e.From == i ? e.To : e.From;
                if (other != i && component[other] == component[i])
                {
                    var d = deps[i][e.Dep];
                    if (d.Status == CliPluginDependencyStatuses.Ok)
                        deps[i][e.Dep] = d.With(CliPluginDependencyStatuses.Cycle, Message(d.With(CliPluginDependencyStatuses.Cycle, null)));
                }
            }
        }
        var blocked = deps.Select(list => list.Any(d => d.Kind != CliPluginDependencyKinds.Optional && d.Status != CliPluginDependencyStatuses.Ok)).ToList();

        // The ordering graph of the plugins attempted: hard edges, then the optional edges that close no cycle
        var after = plugins.Select(_ => new List<int>()).ToList();
        var before = plugins.Select(_ => new List<int>()).ToList();
        void Link(int from, int to)
        {
            if (after[from].Contains(to)) return;
            after[from].Add(to);
            before[to].Add(from);
        }
        foreach (var list in hard)
            foreach (var e in list)
                if (!blocked[e.From] && !blocked[e.To]) Link(e.From, e.To);
        foreach (var (from, to) in optionalEdges)
            if (!blocked[from] && !blocked[to] && !Reaches(after, to, from)) Link(from, to);

        // 4. Effective order
        var effective = orders.ToArray();
        var done = new bool[n];
        int Visit(int i)
        {
            if (done[i]) return effective[i];
            done[i] = true;
            foreach (var j in after[i]) effective[i] = Math.Min(effective[i], Visit(j));
            return effective[i];
        }
        for (var i = 0; i < n; i++) Visit(i);

        // 5. Stable topological sort
        int Rank(int i) => plugins[i].Source == "marketplace" ? 1 : 0;
        var queue = Enumerable.Range(0, n).Where(i => !blocked[i])
            .OrderBy(i => effective[i]).ThenBy(Rank).ThenBy(i => i).ToList();
        var placed = new bool[n];
        var indexes = new List<int>();
        while (queue.Count > 0)
        {
            var k = queue.FindIndex(i => before[i].All(j => placed[j]));
            // Cannot happen (cycles are blocked); kept total: the first one
            if (k < 0) k = 0;
            var picked = queue[k];
            queue.RemoveAt(k);
            placed[picked] = true;
            indexes.Add(picked);
        }

        // Dependents: who hard-requires a plugin (by id, or a capability it provides)
        var dependents = plugins.Select(_ => new List<string>()).ToList();
        for (var i = 0; i < n; i++)
        {
            foreach (var d in deps[i])
            {
                if (d.Kind == CliPluginDependencyKinds.Optional) continue;
                var targets = d.Kind == CliPluginDependencyKinds.Capability ? d.ProvidedBy ?? [] : [d.Id];
                foreach (var id in targets)
                    if (index.TryGetValue(id, out var j) && j != i && !dependents[j].Contains(ids[i])) dependents[j].Add(ids[i]);
            }
        }

        var resolved = Enumerable.Range(0, n).Select(i => new CliPluginResolved
        {
            Id = ids[i], EffectiveOrder = effective[i], Blocked = blocked[i], Dependencies = deps[i], Dependents = dependents[i],
        }).ToList();
        var effectiveOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var blockedById = new Dictionary<string, IReadOnlyList<CliPluginDependencyState>>(StringComparer.Ordinal);
        foreach (var r in resolved)
        {
            effectiveOrder.TryAdd(r.Id, r.EffectiveOrder);
            if (r.Blocked && !blockedById.ContainsKey(r.Id))
                blockedById[r.Id] = r.Dependencies.Where(d => d.Kind != CliPluginDependencyKinds.Optional && d.Status != CliPluginDependencyStatuses.Ok).ToList();
        }
        return new CliPluginResolution
        {
            Order = indexes.Select(i => ids[i]).ToList(), Indexes = indexes, Plugins = resolved, EffectiveOrder = effectiveOrder, Blocked = blockedById,
        };
    }

    /// <summary>True when <paramref name="to"/> is reachable from <paramref name="from"/>.</summary>
    private static bool Reaches(List<List<int>> edges, int from, int to)
    {
        var seen = new HashSet<int> { from };
        var stack = new Stack<int>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            if (i == to) return true;
            foreach (var j in edges[i])
                if (seen.Add(j)) stack.Push(j);
        }
        return false;
    }

    /// <summary>Tarjan's strongly connected components (iterative): the component id of each node.</summary>
    private static int[] StronglyConnected(int n, List<List<int>> succ)
    {
        var indexOf = Enumerable.Repeat(-1, n).ToArray();
        var low = new int[n];
        var onStack = new bool[n];
        var component = Enumerable.Repeat(-1, n).ToArray();
        var stack = new Stack<int>();
        var counter = 0;
        var components = 0;
        for (var root = 0; root < n; root++)
        {
            if (indexOf[root] >= 0) continue;
            var work = new List<(int Node, int Next)> { (root, 0) };
            indexOf[root] = low[root] = counter++;
            stack.Push(root);
            onStack[root] = true;
            while (work.Count > 0)
            {
                var (node, next) = work[^1];
                if (next < succ[node].Count)
                {
                    work[^1] = (node, next + 1);
                    var w = succ[node][next];
                    if (indexOf[w] < 0)
                    {
                        indexOf[w] = low[w] = counter++;
                        stack.Push(w);
                        onStack[w] = true;
                        work.Add((w, 0));
                    }
                    else if (onStack[w]) low[node] = Math.Min(low[node], indexOf[w]);
                    continue;
                }
                if (low[node] == indexOf[node])
                {
                    int w;
                    do
                    {
                        w = stack.Pop();
                        onStack[w] = false;
                        component[w] = components;
                    } while (w != node);
                    components++;
                }
                work.RemoveAt(work.Count - 1);
                if (work.Count > 0)
                {
                    var parent = work[^1].Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }
            }
        }
        return component;
    }

    /// <summary>
    /// The dependencies of a plugin about to load (step 6): a hard dependency <c>ok</c> statically must be loaded by now
    /// (a host package always is); one that is not (failed, needs configuration or dependencies, skipped) becomes
    /// <c>not-loaded</c>. A <c>before</c> dependency loads after the plugin and a capability needs one loaded provider.
    /// <paramref name="isLoaded"/> tells whether a plugin of this start is loaded (false for one not attempted yet).
    /// </summary>
    public static List<CliPluginDependencyState> AtLoad(IEnumerable<CliPluginDependencyState> dependencies, Func<string, bool> isLoaded, Func<string, bool> isHost) =>
        dependencies.Select(d =>
        {
            if (d.Status != CliPluginDependencyStatuses.Ok || d.Kind == CliPluginDependencyKinds.Optional || d.Order == "before") return d;
            var targets = d.Kind == CliPluginDependencyKinds.Capability ? d.ProvidedBy ?? [] : [d.Id];
            if (targets.Any(id => isHost(id) || isLoaded(id))) return d;
            var notLoaded = d.With(CliPluginDependencyStatuses.NotLoaded, null);
            return notLoaded.With(CliPluginDependencyStatuses.NotLoaded, Message(notLoaded));
        }).ToList();
}

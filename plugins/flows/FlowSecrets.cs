using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Flows;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>Resolves a secret by name; a missing secret is null.</summary>
public delegate string? FlowSecretResolver(string name);

/// <summary>
/// Where a flow's <c>secrets.&lt;NAME&gt;</c> come from: the host (a function), the environment (<c>QCLI_FLOW_SECRET_&lt;NAME upper&gt;</c>) and the
/// <see cref="IFlowSecretService"/> another plugin provides. The first that has the name wins.
/// </summary>
public sealed class FlowSecretSources
{
    /// <summary>A function <c>name =&gt; value</c> (or null).</summary>
    public Func<string, string?>? Host { get; init; }

    /// <summary>The environment to read (default: the process environment).</summary>
    public IReadOnlyDictionary<string, string?>? Env { get; init; }

    /// <summary>The service of another plugin (the secrets plugin), when there is one.</summary>
    public Func<string, string?>? Service { get; init; }
}

public static class FlowSecrets
{
    /// <summary>Secret values of at least this many characters are masked.</summary>
    public const int MinMaskedLength = 4;

    public const string EnvironmentPrefix = "QCLI_FLOW_SECRET_";

    /// <summary>The first of host, environment and service that has the name; a missing secret is null.</summary>
    public static FlowSecretResolver CreateResolver(FlowSecretSources? sources = null)
    {
        sources ??= new FlowSecretSources();
        return name =>
        {
            var fromHost = sources.Host?.Invoke(name);
            if (fromHost != null) return fromHost;
            var variable = EnvironmentPrefix + name.ToUpperInvariant();
            string? env;
            if (sources.Env != null) env = sources.Env.TryGetValue(variable, out var value) ? value : null;
            else env = Environment.GetEnvironmentVariable(variable);
            if (env != null) return env;
            return sources.Service?.Invoke(name);
        };
    }

    private static readonly Regex DotName = new(@"\bsecrets\s*\.\s*([A-Za-z_$][A-Za-z0-9_$]*)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex IndexName = new(@"\bsecrets\s*\[\s*(?:'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)"")\s*\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// The secret names a node's config can read: <c>secrets.NAME</c> and <c>secrets['NAME']</c> / <c>secrets["NAME"]</c> found in any string of the config
    /// (templates and expression fields alike). The expressions read the <c>secrets</c> root from a JSON object, so the engine fills it with exactly these
    /// names, resolved when the node renders; a secret whose name is computed (<c>secrets[vars.which]</c>) is not found and reads as null.
    /// </summary>
    public static IReadOnlyList<string> NamesIn(JsonNode? config)
    {
        var names = new List<string>();
        void Visit(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (_, v) in o) Visit(v);
                    break;
                case JsonArray a:
                    foreach (var v in a) Visit(v);
                    break;
                case JsonValue v when v.TryGetValue(out string? text) && text.Contains("secrets", StringComparison.Ordinal):
                    foreach (Match m in DotName.Matches(text)) Add(m.Groups[1].Value);
                    foreach (Match m in IndexName.Matches(text)) Add(Regex.Unescape(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
                    break;
            }
        }
        void Add(string name)
        {
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }
        Visit(config);
        return names;
    }
}

/// <summary>Replaces every secret value read during a run with <c>***</c> (rows, run errors, logs, the saved state).</summary>
public sealed class SecretMasker
{
    private readonly HashSet<string> _values = new(StringComparer.Ordinal);
    private string[] _ordered = [];

    public void Add(string value)
    {
        if (value.Length < FlowSecrets.MinMaskedLength) return;
        lock (_values)
        {
            if (_values.Add(value)) _ordered = [.. _values.OrderByDescending(v => v.Length)];
        }
    }

    public int Size
    {
        get
        {
            lock (_values) return _values.Count;
        }
    }

    public string Text(string input)
    {
        string[] ordered;
        lock (_values) ordered = _ordered;
        if (ordered.Length == 0) return input;
        var output = input;
        // Longest first, so a secret that contains another is replaced whole
        foreach (var secret in ordered)
            if (output.Contains(secret, StringComparison.Ordinal)) output = output.Replace(secret, "***", StringComparison.Ordinal);
        return output;
    }

    /// <summary>A copy of <paramref name="input"/> with the secrets masked in every string (always a new tree).</summary>
    public JsonNode? Value(JsonNode? input)
    {
        switch (input)
        {
            case null:
                return null;
            case JsonObject o:
            {
                var copy = new JsonObject();
                foreach (var (key, v) in o) copy[key] = Value(v);
                return copy;
            }
            case JsonArray a:
                return new JsonArray([.. a.Select(Value)]);
            case JsonValue v when v.TryGetValue(out string? text):
                return JsonValue.Create(Text(text));
            default:
                return input.DeepClone();
        }
    }
}

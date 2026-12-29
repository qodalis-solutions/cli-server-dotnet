using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// Turns a configuration section into definition JSON. <c>IConfiguration</c> holds strings and numbers its arrays as keys, so each value is
/// converted by the definition's schema (numbers and booleans where the model has them, text elsewhere, arrays from numeric keys); members
/// the model leaves free (<c>source.options</c>, <c>source.model</c>, a parameter's <c>default</c>) are converted by value shape. A child whose
/// value is a JSON object text is used as is (the form of environment variables and secret stores).
/// </summary>
internal static class ReportsConfigurationConverter
{
    private abstract record Schema;
    private sealed record Text : Schema;
    private sealed record Whole : Schema;
    private sealed record Number : Schema;
    private sealed record Flag : Schema;
    private sealed record Free : Schema;
    private sealed record TextTree : Schema;
    private sealed record ListOf(Schema Item) : Schema;
    private sealed record Members(Dictionary<string, Schema> Names, Schema? Other = null) : Schema;

    private static readonly Schema T = new Text(), W = new Whole(), N = new Number(), B = new Flag(), F = new Free();

    private static Members Obj(params (string Name, Schema Schema)[] members) => new(members.ToDictionary(m => m.Name.ToLowerInvariant(), m => m.Schema), null) { };

    private static readonly Dictionary<string, string> CanonicalNames = [];

    private static Schema Define(params (string Name, Schema Schema)[] members)
    {
        foreach (var (name, _) in members) CanonicalNames[name.ToLowerInvariant()] = name;
        return Obj(members);
    }

    private static readonly Schema Definition;

    static ReportsConfigurationConverter()
    {
        var parameter = Define(("key", T), ("label", T), ("description", T), ("type", T), ("required", B), ("default", F), ("min", N), ("max", N), ("options", new TextTree()));
        var column = Define(("key", T), ("label", T), ("type", T), ("format", T), ("decimals", W), ("currency", T), ("currencyColumn", T), ("hidden", B));
        var source = Define(("provider", T), ("source", T), ("query", T), ("model", F), ("options", F));
        var dataset = Define(("id", T), ("source", source), ("params", new Members([], T)), ("columns", new ListOf(column)));
        var series = Define(("column", T), ("label", T), ("aggregate", T), ("kind", T), ("axis", T));
        var chart = Define(("kind", T), ("x", T), ("series", new ListOf(series)), ("splitBy", T), ("bucket", T), ("stacked", B), ("horizontal", B), ("percent", B),
            ("yFormat", T), ("y2Format", T), ("limit", W));
        var block = Define(("id", T), ("width", W), ("title", T), ("type", T), ("dataset", T), ("value", T), ("aggregate", T), ("label", T), ("format", T), ("compare", T),
            ("sparkline", Define(("x", T), ("bucket", T))), ("columns", new ListOf(T)), ("sort", Define(("column", T), ("desc", B))), ("totals", new ListOf(T)),
            ("pageSize", W), ("chart", chart), ("markdown", T));
        Definition = Define(("id", T), ("title", T), ("description", T), ("category", T), ("icon", T), ("requiredPermission", T), ("parameters", new ListOf(parameter)),
            ("datasets", new ListOf(dataset)), ("blocks", new ListOf(block)), ("origin", T), ("originSource", T), ("originDetail", T), ("version", W),
            ("createdAt", T), ("updatedAt", T), ("updatedBy", T));
    }

    /// <summary>The children of <paramref name="section"/>: numeric keys first (numerically), then the others (ordinal, ignoring case).</summary>
    private static List<IConfigurationSection> Ordered(IConfiguration node) =>
        [.. node.GetChildren().OrderBy(c => long.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? 0 : 1)
            .ThenBy(c => long.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ThenBy(c => c.Key, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Each child of the section as a definition (JSON), with the key it came from (its origin detail).</summary>
    public static List<(string Key, JsonObject Json)> Convert(IConfiguration section)
    {
        var list = new List<(string, JsonObject)>();
        foreach (var child in Ordered(section))
        {
            var key = child.Path;
            if (!child.GetChildren().Any())
            {
                var text = child.Value;
                if (string.IsNullOrWhiteSpace(text)) continue;
                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    throw new ReportDefinitionSourceException(key, "", "is not valid JSON");
                }
                list.Add((key, parsed as JsonObject ?? throw new ReportDefinitionSourceException(key, "", "the definition must be an object")));
                continue;
            }
            list.Add((key, (JsonObject)Convert(child, Definition, key)!));
        }
        return list;
    }

    private static ReportDefinitionSourceException Bad(string key, string message) => new(key, "", message);

    private static JsonNode? Convert(IConfigurationSection node, Schema schema, string key)
    {
        var children = Ordered(node);
        switch (schema)
        {
            case Text:
                if (children.Count > 0) throw Bad(key, "must be a text");
                return node.Value == null ? null : JsonValue.Create(node.Value);
            case Whole:
                if (children.Count > 0 || !long.TryParse(node.Value?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)) throw Bad(key, "must be a whole number");
                return JsonValue.Create(whole);
            case Number:
                if (children.Count > 0 || !double.TryParse(node.Value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) throw Bad(key, "must be a number");
                return NumberNode(number);
            case Flag:
                if (children.Count == 0 && node.Value?.Trim().ToLowerInvariant() is "true" or "false") return JsonValue.Create(node.Value.Trim().ToLowerInvariant() == "true");
                throw Bad(key, "must be true or false");
            case Free:
                return Shape(node, children);
            case TextTree:
                if (children.Count == 0) return node.Value == null ? null : JsonValue.Create(node.Value);
                return Tree(children, key, c => Convert(c, schema, $"{key}:{c.Key}"), keepCase: false);
            case ListOf list:
            {
                if (children.Count == 0 || !children.All(c => long.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                    throw Bad(key, "must be a list (keys 0, 1, ...)");
                return new JsonArray(children.Select(c => Convert(c, list.Item, $"{key}:{c.Key}")).ToArray());
            }
            case Members members:
            {
                if (children.Count == 0) throw Bad(key, "must be an object");
                var obj = new JsonObject();
                foreach (var c in children)
                {
                    var childKey = $"{key}:{c.Key}";
                    if (members.Names.TryGetValue(c.Key.ToLowerInvariant(), out var s)) obj[CanonicalNames[c.Key.ToLowerInvariant()]] = Convert(c, s, childKey);
                    else obj[c.Key] = Convert(c, members.Other ?? F, childKey);
                }
                return obj;
            }
        }
        throw new InvalidOperationException("unknown schema");
    }

    private static JsonNode? Tree(List<IConfigurationSection> children, string key, Func<IConfigurationSection, JsonNode?> convert, bool keepCase)
    {
        if (children.All(c => long.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return new JsonArray(children.Select(convert).ToArray());
        var obj = new JsonObject();
        foreach (var c in children) obj[keepCase ? c.Key : CamelOf(c.Key)] = convert(c);
        return obj;
    }

    private static readonly string[] TextTreeNames = ["value", "label", "dataset"];

    private static string CamelOf(string name) => TextTreeNames.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

    /// <summary>A free member by value shape: exactly <c>true</c>/<c>false</c>, a number whose canonical text is the value, else text; numeric keys make arrays, other keys objects.</summary>
    private static JsonNode? Shape(IConfigurationSection node, List<IConfigurationSection> children)
    {
        if (children.Count > 0) return Tree(children, node.Path, c => Shape(c, Ordered(c)), keepCase: true);
        var v = node.Value;
        if (v == null) return null;
        if (v == "true") return JsonValue.Create(true);
        if (v == "false") return JsonValue.Create(false);
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d.ToString("R", CultureInfo.InvariantCulture) == v) return NumberNode(d);
        return JsonValue.Create(v);
    }

    private static JsonNode NumberNode(double d) => d == Math.Floor(d) && Math.Abs(d) < 9e15 ? JsonValue.Create((long)d) : JsonValue.Create(d);
}

/// <summary>Definitions from a configuration section (appsettings, environment variables, a secret store); reloads when the configuration does.</summary>
internal sealed class ConfigurationDefinitionSource(string id, Func<IServiceProvider, IConfiguration> section, ReportDefinitionMode mode) : IReportDefinitionSource, IReportsSourceKind, IReportsAttachedSource
{
    private IConfiguration? _section;

    public string Id => id;
    public string? Title => "configuration";
    public ReportDefinitionMode Mode => mode;
    public string Kind => "configuration";

    public void Attach(ReportDefinitionLoadContext context) => _section ??= section(context.Services);

    public Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken)
    {
        Attach(context);
        var defs = new List<ReportDefinition>();
        foreach (var (key, json) in ReportsConfigurationConverter.Convert(_section!)) defs.Add(ReportsDefinitionContent.One(json, key));
        return Task.FromResult<IReadOnlyList<ReportDefinition>>(defs);
    }

    public IChangeToken? Watch() => _section?.GetReloadToken();
}

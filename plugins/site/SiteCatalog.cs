using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>One field of a block (or of a list row): the part of the engine's catalogue the validator reads.</summary>
public sealed class SiteField
{
    public string Name { get; init; } = "";
    public string Label { get; init; } = "";
    /// <summary>string, text, markdown, number, boolean, anchor, select, media, link, form, collection, datafield, menu, part or list.</summary>
    public string Type { get; init; } = "";
    public bool Required { get; init; }
    public int? MaxLength { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public IReadOnlyList<string>? Options { get; init; }
    public IReadOnlyList<SiteField>? ItemFields { get; init; }
    public int? MaxItems { get; init; }
    /// <summary>The field's default when it holds a text (a select's default); read by <see cref="RequiredWhen"/>.</summary>
    public string? Default { get; init; }
    /// <summary><c>false</c>: <c>{{field}}</c> tokens are never made in this setting (it holds an address, or something the server reads).</summary>
    public bool? Tokens { get; init; }
    /// <summary>A <c>datafield</c>: the name of the field of the same block that holds the collection; null: the item page's collection.</summary>
    public string? CollectionFrom { get; init; }
    /// <summary>A <c>datafield</c>: only collection fields of these types are accepted (null: any).</summary>
    public IReadOnlyList<string>? FieldTypes { get; init; }
    /// <summary>Required when the setting <c>Field</c> of the same block (its default when absent) is one of <c>Values</c>.</summary>
    public SiteRequiredWhen? RequiredWhen { get; init; }
    /// <summary>A <c>markdown</c> field that holds only a table: at most 100 rows and 12 columns (<c>too_many_items</c>, see <see cref="SiteTables"/>).</summary>
    public bool Table { get; init; }
    /// <summary>Kept for old documents; the Console should not offer it (a newer field replaces it). Validation still accepts it.</summary>
    public bool Deprecated { get; init; }
}

/// <summary>A conditional <c>required</c> of a field.</summary>
public sealed record SiteRequiredWhen(string Field, IReadOnlyList<string> Values);

/// <summary>One block type of the catalogue.</summary>
public sealed class SiteBlockDefinition
{
    public string Type { get; init; } = "";
    public string Title { get; init; } = "";
    public bool Container { get; init; }
    /// <summary>Null: any block except a <c>section</c>.</summary>
    public IReadOnlyList<string>? AllowedChildren { get; init; }
    /// <summary>True for <c>data-text</c> and <c>data-image</c>: only an item page may hold the block.</summary>
    public bool ItemPageOnly { get; init; }
    public IReadOnlyList<SiteField> Fields { get; init; } = [];
    /// <summary>The style keys the block takes (see <see cref="SiteStyles"/>); a block without any (a custom catalogue) takes no style key at all: every key is <c>unknown_style</c>.</summary>
    public IReadOnlyList<string> Styles { get; init; } = [];
}

/// <summary>The block catalogue of the site engine (<c>catalog.json</c>): what documents are validated against.</summary>
public sealed class SiteCatalog
{
    public IReadOnlyList<SiteBlockDefinition> Blocks { get; }
    private readonly Dictionary<string, SiteBlockDefinition> _byType;

    private SiteCatalog(IReadOnlyList<SiteBlockDefinition> blocks)
    {
        Blocks = blocks;
        _byType = new Dictionary<string, SiteBlockDefinition>(StringComparer.Ordinal);
        foreach (var b in blocks) _byType[b.Type] = b;
    }

    /// <summary>This catalogue followed by <paramref name="extra"/> blocks (the own blocks of a theme or a pack; their types hold a colon, so they never clash with the engine's).</summary>
    internal SiteCatalog Extended(IEnumerable<SiteBlockDefinition> extra) => new(Blocks.Concat(extra).ToList());

    /// <summary>A catalogue of exactly these blocks.</summary>
    internal SiteCatalog WithBlocks(IReadOnlyList<SiteBlockDefinition> blocks) => new(blocks);

    public SiteBlockDefinition? Find(string type) => _byType.GetValueOrDefault(type);

    private static readonly Lazy<SiteCatalog> Embedded = new(() =>
    {
        var assembly = typeof(SiteCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream("site.catalog.json")
            ?? throw new InvalidOperationException("The embedded site catalogue is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    /// <summary>The catalogue copied from the engine (embedded in this assembly; <c>scripts/sync-site-engine.sh</c>).</summary>
    public static SiteCatalog Load() => Embedded.Value;

    /// <summary>The version of the site engine the embedded catalogue was copied from.</summary>
    public static string EngineVersion()
    {
        using var stream = typeof(SiteCatalog).Assembly.GetManifestResourceStream("site.engine-version.txt")
            ?? throw new InvalidOperationException("The embedded site engine version is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    /// <summary>A catalogue from its JSON (<c>{ version, blocks: [...] }</c>), for the standard one or a test's own.</summary>
    public static SiteCatalog Parse(string json) => FromNode(SiteDocuments.Parse(json));

    public static SiteCatalog FromNode(JsonNode? node)
    {
        if (node is not JsonObject root || root["blocks"] is not JsonArray blocks)
            throw new ArgumentException("A catalogue is an object with a list of blocks.");
        return new SiteCatalog(blocks.Select(b => Block((JsonObject)b!)).ToList());
    }

    private static SiteBlockDefinition Block(JsonObject o) => new()
    {
        Type = Str(o, "type") ?? "",
        Title = Str(o, "title") ?? "",
        Container = o["container"]?.GetValueKind() == JsonValueKind.True,
        ItemPageOnly = o["itemPageOnly"]?.GetValueKind() == JsonValueKind.True,
        AllowedChildren = o["allowedChildren"] is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : null,
        Fields = Fields(o["fields"]),
        Styles = o["styles"] is JsonArray st ? st.Select(x => x!.GetValue<string>()).ToList() : [],
    };

    private static List<SiteField> Fields(JsonNode? node) =>
        node is JsonArray a ? a.Select(f => Field((JsonObject)f!)).ToList() : [];

    /// <summary>One field from its JSON (the shape of <c>catalog.json</c>), for tests that build fields from vectors.</summary>
    internal static SiteField ParseField(JsonObject o) => Field(o);

    private static SiteField Field(JsonObject o) => new()
    {
        Name = Str(o, "name") ?? "",
        Label = Str(o, "label") ?? "",
        Type = Str(o, "type") ?? "",
        Required = o["required"]?.GetValueKind() == JsonValueKind.True,
        MaxLength = Int(o, "maxLength"),
        Min = Dbl(o, "min"),
        Max = Dbl(o, "max"),
        Options = o["options"] is JsonArray opts ? opts.Select(x => ((JsonObject)x!)["value"]!.GetValue<string>()).ToList() : null,
        ItemFields = o["itemFields"] is JsonArray ? Fields(o["itemFields"]) : null,
        MaxItems = Int(o, "maxItems"),
        Default = Str(o, "default"),
        Tokens = o["tokens"]?.GetValueKind() == JsonValueKind.False ? false : null,
        CollectionFrom = Str(o, "collectionFrom"),
        FieldTypes = o["fieldTypes"] is JsonArray ft ? ft.Select(x => x!.GetValue<string>()).ToList() : null,
        RequiredWhen = o["requiredWhen"] is JsonObject rw && Str(rw, "field") is { } rf && rw["values"] is JsonArray rv
            ? new SiteRequiredWhen(rf, rv.Select(x => x!.GetValue<string>()).ToList())
            : null,
        Table = o["table"]?.GetValueKind() == JsonValueKind.True,
        Deprecated = o["deprecated"]?.GetValueKind() == JsonValueKind.True,
    };

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static double? Dbl(JsonObject o, string key) =>
        o[key] is { } n && n.GetValueKind() == JsonValueKind.Number ? double.Parse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) : null;
    private static int? Int(JsonObject o, string key) => Dbl(o, key) is { } d ? (int)d : null;
}

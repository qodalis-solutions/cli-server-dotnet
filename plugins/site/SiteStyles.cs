using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The kind of a style key: an enum (one of a list), a colour (a list value or <c>palette:&lt;id&gt;</c>), a media id or a boolean.</summary>
public enum SiteStyleKind { Enum, Color, Media, Boolean }

/// <summary>One style key of a block (<c>paddingTop</c>, <c>background</c>, ...): its short class name, kind and the values it takes.</summary>
public sealed record SiteStyleKey(string Name, string Abbr, SiteStyleKind Kind, IReadOnlyList<string> Values);

/// <summary>
/// The enumerated style system of the site engine (<c>styles.ts</c>, and <c>styles</c> of <c>catalog.json</c>, which a test compares with this table).
/// A block's <c>style</c> is <c>{ base?, tablet?, mobile? }</c>, each a set of style keys with a value of a fixed list, never CSS.
/// </summary>
public static class SiteStyles
{
    /// <summary>The three breakpoints, in the order their errors are reported.</summary>
    public static readonly string[] Breakpoints = ["base", "tablet", "mobile"];

    private static readonly string[] Spacing = ["none", "xs", "sm", "md", "lg", "xl", "2xl"];

    /// <summary>Every style key, in the order of the engine's table.</summary>
    public static readonly IReadOnlyList<SiteStyleKey> Keys =
    [
        new("paddingTop", "pt", SiteStyleKind.Enum, Spacing),
        new("paddingBottom", "pb", SiteStyleKind.Enum, Spacing),
        new("paddingX", "px", SiteStyleKind.Enum, Spacing),
        new("marginTop", "mt", SiteStyleKind.Enum, Spacing),
        new("marginBottom", "mb", SiteStyleKind.Enum, Spacing),
        new("gap", "gp", SiteStyleKind.Enum, Spacing),
        new("width", "sw", SiteStyleKind.Enum, ["narrow", "normal", "wide", "full"]),
        new("align", "al", SiteStyleKind.Enum, ["left", "center", "right"]),
        new("background", "bg", SiteStyleKind.Color, ["none", "default", "surface", "muted", "primary", "dark", "gradient"]),
        new("textColor", "tc", SiteStyleKind.Color, ["default", "muted", "primary", "onPrimary", "light", "dark"]),
        new("textSize", "ts", SiteStyleKind.Enum, ["sm", "md", "lg", "xl"]),
        new("radius", "rd", SiteStyleKind.Enum, ["none", "sm", "md", "lg", "full"]),
        new("border", "bd", SiteStyleKind.Enum, ["none", "thin", "thick"]),
        new("borderColor", "bc", SiteStyleKind.Color, ["default", "muted", "primary"]),
        new("shadow", "sh", SiteStyleKind.Enum, ["none", "sm", "md", "lg"]),
        new("minHeight", "mh", SiteStyleKind.Enum, ["none", "sm", "md", "lg", "screen"]),
        new("overlay", "ov", SiteStyleKind.Enum, ["none", "light", "dark"]),
        new("backgroundImage", "bgi", SiteStyleKind.Media, []),
        new("hidden", "hide", SiteStyleKind.Boolean, []),
    ];

    private static readonly Dictionary<string, SiteStyleKey> ByName = Keys.ToDictionary(k => k.Name, StringComparer.Ordinal);

    /// <summary>The key of that name, or null (also for names like <c>__proto__</c>: only the table's own keys exist).</summary>
    public static SiteStyleKey? Find(string name) => ByName.GetValueOrDefault(name);

    /// <summary><c>palette:&lt;id&gt;</c> with an id of <c>[a-z0-9-]{1,32}</c>, the whole value.</summary>
    public static bool IsPaletteRef(string value) => value.StartsWith("palette:", StringComparison.Ordinal) && SiteTheme.IsThemeId(value.AsSpan(8));

    /// <summary>
    /// Whether the node is a value of the key: an enum value, a colour value or <c>palette:&lt;id&gt;</c>, a non-empty media id of at most 64 code points,
    /// a boolean. (Whether the media or the palette colour exists is a question for the references.)
    /// </summary>
    public static bool ValueOk(SiteStyleKey key, JsonNode? value)
    {
        var text = SiteValidation.AsString(value);
        switch (key.Kind)
        {
            case SiteStyleKind.Enum: return text != null && key.Values.Contains(text);
            case SiteStyleKind.Color: return text != null && (key.Values.Contains(text) || IsPaletteRef(text));
            case SiteStyleKind.Media: return text != null && text != "" && SiteDocuments.CodePointLength(text) <= 64;
            default: return SiteValidation.AsBool(value) != null;
        }
    }
}

/// <summary>The size of the Markdown table of a <c>table</c> block, counted as the engine does (<c>table.ts</c>): at most 100 rows and 12 columns.</summary>
public static class SiteTables
{
    public const int MaxRows = 100;
    public const int MaxColumns = 12;

    /// <summary>Cells of one table line: the unescaped pipes, not counting one at the very start and one at the very end (after trimming blanks).</summary>
    private static int CellCount(string line)
    {
        var start = 0;
        var end = line.Length;
        while (start < end && (line[start] == ' ' || line[start] == '\t')) start++;
        while (end > start && (line[end - 1] == ' ' || line[end - 1] == '\t')) end--;
        var pipes = 0;
        for (var i = start; i < end; i++)
        {
            if (line[i] == '\\') i++;
            else if (line[i] == '|') pipes++;
        }
        if (start < end && line[start] == '|') pipes--;
        if (end - 1 > start && line[end - 1] == '|' && line[end - 2] != '\\') pipes--;
        return Math.Max(1, pipes + 1);
    }

    /// <summary>Rows (the lines holding a <c>|</c>, minus the header and the delimiter line) and the widest line in cells.</summary>
    public static (int Rows, int Columns) Size(string body)
    {
        var lines = 0;
        var columns = 0;
        foreach (var line in body.Split('\n'))
        {
            if (!line.Contains('|')) continue;
            lines++;
            columns = Math.Max(columns, CellCount(line));
        }
        return (Math.Max(0, lines - 2), columns);
    }

    public static bool TooBig(string body)
    {
        var (rows, columns) = Size(body);
        return rows > MaxRows || columns > MaxColumns;
    }
}

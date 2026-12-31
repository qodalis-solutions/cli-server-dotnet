using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.Plugins;

/// <summary>
/// What a plugin may declare it does beyond its own server (<c>Capabilities</c> of its entry, or <c>capabilities</c> in its <c>qodalis.json</c> and the Plugin store's version): a closed list, shown to the administrator before
/// the plugin is installed and on its row. A plugin that uses one of these without declaring it is refused where the host checks (the site plugin refuses the block pack of a loaded plugin that did not declare
/// <c>site-blocks</c>, and <c>visitor-scripts</c> for a pack with scripts). An unknown value is ignored. Separate from the dependency declarations (which have four fields).
/// </summary>
public static class QdPluginCapabilities
{
    public const string SiteBlocks = "site-blocks";
    public const string VisitorScripts = "visitor-scripts";
    public const string PublicRoutes = "public-routes";
    public const string OutboundHttp = "outbound-http";

    /// <summary>The known capabilities and what each means (in the words the Console shows).</summary>
    public static readonly IReadOnlyDictionary<string, string> All = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SiteBlocks] = "adds blocks to the site builder",
        [VisitorScripts] = "runs scripts for the visitors of your sites",
        [PublicRoutes] = "answers anonymous requests",
        [OutboundHttp] = "calls other servers",
    };

    /// <summary>Whether a value is one of <see cref="All"/>.</summary>
    public static bool IsKnown(string? value) => value != null && All.ContainsKey(value);

    /// <summary>The declared capabilities: known values only, sorted, no repeats. Several sources merge as a whole, a later one that declares the field winning (the record's, then the entry's).</summary>
    public static List<string> Normalize(params IReadOnlyList<string>?[] sources)
    {
        IReadOnlyList<string>? found = null;
        foreach (var s in sources) if (s != null) found = s;
        return (found ?? []).Where(IsKnown).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The <c>capabilities</c> list of a JSON object (a record, a marketplace version, a manifest); null when the field is absent.</summary>
    public static List<string>? DeclarationOf(JsonNode? source) =>
        source is JsonObject o && o.TryGetPropertyValue("capabilities", out var value)
            ? (value as JsonArray)?.Select(v => v is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>() : "").ToList() ?? []
            : null;
}

namespace Qodalis.Server.Abstractions.Helpers;

/// <summary>
/// The names a 3.0.0 install used, in one place: the upgrade (spec 2026-12-29-qd-rename-design) renames what it finds under them, and the
/// stores that keep a table of the first generation (<c>LegacyTableNames = true</c>) name it with them. Nothing else in the server reads an old name.
/// </summary>
public static class QdPreviousNames
{
    /// <summary>The default table prefix of 3.0.0: <c>QcliFlows</c> becomes <c>QdFlows</c>.</summary>
    public const string TablePrefix = "Qcli";

    /// <summary>The prefix of the config provider ids of 3.0.0 (<c>qcli.secrets</c>, <c>qcli.data-sources</c>, <c>qcli.connections</c>): <c>qd.</c> now.</summary>
    public const string ConfigProviderPrefix = "qcli.";

    /// <summary>The Redis key prefix of the stored config sections of 3.0.0 (<c>qcli:config:</c>): <c>qd:config:</c> now. <c>qcli:cache:</c> is left to expire.</summary>
    public const string RedisConfigPrefix = "qcli:config:";

    /// <summary>The config provider id <paramref name="provider"/> under the new name (<c>qcli.secrets</c> → <c>qd.secrets</c>); other ids as they are.</summary>
    public static string ConfigProvider(string provider) =>
        provider.StartsWith(ConfigProviderPrefix, StringComparison.Ordinal) ? "qd." + provider[ConfigProviderPrefix.Length..] : provider;

    /// <summary>The NuGet package (and assembly) of the server in 3.0.0 and the prefix of its plugins (<c>Qodalis.Cli.Plugin.Weather</c>).</summary>
    public const string Package = "Qodalis.Cli";

    /// <summary>
    /// An official package name of 3.0.0 under its new name (<c>Qodalis.Cli.Plugin.Weather</c> → <c>Qodalis.Server.Plugin.Weather</c>, <c>Qodalis.Cli</c> →
    /// <c>Qodalis.Server</c>); anything else as it is. The names stored in rows and files (event sources, which decide who may claim <c>system</c>) follow it.
    /// </summary>
    public static string OfficialPackage(string name) =>
        name == Package || name.StartsWith(Package + ".", StringComparison.Ordinal) ? "Qodalis.Server" + name[Package.Length..] : name;

    /// <summary>The prefix of a stored event source in 3.0.0 (<c>qcli/users</c>, the form of the CloudEvents source) and its new one.</summary>
    public const string SourcePathPrefix = "qcli/";

    /// <summary>The npm and PyPI names of the official server packages of 3.0.0 (prefix → new prefix); <c>@qodalis/cli-server-jobs</c> is a CLI plugin and keeps its name.</summary>
    public static readonly IReadOnlyList<(string Old, string New)> PackagePrefixes =
    [
        ("@qodalis/cli-server-plugin-", "@qodalis/server-plugin-"),
        ("@qodalis/cli-server-node", "@qodalis/server-node"),
        ("@qodalis/cli-server-abstractions", "@qodalis/server-abstractions"),
        ("qodalis-cli-server", "qodalis-server"),
    ];

    /// <summary>
    /// An event source, or a package name stored as one, of 3.0.0 under its new name: <c>qcli/users</c> → <c>qd/users</c>, an official npm, PyPI or NuGet package
    /// (<see cref="OfficialPackage"/>); a name that only contains or ends with such a name, and any other value, as it is (the rule of <c>fixtures/upgrade/stored-names.json</c>).
    /// </summary>
    public static string Source(string source)
    {
        if (source.StartsWith(SourcePathPrefix, StringComparison.Ordinal)) return "qd/" + source[SourcePathPrefix.Length..];
        foreach (var (old, renamed) in PackagePrefixes)
            if (source.StartsWith(old, StringComparison.Ordinal)) return renamed + source[old.Length..];
        return OfficialPackage(source);
    }

    /// <summary>
    /// A permission of 3.0.0 under its new name: the resource <c>dashboard</c> is <c>console</c> now (<c>dashboard:install</c> → <c>console:install</c>, <c>dashboard:*</c> →
    /// <c>console:*</c>); any other permission as it is. The upgrade rewrites the grants it stores (API token scopes) with it, once.
    /// </summary>
    public static string Permission(string permission)
    {
        var trimmed = permission.Trim();
        var colon = trimmed.IndexOf(':');
        var resource = colon < 0 ? trimmed : trimmed[..colon];
        return string.Equals(resource, "dashboard", StringComparison.OrdinalIgnoreCase) ? "console" + trimmed[resource.Length..] : permission;
    }

    /// <summary>An event type or pattern of 3.0.0 under its new name (<c>dashboard:extensions-changed</c> → <c>console:extensions-changed</c>); others as they are.</summary>
    public static string EventType(string type) => Permission(type);

    /// <summary>A code source id of 3.0.0 (<c>embedded.qodalis.cli.tests</c>, from the assembly name) under its new name; others as they are.</summary>
    public static string OriginSource(string source) =>
        source == "embedded.qodalis.cli" || source.StartsWith("embedded.qodalis.cli.", StringComparison.Ordinal) ? "embedded.qodalis.server" + source["embedded.qodalis.cli".Length..] : source;

    /// <summary>
    /// Rewrites the names of 3.0.0 inside a stored document (a flow's draft, a published definition, a custom action, the runners): every string of a
    /// <c>permissions</c> array and of a <c>permission</c> property is a permission, every <c>event</c> property an event type. Answers whether it changed anything.
    /// </summary>
    public static bool RewriteDocument(System.Text.Json.Nodes.JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    var value = o[key];
                    if (value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        var renamed = key switch { "permission" => Permission(text), "event" => EventType(text), _ => text };
                        if (renamed != text) { o[key] = renamed; changed = true; }
                    }
                    else if (key == "permissions" && value is System.Text.Json.Nodes.JsonArray list)
                    {
                        for (var i = 0; i < list.Count; i++)
                            if (list[i] is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<string>(out var p) && Permission(p) != p) { list[i] = Permission(p); changed = true; }
                    }
                    else changed |= RewriteDocument(value);
                }
                break;
            case System.Text.Json.Nodes.JsonArray a:
                foreach (var item in a) changed |= RewriteDocument(item);
                break;
        }
        return changed;
    }

    /// <summary>The text of a stored document with <see cref="RewriteDocument"/> applied; the same text when nothing changes or it is not JSON.</summary>
    public static string RewriteDocument(string json)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            return RewriteDocument(node) ? node!.ToJsonString() : json;
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    /// <summary>The first generation of table names (<c>qcli_events</c>), kept with <see cref="QdTableNameOptions.LegacyTableNames"/>.</summary>
    public const string FirstGenerationTablePrefix = "qcli_";

    /// <summary>The prefix of the migration source ids in the history tables (<c>qcli-flows</c> becomes <c>qd-flows</c>).</summary>
    public const string SourcePrefix = "qcli-";

    /// <summary>The first-generation name of the table <paramref name="baseName"/> (<c>Events</c> → <c>qcli_Events</c>).</summary>
    public static string FirstGenerationTable(string baseName) => FirstGenerationTablePrefix + baseName;

    /// <summary>The 3.0.0 name of the table <paramref name="baseName"/> (<c>Flows</c> → <c>QcliFlows</c>).</summary>
    public static string Table(string baseName) => TablePrefix + baseName;
}

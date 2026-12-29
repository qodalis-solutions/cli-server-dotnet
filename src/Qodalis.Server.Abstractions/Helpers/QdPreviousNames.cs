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

    /// <summary>The first generation of table names (<c>qcli_events</c>), kept with <see cref="QdTableNameOptions.LegacyTableNames"/>.</summary>
    public const string FirstGenerationTablePrefix = "qcli_";

    /// <summary>The prefix of the migration source ids in the history tables (<c>qcli-flows</c> becomes <c>qd-flows</c>).</summary>
    public const string SourcePrefix = "qcli-";

    /// <summary>The first-generation name of the table <paramref name="baseName"/> (<c>Events</c> → <c>qcli_Events</c>).</summary>
    public static string FirstGenerationTable(string baseName) => FirstGenerationTablePrefix + baseName;

    /// <summary>The 3.0.0 name of the table <paramref name="baseName"/> (<c>Flows</c> → <c>QcliFlows</c>).</summary>
    public static string Table(string baseName) => TablePrefix + baseName;
}

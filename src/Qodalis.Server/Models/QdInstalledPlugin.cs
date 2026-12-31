using System.Reflection;
using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Plugins;

namespace Qodalis.Server.Models;

/// <summary>
/// A server plugin package the host installed (users, admin, jobs, a storage provider, ...), as listed by the
/// Qodalis Console's plugins page. Read from the package's assembly: its name, version, description and icon.
/// </summary>
public class QdInstalledPlugin
{
    private const string PackagePrefix = "Qodalis.Server.Plugin.";

    /// <summary>
    /// The <see cref="AssemblyMetadataAttribute"/> key of a package's icon. In the plugin's project:
    /// <c>&lt;AssemblyMetadata Include="QodalisCliIcon" Value="🧩" /&gt;</c>.
    /// </summary>
    public const string IconMetadataKey = "QodalisCliIcon";

    /// <summary>The package id, e.g. <c>Qodalis.Server.Plugin.Users</c>.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>A short name, e.g. <c>Users</c> or <c>Jobs.EfCore</c>.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The package version, without the build metadata (e.g. <c>1.0.0-beta.15</c>).</summary>
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>What the package does (its NuGet description).</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>One emoji or an image URL for the package (<see cref="IconMetadataKey"/>); <c>null</c> when it has none.</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; init; }

    /// <summary>
    /// How it was installed: null when the host added it in code, <see cref="MarketplaceSource"/> when it was installed
    /// at runtime from the marketplace.
    /// </summary>
    [JsonPropertyName("source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }

    /// <summary>The <see cref="Source"/> of a plugin installed from the marketplace.</summary>
    public const string MarketplaceSource = "marketplace";

    /// <summary>The <see cref="Source"/> of a plugin added in code through its entry (<c>qd.AddPlugin</c>).</summary>
    public const string CodeSource = "code";

    /// <summary>A server plugin's status (<c>loaded</c>, <c>needs-configuration</c>, ...); null for a package added otherwise.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; set; }

    /// <summary>While <c>needs-configuration</c>: the required settings without a value.</summary>
    [JsonPropertyName("missing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Missing { get; set; }

    /// <summary>The config provider of a server plugin's settings.</summary>
    [JsonPropertyName("settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Settings { get; set; }

    /// <summary>The plugin's marketplace id (<c>users</c>), for a package loaded through its entry.</summary>
    [JsonPropertyName("pluginId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginId { get; set; }

    /// <summary>Its dependencies on other plugins as declared (normalized: <c>before:&lt;range&gt;</c>); absent when none.</summary>
    [JsonPropertyName("requires")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Requires { get; set; }

    [JsonPropertyName("optional")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Optional { get; set; }

    [JsonPropertyName("requiresCapability")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiresCapability { get; set; }

    [JsonPropertyName("provides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Provides { get; set; }

    /// <summary>What it declared it does beyond its server (<see cref="Qodalis.Server.Abstractions.Plugins.QdPluginCapabilities"/>), known values only.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; set; }

    /// <summary>Its declared dependencies and how each is doing.</summary>
    [JsonPropertyName("dependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QdPluginDependencyState>? Dependencies { get; set; }

    /// <summary>Ids of the plugins that hard-require it.</summary>
    [JsonPropertyName("dependents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Dependents { get; set; }

    /// <summary>Describes the package an assembly belongs to.</summary>
    public static QdInstalledPlugin FromAssembly(Assembly assembly)
    {
        var id = assembly.GetName().Name ?? assembly.FullName ?? "unknown";
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
        return new QdInstalledPlugin
        {
            Id = id,
            Name = id.StartsWith(PackagePrefix, StringComparison.Ordinal) ? id[PackagePrefix.Length..]
                : id == "Qodalis.Server" ? "Core" : id,
            // Drop the source revision the SDK appends (1.0.0-beta.15+abc123).
            Version = version?.Split('+')[0],
            Description = assembly.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description,
            Icon = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == IconMetadataKey && !string.IsNullOrWhiteSpace(a.Value))?.Value?.Trim(),
        };
    }
}

/// <summary>The server plugins installed on this host, in the order they were added (see <c>QdBuilder.AddInstalledPlugin</c>).</summary>
public class QdInstalledPlugins(IReadOnlyList<QdInstalledPlugin> plugins)
{
    /// <summary>Every installed plugin, the core server first.</summary>
    public IReadOnlyList<QdInstalledPlugin> All { get; } = plugins;
}

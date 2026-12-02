using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Plugins;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugins;

namespace Qodalis.Cli.Plugin.Admin.Services;

/// <summary>A plugin of the dependency graph: one this start loaded (or tried to), a host package, or a missing dependency.</summary>
public sealed class PluginDependencyGraphNode
{
    /// <summary>The plugin id (a capability's name for a capability nobody provides).</summary>
    public required string Id { get; init; }

    public string? Package { get; init; }
    public string? Version { get; init; }

    /// <summary>The plugin's status this start (<c>loaded</c>, <c>needs-dependencies</c>, ...), or <c>missing</c>.</summary>
    public required string Status { get; init; }

    /// <summary><c>code</c>, <c>marketplace</c> or <c>host</c> (a package installed without an entry); null for a missing node.</summary>
    public string? Source { get; init; }

    /// <summary>Its id and the capabilities it declares.</summary>
    public required IReadOnlyList<string> Provides { get; init; }

    /// <summary>As the Node and Python servers serve it: a missing node is <c>{ id, status, provides }</c>; a host package's unknown version is null.</summary>
    public JsonObject ToJson()
    {
        if (Status == CliPluginDependencyStatuses.Missing && Package == null)
            return new JsonObject { ["id"] = Id, ["status"] = Status, ["provides"] = new JsonArray() };
        return new JsonObject
        {
            ["id"] = Id, ["package"] = Package, ["version"] = Version, ["status"] = Status, ["source"] = Source,
            ["provides"] = new JsonArray([.. Provides.Select(p => (JsonNode)p)]),
        };
    }
}

/// <summary>A dependency: <c>From</c> needs <c>To</c> (<c>kind: capability</c>: through <c>Capability</c>, one edge per provider).</summary>
public sealed class PluginDependencyGraphEdge
{
    public required string From { get; init; }
    public required string To { get; init; }

    /// <summary><c>requires</c>, <c>optional</c> or <c>capability</c>.</summary>
    public required string Kind { get; init; }

    public string? Capability { get; init; }
    public string? Range { get; init; }
    public string? Order { get; init; }
    public required string Status { get; init; }

    /// <summary>The version found.</summary>
    public string? Version { get; init; }

    /// <summary>One line for people, when it is not ok.</summary>
    public string? Message { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["from"] = From, ["to"] = To, ["kind"] = Kind };
        if (Capability != null) o["capability"] = Capability;
        if (Range != null) o["range"] = Range;
        if (Order != null) o["order"] = Order;
        o["status"] = Status;
        if (Version != null) o["version"] = Version;
        if (Message != null) o["message"] = Message;
        return o;
    }
}

/// <summary><c>GET /api/v1/qcli/plugins/dependencies</c> and <c>admin plugins deps</c>.</summary>
public sealed class PluginDependencyGraph
{
    public required List<PluginDependencyGraphNode> Nodes { get; init; }
    public required List<PluginDependencyGraphEdge> Edges { get; init; }

    public JsonObject ToJson() => new()
    {
        ["nodes"] = new JsonArray([.. Nodes.Select(n => (JsonNode)n.ToJson())]),
        ["edges"] = new JsonArray([.. Edges.Select(e => (JsonNode)e.ToJson())]),
    };

    /// <summary>
    /// The dependency graph of this start: a node per plugin the server loaded through its entry (code or marketplace)
    /// and per host package, an edge per declared dependency with its status; a dependency nobody has is a <c>missing</c> node.
    /// </summary>
    public static PluginDependencyGraph Of(IReadOnlyList<CliServerPluginState> states, IReadOnlyList<CliInstalledPlugin> installed)
    {
        var nodes = new List<PluginDependencyGraphNode>();
        var byId = new HashSet<string>(StringComparer.Ordinal);
        void Add(PluginDependencyGraphNode node)
        {
            if (byId.Add(node.Id)) nodes.Add(node);
        }
        foreach (var s in states)
            Add(new PluginDependencyGraphNode
            {
                Id = s.Name, Package = s.Package, Version = s.Version, Status = s.Status, Source = s.Source,
                Provides = [s.Name, .. (s.Provides ?? []).Where(p => p != s.Name)],
            });
        var entryPackages = states.Select(s => s.Package).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in installed)
        {
            if (p.Source == CliInstalledPlugin.MarketplaceSource || entryPackages.Contains(p.Id)) continue;
            var id = CliPluginDependencyResolver.PluginIdOfPackage(p.Id);
            Add(new PluginDependencyGraphNode { Id = id, Package = p.Id, Version = p.Version, Status = CliServerPluginStatuses.Loaded, Source = "host", Provides = [id] });
        }
        void Missing(string id) => Add(new PluginDependencyGraphNode { Id = id, Status = CliPluginDependencyStatuses.Missing, Provides = [] });
        var edges = new List<PluginDependencyGraphEdge>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in states)
        {
            if (!seen.Add(s.Name)) continue;
            foreach (var d in s.Dependencies ?? [])
            {
                var message = d.Status != CliPluginDependencyStatuses.Ok ? d.Message : null;
                if (d.Kind == CliPluginDependencyKinds.Capability)
                {
                    var providers = d.ProvidedBy is { Count: > 0 } ? d.ProvidedBy : [d.Id];
                    foreach (var to in providers)
                    {
                        if (d.ProvidedBy is not { Count: > 0 }) Missing(to);
                        edges.Add(new PluginDependencyGraphEdge
                        {
                            From = s.Name, To = to, Kind = d.Kind, Capability = d.Id, Status = d.Status, Version = d.Version, Message = message,
                        });
                    }
                    continue;
                }
                Missing(d.Id);
                edges.Add(new PluginDependencyGraphEdge
                {
                    From = s.Name, To = d.Id, Kind = d.Kind, Range = string.IsNullOrEmpty(d.Range) ? null : d.Range, Order = d.Order, Status = d.Status,
                    Version = d.Version, Message = message,
                });
            }
        }
        return new PluginDependencyGraph { Nodes = nodes, Edges = edges };
    }

    /// <summary>
    /// The installed plugins as <c>GET /api/v1/qcli/plugins/installed</c> serves them: every package with its
    /// <c>pluginId</c> (a host package's derived from its name) and, for a host package, the plugins of this start that
    /// hard-require it.
    /// </summary>
    public static List<CliInstalledPlugin> InstalledWithIds(IReadOnlyList<CliInstalledPlugin> installed, IReadOnlyList<CliServerPluginState> states) =>
        installed.Select(p =>
        {
            var pluginId = p.PluginId ?? CliPluginDependencyResolver.PluginIdOfPackage(p.Id);
            var dependents = p.Dependents;
            if (dependents == null)
            {
                var found = states
                    .Where(s => (s.Dependencies ?? []).Any(d => d.Kind != CliPluginDependencyKinds.Optional
                        && (d.Kind == CliPluginDependencyKinds.Capability ? (d.ProvidedBy ?? []).Contains(pluginId) : d.Id == pluginId)))
                    .Select(s => s.Name).Distinct().Where(id => id != pluginId).ToList();
                dependents = found.Count > 0 ? found : null;
            }
            return new CliInstalledPlugin
            {
                Id = p.Id, Name = p.Name, Version = p.Version, Description = p.Description, Icon = p.Icon, Source = p.Source, Status = p.Status,
                Missing = p.Missing, Settings = p.Settings, PluginId = pluginId, Requires = p.Requires, Optional = p.Optional,
                RequiresCapability = p.RequiresCapability, Provides = p.Provides, Dependencies = p.Dependencies, Dependents = dependents,
            };
        }).ToList();
}

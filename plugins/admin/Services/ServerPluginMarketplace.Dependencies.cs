using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>A plugin the plan installs or updates with the one asked for.</summary>
public sealed class ServerPluginPlanItem
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("package")] public required string Package { get; init; }

    /// <summary>The version installed.</summary>
    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary><c>update</c>: the installed version.</summary>
    [JsonPropertyName("from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? From { get; init; }

    /// <summary>The range asked for (several dependents: the first one's).</summary>
    [JsonPropertyName("range")] public required string Range { get; init; }

    /// <summary>The plugins that require it.</summary>
    [JsonPropertyName("requiredBy")] public required List<string> RequiredBy { get; init; }
}

/// <summary>Why a plan cannot be carried out.</summary>
public sealed class ServerPluginPlanConflict
{
    /// <summary>The plugin, capability or dependent concerned.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary><c>requires</c>, <c>capability</c> or <c>dependent</c>.</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    /// <summary>
    /// <c>missing</c> (the marketplace has no such plugin), <c>incompatible</c> (no version in the range, or the host's
    /// own is out of it), <c>invalid</c> (a declaration that cannot be read), <c>needs-setup</c> (only
    /// <c>autoInstall: false</c> versions), <c>blocked</c> (the install policy refuses it: unverified publisher, install
    /// off, no .NET package), <c>capability</c> (nobody present provides it: never installed automatically),
    /// <c>breaks-dependent</c> (an update leaves the range of an installed plugin that requires it).
    /// </summary>
    [JsonPropertyName("reason")] public required string Reason { get; init; }

    [JsonPropertyName("range")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Range { get; init; }

    /// <summary>The version found.</summary>
    [JsonPropertyName("found")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Found { get; init; }

    [JsonPropertyName("message")] public required string Message { get; init; }

    [JsonPropertyName("requiredBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RequiredBy { get; set; }
}

/// <summary>The plugin a plan is about.</summary>
public sealed class ServerPluginPlanTarget
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Version { get; init; }

    /// <summary>What the plugin declares it does beyond its server (<see cref="QdPluginCapabilities"/>), so the Console can show it before the install; absent: none.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; set; }
}

/// <summary>A required plugin already there in range.</summary>
public sealed class ServerPluginPlanSatisfied
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Version { get; init; }

    [JsonPropertyName("range")] public required string Range { get; init; }

    /// <summary><c>marketplace</c>, <c>code</c> or <c>host</c>.</summary>
    [JsonPropertyName("source")] public required string Source { get; init; }
}

/// <summary>An optional plugin: listed, never installed.</summary>
public sealed class ServerPluginPlanOptional
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("range")] public required string Range { get; init; }
    [JsonPropertyName("installed")] public bool Installed { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }
}

/// <summary>A required capability and who provides it.</summary>
public sealed class ServerPluginPlanCapability
{
    [JsonPropertyName("capability")] public required string Capability { get; init; }
    [JsonPropertyName("providedBy")] public required List<string> ProvidedBy { get; set; }
}

/// <summary>An installed or loaded plugin that hard-requires another one.</summary>
public sealed class ServerPluginDependent
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    [JsonPropertyName("range")] public required string Range { get; init; }
}

/// <summary>An installed or updated package of a change (<c>installed</c> of its answer).</summary>
public sealed record ServerPluginInstalledItem([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("version")] string Version);

/// <summary><c>GET /plan</c>: what installing, updating or removing a plugin does to the others.</summary>
public sealed class ServerPluginPlan
{
    /// <summary><c>install</c>, <c>update</c> or <c>remove</c>.</summary>
    [JsonPropertyName("action")] public required string Action { get; init; }

    /// <summary>False when there are conflicts (install, update) or dependents (remove).</summary>
    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;

    [JsonPropertyName("plugin")] public required ServerPluginPlanTarget Plugin { get; init; }
    [JsonPropertyName("install")] public List<ServerPluginPlanItem> Install { get; init; } = [];
    [JsonPropertyName("update")] public List<ServerPluginPlanItem> Update { get; init; } = [];

    /// <summary>Required plugins already there in range.</summary>
    [JsonPropertyName("satisfied")] public List<ServerPluginPlanSatisfied> Satisfied { get; init; } = [];

    /// <summary>Optional plugins: listed, never installed.</summary>
    [JsonPropertyName("optional")] public List<ServerPluginPlanOptional> Optional { get; init; } = [];

    /// <summary>Required capabilities and who provides them.</summary>
    [JsonPropertyName("capabilities")] public List<ServerPluginPlanCapability> Capabilities { get; init; } = [];

    [JsonPropertyName("conflicts")] public List<ServerPluginPlanConflict> Conflicts { get; init; } = [];

    /// <summary>Installed or loaded plugins that hard-require it (remove, update).</summary>
    [JsonPropertyName("dependents")] public List<ServerPluginDependent> Dependents { get; set; } = [];
}

/// <summary>How an install, update or removal treats the other plugins.</summary>
public sealed class ServerPluginChangeOptions
{
    /// <summary>Install: with the plugins it requires first (default); false installs it alone (it then shows <c>needs-dependencies</c>).</summary>
    public bool Dependencies { get; init; } = true;

    /// <summary>Update and remove: even when installed plugins require it (an update leaving their range, a removal).</summary>
    public bool Force { get; init; }
}

public sealed partial class ServerPluginMarketplace
{
    /// <summary>A plugin present on this server for the plan: installed from the marketplace, added in code, or a host package.</summary>
    private sealed record PresentPlugin(string Name, string Package, string? Version, string Source, QdPluginDependencies Dependencies);

    /// <summary>One install or update the plan carries out, dependencies first.</summary>
    private sealed record PlanStep(string Action, ServerPluginPlanItem Item);

    private sealed record Planned(string Version, QdPluginDependencies Dependencies, PlanStep? Step);

    private static ServerPluginPlan EmptyPlan(string action, string name, string? version) =>
        new() { Action = action, Plugin = new ServerPluginPlanTarget { Name = name, Version = version } };

    /// <summary><c>before:*</c> -&gt; <c>*</c>.</summary>
    private static string RangeOfRequirement(string value)
    {
        var range = value.StartsWith(QdPluginDependencyResolver.BeforePrefix, StringComparison.Ordinal)
            ? value[QdPluginDependencyResolver.BeforePrefix.Length..]
            : value;
        return range.Trim() is { Length: > 0 } r ? r : "*";
    }

    /// <summary>The declarations of a marketplace version (<c>requires</c>, <c>optional</c>, <c>requiresCapability</c>, <c>provides</c>).</summary>
    private static QdPluginDependencies DependenciesOf(JsonObject? version) =>
        QdPluginDependencyResolver.Normalize(QdPluginDependencyResolver.DeclarationOf(version));

    /// <summary>The declared fields as a record or a view keeps them (null when empty).</summary>
    private static (IReadOnlyDictionary<string, string>? Requires, IReadOnlyDictionary<string, string>? Optional, IReadOnlyList<string>? Capabilities,
        IReadOnlyList<string>? Provides) Fields(QdPluginDependencies d) => (
        d.Requires.Count > 0 ? new Dictionary<string, string>(d.Requires) : null,
        d.Optional.Count > 0 ? new Dictionary<string, string>(d.Optional) : null,
        d.RequiresCapability.Count > 0 ? [.. d.RequiresCapability] : null,
        d.Provides.Count > 0 ? [.. d.Provides] : null);

    /// <summary>
    /// <c>GET /plan</c>: what installing (<c>install</c>), updating (<c>update</c>) or removing (<c>remove</c>) a plugin
    /// does to the others: the plugins installed or updated with it, those already there, the conflicts, its dependents.
    /// </summary>
    public async Task<ServerPluginPlan> PlanAsync(string? action, string? name, string? version = null, CancellationToken cancellationToken = default)
    {
        if (action is not ("install" or "update" or "remove")) throw new ConsoleMarketplaceException(400, "invalid action (install, update, remove)");
        if (!QdServerPlugins.IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid plugin name");
        if (action == "remove")
        {
            var current = RecordOf(name!) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
            var dependents = DependentsOf(current.Name);
            var plan = EmptyPlan("remove", current.Name, current.Version);
            plan.Ok = dependents.Count == 0;
            plan.Dependents = dependents;
            return plan;
        }
        if (action == "update" && RecordOf(name!) == null) throw new ConsoleMarketplaceException(404, $"not installed: {name}");
        var (plugin, own, target) = await PrepareAsync(name, string.IsNullOrEmpty(version) ? null : version, cancellationToken);
        return (await PlanChangeAsync(action, plugin, own, target, cancellationToken)).Plan;
    }

    /// <summary>What is on this server for the dependencies: the installed records, the plugins added in code, the host's packages.</summary>
    private Dictionary<string, PresentPlugin> Present()
    {
        var present = new Dictionary<string, PresentPlugin>(StringComparer.Ordinal);
        var order = new List<string>();
        void Add(PresentPlugin p)
        {
            if (present.TryAdd(p.Name, p)) order.Add(p.Name);
        }
        foreach (var r in _plugins.Records())
            Add(new PresentPlugin(r.Name, r.Package, r.Version, QdServerPluginSources.Marketplace, QdPluginDependencyResolver.Normalize(r.Declaration())));
        var states = _plugins.States();
        foreach (var s in states.Where(s => s.Source == QdServerPluginSources.Code))
            Add(new PresentPlugin(s.Name, s.Package, s.Version, QdServerPluginSources.Code, QdPluginDependencyResolver.Normalize(s.Declaration())));
        var entryPackages = states.Select(s => s.Package).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _installed())
        {
            if (p.Source == QdInstalledPlugin.MarketplaceSource || entryPackages.Contains(p.Id)) continue;
            Add(new PresentPlugin(QdPluginDependencyResolver.PluginIdOfPackage(p.Id), p.Id, p.Version, "host", QdPluginDependencyResolver.Normalize()));
        }
        // Insertion order kept (Dictionary keeps it while nothing is removed)
        return present;
    }

    /// <summary>
    /// The installed or loaded plugins that hard-require <paramref name="name"/>: by id, or through a capability no other
    /// plugin present provides.
    /// </summary>
    public List<ServerPluginDependent> DependentsOf(string name) => DependentsOf(name, Present());

    private static List<ServerPluginDependent> DependentsOf(string name, Dictionary<string, PresentPlugin> present)
    {
        var output = new List<ServerPluginDependent>();
        List<string> Providers(string cap) => present.Values.Where(p => p.Name == cap || p.Dependencies.Provides.Contains(cap)).Select(p => p.Name).ToList();
        foreach (var p in present.Values)
        {
            if (p.Name == name) continue;
            if (p.Dependencies.Requires.TryGetValue(name, out var required))
            {
                output.Add(new ServerPluginDependent { Name = p.Name, Version = p.Version, Range = RangeOfRequirement(required) });
                continue;
            }
            var only = p.Dependencies.RequiresCapability.FirstOrDefault(cap =>
            {
                var by = Providers(cap).Where(id => id != p.Name).ToList();
                return by.Count == 1 && by[0] == name;
            });
            if (only != null) output.Add(new ServerPluginDependent { Name = p.Name, Version = p.Version, Range = "*" });
        }
        return output;
    }

    /// <summary>
    /// The plan of installing or updating <paramref name="plugin"/> at <paramref name="target"/>: depth first through what
    /// it requires (a plugin present and in range is satisfied; one installed from the marketplace and out of range is
    /// updated to the newest version in the range and its dependents' ranges; an absent one is installed at the newest
    /// version in range the server can install; the host's own out of range, an unknown plugin, a capability nobody
    /// present provides are conflicts). <c>Steps</c>: the installs and updates in order, dependencies first.
    /// </summary>
    private async Task<(ServerPluginPlan Plan, List<PlanStep> Steps)> PlanChangeAsync(string action, JsonObject plugin, JsonObject own, JsonObject target,
        CancellationToken cancellationToken)
    {
        var pluginName = Str(plugin, "name")!;
        var plan = EmptyPlan(action, pluginName, Str(target, "version"));
        if (QdPluginCapabilities.Normalize(QdPluginCapabilities.DeclarationOf(target)) is { Count: > 0 } declaredCapabilities) plan.Plugin.Capabilities = declaredCapabilities;
        var steps = new List<PlanStep>();
        var present = Present();
        // What will be there once the plan is carried out: id -> version and dependencies
        var planned = new Dictionary<string, Planned>(StringComparer.Ordinal) { [pluginName] = new(Str(target, "version")!, DependenciesOf(target), null) };
        void Conflict(ServerPluginPlanConflict c)
        {
            var known = plan.Conflicts.FirstOrDefault(x => x.Id == c.Id && x.Reason == c.Reason && x.Kind == c.Kind);
            if (known == null) plan.Conflicts.Add(c);
            else if (c.RequiredBy != null) known.RequiredBy = [.. (known.RequiredBy ?? []).Concat(c.RequiredBy).Distinct()];
        }
        string? VersionOf(string id) => planned.TryGetValue(id, out var p) ? p.Version : present.TryGetValue(id, out var q) ? q.Version : null;
        bool Provides(string id, string cap) =>
            id == cap || (planned.TryGetValue(id, out var p) ? p.Dependencies : present.GetValueOrDefault(id)?.Dependencies)?.Provides.Contains(cap) == true;

        async Task Visit(string from, QdPluginDependencies dependencies)
        {
            foreach (var entry in QdPluginDependencyResolver.Entries(from, dependencies))
            {
                if (entry.Kind == QdPluginDependencyKinds.Optional)
                {
                    if (!plan.Optional.Any(o => o.Name == entry.Id))
                    {
                        var version = VersionOf(entry.Id);
                        plan.Optional.Add(new ServerPluginPlanOptional { Name = entry.Id, Range = entry.Range, Installed = version != null, Version = version });
                    }
                    continue;
                }
                if (entry.Invalid != null)
                {
                    Conflict(new ServerPluginPlanConflict
                    {
                        Id = entry.Id, Kind = entry.Kind == QdPluginDependencyKinds.Capability ? "capability" : "requires", Reason = "invalid",
                        Message = $"{from}: {entry.Invalid}", RequiredBy = [from],
                    });
                    continue;
                }
                if (entry.Kind == QdPluginDependencyKinds.Capability)
                {
                    var by = present.Keys.Concat(planned.Keys).Distinct().Where(id => id != from && Provides(id, entry.Id)).ToList();
                    if (by.Count > 0)
                    {
                        var known = plan.Capabilities.FirstOrDefault(c => c.Capability == entry.Id);
                        if (known != null) known.ProvidedBy = [.. known.ProvidedBy.Concat(by).Distinct()];
                        else plan.Capabilities.Add(new ServerPluginPlanCapability { Capability = entry.Id, ProvidedBy = by });
                        continue;
                    }
                    var offered = await CapabilityProvidersAsync(entry.Id, cancellationToken);
                    Conflict(new ServerPluginPlanConflict
                    {
                        Id = entry.Id, Kind = "capability", Reason = "capability",
                        Message = $"{from} needs a plugin that provides {entry.Id}: none is installed{(offered.Count > 0 ? $" (the plugin store has: {string.Join(", ", offered)})" : "")}",
                        RequiredBy = [from],
                    });
                    continue;
                }
                var id = entry.Id;
                var range = entry.Range;
                if (planned.TryGetValue(id, out var already))
                {
                    if (!QdPluginDependencyResolver.Satisfies(already.Version, range))
                    {
                        Conflict(new ServerPluginPlanConflict
                        {
                            Id = id, Kind = "requires", Reason = "incompatible", Range = range, Found = already.Version,
                            Message = $"{from} needs {id} {range}: {already.Version} is planned", RequiredBy = [from],
                        });
                    }
                    else if (already.Step != null && !already.Step.Item.RequiredBy.Contains(from)) already.Step.Item.RequiredBy.Add(from);
                    continue;
                }
                var current = present.GetValueOrDefault(id);
                if (current is { Version: not null } && QdPluginDependencyResolver.Satisfies(current.Version, range))
                {
                    if (!plan.Satisfied.Any(x => x.Name == id))
                        plan.Satisfied.Add(new ServerPluginPlanSatisfied { Name = id, Version = current.Version, Range = range, Source = current.Source });
                    continue;
                }
                if (current != null && current.Source != QdServerPluginSources.Marketplace)
                {
                    Conflict(new ServerPluginPlanConflict
                    {
                        Id = id, Kind = "requires", Reason = "incompatible", Range = range, Found = current.Version,
                        Message = $"{from} needs {id} {range}: the host has {current.Version ?? "an unknown version"} (update it in code)", RequiredBy = [from],
                    });
                    continue;
                }
                // From the marketplace: the newest version in the range (and in the ranges of what already requires it)
                var ranges = new List<string> { range };
                if (current != null)
                    ranges.AddRange(DependentsOf(id, present).Where(d => d.Name != pluginName && !planned.ContainsKey(d.Name)).Select(d => d.Range));
                var picked = await PickVersionAsync(id, ranges, cancellationToken);
                if (picked.Reason != null)
                {
                    Conflict(new ServerPluginPlanConflict
                    {
                        Id = id, Kind = "requires", Reason = picked.Reason, Range = range, Found = current?.Version,
                        Message = $"{from} needs {id} {range}: {picked.Message}", RequiredBy = [from],
                    });
                    continue;
                }
                var item = new ServerPluginPlanItem
                {
                    Name = id, Package = picked.Package!, Version = Str(picked.Version, "version")!, From = current?.Version, Range = range, RequiredBy = [from],
                };
                var step = new PlanStep(current != null ? "update" : "install", item);
                var deps = DependenciesOf(picked.Version);
                planned[id] = new Planned(item.Version, deps, step);
                await Visit(id, deps);
                // Its own dependencies first
                steps.Add(step);
                (current != null ? plan.Update : plan.Install).Add(item);
            }
        }
        await Visit(pluginName, planned[pluginName].Dependencies);

        if (action == "update")
        {
            plan.Dependents = DependentsOf(pluginName, present);
            var version = Str(target, "version")!;
            foreach (var d in plan.Dependents)
            {
                if (!QdPluginDependencyResolver.Satisfies(version, d.Range))
                {
                    Conflict(new ServerPluginPlanConflict
                    {
                        Id = d.Name, Kind = "dependent", Reason = "breaks-dependent", Range = d.Range, Found = version,
                        Message = $"{d.Name} needs {pluginName} {d.Range}, not {version}",
                    });
                }
            }
        }
        plan.Ok = plan.Conflicts.Count == 0;
        return (plan, steps);
    }

    /// <summary>
    /// The newest listed version of a marketplace plugin in every range, that this server can install (its server
    /// range, <c>autoInstall</c>, the install policy); else why not.
    /// </summary>
    private async Task<(string? Package, JsonObject? Version, string? Reason, string? Message)> PickVersionAsync(string name, List<string> ranges,
        CancellationToken cancellationToken)
    {
        JsonObject plugin;
        try
        {
            plugin = await FetchPluginAsync(name, cancellationToken);
        }
        catch (ConsoleMarketplaceException ex) when (ex.Status == 404)
        {
            return (null, null, "missing", "the plugin store has no such plugin");
        }
        var own = PlatformsOf(plugin).GetValueOrDefault(Platform);
        if (Str(plugin, "kind") != "server" || own == null || !QdServerPlugins.IsValidPackage(Str(own, "package")))
            return (null, null, "blocked", $"not available for {Platform}");
        if (Install == "off") return (null, null, "blocked", "install disabled");
        if (Install == "verified" && !IsTrue(plugin["publisher"]?["verified"])) return (null, null, "blocked", "publisher not verified");
        var package = Str(own, "package")!;
        if (AddedInCode(package) is { } code && !IsBuiltIn(name, package, code)) return (null, null, "incompatible", $"added in code: {package}");
        var server = ServerVersion;
        var fitting = ListedVersions(plugin, own)
            .Where(v => ranges.All(r => QdPluginDependencyResolver.Satisfies(Str(v, "version"), r)) && (server == null || SatisfiesServerRange(server, RangeOf(v, own))))
            .ToList();
        var installable = fitting.FirstOrDefault(v => AutoInstallOf(plugin, own, v).AutoInstall);
        if (installable != null) return (package, installable, null, null);
        if (fitting.Count > 0)
        {
            var auto = AutoInstallOf(plugin, own, fitting[0]);
            return (null, null, "needs-setup", $"needs setup in code{(auto.Reason != null ? $": {auto.Reason}" : "")}");
        }
        return (null, null, "incompatible", $"no version of it in {string.Join(" and ", ranges)} runs on this server");
    }

    /// <summary>The marketplace's plugins that provide a capability (<c>GET /plugins?kind=server&amp;provides=</c>); none when it cannot say.</summary>
    private async Task<List<string>> CapabilityProvidersAsync(string capability, CancellationToken cancellationToken)
    {
        try
        {
            var body = await GetJsonAsync($"{Url}{ConsoleMarketplace.MarketplaceApiPath}/plugins?{PlatformQuery()}&provides={Uri.EscapeDataString(capability)}",
                cancellationToken);
            return (body?["items"] as JsonArray)?.OfType<JsonObject>().Select(i => Str(i, "name")).OfType<string>().Where(QdServerPlugins.IsValidName).ToList() ?? [];
        }
        catch (ConsoleMarketplaceException)
        {
            return [];
        }
    }

    /// <summary>Carries out the plan's installs and updates in order; a failure stops there, naming what was installed.</summary>
    private async Task RunStepsAsync(List<PlanStep> steps, ConsoleMarketplaceActor actor, List<ServerPluginInstalledItem> installed, CancellationToken cancellationToken)
    {
        foreach (var step in steps)
        {
            try
            {
                var (plugin, own, target) = await PrepareAsync(step.Item.Name, step.Item.Version, cancellationToken);
                var current = RecordOf(Str(plugin, "name")!);
                var record = await InstallPackageAsync(plugin, own, target, actor, cancellationToken);
                if (step.Action == "install" || current?.Auto == true) record.Auto = true;
                if (current != null)
                {
                    _plugins.Save(_plugins.Records().Select(r => r.Name == record.Name ? record : r).ToList());
                    if (LoadedOf(current.Name)?.Version != current.Version) DeleteVersion(current.Package, current.Version);
                    SyncRestart(record.Name, $"Update {record.Name} {current.Version} -> {record.Version}");
                    await ChangedAsync("update", record, actor, current.Version);
                }
                else
                {
                    _plugins.Save([.. _plugins.Records().Where(r => r.Name != record.Name), record]);
                    SyncRestart(record.Name, $"Install {record.Name} {record.Version} (required by {string.Join(", ", step.Item.RequiredBy)})");
                    await ChangedAsync("install", record, actor, null);
                }
                installed.Add(new ServerPluginInstalledItem(record.Name, record.Version));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var status = ex is ConsoleMarketplaceException d ? d.Status : 500;
                var message = ex is ConsoleMarketplaceException ? ex.Message
                    : ex is IOException or UnauthorizedAccessException && PluginsFolder.ErrorFor(ex, _plugins.Dir, FolderHint) is { } folder ? folder
                    : $"install failed: {ex.Message}";
                var done = installed.Count > 0 ? $"; installed before it: {string.Join(", ", installed.Select(i => $"{i.Name}@{i.Version}"))}" : "";
                throw new ConsoleMarketplaceException(status, $"{step.Item.Name} (required by {string.Join(", ", step.Item.RequiredBy)}): {message}{done}",
                    details: new JsonObject
                    {
                        ["code"] = "dependency-failed",
                        ["failed"] = step.Item.Name,
                        ["installed"] = new JsonArray([.. installed.Select(i => (JsonNode)new JsonObject { ["name"] = i.Name, ["version"] = i.Version })]),
                    });
            }
        }
    }

    /// <summary>A plan as the body of a 409.</summary>
    private static JsonNode? PlanJson(ServerPluginPlan plan) => System.Text.Json.JsonSerializer.SerializeToNode(plan);
}

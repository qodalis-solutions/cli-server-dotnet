using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin plugins search|info|installed|install|update|remove: server plugins from the plugin store (NuGet packages loaded at the next start)
public sealed partial class CliAdminCommandProcessor
{
    private static ICliCommandProcessor[] ServerPluginProcessors(ServerPluginMarketplace marketplace, IServiceProvider services) =>
    [
        new ServerPluginsSearchProcessor(marketplace),
        new ServerPluginsInfoProcessor(marketplace),
        new ServerPluginsInstalledProcessor(marketplace, services),
        new ServerPluginsInstallProcessor(marketplace, services),
        new ServerPluginsUpdateProcessor(marketplace, services),
        new ServerPluginsRemoveProcessor(marketplace, services),
    ];

    /// <summary><c>jobs@1.2.0</c> -> name and version (a scoped package keeps its leading <c>@</c>).</summary>
    private static (string Name, string? Version) PluginSpec(string text)
    {
        var at = text.LastIndexOf('@');
        return at > 0 ? (text[..at], text[(at + 1)..]) : (text, null);
    }

    private static string? Str(JsonNode? node, string key) => Text(node?[key]);

    private static CliCommandParameterDescriptor ForceParam(string what) => new()
    {
        Name = "force", Description = $"{what} even when installed plugins require it", Type = CommandParameterType.Boolean,
    };

    /// <summary>After a change: the restart callout and action, or the line saying none is needed.</summary>
    private static void WriteRestart(ICliOutput output, InstalledServerPlugin r, List<CliAction> actions, bool canRestart)
    {
        if (r.RestartRequired == true)
        {
            output.Callout("warning", RestartText, title: RestartTitle);
            if (canRestart) actions.Add(RestartAction);
        }
        else output.Info("No restart needed: the server already runs this.");
    }

    /// <summary>The plugins installed or updated with the one asked for, as an info line.</summary>
    private static void WriteWithIt(ICliOutput output, InstalledServerPlugin r)
    {
        var with = (r.Installed ?? []).Where(i => i.Name != r.Name).ToList();
        if (with.Count > 0) output.Info($"With the plugins it requires: {string.Join(", ", with.Select(i => $"{i.Name} {i.Version}"))}.");
    }

    /// <summary>A plugin's status in the plugin store (<c>installed</c>, <c>update available</c>, <c>installable</c>, <c>blocked</c>, <c>in code</c>) and its detail.</summary>
    internal static (string Status, string Detail) ServerStoreStatus(JsonObject p)
    {
        var update = BoolOf(p["updateAvailable"]);
        if (p["installed"] is JsonObject code && Str(code, "source") == "code")
            return ("in code", $"added in code{(Str(code, "version") is { } cv ? $" {cv}" : "")}{(update ? ", newer version in the plugin store" : "")}");
        if (Str(p["platform"], "installed") is { } installed) return (update ? "update available" : "installed", $"installed {installed}");
        if (BoolOf(p["allowed"])) return ("installable", "");
        return ("blocked", $"{Str(p, "blockedReason")}{(Str(p, "autoInstallReason") is { } why ? $" ({why})" : "")}");
    }

    /// <summary>This platform first when the plugin has a package for it, then the others.</summary>
    private static string[] PlatformsOf(JsonObject p) =>
        (p["platform"] is JsonObject ? new[] { ServerPluginMarketplace.Platform } : [])
            .Concat((p["otherPlatforms"] as JsonArray)?.Select(Text).OfType<string>().Where(x => x != ServerPluginMarketplace.Platform) ?? [])
            .ToArray();

    /// <summary>Tones of the plan's actions.</summary>
    private static readonly Dictionary<string, string> PlanActionTones = new()
    {
        ["install"] = CliTones.Info,
        ["update"] = CliTones.Info,
        ["remove"] = CliTones.Warning,
        ["keep"] = CliTones.Success,
        ["capability"] = CliTones.Muted,
        ["optional"] = CliTones.Muted,
        ["requires it"] = CliTones.Warning,
        ["conflict"] = CliTones.Error,
    };

    /// <summary>The rows of the plan table Plugin, Action, Version, From, Detail: the plugin first, then what comes with it.</summary>
    internal static List<object?[]> PlanRows(ServerPluginPlan plan, string? from = null)
    {
        var rows = new List<object?[]> { new object?[] { plan.Plugin.Name, plan.Action, plan.Plugin.Version, from ?? "", "" } };
        rows.AddRange(plan.Install.Select(i => new object?[] { i.Name, "install", i.Version, "", $"required by {string.Join(", ", i.RequiredBy)} ({i.Range})" }));
        rows.AddRange(plan.Update.Select(u => new object?[] { u.Name, "update", u.Version, u.From ?? "", $"required by {string.Join(", ", u.RequiredBy)} ({u.Range})" }));
        rows.AddRange(plan.Satisfied.Select(s => new object?[] { s.Name, "keep", s.Version, "", $"{s.Range}, {(s.Source == "marketplace" ? "plugin store" : s.Source)}" }));
        rows.AddRange(plan.Capabilities.Select(c => new object?[]
            { c.Capability, "capability", null, "", c.ProvidedBy.Count > 0 ? $"provided by {string.Join(", ", c.ProvidedBy)}" : "nobody provides it" }));
        rows.AddRange(plan.Optional.Select(o => new object?[] { o.Name, "optional", o.Version, "", o.Installed ? $"used ({o.Range})" : $"not installed ({o.Range})" }));
        rows.AddRange(plan.Dependents.Select(d => new object?[] { d.Name, "requires it", d.Version, "", d.Range }));
        rows.AddRange(plan.Conflicts.Select(c => new object?[] { c.Id, "conflict", c.Found, "", c.Message }));
        return rows;
    }

    /// <summary>The plan as a table Plugin, Action (status), Version, From, Detail: the plugin first, then what comes with it.</summary>
    private static void WritePlan(ICliOutput output, ServerPluginPlan plan, string? from = null) =>
        output.Table(PlanRows(plan, from), [Col.Text("Plugin"), Col.Status("Action", PlanActionTones), Col.Text("Version"), Col.Text("From"), Col.Text("Detail")]);

    /// <summary>Whether the plan does more than the change asked for (other plugins installed, updated, kept, affected).</summary>
    private static bool PlanInvolvesOthers(ServerPluginPlan plan) =>
        plan.Install.Count + plan.Update.Count + plan.Satisfied.Count + plan.Capabilities.Count + plan.Optional.Count + plan.Dependents.Count
        + plan.Conflicts.Count > 0;

    /// <summary>One line per conflict, or the dependents of a removal.</summary>
    internal static string PlanProblems(ServerPluginPlan plan)
    {
        if (plan.Conflicts.Count > 0) return string.Join('\n', plan.Conflicts.Select(c => c.Message));
        if (plan.Dependents.Count > 0)
            return $"Installed plugins require it: {string.Join(", ", plan.Dependents.Select(d => $"{d.Name} ({d.Range})"))}; --force removes it anyway.";
        return "The plugin store refuses it.";
    }

    /// <summary>The installed version of a plugin from the plugin store (the From column of an update).</summary>
    private static string? InstalledVersion(IServiceProvider services, string name) =>
        services.GetService<QdServerPlugins>()?.Records().FirstOrDefault(r => r.Name == name)?.Version;

    /// <summary>
    /// The plan before a change: <c>Plan</c> null when it cannot be read (the change itself then says why). With
    /// <c>--dry-run</c>: the plan table, a callout and <c>Exit</c> (1 when it cannot be done as is).
    /// </summary>
    private static async Task<(ServerPluginPlan? Plan, int? Exit)> Preview(ICliOutput output, CliProcessCommand command, ServerPluginMarketplace marketplace,
        IServiceProvider services, string action, string name, string? version, CancellationToken cancellationToken)
    {
        if (Flag(command, "dry-run"))
        {
            return (null, await StoreCall(output, async () =>
            {
                var plan = await marketplace.PlanAsync(action, name, version, cancellationToken);
                if (Flag(command, "json"))
                {
                    output.Text(RouteJsonText(plan));
                    return plan.Ok ? 0 : 1;
                }
                WritePlan(output, plan, plan.Action == "update" ? InstalledVersion(services, plan.Plugin.Name) : null);
                if (plan.Ok) output.Callout("info", "Nothing was changed (--dry-run).", title: "The plan can be carried out");
                else output.Callout("danger", PlanProblems(plan), title: "The plan cannot be carried out as is");
                return plan.Ok ? 0 : 1;
            }));
        }
        try
        {
            return (await marketplace.PlanAsync(action, name, version, cancellationToken), null);
        }
        catch (ConsoleMarketplaceException)
        {
            return (null, null);
        }
    }

    private sealed class ServerPluginsSearchProcessor(ServerPluginMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "search";
        public override string Description { get; set; } =
            "Searches the plugin store's server plugins: this server's package, version, platforms, whether it can be installed";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "platform",
                Description = $"Whose plugins: {string.Join(", ", ServerPluginMarketplace.PlatformFilters)} (default this: the ones for this server)",
                Type = CommandParameterType.String,
            },
            JsonParam,
        ];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin plugins search jobs", "Server plugins about jobs"),
            new("admin plugins search --platform=all", "Every server plugin, also the ones for other platforms"),
        ];

        /// <summary>
        /// Output v2: a table Plugin, Package, Version, Platforms (tags), Publisher, Verified (bool), Status (status),
        /// Detail; each row opens <c>admin plugins info &lt;name&gt;</c>; <c>&lt;n&gt; of &lt;total&gt; shown</c> when the store has more.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var query = string.Join(' ', QdValueHelpers.GetPositionals(command));
            var platform = command.Args.TryGetValue("platform", out var raw) && raw != null ? raw.ToString() : null;
            var result = await marketplace.SearchAsync(query, pageSize: 50, platform: platform, cancellationToken: cancellationToken);
            if (Flag(command, "json"))
            {
                output.Text(result.ToJsonString(Json));
                return 0;
            }
            var items = (result["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (items.Count == 0)
            {
                output.Info(query.Length > 0 ? $"No server plugins match \"{query}\"." : "The plugin store lists no server plugins.");
                return 0;
            }
            var rows = items.Select(p =>
            {
                var (status, detail) = ServerStoreStatus(p);
                var platformInfo = p["platform"] as JsonObject;
                var publisher = p["publisher"] as JsonObject;
                return new object?[]
                {
                    Str(p, "name"),
                    Str(platformInfo, "package") ?? $"(not for {ServerPluginMarketplace.Platform})",
                    Str(platformInfo, "latest"),
                    PlatformsOf(p),
                    Str(publisher, "name"),
                    BoolOf(publisher?["verified"]),
                    status,
                    detail,
                };
            }).ToList();
            output.Table(rows,
            [
                Col.Text("Plugin"), Col.Text("Package"), Col.Text("Version"), Col.Tags("Platforms"), Col.Text("Publisher"), Col.Bool("Verified"),
                Col.Status("Status", StoreStatusTones), Col.Text("Detail"),
            ], new CliTableOptions { RowCommand = row => $"admin plugins info {((object?[])row)[0]}" });
            var total = result["total"] is JsonValue t && t.TryGetValue<int>(out var n) ? n : items.Count;
            if (total > items.Count) output.Info($"{items.Count} of {total} shown");
            return 0;
        });
    }

    private sealed class ServerPluginsInfoProcessor(ServerPluginMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "info";
        public override string Description { get; set; } =
            "Shows a server plugin of the plugin store: this server's package, the versions, what each needs, whether it is installed";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin plugins info weather", "The weather plugin in the plugin store")];

        /// <summary>
        /// Output v2: a heading (the title), a key-value Plugin, Package, Latest, Installed, Status (status), Detail,
        /// Publisher, Verified (bool), Platforms (tags), Description; a table of this server's versions Version,
        /// Published (datetime), Server (the range it needs), Requires, Allowed (bool), Reason; actions by its state.
        /// <c>--json</c>: <c>GET /server/marketplace/plugins/{name}</c>.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one plugin: admin plugins info <name>");
                return 1;
            }
            var p = await marketplace.DetailsAsync(words[0], cancellationToken);
            if (Flag(command, "json"))
            {
                output.Text(RouteJsonText(p));
                return 0;
            }
            var (status, detail) = ServerStoreStatus(p);
            var name = Str(p, "name") ?? words[0];
            var platformInfo = p["platform"] as JsonObject;
            var publisher = p["publisher"] as JsonObject;
            var installed = p["installed"] as JsonObject;
            output.Heading(Str(p, "title") ?? name, icon: CliIcons.Plug);
            var entries = new List<KeyValuePair<string, object?>>
            {
                Entry("Plugin", name),
                Entry("Package", Str(platformInfo, "package") ?? $"(not for {ServerPluginMarketplace.Platform})"),
                Entry("Latest", Str(platformInfo, "latest") ?? "-"),
                Entry("Installed", installed != null
                    ? $"{Str(installed, "version") ?? "unknown version"}{(Str(installed, "source") == "code" ? " (added in code)" : "")}"
                    : "no"),
                Entry("Status", CliTyped.Status(status, StoreStatusTones)),
            };
            if (detail.Length > 0) entries.Add(Entry("Detail", detail));
            entries.Add(Entry("Publisher", Str(publisher, "name") ?? "-"));
            entries.Add(Entry("Verified", CliTyped.Bool(BoolOf(publisher?["verified"]))));
            entries.Add(Entry("Platforms", CliTyped.Tags(PlatformsOf(p))));
            if (Str(p, "description") is { Length: > 0 } description) entries.Add(Entry("Description", description));
            output.KeyValue(entries);
            var versions = (p["versions"] as JsonArray)?.OfType<JsonObject>()
                .Where(v => (Str(v, "platform") ?? ServerPluginMarketplace.Platform) == ServerPluginMarketplace.Platform).ToList() ?? [];
            if (versions.Count > 0)
            {
                output.Heading("Versions", level: 2);
                output.Table(versions.Select(v => new object?[]
                {
                    Str(v, "version"),
                    Str(v, "publishedAt"),
                    Str(v, "serverRange"),
                    v["requires"] is JsonObject requires && requires.Count > 0 ? string.Join(", ", requires.Select(r => $"{r.Key} {Text(r.Value)}")) : "",
                    !(v["allowed"] is JsonValue a && a.TryGetValue<bool>(out var allowed) && !allowed),
                    Str(v, "blockedReason") ?? "",
                }), [Col.Text("Version"), Col.DateTime("Published"), Col.Code("Server"), Col.Text("Requires"), Col.Bool("Allowed"), Col.Text("Reason")]);
            }
            var actions = new List<CliAction>();
            if (installed == null && BoolOf(p["allowed"])) actions.Add(new CliAction { Label = "Install", Command = $"admin plugins install {name}" });
            if (installed != null && Str(installed, "source") == "marketplace")
            {
                if (BoolOf(p["updateAvailable"])) actions.Add(new CliAction { Label = "Update", Command = $"admin plugins update {name}" });
                actions.Add(new CliAction { Label = "Show", Command = $"admin plugins show {name}" });
                actions.Add(new CliAction { Label = "Remove", Command = $"admin plugins remove {name}", Tone = CliTones.Error });
            }
            WriteActions(output, actions);
            return 0;
        });
    }

    private sealed class ServerPluginsInstalledProcessor(ServerPluginMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "installed";
        public override string Description { get; set; } =
            "Lists the server plugins installed from the plugin store: package, version, status (loaded, pending restart, failed)";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>
        /// Output v2: an info line (count, plugin store, install mode), a table Plugin, Package, Version, Update (bool:
        /// update available), Status (status), Error, Installed (datetime), By (each row opens <c>admin plugins show
        /// &lt;name&gt;</c>); a callout per plugin needing settings, one for the changes waiting for a restart; actions
        /// Update &lt;name&gt; for each update, Configure &lt;name&gt;, Restart.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var plugins = (await marketplace.InstalledAsync(checkUpdates: true, cancellationToken)).ToList();
            if (Flag(command, "json"))
            {
                output.Text(ToJson(plugins));
                return 0;
            }
            if (plugins.Count == 0)
            {
                output.Info($"No server plugins installed from the plugin store ({marketplace.Url}, install: {marketplace.Install}; admin plugins search <query> finds some).");
                return 0;
            }
            output.Info($"{plugins.Count} server plugin(s) from {marketplace.Url} (install: {marketplace.Install})");
            output.Table(plugins.Select(p => new object?[]
            {
                p.Name, p.Package, p.Version, p.UpdateAvailable == true, p.Status, p.Error ?? "",
                IsoTime(p.InstalledAt),
                string.IsNullOrEmpty(p.InstalledBy) ? "-" : p.InstalledBy,
            }),
            [
                Col.Text("Plugin"), Col.Text("Package"), Col.Text("Version"), Col.Bool("Update"),
                Col.Status("Status", PluginStatusTones), Col.Text("Error"), Col.DateTime("Installed"), Col.Text("By"),
            ], new CliTableOptions { RowCommand = row => $"admin plugins show {((object?[])row)[0]}" });
            var actions = plugins.Where(p => p.UpdateAvailable == true)
                .Select(p => new CliAction { Label = $"Update {p.Name}", Command = $"admin plugins update {p.Name}" }).ToList();
            foreach (var p in plugins.Where(x => x.Status == "needs-configuration"))
            {
                output.Callout("warning", NeedsConfigurationText(p.Name, p.Settings, p.Missing), title: $"{p.Name} needs configuration");
                if (p.Settings != null) actions.Add(new CliAction { Label = $"Configure {p.Name}", Command = $"config get {p.Settings}" });
            }
            var waiting = plugins.Where(p => p.Status is "pending" or "removed").ToList();
            if (waiting.Count > 0)
            {
                output.Callout("warning", $"{string.Join(", ", waiting.Select(p => p.Name))}: {RestartText}", title: RestartTitle);
                if (CanRestart(services)) actions.Add(RestartAction);
            }
            WriteActions(output, actions);
            return 0;
        });
    }

    private sealed class ServerPluginsInstallProcessor(ServerPluginMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "install";
        public override string Description { get; set; } =
            "Installs a server plugin from the plugin store (this server's package, the newest compatible version or name@version) with the plugins it requires; runs after a restart";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.PluginsInstall];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "no-deps", Description = "Install the plugin alone, not the plugins it requires (it waits for them)", Type = CommandParameterType.Boolean,
            },
            DryRunParam,
            YesParam("Install"),
            JsonParam,
        ];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin plugins install weather", "The newest compatible version"),
            new("admin plugins install jobs@1.0.0-beta.31", "A given version"),
            new("admin plugins install store --dry-run", "What would be installed with it"),
            new("admin plugins install store --no-deps", "Without the plugins it requires"),
        ];

        /// <summary>
        /// Output v2: the plan table when other plugins come with it; the confirm <c>Install &lt;name&gt; &lt;version&gt;[
        /// with &lt;n&gt; other plugin(s)]?</c> (default yes: a request that cannot answer installs); a progress done with
        /// <c>Installed ...</c> (failed with the refusal); info lines for what came with it; the restart callout and action.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one plugin: admin plugins install <name>[@version]");
                return 1;
            }
            var (name, version) = PluginSpec(words[0]);
            var noDeps = Flag(command, "no-deps") || (command.Args.TryGetValue("deps", out var deps) && deps?.ToString() is "False" or "false");
            ServerPluginPlan? plan = null;
            if (!noDeps)
            {
                var (p, exit) = await Preview(output, command, marketplace, services, "install", name, version, cancellationToken);
                if (exit != null) return exit.Value;
                plan = p;
            }
            else if (Flag(command, "dry-run"))
            {
                output.Info("Installed alone (--no-deps): nothing else is installed with it. Nothing was changed (--dry-run).");
                return 0;
            }
            var asJson = Flag(command, "json");
            if (plan is { Ok: true })
            {
                if (!asJson && PlanInvolvesOthers(plan)) WritePlan(output, plan);
                var others = plan.Install.Count;
                var question = $"Install {plan.Plugin.Name}{(plan.Plugin.Version != null ? $" {plan.Plugin.Version}" : "")}{(others > 0 ? $" with {others} other plugin(s)" : "")}?";
                if (!await Confirmed(output, command, question, defaultYes: true))
                {
                    output.Info("Not installed.");
                    return 0;
                }
            }
            var (r, failed) = await UnderProgress(output, $"Installing {words[0]} ...",
                () => marketplace.InstallPluginAsync(name, version, TerminalActor(services), new ServerPluginChangeOptions { Dependencies = !noDeps }, cancellationToken),
                x => $"Installed {x.Name}: {x.Package}@{x.Version}.", asJson, ConflictHint);
            if (failed) return 1;
            if (asJson)
            {
                output.Text(RouteJsonText(r));
                return 0;
            }
            WriteWithIt(output, r!);
            if (noDeps && r!.Requires is { Count: > 0 }) output.Info($"Not installed with it (--no-deps): {string.Join(", ", r.Requires.Keys)}.");
            var actions = new List<CliAction>();
            WriteRestart(output, r!, actions, CanRestart(services));
            WriteActions(output, actions);
            return 0;
        }
    }

    private sealed class ServerPluginsUpdateProcessor(ServerPluginMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "update";
        public override string Description { get; set; } =
            "Updates an installed server plugin to the newest compatible version (or name@version) with what it requires; refused when installed plugins need the current version, unless --force; runs after a restart";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.PluginsInstall];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [ForceParam("Update it"), DryRunParam, YesParam("Update"), JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin plugins update weather", "To the newest compatible version"),
            new("admin plugins update store --dry-run", "What would be updated with it"),
        ];

        /// <summary>
        /// Output v2: the plan table when other plugins are involved; the confirm <c>Update &lt;name&gt; from &lt;a&gt; to
        /// &lt;b&gt;[ with &lt;n&gt; other plugin(s)]?</c> (default yes) when it changes anything; a progress done with
        /// <c>Updated ...</c>; the restart callout and action. Already current: the progress says so.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one plugin: admin plugins update <name>[@version]");
                return 1;
            }
            var (name, version) = PluginSpec(words[0]);
            var force = Flag(command, "force");
            var (plan, exit) = await Preview(output, command, marketplace, services, "update", name, version, cancellationToken);
            if (exit != null) return exit.Value;
            var asJson = Flag(command, "json");
            var current = plan != null ? InstalledVersion(services, plan.Plugin.Name) : null;
            if (plan != null && plan.Plugin.Version != current && (plan.Ok || force))
            {
                if (!asJson && PlanInvolvesOthers(plan)) WritePlan(output, plan, current);
                var others = plan.Install.Count + plan.Update.Count;
                var question = $"Update {plan.Plugin.Name} from {current} to {plan.Plugin.Version}{(others > 0 ? $" with {others} other plugin(s)" : "")}?";
                if (!await Confirmed(output, command, question, defaultYes: true))
                {
                    output.Info("Not updated.");
                    return 0;
                }
            }
            var (r, failed) = await UnderProgress(output, $"Updating {words[0]} ...",
                () => marketplace.UpdatePluginAsync(name, version, TerminalActor(services), new ServerPluginChangeOptions { Force = force }, cancellationToken),
                x => x.Changed == false ? $"{x.Name} is already at {x.Version}." : $"Updated {x.Name} from {x.PreviousVersion} to {x.Version}.", asJson);
            if (failed) return 1;
            if (asJson)
            {
                output.Text(RouteJsonText(r));
                return 0;
            }
            if (r!.Changed == false) return 0;
            WriteWithIt(output, r);
            var actions = new List<CliAction>();
            WriteRestart(output, r, actions, CanRestart(services));
            WriteActions(output, actions);
            return 0;
        }
    }

    private sealed class ServerPluginsRemoveProcessor(ServerPluginMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override string Command { get; set; } = "remove";
        public override IEnumerable<string>? Aliases { get; set; } = ["uninstall"];
        public override string Description { get; set; } =
            "Removes a server plugin installed from the plugin store after a confirm (--yes skips it; refused while installed plugins require it, unless --force); it runs until a restart";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.PluginsInstall];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [ForceParam("Remove it (and do not ask)"), DryRunParam, YesParam("Remove"), JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin plugins remove weather", "Asks, then removes it"),
            new("admin plugins remove contacts --dry-run", "Which installed plugins require it"),
            new("admin plugins remove weather --yes", "Without asking"),
        ];

        /// <summary>
        /// Output v2: the plan table when installed plugins require it; the confirm <c>Remove the server plugin &lt;name&gt;
        /// &lt;version&gt;?</c> (flag <c>yes</c>, also <c>-y</c> and <c>--force</c>; no default) when the removal can be
        /// done; the result line; the restart callout and action.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one plugin: admin plugins remove <name>");
                return 1;
            }
            var force = Flag(command, "force");
            var (plan, exit) = await Preview(output, command, marketplace, services, "remove", words[0], null, cancellationToken);
            if (exit != null) return exit.Value;
            if (plan != null && (plan.Ok || force))
            {
                if (!Flag(command, "json") && PlanInvolvesOthers(plan)) WritePlan(output, plan);
                var question = $"Remove the server plugin {plan.Plugin.Name}{(plan.Plugin.Version != null ? $" {plan.Plugin.Version}" : "")}?";
                if (!await Confirmed(output, command, question, alsoYes: ["force"]))
                {
                    output.Info("Not removed.");
                    return 0;
                }
            }
            return await StoreCall(output, async () =>
            {
                var r = await marketplace.RemovePluginAsync(words[0], TerminalActor(services), new ServerPluginChangeOptions { Force = force });
                if (Flag(command, "json"))
                {
                    output.Text(RouteJsonText(r));
                    return 0;
                }
                output.Success($"Removed {r.Name} ({r.Package}@{r.Version}).");
                var actions = new List<CliAction>();
                WriteRestart(output, r, actions, CanRestart(services));
                WriteActions(output, actions);
                return 0;
            });
        }
    }
}

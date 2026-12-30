using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin console list|search|info|config|install|update|remove: Console plugins from the plugin store
public sealed partial class CliAdminCommandProcessor
{
    /// <summary>Who runs the command: the signed-in caller, else <c>anonymous</c> (a server without sign-in).</summary>
    private static ConsoleMarketplaceActor TerminalActor(IServiceProvider services) =>
        services.GetService<IHttpContextAccessor>().GetQdPrincipal() is { } principal
            ? new ConsoleMarketplaceActor(principal.UserId, principal.UserName)
            : ConsoleMarketplaceActor.Anonymous;

    private static readonly CliCommandParameterDescriptor ConfigParam = new()
    {
        Name = "config",
        Description = "The values of the plugin's settings, a JSON object: --config '{\"refreshSeconds\":60}'",
        Type = CommandParameterType.String,
    };

    /// <summary>
    /// <c>--config</c>: a JSON object (text, or already parsed by the client); null when absent. Throws 400 when it is
    /// not one.
    /// </summary>
    private static JsonObject? ConfigArg(CliProcessCommand command)
    {
        if (!command.Args.TryGetValue("config", out var raw) || raw == null) return null;
        JsonNode? value = null;
        try
        {
            value = raw switch
            {
                JsonElement { ValueKind: JsonValueKind.String } e => JsonNode.Parse(e.GetString()!),
                JsonElement e => JsonNode.Parse(e.GetRawText()),
                JsonNode node => node.DeepClone(),
                string text => JsonNode.Parse(text),
                _ => null,
            };
        }
        catch (JsonException)
        {
        }
        return value as JsonObject
            ?? throw new ConsoleMarketplaceException(400, "invalid --config: use a JSON object, e.g. --config '{\"key\":\"value\"}'");
    }

    /// <summary>A setting's value as printed: strings as they are, anything else as JSON.</summary>
    private static string SettingText(JsonNode? value) => value switch
    {
        null => "(none)",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => value.ToJsonString(Compact),
    };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary><c>required; min 5; max 3600; pattern x; one of a, b</c>, or empty.</summary>
    private static string RuleText(ConsolePluginSetting s)
    {
        var v = s.Validation;
        if (v == null) return "";
        return string.Join("; ", new[]
        {
            v.Required == true ? "required" : "",
            v.Min is { } min ? $"min {min.ToString(CultureInfo.InvariantCulture)}" : "",
            v.Max is { } max ? $"max {max.ToString(CultureInfo.InvariantCulture)}" : "",
            v.Pattern != null ? $"pattern {v.Pattern}" : "",
            v.Options is { Count: > 0 } options ? $"one of {string.Join(", ", options)}" : "",
        }.Where(r => r.Length > 0));
    }

    /// <summary>The settings table: Key (code), Value, Type, Default, Rule, Changed (bool).</summary>
    private static void WriteSettings(ICliOutput output, ConsolePluginInfo info) =>
        output.Table(info.Settings.Select(s => new object?[] { s.Key, SettingText(s.Value), s.Type, SettingText(s.Default), RuleText(s), !s.IsDefault }),
            [Col.Code("Key"), Col.Text("Value"), Col.Text("Type"), Col.Text("Default"), Col.Text("Rule"), Col.Bool("Changed")]);

    /// <summary>The warnings of an install or update (settings ignored), as one callout.</summary>
    private static void WriteWarnings(ICliOutput output, IReadOnlyList<string>? warnings)
    {
        if (warnings is { Count: > 0 }) output.Callout("warning", string.Join('\n', warnings), title: "Warning");
    }

    /// <summary>The status of a Console plugin in the plugin store (as <c>admin plugins search</c>) and its detail.</summary>
    private static (string Status, string Detail) ConsoleStoreStatus(JsonObject p)
    {
        string status, detail;
        var update = BoolOf(p["updateAvailable"]);
        if (p["installed"] is JsonObject code && Text(code["source"]) == "code")
        {
            status = "in code";
            detail = $"added in code{(Text(code["version"]) is { } v ? $" {v}" : "")}{(update ? ", newer version in the plugin store" : "")}";
        }
        else if (p["installed"] is JsonObject installed)
        {
            status = update ? "update available" : "installed";
            detail = $"installed {Text(installed["version"])}";
        }
        else
        {
            var allowed = BoolOf(p["allowed"]);
            status = allowed ? "installable" : "blocked";
            detail = allowed ? "" : Text(p["blockedReason"]) ?? "";
        }
        if (p["requires"] is JsonObject requires && !BoolOf(requires["installed"]))
            detail = $"{(detail.Length > 0 ? $"{detail}; " : "")}needs server plugin {Text(requires["serverPackage"])}";
        return (status, detail);
    }

    /// <summary>The store entry's <c>Installed</c> value: <c>&lt;version&gt;[ (added in code)]</c>, or <c>no</c>.</summary>
    private static string InstalledText(JsonObject? installed) => installed != null
        ? $"{Text(installed["version"]) ?? "unknown version"}{(Text(installed["source"]) == "code" ? " (added in code)" : "")}"
        : "no";

    private sealed class ConsoleProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly ConsoleListProcessor _list;

        public ConsoleProcessor(ConsoleMarketplace marketplace, IServiceProvider services)
        {
            _list = new ConsoleListProcessor(marketplace);
            Processors =
            [
                _list,
                new ConsoleSearchProcessor(marketplace),
                new ConsoleInfoProcessor(marketplace),
                new ConsoleConfigProcessor(marketplace),
                new ConsoleInstallProcessor(marketplace, services),
                new ConsoleUpdateProcessor(marketplace, services),
                new ConsoleRemoveProcessor(marketplace, services),
            ];
        }

        public override string Command { get; set; } = "console";
        // The command's old name
        public override string Description { get; set; } =
            "Console plugins from the plugin store: list the installed ones, search, info, config, install, update, remove";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            _list.HandleOutputAsync(command, output, cancellationToken);
    }

    private sealed class ConsoleListProcessor(ConsoleMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "list";
        public override IEnumerable<string>? Aliases { get; set; } = ["ls"];
        public override string Description { get; set; } = "Lists the Console plugins installed from the plugin store: page id, package, version, who installed them";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>
        /// Output v2: an info line (count, plugin store, install mode), a table ID, Package, Version, Update (bool),
        /// Installed (datetime), By (each row opens <c>admin console info &lt;name&gt;</c>); actions Update &lt;name&gt; per update.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var plugins = await marketplace.InstalledAsync(checkUpdates: true, cancellationToken);
            if (Flag(command, "json"))
            {
                output.Text(ToJson(plugins));
                return 0;
            }
            if (plugins.Count == 0)
            {
                output.Info($"No Console plugins installed (plugin store {marketplace.Url}, install: {marketplace.Install}; admin console search <query> finds some).");
                return 0;
            }
            output.Info($"{plugins.Count} Console plugin(s) from {marketplace.Url} (install: {marketplace.Install})");
            output.Table(plugins.Select(p => new object?[]
            {
                p.Id, p.Name, p.Version, p.UpdateAvailable == true, IsoTime(p.InstalledAt), string.IsNullOrEmpty(p.InstalledBy) ? "-" : p.InstalledBy,
            }), [Col.Text("ID"), Col.Text("Package"), Col.Text("Version"), Col.Bool("Update"), Col.DateTime("Installed"), Col.Text("By")],
                new CliTableOptions { RowCommand = row => $"admin console info {((object?[])row)[1]}" });
            WriteActions(output, plugins.Where(p => p.UpdateAvailable == true)
                .Select(p => new CliAction { Label = $"Update {p.Name}", Command = $"admin console update {p.Name}" }).ToList());
            return 0;
        });
    }

    private sealed class ConsoleSearchProcessor(ConsoleMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "search";
        public override string Description { get; set; } = "Searches the plugin store's Console plugins: package, version, publisher, whether it can be installed";
        public override string? Module { get; set; } = ModuleName;
        public override bool? AcceptsRawInput => true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin console search tickets", "Console plugins about tickets")];

        /// <summary>
        /// Output v2: a table Package, Version, Publisher, Verified (bool), Status (status), Detail (each row opens
        /// <c>admin console info &lt;name&gt; --store</c>); <c>&lt;n&gt; of &lt;total&gt; shown</c> when the store has more.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var query = string.Join(' ', QdValueHelpers.GetPositionals(command));
            var result = await marketplace.SearchAsync(query, pageSize: 50, cancellationToken: cancellationToken);
            if (Flag(command, "json"))
            {
                output.Text(result.ToJsonString(Json));
                return 0;
            }
            var items = (result["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (items.Count == 0)
            {
                output.Info(query.Length > 0 ? $"No Console plugins match \"{query}\"." : "The plugin store lists no Console plugins.");
                return 0;
            }
            output.Table(items.Select(p =>
            {
                var (status, detail) = ConsoleStoreStatus(p);
                return new object?[]
                {
                    Text(p["name"]), Text(p["version"]) ?? Text(p["latest"]), Text(p["publisher"]?["name"]), BoolOf(p["publisher"]?["verified"]), status, detail,
                };
            }), [Col.Text("Package"), Col.Text("Version"), Col.Text("Publisher"), Col.Bool("Verified"), Col.Status("Status", StoreStatusTones), Col.Text("Detail")],
                new CliTableOptions { RowCommand = row => $"admin console info {((object?[])row)[0]} --store" });
            var total = result["total"] is JsonValue t && t.TryGetValue<double>(out var n) ? n : items.Count;
            if (total > items.Count) output.Info($"{items.Count} of {total.ToString(CultureInfo.InvariantCulture)} shown");
            return 0;
        });
    }

    private sealed class ConsoleInstallProcessor(ConsoleMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "install";
        public override string Description { get; set; } = "Installs a Console plugin from the plugin store (the newest version this Console runs, or name@version)";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.ConsoleInstall];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin console install @qodalis/console-module-jobs", "The newest version"),
            new("admin console install @acme/console-plugin-tickets@1.2.0", "A given version"),
            new("admin console install @acme/console-plugin-tickets --config '{\"refreshSeconds\":60}'", "With values for its settings"),
        ];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [ConfigParam, JsonParam];

        /// <summary>
        /// Output v2: a progress <c>Installing &lt;spec&gt; ...</c> done with <c>Installed &lt;name&gt;@&lt;version&gt;: the
        /// Console page "&lt;title&gt;" (/x/&lt;id&gt;).</c> (failed with the refusal); the warnings as a callout; actions
        /// Settings, Info.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one package: admin console install <name>[@version]");
                return 1;
            }
            var spec = words[0];
            var at = spec.LastIndexOf('@');
            var (name, version) = at > 0 ? (spec[..at], spec[(at + 1)..]) : (spec, null);
            var config = ConfigArg(command);
            var asJson = Flag(command, "json");
            var (plugin, failed) = await UnderProgress(output, $"Installing {spec} ...",
                () => marketplace.InstallPluginAsync(name, version, TerminalActor(services), config, cancellationToken),
                p => $"Installed {p.Name}@{p.Version}: the Console page \"{p.Title}\" (/x/{p.Id}).", asJson);
            if (failed) return 1;
            if (asJson)
            {
                output.Text(RouteJsonText(plugin));
                return 0;
            }
            WriteWarnings(output, plugin!.Warnings);
            var actions = new List<CliAction>();
            if (plugin.HasConfig) actions.Add(new CliAction { Label = "Settings", Command = $"admin console config {plugin.Name}" });
            actions.Add(new CliAction { Label = "Info", Command = $"admin console info {plugin.Name}" });
            WriteActions(output, actions);
            return 0;
        });
    }

    private sealed class ConsoleUpdateProcessor(ConsoleMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "update";
        public override string Description { get; set; } =
            "Updates an installed Console plugin to the newest version this Console runs (settings the new version still accepts are kept)";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.ConsoleInstall];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [ConfigParam, JsonParam];

        /// <summary>
        /// Output v2: a progress <c>Updating &lt;name&gt; ...</c> done with <c>Updated &lt;name&gt; from &lt;a&gt; to &lt;b&gt;.</c>
        /// or <c>&lt;name&gt; is already at &lt;v&gt;, the newest version.[ Its settings were changed.]</c>; the settings dropped
        /// and the warnings as callouts; action Settings. <c>--json</c>: the route's payload.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one package: admin console update <name>");
                return 1;
            }
            var config = ConfigArg(command);
            var applied = config is { Count: > 0 } ? " Its settings were changed." : "";
            var asJson = Flag(command, "json");
            var (result, failed) = await UnderProgress(output, $"Updating {words[0]} ...",
                () => marketplace.UpdatePluginAsync(words[0], null, TerminalActor(services), config, cancellationToken),
                r => r.Changed
                    ? $"Updated {r.Plugin.Name} from {r.PreviousVersion} to {r.Plugin.Version}."
                    : $"{r.Plugin.Name} is already at {r.Plugin.Version}, the newest version.{applied}", asJson);
            if (failed) return 1;
            if (asJson)
            {
                // As PUT /console/marketplace/installed/{name}: the plugin, configDropped, then warnings
                var plugin = JsonSerializer.SerializeToNode(result!.Plugin, RouteJson)!.AsObject();
                var warnings = plugin["warnings"];
                plugin.Remove("warnings");
                plugin["configDropped"] = new JsonArray(result.ConfigDropped.Select(k => (JsonNode?)k).ToArray());
                if (warnings != null) plugin["warnings"] = warnings;
                output.Text(plugin.ToJsonString(RouteJson));
                return 0;
            }
            if (!result!.Changed) return 0;
            if (result.ConfigDropped.Count > 0)
                output.Callout("warning", $"Settings dropped (the new version no longer accepts them): {string.Join(", ", result.ConfigDropped)}");
            WriteWarnings(output, result.Plugin.Warnings);
            if (result.Plugin.HasConfig) output.Actions([new CliAction { Label = "Settings", Command = $"admin console config {result.Plugin.Name}" }]);
            return 0;
        });
    }

    private sealed class ConsoleRemoveProcessor(ConsoleMarketplace marketplace, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override string Command { get; set; } = "remove";
        public override IEnumerable<string>? Aliases { get; set; } = ["uninstall"];
        public override string Description { get; set; } = "Removes an installed Console plugin after a confirm (--yes skips it): its page, its files and its settings";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.ConsoleInstall];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [YesParam("Remove"), JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin console remove @acme/console-plugin-tickets", "Asks, then removes it"),
            new("admin console remove @acme/console-plugin-tickets --yes", "Without asking"),
        ];

        /// <summary>
        /// Output v2: the confirm <c>Remove the Console plugin &lt;name&gt;@&lt;version&gt; (the page &lt;id&gt;) and its
        /// settings?</c> (flag <c>yes</c>, also <c>-y</c>; no default) when it is installed, then a success line.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one package: admin console remove <name>");
                return 1;
            }
            // Asked only when it is installed: otherwise the removal says why it cannot
            if (marketplace.RecordOf(words[0]) is { } record
                && !await Confirmed(output, command, $"Remove the Console plugin {record.Name}@{record.Version} (the page {record.Id}) and its settings?"))
            {
                output.Info("Not removed.");
                return 0;
            }
            var plugin = await marketplace.RemovePluginAsync(words[0], TerminalActor(services));
            if (Flag(command, "json"))
            {
                output.Text(RouteJsonText(plugin));
                return 0;
            }
            output.Success($"Removed {plugin.Name}@{plugin.Version} (the page {plugin.Id}).");
            return 0;
        });
    }

    private sealed class ConsoleInfoProcessor(ConsoleMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "info";
        public override string Description { get; set; } =
            "Shows an installed Console plugin: version, page, files, and its settings with their values; --store: the plugin store's entry and versions";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "store", Description = "The plugin store's entry (versions, publisher), installed or not", Type = CommandParameterType.Boolean,
            },
            JsonParam,
        ];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin console info @acme/console-plugin-tickets", "The plugin and its settings"),
            new("admin console info @acme/console-plugin-tickets --store", "Its versions in the plugin store"),
        ];

        /// <summary>
        /// Output v2: a heading <c>&lt;name&gt;@&lt;version&gt;</c>, a key-value Page, Installed (datetime), By, Files
        /// (tags); the settings (heading, table, info how to change one) or <c>Settings: none</c>; actions Settings,
        /// Update, Remove. <c>--store</c>: the plugin store's entry.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one package: admin console info <name>");
                return 1;
            }
            if (Flag(command, "store")) return await Store(words[0], Flag(command, "json"), output, cancellationToken);
            var info = await marketplace.PluginInfoAsync(words[0], cancellationToken);
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(info, Compact));
                return 0;
            }
            var p = info.Plugin;
            output.Heading($"{p.Name}@{p.Version}", icon: CliIcons.Plug);
            var entries = new List<KeyValuePair<string, object?>>
            {
                Entry("Page", $"{p.Title} (/x/{p.Id})"),
                Entry("Installed", new CliTyped(IsoTime(p.InstalledAt), CliColumnTypes.DateTime)),
                Entry("By", string.IsNullOrEmpty(p.InstalledBy) ? "-" : p.InstalledBy),
                Entry("Files", CliTyped.Tags(info.Files.Select(f => $"{f.File} ({f.Size} bytes)"))),
            };
            if (info.Settings.Count == 0) entries.Add(Entry("Settings", "none"));
            output.KeyValue(entries);
            if (info.Settings.Count > 0)
            {
                output.Heading($"Settings (version {info.ConfigVersion})", level: 2);
                WriteSettings(output, info);
                output.Info($"Change one: config set {ConsolePluginConfigs.ProviderId}.{p.Id}.<key> <value>");
            }
            var actions = new List<CliAction>();
            if (info.Settings.Count > 0) actions.Add(new CliAction { Label = "Settings", Command = $"admin console config {p.Name}" });
            actions.Add(new CliAction { Label = "Update", Command = $"admin console update {p.Name}" });
            actions.Add(new CliAction { Label = "Remove", Command = $"admin console remove {p.Name}", Tone = CliTones.Error });
            output.Actions(actions);
            return 0;
        });

        /// <summary>
        /// <c>--store</c>: a heading (the title), a key-value Package, Latest, Installed, Status (status), Detail,
        /// Publisher, Verified; a table of the versions Version, Published (datetime), Allowed (bool), Reason; action
        /// Install when it can be. <c>--json</c>: <c>GET /console/marketplace/plugins/{name}</c>.
        /// </summary>
        private async Task<int> Store(string name, bool asJson, ICliOutput output, CancellationToken cancellationToken)
        {
            var p = await marketplace.DetailsAsync(name, cancellationToken);
            if (asJson)
            {
                output.Text(RouteJsonText(p));
                return 0;
            }
            var (status, detail) = ConsoleStoreStatus(p);
            var package = Text(p["name"]) ?? name;
            output.Heading(Text(p["title"]) ?? package, icon: CliIcons.Plug);
            var entries = new List<KeyValuePair<string, object?>>
            {
                Entry("Package", package),
                Entry("Latest", Text(p["latest"]) ?? "-"),
                Entry("Installed", InstalledText(p["installed"] as JsonObject)),
                Entry("Status", CliTyped.Status(status, StoreStatusTones)),
            };
            if (detail.Length > 0) entries.Add(Entry("Detail", detail));
            entries.Add(Entry("Publisher", Text(p["publisher"]?["name"]) ?? "-"));
            entries.Add(Entry("Verified", CliTyped.Bool(BoolOf(p["publisher"]?["verified"]))));
            output.KeyValue(entries);
            var versions = (p["versions"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (versions.Count > 0)
            {
                output.Heading("Versions", level: 2);
                output.Table(versions.Select(v => new object?[]
                {
                    Text(v["version"]),
                    Text(v["publishedAt"]),
                    !(v["allowed"] is JsonValue a && a.TryGetValue<bool>(out var allowed) && !allowed),
                    Text(v["blockedReason"]) ?? "",
                }), [Col.Text("Version"), Col.DateTime("Published"), Col.Bool("Allowed"), Col.Text("Reason")]);
            }
            if (p["installed"] is not JsonObject && BoolOf(p["allowed"]))
                output.Actions([new CliAction { Label = "Install", Command = $"admin console install {package}" }]);
            return 0;
        }
    }

    private sealed class ConsoleConfigProcessor(ConsoleMarketplace marketplace) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "config";
        public override IEnumerable<string>? Aliases { get; set; } = ["settings"];
        public override string Description { get; set; } =
            "Shows an installed Console plugin's settings and their values (they live in the config provider console-plugins: change them with config set)";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin console config @acme/console-plugin-tickets", "Its settings")];

        /// <summary>
        /// Output v2: a heading <c>&lt;name&gt; settings</c>, the settings table, a callout info saying where they live and
        /// how to change one; actions Show in config, Change. <c>--json</c>: <c>{ values, version }</c> as
        /// <c>GET .../installed/{name}/config</c>.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => StoreCall(output, async () =>
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one package: admin console config <name>");
                return 1;
            }
            if (Flag(command, "json"))
            {
                output.Text(RouteJsonText(await marketplace.PluginConfigAsync(words[0], cancellationToken)));
                return 0;
            }
            var info = await marketplace.PluginInfoAsync(words[0], cancellationToken);
            var p = info.Plugin;
            if (info.Settings.Count == 0)
            {
                output.Info($"{p.Name} has no settings.");
                return 0;
            }
            var provider = ConsolePluginConfigs.ProviderId;
            var section = $"{provider}.{p.Id}";
            output.Heading($"{p.Name} settings", icon: CliIcons.Key);
            WriteSettings(output, info);
            output.Callout("info",
                $"They live in the config provider {provider}, section {p.Id} (version {info.ConfigVersion}): config set {section}.<key> <value> changes one, config reset {section}.<key> restores its default.",
                title: "Changing them");
            output.Actions(
            [
                new CliAction { Label = "Show in config", Command = $"config get {section}" },
                new CliAction { Label = "Change", Command = $"config set {section}.{info.Settings[0].Key} <value>" },
            ]);
            return 0;
        });
    }
}

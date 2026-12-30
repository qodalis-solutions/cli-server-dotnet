using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin plugins show <id>: one plugin as the Console's plugin page shows it
public sealed partial class CliAdminCommandProcessor
{
    /// <summary>What a plugin in <c>needs-configuration</c> needs: the settings, how to save them, the restart.</summary>
    private static string NeedsConfigurationText(string name, string? settings, IReadOnlyList<string>? missing)
    {
        var list = missing is { Count: > 0 } ? string.Join(", ", missing) : "its required settings";
        var how = settings != null ? $"config set {settings}.<section>.<key> <value>" : "config set";
        return $"{name} loaded without its commands: {list} need a value. Save them ({how}), then restart the server.";
    }

    /// <summary><c>{ a: '&gt;=1', b: '*' }</c> -> <c>a &gt;=1, b *</c>; empty when none.</summary>
    private static string RequiresText(IReadOnlyDictionary<string, string>? requires) =>
        requires is { Count: > 0 } ? string.Join(", ", requires.Select(r => $"{r.Key} {r.Value}")) : "";

    /// <summary>
    /// <c>admin plugins show &lt;id&gt;</c>: its command module (enabled or disabled, commands), how it loaded this start
    /// (status, source, settings provider, dependencies) and, installed from the plugin store, its install record. The
    /// same services as <c>GET /plugins/{id}</c>, <c>GET /plugins/installed</c> and <c>GET /server/marketplace/installed</c>.
    /// </summary>
    private sealed class PluginsShowProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "show";
        public override IEnumerable<string>? Aliases { get; set; } = ["get"];
        public override string Description { get; set; } =
            "Shows a plugin: version, source, status, commands, dependencies, its settings provider; actions to configure, enable or disable it";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin plugins show weather", "The weather plugin")];

        /// <summary>
        /// Output v2: a heading (<c>&lt;name&gt; &lt;version&gt;</c>), a key-value (the fields it has), a callout for a
        /// plugin that needs configuration, other plugins, a restart or failed, and actions Configure, Enable/Disable,
        /// Dependencies, Restart, Remove. <c>--json</c>: <c>{ module, plugin, installed }</c>. Exit 1 for an unknown id.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error("Error: name one plugin: admin plugins show <id>");
                return Task.FromResult(1);
            }
            var id = words[0];
            var module = services.GetRequiredService<ModuleRegistry>().GetById(id);
            var serverPlugins = services.GetService<QdServerPlugins>();
            var states = serverPlugins?.States() ?? [];
            var state = states.FirstOrDefault(s => string.Equals(s.Name, id, StringComparison.OrdinalIgnoreCase) || s.Package == id)
                ?? (module != null ? states.FirstOrDefault(s => string.Equals(s.Name, module.Id, StringComparison.OrdinalIgnoreCase)) : null);
            var marketplace = services.GetService<ServerPluginMarketplace>();
            var record = marketplace == null || serverPlugins == null
                ? null
                : serverPlugins.Records().FirstOrDefault(r =>
                    string.Equals(r.Name, id, StringComparison.OrdinalIgnoreCase) || r.Package == id || (state != null && r.Name == state.Name));
            var installed = record != null ? marketplace!.View(record) : null;
            if (module == null && state == null && installed == null)
            {
                output.Error($"Error: unknown plugin: {id} (admin plugins lists the command modules, admin plugins installed the plugins from the plugin store)");
                return Task.FromResult(1);
            }
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject
                {
                    ["module"] = module == null ? null : JsonSerializer.SerializeToNode(module, Json),
                    ["plugin"] = state == null ? null : JsonSerializer.SerializeToNode(state, RouteJson),
                    ["installed"] = installed == null ? null : JsonSerializer.SerializeToNode(installed, RouteJson),
                }.ToJsonString(RouteJson));
                return Task.FromResult(0);
            }

            var name = state?.Name ?? installed?.Name ?? module!.Id;
            var version = installed?.Version ?? state?.Version ?? module?.Version;
            if (string.IsNullOrEmpty(version)) version = null;
            // The status of the plugin: the store record's (it knows pending and removed), else this start's
            var status = installed?.Status ?? state?.Status;
            var settings = installed?.Settings ?? state?.Settings;
            var missing = installed?.Missing ?? state?.Missing;
            var error = installed?.Error ?? state?.Error;
            var graph = serverPlugins != null ? PluginDependencyGraph.Of(states, services.GetService<QdInstalledPlugins>()?.All ?? []) : null;
            var node = graph?.Nodes.FirstOrDefault(n => n.Id == name && n.Status != "missing");
            var dependents = installed?.Dependents ?? state?.Dependents
                ?? (graph != null ? graph.Edges.Where(e => e.To == name && e.Kind != "optional").Select(e => e.From).Distinct().ToList() : []);
            var requires = RequiresText(installed?.Requires ?? state?.Requires);

            output.Heading($"{name}{(version != null ? $" {version}" : "")}", icon: CliIcons.Plug);
            var entries = new List<KeyValuePair<string, object?>>();
            if (installed != null && !string.IsNullOrEmpty(installed.Title) && installed.Title != name) entries.Add(Entry("Title", installed.Title));
            else if (module != null && module.Name != name) entries.Add(Entry("Name", module.Name));
            if (status != null) entries.Add(Entry("Status", CliTyped.Status(status, PluginStatusTones)));
            entries.Add(Entry("Source", SourceText(installed != null ? "marketplace" : state?.Source ?? node?.Source ?? "code")));
            if ((installed?.Package ?? state?.Package) is { Length: > 0 } package) entries.Add(Entry("Package", package));
            if (module != null)
            {
                entries.Add(Entry("Module", CliTyped.Status(module.Enabled ? "enabled" : "disabled", ModuleTones)));
                entries.Add(Entry("Commands", CliTyped.Tags(module.Processors)));
                if (!string.IsNullOrEmpty(module.Author)) entries.Add(Entry("Author", module.Author));
            }
            var description = installed?.Description ?? module?.Description;
            if (!string.IsNullOrEmpty(description)) entries.Add(Entry("Description", description));
            entries.Add(Entry("Settings", settings != null ? $"config get {settings}" : "none"));
            if (requires.Length > 0) entries.Add(Entry("Requires", requires));
            entries.Add(Entry("Required by", dependents.Count > 0 ? string.Join(", ", dependents) : "none"));
            if (installed != null)
            {
                entries.Add(Entry("Installed", new CliTyped(IsoTime(installed.InstalledAt), CliColumnTypes.DateTime)));
                entries.Add(Entry("By", string.IsNullOrEmpty(installed.InstalledBy) ? "-" : installed.InstalledBy));
                if (!string.IsNullOrEmpty(installed.LoadedVersion) && installed.LoadedVersion != installed.Version)
                    entries.Add(Entry("Running", installed.LoadedVersion));
            }
            if (!string.IsNullOrEmpty(error)) entries.Add(Entry("Error", error));
            output.KeyValue(entries);

            var actions = new List<CliAction>();
            if (settings != null) actions.Add(new CliAction { Label = "Configure", Command = $"config get {settings}" });
            var needsRestart = false;
            switch (status)
            {
                case "needs-configuration":
                    output.Callout("warning", NeedsConfigurationText(name, settings, missing), title: "Needs configuration");
                    needsRestart = true;
                    break;
                case "needs-dependencies":
                    output.Callout("warning", $"A plugin it requires is missing, incompatible or did not load: admin plugins deps {name} shows which.",
                        title: "Needs other plugins");
                    break;
                case "failed":
                    output.Callout("danger", error ?? "The last start could not load it.", title: "Failed to load");
                    break;
                case "pending":
                    output.Callout("warning", $"Installed or updated: {version} runs after a restart (admin restart, or the Console).", title: RestartTitle);
                    needsRestart = true;
                    break;
                case "removed":
                    output.Callout("warning", "Removed: it runs until the server restarts (admin restart, or the Console).", title: RestartTitle);
                    needsRestart = true;
                    break;
            }
            if (module != null && !string.Equals(module.Id, ModuleName, StringComparison.OrdinalIgnoreCase))
            {
                actions.Add(module.Enabled
                    ? new CliAction { Label = "Disable", Command = $"admin plugins disable {module.Id}", Tone = CliTones.Warning }
                    : new CliAction { Label = "Enable", Command = $"admin plugins enable {module.Id}" });
            }
            if (node != null || requires.Length > 0 || dependents.Count > 0)
                actions.Add(new CliAction { Label = "Dependencies", Command = $"admin plugins deps {name}" });
            if (needsRestart && CanRestart(services)) actions.Add(RestartAction);
            if (installed != null && installed.Status != "removed")
                actions.Add(new CliAction { Label = "Remove", Command = $"admin plugins remove {installed.Name}", Tone = CliTones.Error });
            WriteActions(output, actions);
            return Task.FromResult(0);
        }
    }
}

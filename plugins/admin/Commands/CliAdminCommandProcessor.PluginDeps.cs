using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin plugins deps [id]: the plugins' dependencies (as the Node server)
public sealed partial class CliAdminCommandProcessor
{
    /// <summary>
    /// <c>admin plugins deps [id]</c>: the dependencies of a plugin (what it requires, each with its status, and what
    /// requires it), or every plugin with dependencies and a summary of the problems.
    /// </summary>
    private sealed class PluginsDepsProcessor(Func<PluginDependencyGraph> graph) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "deps";
        public override IEnumerable<string>? Aliases { get; set; } = ["dependencies"];
        public override string Description { get; set; } =
            "Plugin dependencies: what a plugin requires (with the status of each) and what requires it; without an id, every plugin with dependencies and the problems";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin plugins deps", "Every plugin with dependencies, and the problems"),
            new("admin plugins deps users-efcore", "What users-efcore requires and what requires it"),
        ];

        /// <summary><c>contacts &gt;=1.2</c>, <c>users (before)</c>: what an edge asks for.</summary>
        private static string Wanted(PluginDependencyGraphEdge e)
        {
            var what = e.Kind == "capability" ? e.Capability ?? e.To : e.To;
            return $"{what}{(e.Range != null && e.Range != "*" ? $" {e.Range}" : "")}{(e.Order == "before" ? " (before)" : "")}";
        }

        /// <summary><c>1.3.0</c>, <c>smtp</c> (the provider of a capability), the message of a problem, or empty.</summary>
        private static string DetailOf(PluginDependencyGraphEdge e)
        {
            if (e.Status != "ok") return e.Message ?? "";
            if (e.Kind == "capability") return e.To;
            return e.Version ?? "";
        }

        /// <summary>Exit code 1 for an error (an unknown plugin, more than one id).</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var g = graph();
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count > 1)
            {
                output.Error("Error: name one plugin: admin plugins deps [id]");
                return Task.FromResult(1);
            }
            if (words.Count == 0)
            {
                All(g, Flag(command, "json"), output);
                return Task.FromResult(0);
            }
            if (!One(g, words[0], Flag(command, "json"), output))
            {
                output.Error($"Error: unknown plugin: {words[0]} (admin plugins deps lists them)");
                return Task.FromResult(1);
            }
            return Task.FromResult(0);
        }

        /// <summary>
        /// Output v2: a heading (the plugin and its version), a key-value Status (status), Source, Required by, and a
        /// table Dependency, Kind, Status (status), Detail. False for an unknown plugin.
        /// </summary>
        private static bool One(PluginDependencyGraph g, string id, bool asJson, ICliOutput output)
        {
            var node = g.Nodes.FirstOrDefault(n => n.Id == id || n.Package == id);
            if (node == null || node.Status == "missing") return false;
            var edges = g.Edges.Where(e => e.From == node.Id).ToList();
            var dependents = g.Edges.Where(e => e.To == node.Id && e.Kind != "optional").Select(e => e.From).Distinct().ToList();
            if (asJson)
            {
                output.Text(new System.Text.Json.Nodes.JsonObject
                {
                    ["node"] = node.ToJson(),
                    ["dependencies"] = new System.Text.Json.Nodes.JsonArray([.. edges.Select(e => (System.Text.Json.Nodes.JsonNode)e.ToJson())]),
                    ["dependents"] = new System.Text.Json.Nodes.JsonArray([.. dependents.Select(d => (System.Text.Json.Nodes.JsonNode)d)]),
                }.ToJsonString(Json));
                return true;
            }
            output.Heading($"{node.Id}{(node.Version != null ? $" {node.Version}" : "")}", icon: CliIcons.Plug);
            output.KeyValue(
            [
                Entry("Status", CliTyped.Status(node.Status, PluginStatusTones)),
                Entry("Source", SourceText(node.Source)),
                Entry("Required by", dependents.Count > 0 ? string.Join(", ", dependents) : "none"),
            ]);
            // Requires, then capabilities, then optional ones
            string[] order = ["requires", "capability", "optional"];
            var sorted = edges.OrderBy(e => Array.IndexOf(order, e.Kind)).ToList();
            if (sorted.Count == 0)
            {
                output.Text("Requires nothing.");
                return true;
            }
            output.Table(sorted.Select(e => new object?[] { Wanted(e), e.Kind, e.Status, DetailOf(e) }),
                [Col.Text("Dependency"), Col.Text("Kind"), Col.Status("Status", DependencyStatusTones), Col.Text("Detail")]);
            return true;
        }

        /// <summary>
        /// Output v2: a table Plugin, Version, Status (status), Requires, Required by (each row opens <c>admin plugins
        /// deps &lt;id&gt;</c>), then a callout: warning with one line per plugin that needs others, or success.
        /// </summary>
        private static void All(PluginDependencyGraph g, bool asJson, ICliOutput output)
        {
            if (asJson)
            {
                output.Text(g.ToJson().ToJsonString(Json));
                return;
            }
            var involved = g.Nodes.Where(n => n.Status != "missing" && g.Edges.Any(e => e.From == n.Id || (e.To == n.Id && e.Kind != "optional"))).ToList();
            if (involved.Count == 0)
            {
                output.Info("No plugin declares dependencies.");
                return;
            }
            var rows = involved.Select(n =>
            {
                var requires = g.Edges.Where(e => e.From == n.Id && e.Kind != "optional").ToList();
                var dependents = g.Edges.Where(e => e.To == n.Id && e.Kind != "optional").Select(e => e.From).Distinct().ToList();
                return new object?[]
                {
                    n.Id,
                    n.Version ?? "-",
                    n.Status,
                    requires.Count > 0 ? string.Join(", ", requires.Select(e => $"{Wanted(e)}{(e.Status == "ok" ? "" : $" ({e.Status})")}")) : "-",
                    dependents.Count > 0 ? string.Join(", ", dependents) : "-",
                };
            }).ToList();
            output.Table(rows,
                [Col.Text("Plugin"), Col.Text("Version"), Col.Status("Status", PluginStatusTones), Col.Text("Requires"), Col.Text("Required by")],
                new CliTableOptions { RowCommand = row => $"admin plugins deps {((object?[])row)[0]}" });
            var problems = involved.Where(n => n.Status == "needs-dependencies").ToList();
            if (problems.Count == 0)
            {
                output.Callout("success", "No dependency problems.");
                return;
            }
            output.Callout("warning", string.Join('\n', problems.Select(n =>
            {
                var bad = g.Edges.Where(e => e.From == n.Id && e.Kind != "optional" && e.Status != "ok").ToList();
                return $"{n.Id}: {(bad.Count > 0 ? string.Join(", ", bad.Select(e => $"{Wanted(e)} ({e.Status})")) : "a dependency did not load")}";
            })), title: $"{problems.Count} plugin(s) need other plugins");
        }
    }

    /// <summary>Tones of a plugin's status (<c>loaded</c>, <c>needs-dependencies</c>, ...).</summary>
    internal static readonly Dictionary<string, string> PluginStatusTones = new()
    {
        ["loaded"] = CliTones.Success,
        ["pending"] = CliTones.Warning,
        ["needs-configuration"] = CliTones.Warning,
        ["needs-dependencies"] = CliTones.Warning,
        ["failed"] = CliTones.Error,
        ["skipped"] = CliTones.Muted,
        ["removed"] = CliTones.Muted,
        ["disabled"] = CliTones.Muted,
    };

    /// <summary>Tones of a dependency's status.</summary>
    internal static readonly Dictionary<string, string> DependencyStatusTones = new()
    {
        ["ok"] = CliTones.Success,
        ["missing"] = CliTones.Error,
        ["incompatible"] = CliTones.Error,
        ["not-loaded"] = CliTones.Warning,
        ["cycle"] = CliTones.Error,
        ["invalid"] = CliTones.Error,
    };
}

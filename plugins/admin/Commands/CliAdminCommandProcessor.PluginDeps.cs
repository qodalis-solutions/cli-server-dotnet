using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Plugin.Admin.Services;

namespace Qodalis.Cli.Plugin.Admin.Commands;

// admin plugins deps [id]: the plugins' dependencies (as the Node server)
public sealed partial class CliAdminCommandProcessor
{
    /// <summary>
    /// <c>admin plugins deps [id]</c>: the dependencies of a plugin (what it requires, each with its status, and what
    /// requires it), or every plugin with dependencies and a summary of the problems.
    /// </summary>
    private sealed class PluginsDepsProcessor(Func<PluginDependencyGraph> graph) : CliCommandProcessor, ICliCommandProcessor
    {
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

        /// <summary><c>ok (1.3.0)</c>, <c>ok: smtp</c>, <c>missing: needs contacts: not installed</c>.</summary>
        private static string StatusOf(PluginDependencyGraphEdge e)
        {
            if (e.Status != "ok") return e.Message != null ? $"{e.Status}: {e.Message}" : e.Status;
            if (e.Kind == "capability") return $"ok: {e.To}";
            return e.Version != null ? $"ok ({e.Version})" : "ok";
        }

        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(Run(command).Text);

        /// <summary>The text, exit code 1 with the error style for an error (an unknown plugin, more than one id).</summary>
        Task<ICliStructuredResponse?> ICliCommandProcessor.HandleStructuredAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        {
            var (text, error) = Run(command);
            var response = new Qodalis.Cli.Services.CliResponseBuilder();
            response.WriteText(text, error ? "error" : null);
            response.SetExitCode(error ? 1 : 0);
            return Task.FromResult<ICliStructuredResponse?>(response.Build());
        }

        private (string Text, bool Error) Run(CliProcessCommand command)
        {
            var g = graph();
            var words = CliValueHelpers.GetPositionals(command);
            if (words.Count > 1) return ("Error: name one plugin: admin plugins deps [id]", true);
            if (words.Count == 0) return (All(g, Flag(command, "json")), false);
            return One(g, words[0], Flag(command, "json")) is { } text ? (text, false) : ($"Error: unknown plugin: {words[0]} (admin plugins deps lists them)", true);
        }

        /// <summary>Null for an unknown plugin.</summary>
        private static string? One(PluginDependencyGraph g, string id, bool asJson)
        {
            var node = g.Nodes.FirstOrDefault(n => n.Id == id || n.Package == id);
            if (node == null || node.Status == "missing") return null;
            var output = g.Edges.Where(e => e.From == node.Id).ToList();
            var dependents = g.Edges.Where(e => e.To == node.Id && e.Kind != "optional").Select(e => e.From).Distinct().ToList();
            if (asJson)
            {
                return new System.Text.Json.Nodes.JsonObject
                {
                    ["node"] = node.ToJson(),
                    ["dependencies"] = new System.Text.Json.Nodes.JsonArray([.. output.Select(e => (System.Text.Json.Nodes.JsonNode)e.ToJson())]),
                    ["dependents"] = new System.Text.Json.Nodes.JsonArray([.. dependents.Select(d => (System.Text.Json.Nodes.JsonNode)d)]),
                }.ToJsonString(Json);
            }
            var lines = new List<string> { $"{node.Id}{(node.Version != null ? $" {node.Version}" : "")} ({node.Status}, {node.Source ?? "-"})" };
            var width = output.Count > 0 ? output.Max(e => Wanted(e).Length) : 0;
            foreach (var (kind, title) in new[] { ("requires", "Requires"), ("capability", "Capabilities"), ("optional", "Optional") })
            {
                var edges = output.Where(e => e.Kind == kind).ToList();
                if (edges.Count == 0) continue;
                lines.Add($"{title}:");
                lines.AddRange(edges.Select(e => $"  {Wanted(e).PadRight(width)}  {StatusOf(e)}"));
            }
            if (output.Count == 0) lines.Add("Requires nothing.");
            lines.Add($"Required by: {(dependents.Count > 0 ? string.Join(", ", dependents) : "none")}");
            return string.Join('\n', lines);
        }

        private static string All(PluginDependencyGraph g, bool asJson)
        {
            if (asJson) return g.ToJson().ToJsonString(Json);
            var involved = g.Nodes.Where(n => n.Status != "missing" && g.Edges.Any(e => e.From == n.Id || (e.To == n.Id && e.Kind != "optional"))).ToList();
            if (involved.Count == 0) return "No plugin declares dependencies.";
            var rows = involved.Select(n =>
            {
                var requires = g.Edges.Where(e => e.From == n.Id && e.Kind != "optional").ToList();
                var dependents = g.Edges.Where(e => e.To == n.Id && e.Kind != "optional").Select(e => e.From).Distinct().ToList();
                return new[]
                {
                    n.Id,
                    n.Version ?? "-",
                    n.Status,
                    requires.Count > 0 ? string.Join(", ", requires.Select(e => $"{Wanted(e)}{(e.Status == "ok" ? "" : $" ({e.Status})")}")) : "-",
                    dependents.Count > 0 ? string.Join(", ", dependents) : "-",
                };
            }).ToList();
            var problems = involved.Where(n => n.Status == "needs-dependencies").ToList();
            var summary = problems.Count > 0
                ? new[] { $"{problems.Count} plugin(s) need other plugins:" }.Concat(problems.Select(n =>
                {
                    var bad = g.Edges.Where(e => e.From == n.Id && e.Kind != "optional" && e.Status != "ok").ToList();
                    return $"  {n.Id}: {(bad.Count > 0 ? string.Join(", ", bad.Select(e => $"{Wanted(e)} ({e.Status})")) : "a dependency did not load")}";
                })).ToList()
                : ["No dependency problems."];
            return string.Join('\n', new[] { AdminFormat.Table(["Plugin", "Version", "Status", "Requires", "Required by"], rows) }.Concat(summary));
        }
    }
}

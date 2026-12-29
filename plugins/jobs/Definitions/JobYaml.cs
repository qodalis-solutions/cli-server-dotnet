using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>A job read from YAML: its definition in canonical form, the line of its document and the warnings of its validation (errors make the document unreadable).</summary>
public sealed record JobYamlDocument(string Name, JsonObject Definition, int Line, IReadOnlyList<JobIssue> Issues);

/// <summary>What <see cref="JobYaml.Read"/> gives: the jobs of the documents without errors and every error. A document with errors has no entry in <c>Jobs</c>.</summary>
public sealed record JobYamlResult(IReadOnlyList<JobYamlDocument> Jobs, IReadOnlyList<YamlProblem> Errors);

/// <summary>
/// Job definitions as YAML (contract section 17, rules of section 8): the reader, the writer and their keys. The scalar rules, positions, error shape and the byte-exact writer are the shared
/// core of the abstractions (<see cref="YamlTreeReader"/>, <see cref="YamlWriterCore"/>); this class knows the document of a job (snake_case keys, the order of <see cref="JobDefinitionModel.Keys"/>).
/// </summary>
public static class JobYaml
{
    public const int MaxYamlBytes = 256 * 1024;

    private static readonly string[] RunOrderCommand = ["type", "commands", "continueOnError"];
    private static readonly string[] RunOrderHttp = ["type", "method", "url", "headers", "body", "expectStatus"];
    private static readonly string[] RunOrderFlow = ["type", "flow", "input", "wait"];
    private static readonly string[] RunOrderStep = ["type", "with"];

    private static string[] RunOrder(string type) => type switch
    {
        "command" => RunOrderCommand,
        "http" => RunOrderHttp,
        "flow" => RunOrderFlow,
        _ => RunOrderStep,
    };

    // ------------------------------------------------------------------------------------------------ reading

    /// <summary>
    /// Reads YAML (or JSON) into job definitions: <c>Jobs</c> in canonical form and <c>Errors</c> with line and column. <paramref name="context"/> says what the flows plugin gives
    /// (the registry of actions) or that the check is deferred (a file read at startup).
    /// </summary>
    public static JobYamlResult Read(string text, RunKindContext? context = null)
    {
        var reader = new Reader(context ?? new RunKindContext());
        var jobs = reader.Run(text);
        return new JobYamlResult(jobs, reader.Problems);
    }

    private sealed class Reader(RunKindContext context) : YamlTreeReader
    {
        public IReadOnlyList<YamlProblem> Problems { get; private set; } = [];

        public List<JobYamlDocument> Run(string source)
        {
            var jobs = ReadDocuments(source, MaxYamlBytes, ReadDocument);
            Problems = DistinctErrors();
            return jobs;
        }

        private static YamlPos PositionOf(Dictionary<string, YamlPos> positions, string field, YamlPos fallback)
        {
            for (var path = field; path.Length > 0; path = path.Contains('.') ? path[..path.LastIndexOf('.')] : "")
                if (positions.TryGetValue(path, out var found)) return found;
            return fallback;
        }

        private JobYamlDocument? ReadDocument(YNode root)
        {
            if (root is not YMap map)
            {
                Error(At(root), "invalid_type", "a job is a map");
                return null;
            }
            var start = Errors.Count;
            var docStart = FirstKey(map);
            var positions = new Dictionary<string, YamlPos>(StringComparer.Ordinal);
            var definition = new JsonObject();
            foreach (var entry in Entries(map))
            {
                var key = YamlNames.SnakeToCamel(entry.Key);
                if (!JobDefinitionModel.Keys.Contains(key) || YamlNames.CamelToSnake(key) != entry.Key)
                {
                    Error(At(entry.KeyNode), "unknown_key", $"{entry.Key} is not a key of a job");
                    continue;
                }
                positions[key] = At(entry.Value);
                definition[key] = key switch
                {
                    "run" => ReadRun(entry.Value, positions),
                    "retry" => ReadRetry(entry.Value, positions),
                    _ => ToJson(entry.Value),
                };
            }
            if (Errors.Count > start) return null;
            var canonical = JobDefinitionModel.Canonicalize(definition);
            var warnings = new List<JobIssue>();
            foreach (var issue in JobDefinitionModel.Validate(canonical, context))
            {
                if (issue.Severity == "error") Error(PositionOf(positions, issue.Field, docStart), issue.Code, issue.Message, issue.Field);
                else warnings.Add(issue);
            }
            if (Errors.Count > start) return null;
            return new JobYamlDocument((string)canonical["name"]!, canonical, docStart.Line, warnings);
        }

        private JsonNode? ReadRetry(YNode node, Dictionary<string, YamlPos> positions)
        {
            if (node is not YMap map) return ToJson(node);
            var output = new JsonObject();
            foreach (var entry in Entries(map))
            {
                if (!JobDefinitionModel.RetryKeys.Contains(entry.Key))
                {
                    Error(At(entry.KeyNode), "unknown_key", $"{entry.Key} is not a key of retry");
                    continue;
                }
                positions[$"retry.{entry.Key}"] = At(entry.Value);
                output[entry.Key] = ToJson(entry.Value);
            }
            return output;
        }

        private JsonNode? ReadRun(YNode node, Dictionary<string, YamlPos> positions)
        {
            if (node is not YMap map) return ToJson(node);
            var entries = Entries(map);
            var typeAt = entries.FindIndex(e => e.Key == "type");
            var type = typeAt >= 0 && entries[typeAt].Value is YScalar scalar ? scalar.Value : null;
            var allowed = !string.IsNullOrEmpty(type) ? JobDefinitionModel.RunKeys(type).Select(YamlNames.CamelToSnake).ToList() : null;
            var output = new JsonObject();
            foreach (var entry in entries)
            {
                var key = YamlNames.SnakeToCamel(entry.Key);
                if (allowed != null && !allowed.Contains(entry.Key))
                {
                    Error(At(entry.KeyNode), "unknown_key", $"{entry.Key} is not a setting of a {type} job");
                    continue;
                }
                positions[$"run.{key}"] = At(entry.Value);
                // The settings of a step type (with), the input of a flow, headers and the body are data: they keep their keys as written
                output[key] = ToJson(entry.Value);
            }
            return output;
        }
    }

    // ------------------------------------------------------------------------------------------------ writing

    private static YamlOrdered RunMap(JsonObject run)
    {
        var map = new YamlOrdered();
        var type = FlowExpression.IsString(run["type"], out var t) ? t : "";
        var order = RunOrder(type);
        foreach (var key in order)
            if (run.ContainsKey(key)) map.Set(YamlNames.CamelToSnake(key), run[key]);
        // Keys the order does not know are kept (a definition from an older or newer server), after the known ones
        foreach (var key in run.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
            if (!order.Contains(key)) map.Set(YamlNames.CamelToSnake(key), run[key]);
        return map;
    }

    private static YamlOrdered DocumentMap(JsonObject definition)
    {
        var doc = new YamlOrdered();
        foreach (var key in JobDefinitionModel.Keys)
        {
            if (!definition.ContainsKey(key) || definition[key] == null) continue;
            var value = definition[key];
            if (key == "run" && value is JsonObject run) doc.Set("run", RunMap(run));
            else if (key == "retry")
            {
                var retry = new YamlOrdered();
                if (value is JsonObject retryObject)
                    foreach (var k in JobDefinitionModel.RetryKeys)
                        if (retryObject.ContainsKey(k)) retry.Set(k, retryObject[k]);
                if (retry.Count > 0) doc.Set("retry", retry);
            }
            else if (value is JsonArray { Count: 0 }) continue;
            else doc.Set(YamlNames.CamelToSnake(key), value);
        }
        return doc;
    }

    /// <summary>Writes definitions as YAML text, byte for byte the same on every server (several jobs are several documents separated by <c>---</c>).</summary>
    public static string Write(IEnumerable<JsonObject> definitions) =>
        YamlWriterCore.WriteDocuments(definitions.Select(d => DocumentMap(JobDefinitionModel.Canonicalize(d))));
}

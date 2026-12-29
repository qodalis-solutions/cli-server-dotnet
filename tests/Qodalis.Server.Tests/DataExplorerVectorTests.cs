using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared data explorer vectors (a copy of web-cli <c>docs/superpowers/specs/2026-12-26-data-explorer-vectors.json</c>,
/// run by every server): every vector of every section runs here, each section as one fact that reports every failing
/// vector by name.
/// </summary>
internal static class DataExplorerVectors
{
    internal const string FileName = "2026-12-26-data-explorer-vectors.json";

    internal static string CopyPath => Path.Combine(AppContext.BaseDirectory, "data-explorer-fixtures", FileName);

    private static readonly Lazy<JsonObject> Loaded = new(() => (JsonObject)JsonNode.Parse(File.ReadAllText(CopyPath))!);

    internal static JsonArray Section(string name) => (JsonArray)Loaded.Value[name]!;

    internal static JsonObject Object(string name) => (JsonObject)Loaded.Value[name]!;

    internal static DataExplorerLanguage Language(string name) => name switch
    {
        "sql" => DataExplorerLanguage.Sql,
        "json" => DataExplorerLanguage.Json,
        "shell" => DataExplorerLanguage.Shell,
        "graphql" => DataExplorerLanguage.Graphql,
        "redis" => DataExplorerLanguage.Redis,
        "elasticsearch" => DataExplorerLanguage.Elasticsearch,
        _ => throw new InvalidOperationException($"unknown language {name}"),
    };

    internal static DataExplorerDialect? Dialect(string? name) => name switch
    {
        null => null,
        "postgres" => DataExplorerDialect.Postgres,
        "mssql" => DataExplorerDialect.Mssql,
        "mysql" => DataExplorerDialect.Mysql,
        "sqlite" => DataExplorerDialect.Sqlite,
        _ => throw new InvalidOperationException($"unknown dialect {name}"),
    };

    internal static string? Str(JsonNode? node, string key) => node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static List<string>? Strings(JsonNode? node, string key) =>
        node?[key] is JsonArray array ? array.Select(i => i!.GetValue<string>()).ToList() : null;

    /// <summary>Whether two JSON values are equal the way Jasmine's <c>toEqual</c> reads them: object keys in any order, numbers by value.</summary>
    internal static bool JsonEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        switch (a)
        {
            case JsonObject ao:
                {
                    if (b is not JsonObject bo || ao.Count != bo.Count) return false;
                    foreach (var (key, value) in ao)
                    {
                        if (!bo.TryGetPropertyValue(key, out var other) || !JsonEquals(value, other)) return false;
                    }
                    return true;
                }
            case JsonArray aa:
                {
                    if (b is not JsonArray ba || aa.Count != ba.Count) return false;
                    for (var i = 0; i < aa.Count; i++) if (!JsonEquals(aa[i], ba[i])) return false;
                    return true;
                }
            default:
                {
                    var ea = JsonSerializer.SerializeToElement(a);
                    var eb = JsonSerializer.SerializeToElement(b);
                    if (ea.ValueKind == JsonValueKind.Number && eb.ValueKind == JsonValueKind.Number) return ea.GetDouble() == eb.GetDouble();
                    return ea.ValueKind == eb.ValueKind && ea.GetRawText() == eb.GetRawText();
                }
        }
    }

    /// <summary>A JSON text for a failure message.</summary>
    internal static string Show(JsonNode? node) => node is null ? "null" : node.ToJsonString();

    /// <summary>The plain value graph of a normalised value as JSON.</summary>
    internal static JsonNode? ToNode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return JsonValue.Create(s);
            case bool b:
                return JsonValue.Create(b);
            case long l:
                return JsonValue.Create(l);
            case int i:
                return JsonValue.Create(i);
            case double d:
                return JsonValue.Create(d);
            case float f:
                return JsonValue.Create(f);
            case System.Collections.IDictionary dictionary:
                {
                    var obj = new JsonObject();
                    foreach (System.Collections.DictionaryEntry entry in dictionary) obj[(string)entry.Key] = ToNode(entry.Value);
                    return obj;
                }
            case System.Collections.IEnumerable list:
                {
                    var array = new JsonArray();
                    foreach (var item in list) array.Add(ToNode(item));
                    return array;
                }
            default:
                throw new InvalidOperationException($"unexpected {value.GetType()}");
        }
    }

    /// <summary>Builds the CLR value a <c>{"$js": ...}</c> vector input stands for.</summary>
    internal static object? Realise(JsonNode? input)
    {
        switch (input)
        {
            case null:
                return null;
            case JsonArray array:
                return array.Select(Realise).ToList();
            case JsonObject obj when obj.ContainsKey("$js"):
                {
                    var kind = obj["$js"]!.GetValue<string>();
                    switch (kind)
                    {
                        case "bigint":
                            return BigInteger.Parse(obj["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                        case "number":
                            return double.Parse(obj["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                        case "date":
                            return DateTime.Parse(obj["value"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                        case "bytes":
                            if (obj.ContainsKey("base64")) return Convert.FromBase64String(obj["base64"]!.GetValue<string>());
                            var bytes = new byte[obj["length"]!.GetValue<int>()];
                            Array.Fill(bytes, (byte)(obj["fill"]?.GetValue<int>() ?? 0));
                            return bytes;
                        case "nan":
                            return double.NaN;
                        case "infinity":
                            return double.PositiveInfinity;
                        case "-infinity":
                            return double.NegativeInfinity;
                        case "decimal":
                            return decimal.Parse(obj["value"]!.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture);
                        default:
                            throw new InvalidOperationException($"unknown vector input {kind}");
                    }
                }
            case JsonObject plain:
                {
                    var map = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, value) in plain) map[key] = Realise(value);
                    return map;
                }
            case JsonValue scalar:
                {
                    var element = JsonSerializer.SerializeToElement(scalar);
                    return element.ValueKind switch
                    {
                        JsonValueKind.String => element.GetString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => element.TryGetInt64(out var l) && !element.GetRawText().Contains('.') && !element.GetRawText().Contains('e', StringComparison.OrdinalIgnoreCase) ? l : element.GetDouble(),
                        _ => null,
                    };
                }
            default:
                return null;
        }
    }

    /// <summary><c>{"$repeatBase64Of": byte, "length": n}</c> stands for the base64 of n copies of the byte.</summary>
    internal static JsonNode? ExpandExpected(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray array:
                {
                    var copy = new JsonArray();
                    foreach (var item in array) copy.Add(ExpandExpected(item));
                    return copy;
                }
            case JsonObject obj when obj.ContainsKey("$repeatBase64Of"):
                {
                    var bytes = new byte[obj["length"]!.GetValue<int>()];
                    Array.Fill(bytes, (byte)obj["$repeatBase64Of"]!.GetValue<int>());
                    return JsonValue.Create(Convert.ToBase64String(bytes));
                }
            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    foreach (var (key, v) in obj) copy[key] = ExpandExpected(v);
                    return copy;
                }
            default:
                return value?.DeepClone();
        }
    }

    internal static DataExplorerProviderOptions Options(DataExplorerLanguage language, DataExplorerDialect? dialect = null, Action<DataExplorerProviderOptions>? configure = null)
    {
        var options = new DataExplorerProviderOptions { Name = "t", Description = "t", Language = language, Dialect = dialect };
        configure?.Invoke(options);
        return options;
    }
}

public class DataExplorerVectorTests(ITestOutputHelper output)
{
    private readonly List<string> _failures = [];

    private int _run;

    private void Check(string name, Func<string?> check)
    {
        _run++;
        try
        {
            var problem = check();
            if (problem is not null) _failures.Add($"{name}: {problem}");
        }
        catch (Exception e)
        {
            _failures.Add($"{name}: threw {e.GetType().Name}: {e.Message}");
        }
    }

    private void Finish(string section)
    {
        output.WriteLine($"{section}: {_run} run, {_run - _failures.Count} passed");
        Assert.True(_failures.Count == 0, $"{section}: {_failures.Count} of {_run} vectors failed:\n" + string.Join("\n", _failures.Take(40)));
    }

    [Fact]
    public void TheVectorsFileIsTheSpecFile()
    {
        var spec = FindSpec();
        if (spec is null)
        {
            output.WriteLine("the spec file is not reachable from here: skipped");
            return;
        }
        Assert.True(File.ReadAllBytes(spec).AsSpan().SequenceEqual(File.ReadAllBytes(DataExplorerVectors.CopyPath)),
            "tests/Qodalis.Server.Tests/data-explorer-fixtures/" + DataExplorerVectors.FileName + " differs from " + spec);
    }

    private static string? FindSpec()
    {
        var relative = Path.Combine("docs", "superpowers", "specs", DataExplorerVectors.FileName);
        // The worktrees sit next to each other: wt-dx-dotnet/ and wt-dx-web-cli/ (or web-cli/) under one folder
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            foreach (var sibling in new[] { "wt-dx-web-cli", "web-cli" })
            {
                var candidate = Path.Combine(dir.FullName, sibling, relative);
                if (File.Exists(candidate)) return candidate;
                var beside = dir.Parent is null ? null : Path.Combine(dir.Parent.FullName, sibling, relative);
                if (beside is not null && File.Exists(beside)) return beside;
            }
        }
        return null;
    }

    [Fact]
    public void MongoQueries()
    {
        foreach (var v in DataExplorerVectors.Section("mongoQueries"))
        {
            Check(v!["name"]!.GetValue<string>(), () => ParseMongo(v!));
        }
        Finish("mongoQueries");
    }

    private static string? ParseMongo(JsonNode v)
    {
        var result = MongoQueryParser.Parse(v["input"]!.GetValue<string>());
        if (v["error"] is not null)
        {
            return result.IsError && !string.IsNullOrEmpty(result.Error) ? null : "expected an error";
        }
        if (result.IsError) return "unexpected error: " + result.Error;
        var expected = v["expected"];
        var actual = result.Query switch
        {
            MongoShowQuery show => new JsonObject { ["kind"] = "show", ["what"] = show.What },
            MongoCallQuery call => CallToNode(call),
            _ => null,
        };
        return DataExplorerVectors.JsonEquals(actual, expected) ? null : $"got {DataExplorerVectors.Show(actual)}, expected {DataExplorerVectors.Show(expected)}";
    }

    internal static JsonObject CallToNode(MongoCallQuery call)
    {
        var args = new JsonArray();
        foreach (var arg in call.Args) args.Add(arg?.DeepClone());
        var node = new JsonObject { ["kind"] = "call", ["collection"] = call.Collection, ["operation"] = call.Operation, ["args"] = args };
        if (call.Sort is not null) node["sort"] = call.Sort.DeepClone();
        if (call.Skip is not null) node["skip"] = call.Skip;
        if (call.Limit is not null) node["limit"] = call.Limit;
        return node;
    }

    [Fact]
    public void RelaxedJsonVectors()
    {
        foreach (var v in DataExplorerVectors.Section("relaxedJson"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var input = v["input"]!.GetValue<string>();
                if (v["error"] is not null)
                {
                    try
                    {
                        RelaxedJson.Parse(input);
                        return "expected an error";
                    }
                    catch (RelaxedJsonException)
                    {
                        return null;
                    }
                }
                var actual = RelaxedJson.Parse(input);
                return DataExplorerVectors.JsonEquals(actual, v["expected"]) ? null : $"got {DataExplorerVectors.Show(actual)}, expected {DataExplorerVectors.Show(v["expected"])}";
            });
        }
        Finish("relaxedJson");
    }

    [Fact]
    public void ValueVectors()
    {
        foreach (var v in DataExplorerVectors.Section("values"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var normalized = DataExplorerValues.Normalize(DataExplorerVectors.Realise(v["input"]));
                var expected = v["expected"]!;
                var expectedValue = DataExplorerVectors.ExpandExpected(expected["value"]);
                var actual = DataExplorerVectors.ToNode(normalized.Value);
                if (normalized.Type != expected["type"]!.GetValue<string>()) return $"type {normalized.Type}, expected {expected["type"]}";
                return DataExplorerVectors.JsonEquals(actual, expectedValue) ? null : $"got {DataExplorerVectors.Show(actual)}, expected {DataExplorerVectors.Show(expectedValue)}";
            });
        }
        Finish("values");
    }

    [Fact]
    public void SqlStatements()
    {
        foreach (var v in DataExplorerVectors.Section("sqlStatements"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var actual = DataExplorerPolicy.SplitSqlStatements(v["input"]!.GetValue<string>(), DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect")));
                var expected = ((JsonArray)v["expected"]!).Select(i => i!.GetValue<string>()).ToList();
                return actual.SequenceEqual(expected) ? null : $"got {JsonSerializer.Serialize(actual)}, expected {JsonSerializer.Serialize(expected)}";
            });
        }
        Finish("sqlStatements");
    }

    [Fact]
    public void WriteKinds()
    {
        foreach (var v in DataExplorerVectors.Section("writeKinds"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var kind = DataExplorerPolicy.StatementKind(DataExplorerVectors.Language(DataExplorerVectors.Str(v, "language")!), v["input"]!.GetValue<string>(), DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect"))).ToWireName();
                var expected = v["expected"]!.GetValue<string>();
                return kind == expected ? null : $"got {kind}, expected {expected}";
            });
        }
        Finish("writeKinds");
    }

    [Fact]
    public void ConfirmationEstimates()
    {
        foreach (var v in DataExplorerVectors.Section("confirmationEstimates"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var estimate = DataExplorerPolicy.WriteEstimateQuery(
                    DataExplorerVectors.Language(DataExplorerVectors.Str(v, "language")!),
                    v["input"]!.GetValue<string>(),
                    DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect")));
                var expected = v["expected"];
                if (expected is null) return estimate is null ? null : $"expected no estimate, got {JsonSerializer.Serialize(estimate)}";
                if (estimate is null) return "expected an estimate, got none";
                return estimate.Object == DataExplorerVectors.Str(expected, "object") && estimate.CountQuery == DataExplorerVectors.Str(expected, "countQuery")
                    ? null
                    : $"got {JsonSerializer.Serialize(estimate)}, expected {DataExplorerVectors.Show(expected)}";
            });
        }
        Finish("confirmationEstimates");
    }

    /// <summary>
    /// The decision of the policy for a vector of <c>policyRegressions</c>, the way the executor takes it for each statement: on a
    /// read-only source <c>ReadOnlyError</c> and <c>OutsideAccessError</c> (both with the vector's dialect); on a source with
    /// allowed objects, masks or drops <c>QueryTextFunctionError</c>; then <c>ObjectsError</c> and <c>MaskedColumnError</c>.
    /// </summary>
    internal static string PolicyDecision(JsonNode v)
    {
        var language = DataExplorerVectors.Language(DataExplorerVectors.Str(v, "language")!);
        var dialect = DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect"));
        var input = v["input"]!.GetValue<string>();
        var o = v["options"];
        var allowed = DataExplorerVectors.Strings(o, "allowedObjects");
        var mask = DataExplorerVectors.Strings(o, "maskColumns");
        var drop = DataExplorerVectors.Strings(o, "dropColumns");
        var readOnly = o?["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out var r) && r;
        var source = DataExplorerVectors.Options(language, dialect, options =>
        {
            options.ReadOnly = readOnly;
            if (allowed is not null) options.AllowedObjects = allowed;
            if (mask is not null) options.MaskColumns = mask;
            if (drop is not null) options.DropColumns = drop;
        });
        var restricted = (allowed?.Count ?? 0) > 0 || (mask?.Count ?? 0) > 0 || (drop?.Count ?? 0) > 0;
        if (readOnly && DataExplorerPolicy.ReadOnlyError(language, input, dialect) is not null) return "refused";
        if (readOnly && DataExplorerPolicy.OutsideAccessError(language, input, dialect) is not null) return "refused";
        if (restricted && DataExplorerPolicy.QueryTextFunctionError(language, input, dialect) is not null) return "refused";
        if (DataExplorerPolicy.ObjectsError(source, input) is not null) return "refused";
        if (DataExplorerPolicy.MaskedColumnError(source, input) is not null) return "refused";
        return "allowed";
    }

    [Fact]
    public void PolicyRegressions()
    {
        foreach (var v in DataExplorerVectors.Section("policyRegressions"))
        {
            Check(v!["name"]!.GetValue<string>(), () =>
            {
                var decision = PolicyDecision(v);
                var expected = v["expected"]!.GetValue<string>();
                return decision == expected ? null : $"{decision}, expected {expected}: {v["input"]!.GetValue<string>()}";
            });
        }
        Finish("policyRegressions");
    }

    [Fact]
    public void EveryVectorOfTheFileRuns()
    {
        var total = 0;
        foreach (var section in new[] { "mongoQueries", "relaxedJson", "values", "sqlStatements", "writeKinds", "confirmationEstimates", "policyRegressions" })
        {
            var count = DataExplorerVectors.Section(section).Count;
            output.WriteLine($"{section}: {count}");
            total += count;
        }
        output.WriteLine($"total: {total}");
        // The brief counted 3,601 vectors; the file grew since (3,697 in this copy): every section runs in full either way
        Assert.True(total >= 3601, $"only {total} vectors");
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("az-Latn-AZ")]
    [InlineData("lt-LT")]
    public void TheAnswersDoNotDependOnTheCulture(string culture)
    {
        // Every fifth vector of the policy sections, under a culture with its own casing of I and i, answers as it does under the invariant culture
        var previous = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            var vectors = DataExplorerVectors.Section("policyRegressions").Where((_, i) => i % 5 == 0).ToList();
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var baseline = vectors.Select(v => PolicyDecision(v!)).ToList();
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
            var under = vectors.Select(v => PolicyDecision(v!)).ToList();
            var different = baseline.Select((d, i) => d == under[i] ? null : vectors[i]!["name"]!.GetValue<string>()).Where(n => n is not null).ToList();
            Assert.True(different.Count == 0, $"{different.Count} answers differ under {culture}: {string.Join("; ", different.Take(20))}");
            for (var i = 0; i < vectors.Count; i++) Assert.Equal(vectors[i]!["expected"]!.GetValue<string>(), under[i]);

            foreach (var v in DataExplorerVectors.Section("writeKinds"))
            {
                var kind = DataExplorerPolicy.StatementKind(DataExplorerVectors.Language(DataExplorerVectors.Str(v, "language")!), v!["input"]!.GetValue<string>(), DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect"))).ToWireName();
                Assert.Equal(v["expected"]!.GetValue<string>(), kind);
            }
            foreach (var v in DataExplorerVectors.Section("sqlStatements"))
            {
                var actual = DataExplorerPolicy.SplitSqlStatements(v!["input"]!.GetValue<string>(), DataExplorerVectors.Dialect(DataExplorerVectors.Str(v, "dialect")));
                Assert.Equal(((JsonArray)v["expected"]!).Select(i => i!.GetValue<string>()), actual);
            }
            foreach (var v in DataExplorerVectors.Section("values"))
            {
                var normalized = DataExplorerValues.Normalize(DataExplorerVectors.Realise(v!["input"]));
                Assert.Equal(v["expected"]!["type"]!.GetValue<string>(), normalized.Type);
            }
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = previous;
        }
    }
}

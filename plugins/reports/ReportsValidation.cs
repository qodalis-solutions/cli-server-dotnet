using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// Validation of report definitions (<see cref="Validate(JsonNode?)"/>) and of the parameter values of a run (<see cref="ResolveParams"/>).
/// Both throw <see cref="ReportException"/> (<c>invalid_definition</c> with a <c>path</c>, <c>invalid_parameter</c> with the <c>parameter</c>).
/// </summary>
public static class ReportsValidation
{
    /// <summary>Paths of the API that stand where a report id would.</summary>
    public static readonly string[] ReservedIds = ["categories", "preview", "compile", "sources", "providers", "import", "files", "definition-sources", "runs"];

    private static readonly string[] Aggregates = ["sum", "avg", "count", "min", "max"];
    private static readonly string[] StatAggregates = ["sum", "avg", "count", "min", "max", "first", "last"];
    private static readonly string[] ChartKinds = ["line", "area", "bar", "donut", "scatter", "combo"];

    private static ReportException Bad(string message, string path) => ReportException.Of("invalid_definition", message, ("path", path));

    private static bool IsString(JsonNode? n, out string s)
    {
        s = "";
        if (n is JsonValue v && v.TryGetValue<string>(out var t))
        {
            s = t;
            return true;
        }
        return false;
    }

    private static bool IsNumber(JsonNode? n, out double d)
    {
        d = 0;
        return n is JsonValue v && !v.TryGetValue<string>(out _) && !v.TryGetValue<bool>(out _) && v.TryGetValue<double>(out d);
    }

    private static bool IsInteger(JsonNode? n, out double d) => IsNumber(n, out d) && Js.IsInteger(d);

    private static string? Str(JsonNode? v, string path, int max = 500, bool required = true)
    {
        if (v == null)
        {
            if (required) throw Bad("is required", path);
            return null;
        }
        if (!IsString(v, out var s)) throw Bad("must be a text", path);
        if (required && s.Trim() == "") throw Bad("is required", path);
        if (s.Length > max) throw Bad($"is longer than {max} characters", path);
        return s;
    }

    private static JsonArray? ListOf(JsonNode? n, string path)
    {
        if (n == null) return [];
        return n as JsonArray ?? throw Bad("must be a list", path);
    }

    private static HashSet<string>? KnownColumns(JsonObject ds, ReportQueryModel? model)
    {
        if (ds["columns"] is JsonArray cols && cols.Count > 0) return cols.Select(c => (string?)c?["key"] ?? "").ToHashSet();
        if (model != null) return model.Columns.Select(ReportsQueryBuilder.OutputName).ToHashSet();
        return null;
    }

    private static void ValidateParameter(JsonNode? raw, int i)
    {
        var path = $"parameters[{i}]";
        if (raw is not JsonObject p) throw Bad("must be an object", path);
        var key = Str(p["key"], $"{path}.key")!;
        if (!ReportsModel.ParameterKeyPattern().IsMatch(key)) throw Bad("the key must match ^[a-zA-Z][a-zA-Z0-9_]{0,63}$", $"{path}.key");
        Str(p["label"], $"{path}.label", 200);
        Str(p["description"], $"{path}.description", 1000, false);
        var typeNode = p["type"];
        var type = IsString(typeNode, out var ts) ? ts : null;
        if (type == null || !ReportsModel.ParameterTypes.Contains(type)) throw Bad($"unknown type \"{(typeNode == null ? "undefined" : typeNode.ToJsonString().Trim('"'))}\"", $"{path}.type");
        if (p["min"] != null && !IsNumber(p["min"], out _)) throw Bad("min must be a number", $"{path}.min");
        if (p["max"] != null && !IsNumber(p["max"], out _)) throw Bad("max must be a number", $"{path}.max");
        if (IsNumber(p["min"], out var min) && IsNumber(p["max"], out var max) && min > max) throw Bad("min is above max", path);
        if (type is "enum" or "multiEnum")
        {
            var o = p["options"];
            if (o is JsonArray arr)
            {
                if (arr.Count == 0) throw Bad("options must not be empty", $"{path}.options");
                var seen = new HashSet<string>();
                for (var j = 0; j < arr.Count; j++)
                {
                    if (arr[j] is not JsonObject opt || !IsString(opt["value"], out var value) || !IsString(opt["label"], out _)) throw Bad("an option needs value and label", $"{path}.options[{j}]");
                    if (!seen.Add(value)) throw Bad($"duplicate option \"{value}\"", $"{path}.options[{j}]");
                }
            }
            else if (o is JsonObject obj)
            {
                foreach (var f in new[] { "dataset", "value", "label" })
                    if (!IsString(obj[f], out var fv) || fv == "") throw Bad($"options.{f} is required", $"{path}.options.{f}");
            }
            else throw Bad("an enum parameter needs options", $"{path}.options");
        }
        if (p["default"] != null)
        {
            try
            {
                var asParameter = new ReportParameter
                {
                    Key = key,
                    Label = (string?)p["label"] ?? "",
                    Type = type,
                    Min = IsNumber(p["min"], out var mn) ? mn : null,
                    Max = IsNumber(p["max"], out var mx) ? mx : null,
                    Options = p["options"]?.DeepClone(),
                };
                ReportsParameters.Coerce(asParameter, p["default"], "UTC", ReportsTime.Utc(2026, 1, 1), true);
            }
            catch (ReportException e) when (e.Code == "invalid_parameter")
            {
                throw Bad($"the default is invalid: {e.Message}", $"{path}.default");
            }
        }
    }

    private static void ValidateChart(JsonNode? chart, string dsId, HashSet<string>? cols, string path)
    {
        if (chart is not JsonObject c) throw Bad("must be an object", path);
        var kind = IsString(c["kind"], out var k) ? k : null;
        if (kind == null || !ChartKinds.Contains(kind)) throw Bad($"unknown chart kind \"{(c["kind"] == null ? "undefined" : Js.Str(Js.Plain(c["kind"])))}\"", $"{path}.kind");
        Str(c["x"], $"{path}.x", 200);
        void Has(string col, string p)
        {
            if (cols != null && !cols.Contains(col)) throw Bad($"the column \"{col}\" is not in the dataset \"{dsId}\"", p);
        }
        Has((string)c["x"]!, $"{path}.x");
        if (c["series"] is not JsonArray series || series.Count == 0) throw Bad("at least one series is required", $"{path}.series");
        for (var i = 0; i < series.Count; i++)
        {
            var p = $"{path}.series[{i}]";
            if (series[i] is not JsonObject s) throw Bad("must be an object", p);
            Str(s["column"], $"{p}.column", 200);
            Has((string)s["column"]!, $"{p}.column");
            if (s["aggregate"] != null && !(IsString(s["aggregate"], out var agg) && Aggregates.Contains(agg))) throw Bad($"unknown aggregate \"{Js.Str(Js.Plain(s["aggregate"]))}\"", $"{p}.aggregate");
            if (s["kind"] != null && !(IsString(s["kind"], out var sk) && sk is "bar" or "line")) throw Bad("kind is bar or line", $"{p}.kind");
            if (s["axis"] != null && !(IsString(s["axis"], out var ax) && ax is "left" or "right")) throw Bad("axis is left or right", $"{p}.axis");
            if (kind != "combo" && (s["kind"] != null || s["axis"] != null)) throw Bad("kind and axis are only for combo charts", p);
        }
        if (kind == "donut" && series.Count != 1) throw Bad("a donut has exactly one series", $"{path}.series");
        if (kind == "combo" && series.Any(s => s?["kind"] == null)) throw Bad("every series of a combo chart needs a kind", $"{path}.series");
        if (c["splitBy"] != null)
        {
            Str(c["splitBy"], $"{path}.splitBy", 200);
            Has((string)c["splitBy"]!, $"{path}.splitBy");
            if (kind == "donut") throw Bad("a donut cannot be split", $"{path}.splitBy");
        }
        if (c["bucket"] != null && !(IsString(c["bucket"], out var bucket) && ReportsModel.Buckets.Contains(bucket))) throw Bad($"unknown bucket \"{Js.Str(Js.Plain(c["bucket"]))}\"", $"{path}.bucket");
        if (c["bucket"] != null && kind == "scatter") throw Bad("a scatter chart has no bucket", $"{path}.bucket");
        if (Truthy(c["stacked"]) && kind is not ("bar" or "area" or "combo")) throw Bad("only bar, area and combo charts stack", $"{path}.stacked");
        if (Truthy(c["horizontal"]) && kind != "bar") throw Bad("only bar charts are horizontal", $"{path}.horizontal");
        if (Truthy(c["percent"]) && kind is not ("bar" or "area" or "donut")) throw Bad("only bar, area and donut charts show percent", $"{path}.percent");
        foreach (var f in new[] { "yFormat", "y2Format" })
            if (c[f] != null && !(IsString(c[f], out var fmt) && ReportsModel.ColumnFormats.Contains(fmt))) throw Bad($"unknown format \"{Js.Str(Js.Plain(c[f]))}\"", $"{path}.{f}");
        if (c["limit"] != null && !(IsInteger(c["limit"], out var limit) && limit >= 1 && limit <= 1000)) throw Bad("limit must be an integer from 1 to 1000", $"{path}.limit");
    }

    private static bool Truthy(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b || n is JsonValue v2 && !v2.TryGetValue<bool>(out _) && Js.Plain(n) is { } p && p is not (false or "" or 0.0);

    /// <summary>
    /// Validates a definition (shape, ids, references between parameters, datasets and blocks, chart options, builder
    /// models) and returns it with <c>origin</c> ("ui") and <c>version</c> (1) defaulted. Throws <c>invalid_definition</c> with the <c>path</c> of the fault.
    /// </summary>
    /// <summary>
    /// Definitions of the first shape (<c>source: { kind: "handler", handler }</c> or <c>{ kind: "query"|"builder", source, query|model }</c>) become
    /// <c>{ provider, source, query?, model? }</c> when saved, imported or read.
    /// </summary>
    internal static void UpgradeSources(JsonObject def)
    {
        if (def["datasets"] is not JsonArray datasets) return;
        foreach (var ds in datasets)
        {
            if (ds?["source"] is not JsonObject src || src["kind"] is not JsonValue kv || !kv.TryGetValue<string>(out var kind)) continue;
            var upgraded = new JsonObject();
            if (kind == "handler")
            {
                upgraded["provider"] = "code";
                upgraded["source"] = src["handler"]?.DeepClone();
            }
            else
            {
                upgraded["provider"] = "data-explorer";
                upgraded["source"] = src["source"]?.DeepClone();
                if (src["query"] != null) upgraded["query"] = src["query"]!.DeepClone();
                if (src["model"] != null) upgraded["model"] = src["model"]!.DeepClone();
            }
            ds["source"] = upgraded;
        }
    }

    public static ReportDefinition Validate(JsonNode? input)
    {
        // values set in code hold CLR numbers: read everything as parsed JSON, like a definition from the wire
        input = input == null ? null : JsonNode.Parse(input.ToJsonString());
        if (input is not JsonObject def) throw Bad("the definition must be an object", "");
        UpgradeSources(def);
        var id = Str(def["id"], "id", 64)!;
        if (!ReportsModel.IdPattern().IsMatch(id)) throw Bad("the id must match ^[a-z0-9][a-z0-9._-]{0,63}$", "id");
        if (ReservedIds.Contains(id)) throw Bad($"\"{id}\" is reserved (it is a path of the reports API)", "id");
        Str(def["title"], "title", 200);
        Str(def["description"], "description", 4000, false);
        Str(def["category"], "category", 100, false);
        Str(def["icon"], "icon", 40, false);
        Str(def["requiredPermission"], "requiredPermission", 100, false);
        if (def["origin"] != null && !(IsString(def["origin"], out var origin) && origin is "code" or "ui")) throw Bad("origin is code or ui", "origin");
        if (def["version"] != null && !(IsInteger(def["version"], out var version) && version >= 0)) throw Bad("version must be a whole number", "version");
        var parameters = ListOf(def["parameters"], "parameters")!;
        var datasets = ListOf(def["datasets"], "datasets")!;
        var blocks = ListOf(def["blocks"], "blocks")!;

        var parameterMap = new Dictionary<string, JsonObject>();
        for (var i = 0; i < parameters.Count; i++)
        {
            ValidateParameter(parameters[i], i);
            var p = (JsonObject)parameters[i]!;
            var key = (string)p["key"]!;
            if (!parameterMap.TryAdd(key, p)) throw Bad($"duplicate parameter \"{key}\"", $"parameters[{i}].key");
        }
        string? ParamType(string key) => parameterMap.TryGetValue(key, out var p) ? (string?)p["type"] : null;

        // `range.from` / `range.to` / `key`
        void CheckParamRef(JsonNode? reference, string path)
        {
            if (!IsString(reference, out var r) || r == "") throw Bad("must name a report parameter", path);
            var parts = r.Split('.');
            var name = parts[0];
            if (!parameterMap.ContainsKey(name) || parts.Length > 2) throw Bad($"the parameter \"{r}\" does not exist", path);
            if (parts.Length > 1 && !(ParamType(name) == "dateRange" && parts[1] is "from" or "to")) throw Bad($"\"{r}\" is not a dateRange part", path);
        }

        var byId = new Dictionary<string, (JsonObject Node, ReportQueryModel? Model)>();
        for (var i = 0; i < datasets.Count; i++)
        {
            var path = $"datasets[{i}]";
            if (datasets[i] is not JsonObject ds) throw Bad("must be an object", path);
            var did = Str(ds["id"], $"{path}.id", 64)!;
            if (!ReportsModel.DatasetIdPattern().IsMatch(did)) throw Bad("the id must match ^[a-zA-Z][a-zA-Z0-9_]{0,63}$", $"{path}.id");
            if (byId.ContainsKey(did)) throw Bad($"duplicate dataset \"{did}\"", $"{path}.id");
            if (ds["source"] is not JsonObject src) throw Bad("source is required", $"{path}.source");
            ReportQueryModel? model = null;
            var provider = Str(src["provider"], $"{path}.source.provider", 64)!;
            if (!ReportsModel.IdPattern().IsMatch(provider)) throw Bad("the provider must match ^[a-z0-9][a-z0-9._-]{0,63}$", $"{path}.source.provider");
            Str(src["source"], $"{path}.source.source", 200);
            Str(src["query"], $"{path}.source.query", 100_000, false);
            if (src["query"] != null && src["model"] != null) throw Bad("a dataset has a query or a model, not both", $"{path}.source");
            if (src["options"] != null && src["options"] is not JsonObject) throw Bad("options must be an object", $"{path}.source.options");
            if (src["model"] != null)
            {
                var mp = $"{path}.source.model";
                if (src["model"] is not JsonObject rawModel) throw Bad("the model must be an object", mp);
                if (rawModel["limit"] != null && !(IsInteger(rawModel["limit"], out var lim) && lim >= 1)) throw Bad("limit must be a positive integer", $"{mp}.limit");
                try
                {
                    model = rawModel.Deserialize<ReportQueryModel>(ReportsJson.Options);
                }
                catch (JsonException e)
                {
                    throw Bad($"the model is malformed: {e.Message}", mp);
                }
                ReportsQueryBuilder.CheckQueryModel(model, mp);
                foreach (var name in ReportsQueryBuilder.ReferencedParams(model!))
                    if (!parameterMap.ContainsKey(name)) throw Bad($"the parameter \"{name}\" does not exist", mp);
                var where = model!.Where ?? [];
                for (var j = 0; j < where.Count; j++)
                {
                    if (where[j].Op != "inRange") continue;
                    var pname = where[j].Value.GetProperty("param").GetString()!;
                    if (parameterMap.ContainsKey(pname) && ParamType(pname) != "dateRange") throw Bad("inRange needs a dateRange parameter", $"{mp}.where[{j}]");
                }
            }
            if (ds["params"] != null)
            {
                if (ds["params"] is not JsonObject dp) throw Bad("params must be an object", $"{path}.params");
                foreach (var (k, v) in dp)
                {
                    if (!Regex.IsMatch(k, @"^[a-zA-Z_][a-zA-Z0-9_]*\z")) throw Bad($"\"{k}\" is not a valid query parameter name", $"{path}.params.{k}");
                    CheckParamRef(v, $"{path}.params.{k}");
                }
            }
            if (ds["columns"] != null)
            {
                if (ds["columns"] is not JsonArray cols) throw Bad("columns must be a list", $"{path}.columns");
                var seen = new HashSet<string>();
                for (var j = 0; j < cols.Count; j++)
                {
                    var cp = $"{path}.columns[{j}]";
                    if (cols[j] is not JsonObject c) throw Bad("must be an object", cp);
                    var key = Str(c["key"], $"{cp}.key", 200)!;
                    if (!seen.Add(key)) throw Bad($"duplicate column \"{key}\"", $"{cp}.key");
                    if (!(IsString(c["type"], out var ct) && ReportsModel.ColumnTypes.Contains(ct))) throw Bad($"unknown column type \"{(c["type"] == null ? "undefined" : Js.Str(Js.Plain(c["type"])))}\"", $"{cp}.type");
                    if (c["format"] != null && !(IsString(c["format"], out var cf) && ReportsModel.ColumnFormats.Contains(cf))) throw Bad($"unknown format \"{Js.Str(Js.Plain(c["format"]))}\"", $"{cp}.format");
                    if (c["decimals"] != null && !(IsInteger(c["decimals"], out var dec) && dec >= 0 && dec <= 20)) throw Bad("decimals is 0-20", $"{cp}.decimals");
                }
            }
            byId[did] = (ds, model);
        }

        // Enum options from a dataset
        foreach (var (key, p) in parameterMap)
        {
            if (p["options"] is not JsonObject opt) continue;
            var dsName = (string)opt["dataset"]!;
            if (!byId.TryGetValue(dsName, out var found)) throw Bad($"the dataset \"{dsName}\" does not exist", $"parameters.{key}.options.dataset");
            var cols = KnownColumns(found.Node, found.Model);
            foreach (var f in new[] { "value", "label" })
                if (cols != null && !cols.Contains((string)opt[f]!)) throw Bad($"the column \"{(string)opt[f]!}\" is not in the dataset \"{(string)found.Node["id"]!}\"", $"parameters.{key}.options.{f}");
        }

        var dateRangeCount = parameterMap.Values.Count(p => (string?)p["type"] == "dateRange");
        var blockIds = new HashSet<string>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var path = $"blocks[{i}]";
            if (blocks[i] is not JsonObject b) throw Bad("must be an object", path);
            var bid = Str(b["id"], $"{path}.id", 64)!;
            if (!ReportsModel.BlockIdPattern().IsMatch(bid)) throw Bad("the id must match ^[a-zA-Z][a-zA-Z0-9_-]{0,63}$", $"{path}.id");
            if (!blockIds.Add(bid)) throw Bad($"duplicate block \"{bid}\"", $"{path}.id");
            if (b["width"] != null && !(IsInteger(b["width"], out var width) && width >= 1 && width <= 12)) throw Bad("width is a whole number from 1 to 12", $"{path}.width");
            Str(b["title"], $"{path}.title", 200, false);
            var type = IsString(b["type"], out var t) ? t : null;
            if (type == "text")
            {
                var md = Str(b["markdown"], $"{path}.markdown", 100_000, false) ?? "";
                try
                {
                    ReportsTemplate.Compile(md);
                }
                catch (TemplateSyntaxException e)
                {
                    throw Bad($"the text does not compile: {e.Message}", $"{path}.markdown");
                }
                continue;
            }
            if (type is not ("stat" or "table" or "chart")) throw Bad($"unknown block type \"{(b["type"] == null ? "undefined" : Js.Str(Js.Plain(b["type"])))}\"", $"{path}.type");
            var dsRef = Str(b["dataset"], $"{path}.dataset", 64)!;
            if (!byId.TryGetValue(dsRef, out var dsInfo)) throw Bad($"the dataset \"{dsRef}\" does not exist", $"{path}.dataset");
            var cols = KnownColumns(dsInfo.Node, dsInfo.Model);
            var dsId = (string)dsInfo.Node["id"]!;
            void Has(JsonNode? col, string p)
            {
                if (!IsString(col, out var name) || name == "") throw Bad("must name a column", p);
                if (cols != null && !cols.Contains(name)) throw Bad($"the column \"{name}\" is not in the dataset \"{dsId}\"", p);
            }
            if (type == "stat")
            {
                Has(b["value"], $"{path}.value");
                if (b["aggregate"] != null && !(IsString(b["aggregate"], out var agg) && StatAggregates.Contains(agg))) throw Bad($"unknown aggregate \"{Js.Str(Js.Plain(b["aggregate"]))}\"", $"{path}.aggregate");
                if (b["format"] != null && !(IsString(b["format"], out var fmt) && ReportsModel.ColumnFormats.Contains(fmt))) throw Bad($"unknown format \"{Js.Str(Js.Plain(b["format"]))}\"", $"{path}.format");
                if (b["compare"] != null)
                {
                    if (!(IsString(b["compare"], out var cmp) && cmp == "previous-period")) throw Bad("compare is previous-period", $"{path}.compare");
                    if (dateRangeCount != 1) throw Bad("compare needs exactly one dateRange parameter in the report", $"{path}.compare");
                }
                if (b["sparkline"] != null)
                {
                    if (b["sparkline"] is not JsonObject sp) throw Bad("sparkline must be an object", $"{path}.sparkline");
                    Has(sp["x"], $"{path}.sparkline.x");
                    if (sp["bucket"] != null && !(IsString(sp["bucket"], out var sb) && ReportsModel.Buckets.Contains(sb))) throw Bad($"unknown bucket \"{Js.Str(Js.Plain(sp["bucket"]))}\"", $"{path}.sparkline.bucket");
                }
            }
            else if (type == "table")
            {
                var bc = b["columns"] as JsonArray ?? [];
                for (var j = 0; j < bc.Count; j++) Has(bc[j], $"{path}.columns[{j}]");
                if (b["sort"] is JsonObject sort) Has(sort["column"], $"{path}.sort.column");
                var totals = b["totals"] as JsonArray ?? [];
                for (var j = 0; j < totals.Count; j++) Has(totals[j], $"{path}.totals[{j}]");
                if (b["pageSize"] != null && !(IsInteger(b["pageSize"], out var ps) && ps >= 1 && ps <= 1000)) throw Bad("pageSize is 1-1000", $"{path}.pageSize");
            }
            else ValidateChart(b["chart"], dsId, cols, $"{path}.chart");
        }

        var copy = (JsonObject)def.DeepClone();
        copy["parameters"] = parameters.DeepClone();
        copy["datasets"] = datasets.DeepClone();
        copy["blocks"] = blocks.DeepClone();
        copy["origin"] ??= "ui";
        copy["version"] ??= 1;
        try
        {
            return copy.Deserialize<ReportDefinition>(ReportsJson.Options)!;
        }
        catch (JsonException e)
        {
            throw Bad($"the definition is malformed: {e.Message}", "");
        }
    }

    /// <summary>Validates a definition built in code (it goes through the same checks as one from JSON).</summary>
    public static ReportDefinition Validate(ReportDefinition definition) => Validate(JsonSerializer.SerializeToNode(definition, ReportsJson.Options));
}

/// <summary>The values of a run's parameters: typed from the input (typed or text from a query string or <c>--param</c>), defaults, presets.</summary>
public static partial class ReportsParameters
{
    private static ReportException InvalidParam(ReportParameter p, string message) =>
        ReportException.Of("invalid_parameter", $"{(string.IsNullOrEmpty(p.Label) ? p.Key : p.Label)}: {message}", ("parameter", p.Key));

    private static object? ParseJsonMaybe(object? v)
    {
        if (v is not string s) return v;
        var t = s.Trim();
        if (t.StartsWith('{') || t.StartsWith('['))
        {
            try
            {
                return Js.Plain(JsonNode.Parse(t));
            }
            catch (JsonException)
            {
                return v;
            }
        }
        return v;
    }

    private static double ToNumber(ReportParameter p, object? v)
    {
        double? n = Js.IsNumber(v) ? Js.ToDouble(v!) : v is string s ? Js.ParseNumber(s) : null;
        if (n is not { } d || !double.IsFinite(d)) throw InvalidParam(p, "must be a number");
        return d;
    }

    private static string ToRangeBound(ReportParameter p, object? v, string timeZone, string which)
    {
        var ms = ReportsTime.ParseInstant(v, timeZone, true);
        if (ms == null) throw InvalidParam(p, $"{which} is not a date");
        return Js.IsoDate(ms.Value);
    }

    private static string NextDayStart(string day, string timeZone)
    {
        var parts = day.Split('-').Select(long.Parse).ToArray();
        return Js.IsoDate(ReportsTime.StartOfLocalDay(parts[0], parts[1], parts[2] + 1, timeZone));
    }

    private static ReportRange RangeOf(ReportParameter p, object? from, object? to, string timeZone)
    {
        var a = ToRangeBound(p, from, timeZone, "from");
        var b = ToRangeBound(p, to, timeZone, "to");
        if (string.CompareOrdinal(a, b) > 0) throw InvalidParam(p, "from is after to");
        return new ReportRange(a, b);
    }

    /// <summary>Converts one value to the parameter's type (and checks min/max, enum membership); throws <c>invalid_parameter</c>.</summary>
    public static object? Coerce(ReportParameter p, object? rawInput, string timeZone, long now, bool skipOptionCheck = false)
    {
        var raw = Js.Plain(rawInput);
        switch (p.Type)
        {
            case "string":
            {
                if (raw is IReadOnlyDictionary<string, object?> or List<object?>) throw InvalidParam(p, "must be a text");
                var s = Js.Str(raw);
                if (p.Min != null && s.Length < p.Min) throw InvalidParam(p, $"must have at least {Js.Num(p.Min.Value)} characters");
                if (p.Max != null && s.Length > p.Max) throw InvalidParam(p, $"must have at most {Js.Num(p.Max.Value)} characters");
                return s;
            }
            case "number":
            case "integer":
            {
                var n = ToNumber(p, raw);
                if (p.Type == "integer" && !Js.IsInteger(n)) throw InvalidParam(p, "must be a whole number");
                if (p.Min != null && n < p.Min) throw InvalidParam(p, $"must be at least {Js.Num(p.Min.Value)}");
                if (p.Max != null && n > p.Max) throw InvalidParam(p, $"must be at most {Js.Num(p.Max.Value)}");
                return n;
            }
            case "boolean":
            {
                if (raw is bool b) return b;
                var s = Js.Str(raw).Trim().ToLowerInvariant();
                if (s is "true" or "1" or "yes" or "on") return true;
                if (s is "false" or "0" or "no" or "off") return false;
                throw InvalidParam(p, "must be true or false");
            }
            case "date":
            {
                var s = raw is string str ? str.Trim() : raw is DateTime or DateTimeOffset ? Js.Str(raw) : "";
                var day = s.Length > 10 ? s[..10] : s;
                if (!ReportsTime.IsDateOnly(day) || (s.Length > 10 && ReportsTime.ParseInstant(s, timeZone) == null)) throw InvalidParam(p, "must be a date (yyyy-MM-dd)");
                return day;
            }
            case "datetime":
            {
                var ms = ReportsTime.ParseInstant(raw, timeZone, true);
                if (ms == null) throw InvalidParam(p, "must be a date and time (ISO 8601)");
                return Js.IsoDate(ms.Value);
            }
            case "dateRange":
            {
                var v = ParseJsonMaybe(raw);
                if (v is string text)
                {
                    var t = text.Trim();
                    if (ReportsTime.DateRangePresets.Contains(t)) return ReportsTime.ResolvePreset(t, now, timeZone);
                    var parts = t.Split("..");
                    if (parts.Length == 2)
                    {
                        // The text form is what people type: a date-only `to` is the last day INCLUDED (the range ends at the start of the next day)
                        var end = parts[1].Trim();
                        return RangeOf(p, parts[0], ReportsTime.IsDateOnly(end) ? NextDayStart(end, timeZone) : end, timeZone);
                    }
                    throw InvalidParam(p, "must be a preset, a { from, to } range or \"from..to\"");
                }
                if (v is IReadOnlyDictionary<string, object?> o)
                {
                    if (o.TryGetValue("from", out var from) && o.TryGetValue("to", out var to) && from != null && to != null) return RangeOf(p, from, to, timeZone);
                    if (o.TryGetValue("preset", out var preset) && preset is string ps && ReportsTime.DateRangePresets.Contains(ps)) return ReportsTime.ResolvePreset(ps, now, timeZone);
                }
                else if (v is ReportRange rr) return RangeOf(p, rr.From, rr.To, timeZone);
                throw InvalidParam(p, "must be a preset or a { from, to } range");
            }
            case "enum":
            {
                var s = Js.Str(raw);
                if (!skipOptionCheck && p.StaticOptions is { } options && !options.Any(o => o.Value == s)) throw InvalidParam(p, $"\"{s}\" is not one of the options");
                return s;
            }
            default:
            {
                var v = ParseJsonMaybe(raw);
                var list = v is List<object?> l ? l.Select(Js.Str).ToList()
                    : v is string s ? s.Split(',').Select(x => x.Trim()).Where(x => x != "").ToList()
                    : [Js.Str(v)];
                if (!skipOptionCheck && p.StaticOptions is { } options)
                {
                    var allowed = options.Select(o => o.Value).ToHashSet();
                    var wrong = list.FirstOrDefault(x => !allowed.Contains(x));
                    if (wrong != null) throw InvalidParam(p, $"\"{wrong}\" is not one of the options");
                }
                return list;
            }
        }
    }

    /// <summary>
    /// Resolves the values of a run: the input (typed or text from a query string or <c>--param</c>), else the default;
    /// presets of dateRange parameters become <see cref="ReportRange"/> (ISO instants, <c>to</c> exclusive) in <paramref name="timeZone"/>.
    /// In the text form <c>from..to</c> a date-only <c>to</c> is the last day included (resolved to the start of the next day); <c>{ from, to }</c> objects keep <c>to</c> exclusive.
    /// A missing optional parameter resolves to null. Input keys that are not parameters are ignored.
    /// </summary>
    public static Dictionary<string, object?> Resolve(IEnumerable<ReportParameter> parameters, IReadOnlyDictionary<string, object?>? input, string timeZone, long now)
    {
        if (!ReportsTime.IsValidTimeZone(timeZone)) throw ReportException.Of("invalid_parameter", $"unknown time zone \"{timeZone}\"", ("parameter", "timeZone"));
        var output = new Dictionary<string, object?>();
        foreach (var p in parameters)
        {
            object? raw = null;
            input?.TryGetValue(p.Key, out raw);
            raw = Js.Plain(raw);
            bool Missing(object? v) => v == null || (v is string s && s.Trim() == "" && p.Type != "string");
            if (Missing(raw)) raw = Js.Plain(p.Default);
            if (Missing(raw))
            {
                if (p.Required == true) throw InvalidParam(p, "is required");
                output[p.Key] = null;
                continue;
            }
            output[p.Key] = Coerce(p, raw, timeZone, now);
        }
        return output;
    }
}

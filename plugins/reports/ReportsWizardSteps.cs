using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The steps of the wizards: parameters, datasets (with the visual builder and a preview) and blocks.</summary>
internal sealed partial class Wizard
{
    private Dictionary<string, (List<ReportColumn> Columns, int Rows)> _known = [];

    private static readonly string[] Aggregates = ["count", "countDistinct", "sum", "avg", "min", "max"];
    private static readonly string[] StatAggregates = ["sum", "avg", "count", "min", "max", "first", "last"];
    private static readonly string[] SeriesAggregates = ["sum", "avg", "count", "min", "max"];
    private static readonly string[] ChartKinds = ["line", "area", "bar", "donut", "scatter", "combo"];
    private static readonly string[] BlockTypes = ["stat", "table", "chart", "text"];
    private static readonly string[] NumericTypes = ["number", "integer", "duration"];

    private static JsonElement Element(JsonNode? node) => JsonSerializer.Deserialize<JsonElement>(node == null ? "null" : node.ToJsonString());

    // ------------------------------------------------------------ parameters

    /// <summary>The options text of every server: <c>a,b,c</c> or <c>a=Label A,b=Label B</c> (a value without a label is its own label).</summary>
    private static JsonArray OptionsOf(string text) => new(text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(o =>
    {
        var eq = o.IndexOf('=');
        var value = eq > 0 ? o[..eq].Trim() : o;
        return (JsonNode)new JsonObject { ["value"] = value, ["label"] = eq > 0 ? o[(eq + 1)..].Trim() : value };
    }).ToArray());

    private static ReportException Usage(string message) => ReportException.Of("invalid_parameter", message);

    /// <summary>
    /// <c>key:type[:default]</c> (a <c>*</c> after the key makes it required: <c>range*:dateRange:last-30-days</c>); enum and multiEnum take their options from
    /// <paramref name="options"/> (<c>a,b</c> or <c>a=Label,b=Label</c>), a multiEnum default is comma separated.
    /// </summary>
    public static ReportParameter ParseParamDef(string text, string? options = null)
    {
        var first = text.IndexOf(':');
        if (first <= 0) throw Usage($"--param-def needs key:type[:default], got \"{text}\"");
        var rest = text[(first + 1)..];
        var second = rest.IndexOf(':');
        var type = second == -1 ? rest : rest[..second];
        var rawDefault = second == -1 ? null : rest[(second + 1)..];
        var key = text[..first];
        var required = key.EndsWith('*');
        if (required) key = key[..^1];
        if (!ReportsModel.ParameterTypes.Contains(type)) throw Usage($"--param-def \"{text}\": the type is one of {string.Join(", ", ReportsModel.ParameterTypes)}");
        var p = new ReportParameter { Key = key, Label = Titleize(key), Type = type, Required = required ? true : null };
        if (!string.IsNullOrEmpty(rawDefault))
        {
            if (type is "number" or "integer")
                p.Default = double.TryParse(rawDefault, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : throw Usage($"--param-def \"{text}\": the default must be a number");
            else if (type == "boolean") p.Default = JsonValue.Create(rawDefault == "true");
            else if (type == "multiEnum") p.Default = new JsonArray(rawDefault.Split(',', StringSplitOptions.TrimEntries).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
            else p.Default = JsonValue.Create(rawDefault);
        }
        if (type is "enum" or "multiEnum")
        {
            if (string.IsNullOrEmpty(options)) throw Usage($"--param-def \"{text}\": an {type} parameter needs its options (--param-options {key}=a,b,c)");
            p.Options = OptionsOf(options);
        }
        return p;
    }

    /// <summary>The <c>--param-options key=a,b,c</c> flags as key to options text.</summary>
    private static Dictionary<string, string> ParamOptionsOf(IEnumerable<string> values)
    {
        var map = new Dictionary<string, string>();
        foreach (var v in values)
        {
            var i = v.IndexOf('=');
            if (i <= 0) throw Usage($"--param-options needs key=a,b,c, got \"{v}\"");
            map[v[..i]] = v[(i + 1)..];
        }
        return map;
    }

    /// <summary>The parameters: from the <c>--param-def</c> flags, else (in a terminal) asked until the user is done.</summary>
    public async Task ParametersStepAsync(List<ReportParameter> list)
    {
        var defs = F.All("param-def");
        if (defs.Count > 0)
        {
            var options = ParamOptionsOf(F.All("param-options"));
            foreach (var text in defs) list.Add(ParseParamDef(text, options.GetValueOrDefault(text.Split(':')[0].TrimEnd('*'))));
            return;
        }
        if (Interactive) await AskParametersAsync(list);
    }

    public async Task<ReportParameter> ParameterAsync(ReportParameter? existing = null)
    {
        var key = (await TextAsync("key", "Parameter key (letters, digits and _)", existing?.Key, required: true, placeholder: "range"))!;
        var label = await TextAsync("label", "Label", existing?.Label is { Length: > 0 } l ? l : Titleize(key));
        var type = (await SelectAsync("type", "Type", Options(ReportsModel.ParameterTypes), existing?.Type ?? "string"))!;
        var p = new ReportParameter { Key = key, Label = string.IsNullOrEmpty(label) ? Titleize(key) : label, Type = type, Description = existing?.Description, Options = existing?.Options?.DeepClone() };
        var isEnum = type is "enum" or "multiEnum";
        if (isEnum)
        {
            var current = existing?.StaticOptions is { Count: > 0 } so ? string.Join(',', so.Select(o => o.Value == o.Label ? o.Value : $"{o.Value}={o.Label}")) : null;
            var text = await TextAsync("options", "Options (value or value=Label, separated by commas)", current, required: p.Options == null, placeholder: "open=Open,closed=Closed");
            if (!string.IsNullOrEmpty(text)) p.Options = OptionsOf(text);
        }
        p.Default = await DefaultAsync(p, existing);
        p.Required = await ConfirmAsync("Is a value required?", "required", existing?.Required ?? false) ? true : null;
        if (F.Get("min") is { } min && double.TryParse(min, System.Globalization.CultureInfo.InvariantCulture, out var mn)) p.Min = mn;
        else p.Min = existing?.Min;
        if (F.Get("max") is { } max && double.TryParse(max, System.Globalization.CultureInfo.InvariantCulture, out var mx)) p.Max = mx;
        else p.Max = existing?.Max;
        return p;
    }

    private async Task<JsonNode?> DefaultAsync(ReportParameter p, ReportParameter? existing)
    {
        var current = existing?.Default;
        switch (p.Type)
        {
            case "dateRange":
            {
                var choice = await SelectAsync("default", "Default range", Options(ReportsTime.DateRangePresets), current is JsonValue v && v.TryGetValue<string>(out var s) ? s : null, required: false, none: "No default");
                return string.IsNullOrEmpty(choice) ? choice == null ? current : null : JsonValue.Create(choice);
            }
            case "boolean":
            {
                var choice = await SelectAsync("default", "Default value", [new("Yes", "true"), new("No", "false")], current?.ToJsonString(), required: false, none: "No default");
                return string.IsNullOrEmpty(choice) ? choice == null ? current : null : JsonValue.Create(choice == "true");
            }
            case "enum":
            {
                var values = (p.StaticOptions ?? []).Select(o => new CliPromptOption(o.Label, o.Value)).ToList();
                if (values.Count == 0) return JsonValue.Create(F.Get("default"));
                var choice = await SelectAsync("default", "Default option", values, current is JsonValue v && v.TryGetValue<string>(out var s) ? s : null, required: false, none: "No default");
                return string.IsNullOrEmpty(choice) ? choice == null ? current : null : JsonValue.Create(choice);
            }
            case "multiEnum":
            {
                var values = (p.StaticOptions ?? []).Select(o => new CliPromptOption(o.Label, o.Value)).ToList();
                var chosen = F.Has("default") ? F.List("default") : Interactive && values.Count > 0 ? await MultiAsync("default", "Default options", values, required: false) : null;
                return chosen == null ? current : chosen.Count == 0 ? null : new JsonArray(chosen.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
            }
            default:
            {
                var text = await TextAsync("default", "Default value (optional)");
                if (string.IsNullOrEmpty(text)) return text == null ? current : null;
                return p.Type is "number" or "integer" && double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : JsonValue.Create(text);
            }
        }
    }

    /// <summary>Asks for parameters until the user is done (interactive only).</summary>
    public async Task AskParametersAsync(List<ReportParameter> list)
    {
        while (true)
        {
            var choice = await Out.SelectAsync(list.Count == 0 ? "Parameters let the viewer filter the report. Add one?" : "Add another parameter?",
                [new("Add a parameter", "add"), new("Done", "done")], "done");
            if (choice == null) throw new WizardCancelled();
            if (choice == "done") return;
            list.Add(await With(Flags.Of()).ParameterAsync());
        }
    }

    // ------------------------------------------------------------ datasets

    private static string DatasetIdOf(string source)
    {
        var id = Regex.Replace(source, "[^a-zA-Z0-9]+", "_").Trim('_');
        if (id.Length == 0 || !char.IsAsciiLetter(id[0])) id = "d_" + id;
        return id.Length > 40 ? id[..40] : id;
    }

    /// <summary>
    /// One dataset: provider, source (both selects of the server's lists), then by what the source can do the visual builder, a query or nothing, and a preview.
    /// Null: the user did not keep it. <paramref name="existing"/> answers every step that has no flag.
    /// </summary>
    public async Task<ReportDataset?> DatasetAsync(ReportDefinition def, ReportDataset? existing = null, string givenId = "")
    {
        await Service.ProvidersAsync(Caller);
        var providers = Service.Providers;
        var provider = (await SelectAsync("provider", "Provider", providers.Select(p => new CliPromptOption($"{p.Title} ({p.Id})", p.Id)).ToList(), existing?.Source.Provider ?? (providers.Count == 1 ? providers[0].Id : null)))!;
        var sources = await Service.SourcesAsync(provider, Caller, Ct);
        var source = (await SelectAsync("source", $"Source of {provider}", sources.Select(s => new CliPromptOption(SourceLabel(s), s.Id)).ToList(), existing?.Source.Source))!;
        var info = sources.FirstOrDefault(s => s.Id == source);
        var taken = def.Datasets.Where(d => d.Id != existing?.Id).Select(d => d.Id).ToList();
        string id;
        if (existing != null) id = existing.Id;
        else if (givenId != "") id = givenId;
        else if (Interactive) id = (await With(Flags.Of()).TextAsync("dataset", "Dataset id", Unique(DatasetIdOf(source), taken), required: true))!;
        else id = Unique("data", taken);
        if (taken.Contains(id)) throw Usage($"the dataset id \"{id}\" is taken");
        var caps = info?.Capabilities ?? new ReportSourceCapabilities();

        string mode;
        if (F.Any("query", "query-file")) mode = "query";
        else if (F.Any("table", "column")) mode = "builder";
        else if (existing != null && (existing.Source.Model != null || existing.Source.Query != null) && existing.Source.Provider == provider && existing.Source.Source == source) mode = existing.Source.Model != null ? "builder" : "query";
        else if (caps.Builder && caps.Query)
        {
            if (!Interactive) throw Usage($"--query (or --query-file), or --table with --column, is required for the source \"{source}\"");
            mode = (await SelectAsync("mode", "How do you want to read the data?", [new("Visual builder: pick a table, columns and filters", "builder"), new("Query: write it yourself", "query")]))!;
        }
        else mode = caps.Builder ? "builder" : caps.Query ? "query" : "none";

        var ds = new ReportDataset { Id = id, Source = new ReportDatasetSource { Provider = provider, Source = source, Options = existing?.Source.Options?.DeepClone() }, Params = existing?.Params, Columns = existing?.Columns };
        if (mode == "builder")
        {
            if (!caps.Builder) throw Usage($"the source \"{source}\" has no visual builder");
            ds.Source.Model = await BuilderAsync(def, provider, source, existing?.Source.Model);
        }
        else if (mode == "query")
        {
            if (!caps.Query) throw Usage($"the source \"{source}\" takes no query");
            ds.Source.Query = await QueryAsync(info, existing?.Source.Query);
        }

        if (F.Has("map"))
        {
            ds.Params = [];
            foreach (var m in F.All("map"))
            {
                var eq = m.IndexOf('=');
                if (eq <= 0) throw Usage($"--map needs queryParam=reportParam, got \"{m}\"");
                ds.Params[m[..eq]] = m[(eq + 1)..];
            }
        }

        if (!NoPreview)
        {
            var kept = await PreviewDatasetAsync(def, ds);
            if (!kept) return null;
        }
        return ds;
    }

    private static string SourceLabel(ReportSourceListItem s)
    {
        var bits = new[] { s.Language, s.Dialect }.Where(b => !string.IsNullOrEmpty(b));
        var hint = bits.Any() ? $" ({string.Join(", ", bits)})" : "";
        return s.Title == s.Id ? $"{s.Id}{hint}" : $"{s.Title} [{s.Id}]{hint}";
    }

    private async Task<string> QueryAsync(ReportSourceListItem? info, string? current)
    {
        if (F.Get("query-file") is { } path) return (await ReadFileAsync(path, "query-file")).TrimEnd();
        if (F.Get("query") is { } q) return q;
        var message = $"Query{(info?.Language is { } lang ? $" ({lang})" : "")}: one line, or several lines ended by an empty line";
        if (!Interactive) throw new CliPromptUnavailableException("Query", "query");
        var lines = new List<string>();
        while (true)
        {
            var line = await Out.InputAsync(lines.Count == 0 ? message : "...", lines.Count == 0 ? current : null) ?? throw new WizardCancelled();
            if (line.Trim() == "")
            {
                if (lines.Count == 0) continue;
                break;
            }
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static string Qualified(SourceTable t) => string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}";

    private async Task<ReportQueryModel> BuilderAsync(ReportDefinition def, string provider, string source, ReportQueryModel? existing)
    {
        var schema = await Service.SourceSchemaAsync(provider, source, Caller, Ct);
        var existingTable = existing == null ? null : string.IsNullOrEmpty(existing.From.Schema) ? existing.From.Table : $"{existing.From.Schema}.{existing.From.Table}";
        var tableName = (await SelectAsync("table", "Table", schema.Tables.Select(t => new CliPromptOption(Qualified(t), Qualified(t))).ToList(), existingTable))!;
        var table = schema.Tables.FirstOrDefault(t => Qualified(t) == tableName) ?? schema.Tables.FirstOrDefault(t => t.Name == tableName)
            ?? throw new ArgumentException($"the table \"{tableName}\" is not in the source {source}");
        var model = new ReportQueryModel { From = new ReportQueryTable { Table = table.Name, Schema = table.Schema }, Joins = existing?.Joins };

        // columns: --column name[:function[:alias]] (function: count, countDistinct, sum, avg, min, max or a bucket: hour, day, week, month, quarter, year)
        var flagged = F.Has("column");
        var picks = await MultiAsync("column", $"Columns of {table.Name}", table.Columns.Select(c => new CliPromptOption(string.IsNullOrEmpty(c.Type) ? c.Name : $"{c.Name} ({c.Type})", c.Name)).ToList(),
            existing?.Columns.Select(c => c.Column).ToList())
            ?? throw new CliPromptUnavailableException("Columns", "column");
        if (picks.Count == 0) throw new ArgumentException("pick at least one column");
        foreach (var pick in picks)
        {
            if (flagged)
            {
                var parts = pick.Split(':', 3);
                var fn = parts.Length > 1 ? parts[1] : "";
                var col = new ReportQueryColumn { Column = parts[0], As = parts.Length > 2 && parts[2] != "" ? parts[2] : null };
                if (fn is "" or "none") { }
                else if (Aggregates.Contains(fn)) col.Aggregate = fn;
                else if (ReportsModel.Buckets.Contains(fn)) col.Bucket = fn;
                else throw new ArgumentException($"--column: unknown function \"{fn}\" (an aggregate: {string.Join(", ", Aggregates)}; a bucket: {string.Join(", ", ReportsModel.Buckets)})");
                model.Columns.Add(col);
            }
            else
            {
                var was = existing?.Columns.FirstOrDefault(c => c.Column == pick);
                if (!Interactive)
                {
                    model.Columns.Add(was ?? new ReportQueryColumn { Column = pick });
                    continue;
                }
                var options = new List<CliPromptOption> { new("As it is", NoneValue) };
                options.AddRange(Aggregates.Select(a => new CliPromptOption($"Aggregate: {a}", a)));
                options.AddRange(ReportsModel.Buckets.Select(b => new CliPromptOption($"Bucket by {b}", b)));
                var fn = (await Out.SelectAsync($"What to do with {pick}?", options, was?.Aggregate ?? was?.Bucket ?? NoneValue)) ?? throw new WizardCancelled();
                model.Columns.Add(new ReportQueryColumn { Column = pick, Aggregate = Aggregates.Contains(fn) ? fn : null, Bucket = ReportsModel.Buckets.Contains(fn) ? fn : null, As = was?.As });
            }
        }

        // filters: --where "column op value|@parameter" (op: = != < <= > >= in notIn contains startsWith endsWith isNull isNotNull between inRange)
        var where = new List<ReportQueryCondition>();
        if (F.Has("where")) foreach (var text in F.All("where")) where.Add(ConditionOf(text));
        else if (Interactive)
        {
            where.AddRange(existing?.Where ?? []);
            while ((await Out.SelectAsync(where.Count == 0 ? "Filter the rows?" : "Add another filter?", [new("Add a filter", "add"), new("Done", "done")], "done")) is { } more)
            {
                if (more == "done") break;
                where.Add(await ConditionAsync(def, table));
            }
        }
        else where.AddRange(existing?.Where ?? []);
        if (where.Count > 0) model.Where = where;

        // order: --order column[:desc]
        var order = new List<ReportQueryOrder>();
        if (F.Has("order"))
            foreach (var text in F.All("order"))
            {
                var parts = text.Split(':');
                order.Add(new ReportQueryOrder { Column = parts[0], Desc = parts.Length > 1 && parts[1] == "desc" ? true : null });
            }
        else if (Interactive)
        {
            var names = model.Columns.Select(c => c.As ?? c.Column).Distinct().Select(c => new CliPromptOption(c, c)).ToList();
            var by = await SelectAsync("order", "Sort by", names, existing?.OrderBy?.FirstOrDefault()?.Column, required: false, none: "No sorting");
            if (!string.IsNullOrEmpty(by))
            {
                var dir = (await Out.SelectAsync("Direction", [new("Ascending", "asc"), new("Descending", "desc")], existing?.OrderBy?.FirstOrDefault()?.Desc == true ? "desc" : "asc")) ?? throw new WizardCancelled();
                order.Add(new ReportQueryOrder { Column = by, Desc = dir == "desc" ? true : null });
            }
        }
        else order.AddRange(existing?.OrderBy ?? []);
        if (order.Count > 0) model.OrderBy = order;

        var limit = await TextAsync("limit", "Row limit (empty: the plugin's maximum)", existing?.Limit?.ToString());
        model.Limit = string.IsNullOrEmpty(limit) ? limit == null ? existing?.Limit : null : int.TryParse(limit, out var n) ? n : throw new ArgumentException("--limit is a whole number");
        return model;
    }

    private static ReportQueryCondition ConditionOf(string text)
    {
        var m = Regex.Match(text, @"^\s*(\S+)\s+(\S+)(?:\s+(.*?))?\s*$");
        if (!m.Success) throw new ArgumentException($"--where needs \"column op value\", got \"{text}\"");
        var op = m.Groups[2].Value;
        if (!ReportsModel.QueryOps.Contains(op)) throw new ArgumentException($"--where: unknown operator \"{op}\" (one of {string.Join(" ", ReportsModel.QueryOps)})");
        var raw = m.Groups[3].Success ? m.Groups[3].Value : null;
        var cond = new ReportQueryCondition { Column = m.Groups[1].Value, Op = op };
        if (op is "isNull" or "isNotNull") return cond;
        if (raw == null) throw new ArgumentException($"--where: the operator {op} needs a value");
        cond.Value = Element(ValueOf(op, raw));
        return cond;
    }

    private static JsonNode? ValueOf(string op, string raw)
    {
        if (raw.StartsWith('@')) return new JsonObject { ["param"] = raw[1..] };
        if (op is "in" or "notIn" or "between") return new JsonArray(raw.Split(',', StringSplitOptions.TrimEntries).Select(Literal).ToArray());
        return Literal(raw);
    }

    private async Task<ReportQueryCondition> ConditionAsync(ReportDefinition def, SourceTable table)
    {
        var col = (await Out.SelectAsync("Column", table.Columns.Select(c => new CliPromptOption(c.Name, c.Name)).ToList())) ?? throw new WizardCancelled();
        var op = (await Out.SelectAsync("Operator", Options(ReportsModel.QueryOps), "=")) ?? throw new WizardCancelled();
        var cond = new ReportQueryCondition { Column = col, Op = op };
        if (op is "isNull" or "isNotNull") return cond;
        var parameters = def.Parameters.Where(p => op != "inRange" || p.Type == "dateRange").ToList();
        var options = new List<CliPromptOption>();
        if (op != "inRange") options.Add(new CliPromptOption("A value I type", NewValue));
        options.AddRange(parameters.Select(p => new CliPromptOption($"The report parameter {p.Key} ({p.Label})", p.Key)));
        if (options.Count == 0) throw new ArgumentException("inRange needs a dateRange parameter: add one first");
        var source = (await Out.SelectAsync("Value", options, options[0].Value)) ?? throw new WizardCancelled();
        if (source != NewValue) cond.Value = Element(new JsonObject { ["param"] = source });
        else
        {
            var hint = op is "in" or "notIn" ? "values separated by commas" : op == "between" ? "low,high" : "a value";
            var raw = (await Out.InputAsync($"Value ({hint})") ?? throw new WizardCancelled()).Trim();
            cond.Value = Element(ValueOf(op, raw));
        }
        return cond;
    }

    // ------------------------------------------------------------ preview and columns

    private static ReportDefinition WithDataset(ReportDefinition def, ReportDataset ds)
    {
        var copy = JsonSerializer.Deserialize<ReportDefinition>(JsonSerializer.Serialize(def, ReportsJson.Options), ReportsJson.Options)!;
        var i = copy.Datasets.FindIndex(d => d.Id == ds.Id);
        if (i >= 0) copy.Datasets[i] = ds;
        else copy.Datasets.Add(ds);
        return copy;
    }

    private async Task<ReportRun> RunPreviewAsync(ReportDefinition def, int maxRows = 200)
    {
        var node = Node(def).AsObject();
        if (string.IsNullOrEmpty((string?)node["id"])) node["id"] = "preview";
        if (string.IsNullOrEmpty((string?)node["title"])) node["title"] = "Preview";
        node.Remove("version");
        return await Service.PreviewAsync(new JsonObject { ["definition"] = node, ["maxRows"] = (double)maxRows }, Caller, Ct);
    }

    /// <summary>Shows the first 10 rows of a dataset. False: it failed and the user does not want to keep it.</summary>
    private async Task<bool> PreviewDatasetAsync(ReportDefinition def, ReportDataset ds)
    {
        var run = await RunPreviewAsync(WithDataset(def, ds));
        if (!run.Datasets.TryGetValue(ds.Id, out var result)) return true;
        if (result.Error != null)
        {
            Out.Warning($"The preview of {ds.Id} failed: {result.Error.Message}");
            return !Interactive || await Out.ConfirmAsync("Keep this dataset anyway?", false, null);
        }
        _known[ds.Id] = (result.Columns, result.RowCount);
        Out.Heading($"Preview of {ds.Id}", level: 2);
        if (result.Rows.Count == 0) Out.Info("No rows.");
        else Out.Table(result.Rows.Take(10).Select(r => r.Select(c => (object?)ReportsProcessor.Cell(c)).ToArray()).ToList(), result.Columns.Select(c => Col.Text(c.Label ?? c.Key)).ToList());
        if (result.RowCount > 10) Out.Info($"Showing 10 of {result.RowCount} rows.");
        return true;
    }

    /// <summary>The columns of a dataset: declared, the last preview, or a new one.</summary>
    public async Task<List<ReportColumn>> ColumnsOfAsync(ReportDefinition def, string datasetId)
    {
        if (_known.TryGetValue(datasetId, out var known)) return known.Columns;
        var ds = def.Datasets.FirstOrDefault(d => d.Id == datasetId);
        if (ds?.Columns is { Count: > 0 } declared) return declared;
        if (ds == null) return [];
        var run = await RunPreviewAsync(def);
        if (run.Datasets.TryGetValue(datasetId, out var r) && r.Error == null)
        {
            _known[datasetId] = (r.Columns, r.RowCount);
            return r.Columns;
        }
        return [];
    }

    public void Forget(string datasetId) => _known.Remove(datasetId);

    // ------------------------------------------------------------ blocks

    /// <summary>A table per dataset, a chart when there is a date or category column and a number, a stat for a dataset of one row and one number.</summary>
    public async Task<List<ReportBlock>> SuggestBlocksAsync(ReportDefinition def)
    {
        var taken = def.Blocks.Select(b => b.Id).ToList();
        var blocks = new List<ReportBlock>();
        string NewId(string wanted)
        {
            var id = Unique(wanted, taken);
            taken.Add(id);
            return id;
        }
        foreach (var ds in def.Datasets)
        {
            var columns = await ColumnsOfAsync(def, ds.Id);
            var rows = _known.TryGetValue(ds.Id, out var k) ? k.Rows : -1;
            var slug = Slug(ds.Id);
            blocks.Add(new ReportBlock { Id = NewId($"table-{slug}"), Type = "table", Dataset = ds.Id, Title = Titleize(ds.Id), Width = 12 });
            var numeric = columns.Where(c => NumericTypes.Contains(c.Type)).ToList();
            var x = columns.FirstOrDefault(c => c.Type is "date" or "datetime") ?? columns.FirstOrDefault(c => c.Type is "string" or "");
            if (numeric.Count > 0 && x != null && x != numeric[0] && rows != 1)
                blocks.Add(new ReportBlock
                {
                    Id = NewId($"chart-{slug}"), Type = "chart", Dataset = ds.Id, Title = Titleize(numeric[0].Key), Width = 12,
                    Chart = new ReportChart { Kind = x.Type is "date" or "datetime" ? "line" : "bar", X = x.Key, Series = numeric.Take(3).Select(c => new ReportChartSeries { Column = c.Key, Aggregate = "sum" }).ToList() },
                });
            if (rows == 1 && numeric.Count > 0)
                blocks.Add(new ReportBlock { Id = NewId($"stat-{slug}"), Type = "stat", Dataset = ds.Id, Value = numeric[0].Key, Aggregate = "first", Label = numeric[0].Label ?? Titleize(numeric[0].Key), Width = 3 });
        }
        return blocks;
    }

    public static string Describe(ReportBlock b) => b.Type switch
    {
        "table" => $"table of {b.Dataset}",
        "stat" => $"stat {b.Aggregate ?? "sum"} of {b.Dataset}.{b.Value}",
        "chart" => $"{b.Chart?.Kind} chart of {b.Dataset}: {b.Chart?.X} by {string.Join(", ", b.Chart?.Series.Select(s => s.Column) ?? [])}",
        _ => "text",
    };

    /// <summary>Each suggested block: accepted, edited (title, width), replaced by another or skipped (interactive); non-interactive keeps them as they are.</summary>
    public async Task<List<ReportBlock>> ReviewSuggestionsAsync(ReportDefinition def, List<ReportBlock> suggestions)
    {
        var kept = new List<ReportBlock>();
        foreach (var block in suggestions)
        {
            var choice = (await Out.SelectAsync($"Block {block.Id}: {Describe(block)}",
                [new("Keep it", "accept"), new("Change its title or width", "edit"), new("Replace it with another block", "replace"), new("Skip it", "skip")], "accept")) ?? throw new WizardCancelled();
            if (choice == "accept") kept.Add(block);
            else if (choice == "edit") kept.Add(await With(Flags.Of()).BlockAsync(def, block, onlyLayout: true));
            else if (choice == "replace") kept.Add(await With(Flags.Of()).BlockAsync(def, null));
        }
        return kept;
    }

    private static readonly List<CliPromptOption> WidthOptions =
    [
        new("Full width (12 of 12)", "12"), new("Two thirds (8)", "8"), new("Half (6)", "6"), new("A third (4)", "4"), new("A quarter (3)", "3"),
    ];

    /// <summary>One block. <paramref name="onlyLayout"/>: just the title and the width (editing a suggestion).</summary>
    public async Task<ReportBlock> BlockAsync(ReportDefinition def, ReportBlock? existing, string givenId = "", bool onlyLayout = false)
    {
        var type = onlyLayout ? existing!.Type : (await SelectAsync("type", "Block type", Options(BlockTypes), existing?.Type))!;
        var taken = def.Blocks.Where(b => b.Id != existing?.Id).Select(b => b.Id).ToList();
        var block = onlyLayout || existing != null && existing.Type == type ? Clone(existing!) : new ReportBlock { Type = type };
        block.Type = type;
        if (!onlyLayout)
        {
            var dataset = type == "text" ? null : await SelectAsync("on", "Dataset", def.Datasets.Select(d => new CliPromptOption(d.Id, d.Id)).ToList(), existing?.Dataset ?? (def.Datasets.Count == 1 ? def.Datasets[0].Id : null));
            block.Dataset = dataset;
            var wanted = Unique(Slug(type + (dataset != null ? "-" + dataset : "")), taken);
            block.Id = existing?.Id ?? (givenId != "" ? givenId : Interactive ? (await With(Flags.Of()).TextAsync("block", "Block id", wanted, required: true))! : wanted);
            if (existing == null && taken.Contains(block.Id)) throw Usage($"the block id \"{block.Id}\" is taken");
            var columns = dataset != null ? await ColumnsOfAsync(def, dataset) : [];
            var numeric = columns.Where(c => NumericTypes.Contains(c.Type)).ToList();
            if (numeric.Count == 0) numeric = columns;
            switch (type)
            {
                case "table":
                    {
                        var shown = await MultiAsync("columns", "Columns to show (none: all)", columns.Select(c => new CliPromptOption(c.Label ?? c.Key, c.Key)).ToList(), existing?.Columns, required: false);
                        block.Columns = shown is { Count: > 0 } ? shown : null;
                        var by = await SelectAsync("sort", "Sort by", columns.Select(c => new CliPromptOption(c.Label ?? c.Key, c.Key)).ToList(), existing?.Sort?.Column, required: false, none: "As the data comes");
                        if (!string.IsNullOrEmpty(by))
                        {
                            var parts = by.Split(':');
                            bool desc;
                            if (parts.Length > 1) desc = parts[1] == "desc";
                            else if (F.Has("sort")) desc = false;
                            else if (!Interactive) desc = existing?.Sort?.Desc == true;
                            else desc = (await Out.SelectAsync("Direction", [new("Ascending", "asc"), new("Descending", "desc")], existing?.Sort?.Desc == true ? "desc" : "asc")) == "desc";
                            block.Sort = new ReportSort { Column = parts[0], Desc = desc ? true : null };
                        }
                        else if (by == "") block.Sort = null;
                        block.PageSize = F.Get("page-size") is { } ps ? int.TryParse(ps, out var size) ? size : throw Usage("--page-size is a whole number") : block.PageSize;
                        break;
                    }
                case "stat":
                    {
                        block.Value = await SelectAsync("value", "Column", numeric.Select(c => new CliPromptOption(c.Label ?? c.Key, c.Key)).ToList(), existing?.Value);
                        block.Aggregate = await SelectAsync("aggregate", "How to combine the rows", Options(StatAggregates), existing?.Aggregate ?? "sum");
                        block.Label = await TextAsync("label", "Label", existing?.Label ?? Titleize(block.Value ?? ""));
                        var format = await SelectAsync("format", "Format", Options(ReportsModel.ColumnFormats), existing?.Format, required: false, none: "As it is");
                        block.Format = string.IsNullOrEmpty(format) ? format == null ? existing?.Format : null : format;
                        block.Compare = await ConfirmAsync("Compare with the previous period?", "compare", existing?.Compare != null) ? "previous-period" : null;
                        break;
                    }
                case "chart":
                    {
                        var chart = existing?.Chart ?? new ReportChart();
                        var kind = (await SelectAsync("kind", "Chart kind", Options(ChartKinds), existing?.Chart?.Kind ?? "line"))!;
                        var all = columns.Select(c => new CliPromptOption(c.Label ?? c.Key, c.Key)).ToList();
                        var x = (await SelectAsync("x", "X axis (a date or a category)", all, chart.X is { Length: > 0 } cx ? cx : columns.FirstOrDefault(c => c.Type is "date" or "datetime")?.Key))!;
                        var series = new List<ReportChartSeries>();
                        var picks = await MultiAsync("y", "Series (numbers to plot; col or col:aggregate)", numeric.Select(c => new CliPromptOption(c.Label ?? c.Key, c.Key)).ToList(), existing?.Chart?.Series.Select(s => s.Column).ToList())
                            ?? throw new CliPromptUnavailableException("Series", "y");
                        if (picks.Count == 0) throw new ArgumentException("pick at least one series");
                        foreach (var pick in picks)
                        {
                            var parts = pick.Split(':');
                            var was = existing?.Chart?.Series.FirstOrDefault(s => s.Column == parts[0]);
                            var agg = parts.Length > 1 ? parts[1] : F.Has("y") ? "sum" : await SelectAsync("aggregate", $"How to combine {parts[0]}", Options(SeriesAggregates), was?.Aggregate ?? "sum");
                            var s = new ReportChartSeries { Column = parts[0], Aggregate = agg };
                            if (kind == "combo") s.Kind = parts.Length > 2 ? parts[2] : F.Has("y") ? "bar" : await SelectAsync("series-kind", $"Draw {parts[0]} as", Options(["bar", "line"]), was?.Kind ?? "bar");
                            series.Add(s);
                        }
                        var splitBy = kind == "donut" ? null : await SelectAsync("split", "Split every series by", all, chart.SplitBy, required: false, none: "No split");
                        var xIsDate = columns.FirstOrDefault(c => c.Key == x)?.Type is "date" or "datetime";
                        var bucket = kind == "scatter" || !(xIsDate || F.Has("bucket")) ? null : await SelectAsync("bucket", "Group the dates by", Options(ReportsModel.Buckets), chart.Bucket, required: false, none: "As they are");
                        block.Chart = new ReportChart
                        {
                            Kind = kind, X = x, Series = series, SplitBy = string.IsNullOrEmpty(splitBy) ? null : splitBy, Bucket = string.IsNullOrEmpty(bucket) ? null : bucket,
                            Stacked = kind is "bar" or "area" or "combo" && await ConfirmAsync("Stack the series?", "stacked", chart.Stacked == true) ? true : null,
                            Horizontal = kind == "bar" && await ConfirmAsync("Draw the bars horizontally?", "horizontal", chart.Horizontal == true) ? true : null,
                            Percent = F.Has("percent") ? true : chart.Percent, YFormat = F.Get("format") ?? chart.YFormat, Y2Format = chart.Y2Format, Limit = F.Get("limit") is { } lim ? int.TryParse(lim, out var lm) ? lm : throw Usage("--limit is a whole number") : chart.Limit,
                        };
                        break;
                    }
                case "text":
                    block.Markdown = await MarkdownAsync(existing?.Markdown);
                    break;
            }
            block.Title = await TitleAsync(block, existing);
        }
        else block.Title = await TitleAsync(block, existing);
        var width = await SelectAsync("width", "Width on the 12 column grid", WidthOptions, Interactive ? existing?.Width?.ToString() ?? "12" : existing?.Width?.ToString(), required: false);
        if (!string.IsNullOrEmpty(width)) block.Width = int.TryParse(width, out var w) ? w : throw new ArgumentException("--width is a whole number from 1 to 12");
        return block;
    }

    private async Task<string?> TitleAsync(ReportBlock block, ReportBlock? existing)
    {
        var title = await TextAsync("block-title", "Title (optional)", existing?.Title);
        return string.IsNullOrEmpty(title) ? title == null ? block.Title : null : title;
    }

    private async Task<string> MarkdownAsync(string? current)
    {
        if (F.Get("markdown") is { } m) return m;
        if (!Interactive) throw new CliPromptUnavailableException("Text (markdown)", "markdown");
        var lines = new List<string>();
        while (true)
        {
            var line = await Out.InputAsync(lines.Count == 0 ? "Text (markdown), a line at a time; an empty line ends it" : "...", lines.Count == 0 ? current : null) ?? throw new WizardCancelled();
            if (line.Trim() == "" && lines.Count > 0) break;
            if (line.Trim() != "") lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static ReportBlock Clone(ReportBlock b) => JsonSerializer.Deserialize<ReportBlock>(JsonSerializer.Serialize(b, ReportsJson.Options), ReportsJson.Options)!;
}

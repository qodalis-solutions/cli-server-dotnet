using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Models;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>Commands that create and edit reports: the base reads the flags and wraps the wizard.</summary>
internal abstract class ReportsAuthoringProcessor : ReportsProcessor
{
    protected ReportsAuthoringProcessor(ReportsService service, IServiceProvider services, string command, string description) : base(service, services, command, description)
    {
        RequiredPermissions = [ReportsPermissions.Write];
    }

    protected static CliCommandParameterDescriptor Flag(string name, string description) => Param(name, description);
    protected static CliCommandParameterDescriptor Switch(string name, string description, string[]? aliases = null) =>
        new() { Name = name, Description = description, Type = CommandParameterType.Boolean, Aliases = aliases };
    protected static readonly CliCommandParameterDescriptor YesFlag = Switch("yes", "Do not ask for confirmation", ["y"]);
    protected static readonly CliCommandParameterDescriptor NoPreviewFlag = Switch("no-preview", "Do not run a dataset to show its first rows");

    protected static readonly CliCommandParameterDescriptor[] DetailFlags =
    [
        Flag("title", "The title"), Flag("category", "The category"), Flag("description", "The description"),
        Flag("required-permission", "A permission needed to see and run the report: a name of the server's permission catalog (a name outside it is accepted only here; none clears it)"),
    ];

    /// <summary>The flags of a dataset (<c>datasets add</c>, <c>datasets edit</c>).</summary>
    protected static readonly CliCommandParameterDescriptor[] DatasetFlags =
    [
        Flag("id", "The dataset id"), Flag("provider", "The data provider (data-explorer, code, ...)"), Flag("source", "A source of the provider"), Flag("kind", "builder, query or none (when the source allows both)"),
        Flag("query", "The query in the source's language"), Flag("query-file", "A file with the query (a path the filesystem plugin allows)"),
        Flag("table", "Builder: the table (schema.table)"), Flag("column", "Builder: a column, name[:function[:alias]] (a function is count, countDistinct, sum, avg, min, max or a bucket hour, day, week, month, quarter, year); repeat the flag"),
        Flag("where", "Builder: a filter, \"column op value\" or \"column op @parameter\" (repeat the flag; op: = != < <= > >= in notIn contains startsWith endsWith isNull isNotNull between inRange)"),
        Flag("order", "Builder: column[:desc] (repeat the flag)"), Flag("limit", "Builder: the row limit"), Flag("model", "Builder: the whole model as JSON"), NoPreviewFlag,
    ];

    /// <summary>The flags of a block (<c>blocks add</c>, <c>blocks edit</c>).</summary>
    protected static readonly CliCommandParameterDescriptor[] BlockFlags =
    [
        Flag("type", "stat, table, chart or text"), Flag("id", "The block id"), Flag("title", "The title"), Flag("width", "Width on the 12 column grid"), Flag("dataset", "The dataset the block shows"),
        Flag("columns", "table: the columns to show, separated by commas (none: all)"), Flag("sort", "table: column[:desc]"),
        Flag("value", "stat: the column"), Flag("aggregate", "stat: sum, avg, count, min, max, first or last"), Flag("label", "stat: the label"), Flag("format", "stat: the format"), Switch("compare", "stat: compare with the previous period"),
        Flag("kind", "chart: line, area, bar, donut, scatter or combo"), Flag("x", "chart: the x column"), Flag("series", "chart: the series, column[:aggregate[:bar|line]], separated by commas"),
        Flag("split-by", "chart: split the series by this column"), Flag("bucket", "chart: group dates by hour, day, week, month, quarter or year"), Switch("stacked", "chart: stack the series"), Switch("horizontal", "chart: horizontal bars"),
        Flag("markdown", "text: the markdown"),
    ];

    protected Wizard Start(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct) =>
        new(Service, Services, output, caller, Flags.From(command), ct) { NoPreview = Flag(command, "no-preview") };

    protected static string ItemId(CliProcessCommand command, int index) => CliValueHelpers.GetPositionals(command).ElementAtOrDefault(index) ?? "";

    /// <summary>A positional word becomes the flag of the same step (<c>blocks rm sales total</c> is <c>--block total</c>).</summary>
    protected static Wizard KeyedBy(Wizard w, CliProcessCommand command, int index, string flag)
    {
        if (ItemId(command, index) is { Length: > 0 } word && !w.F.Has(flag)) w.F.Add(flag, word);
        return w;
    }

    protected async Task<ReportDefinition> SaveAsync(ReportDefinition def, ReportsCaller caller, CancellationToken ct) =>
        await Service.UpdateReportAsync(def.Id, Wizard.Node(def), caller, ct);

    protected static ReportDefinition ParseDefinition(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ReportDefinition>(json, ReportsJson.Options) ?? throw new JsonException("it is empty");
        }
        catch (JsonException e)
        {
            throw ReportException.Of("invalid_definition", $"the definition is not valid JSON: {e.Message}", ("path", ""));
        }
    }

    protected static void WriteSummary(ICliOutput output, ReportDefinition def)
    {
        output.Heading("Summary", level: 2);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Id", def.Id), new("Title", def.Title), new("Category", def.Category ?? ""), new("Description", def.Description ?? ""), new("Permission", def.RequiredPermission ?? ""),
            new("Parameters", string.Join(", ", def.Parameters.Select(p => $"{p.Key} ({p.Type})"))),
        });
        if (def.Datasets.Count > 0)
            output.Table(def.Datasets.Select(d => new object?[] { d.Id, d.Source.Provider, d.Source.Source, d.Source.Query != null ? "query" : d.Source.Model != null ? "builder" : "" }).ToList(),
                [Col.Code("Dataset"), Col.Text("Provider"), Col.Text("Source"), Col.Text("Kind")]);
        if (def.Blocks.Count > 0)
            output.Table(def.Blocks.Select(b => new object?[] { b.Id, b.Type, Wizard.Describe(b), b.Width?.ToString() ?? "" }).ToList(), [Col.Code("Block"), Col.Text("Type"), Col.Text("What"), Col.Text("Width")]);
    }

    protected static void Saved(ICliOutput output, string verb, ReportDefinition saved)
    {
        output.Success($"{verb} the report {saved.Id} (version {saved.Version}).");
        output.Actions([new CliAction { Label = "Run it", Command = $"reports run {saved.Id}" }]);
    }
}

internal sealed class ReportsGroup : ReportsProcessor
{
    private readonly string _usage;

    public ReportsGroup(ReportsService service, IServiceProvider services, string command, string description, string usage, params ICliCommandProcessor[] children) : base(service, services, command, description)
    {
        _usage = usage;
        Processors = children;
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        output.Info(_usage);
        return Task.FromResult(0);
    }
}

// ------------------------------------------------------------------ create

internal sealed class CreateReport : ReportsAuthoringProcessor
{
    public CreateReport(ReportsService service, IServiceProvider services) : base(service, services, "create", "Creates a report: a wizard in the web terminal, flags in scripts")
    {
        Parameters =
        [
            Flag("id", "The report id (lower case letters, digits, . _ -)"), .. DetailFlags,
            Flag("param-def", "A parameter, key:type[:default[:options]] (options: value[=Label] separated by |); repeat the flag"),
            Flag("dataset", "A dataset, id:provider:source[:query] (the query, or a builder model as JSON when it starts with {); repeat the flag"),
            Flag("block", "A block: auto, table:dataset[:title], stat:dataset:column:aggregate[:label], chart:kind:dataset:x:column[,column][:title], text:markdown; repeat the flag"),
            Flag("json", "The whole definition as JSON (the flags above change it)"), Flag("definition-file", "A file with the definition as JSON"), NoPreviewFlag, YesFlag,
        ];
        Documentation = """
            Creates a report. In an interactive terminal it asks for everything it was not given (id, title, category, permission, parameters, datasets with a preview, blocks, a summary and a confirmation).
            In scripts every value is a flag and the confirmation is --yes. Flag grammar:
              --param-def key:type[:default[:options]]     range:dateRange:last-30-days   status:enum:open:open=Open|closed=Closed
              --dataset id:provider:source[:query]         orders:data-explorer:main:SELECT day, total FROM orders
                                                           orders:data-explorer:main:{"from":{"table":"orders"},"columns":[{"column":"total","aggregate":"sum"}]}
              --block table:dataset[:title] | stat:dataset:column:aggregate[:label] | chart:kind:dataset:x:col[,col][:title] | text:markdown | auto
            Or give the whole definition with --json or --definition-file. The same permissions and validation as the API (reports:write and the rights to the sources).
            """;
        Examples =
        [
            new("reports create", "The wizard"),
            new("reports create --id orders --title \"Orders\" --dataset d:data-explorer:main:\"SELECT * FROM orders\" --block table:d --yes", "Flags only"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var w = Start(command, output, caller, ct);
        var json = w.F.Get("json") ?? (w.F.Get("definition-file") is { } path ? await w.ReadFileAsync(path, "definition-file") : null);
        var def = json != null ? ParseDefinition(json) : new ReportDefinition();
        if (json != null) ApplyFlags(w, def);
        else await DetailsAsync(w, def);

        if (json == null)
        {
            if (w.F.Has("param-def")) foreach (var spec in w.F.All("param-def")) def.Parameters.Add(await w.With(Wizard.ParamDefFlags(spec), quiet: true).ParameterAsync());
            else if (w.Interactive) await w.AskParametersAsync(def.Parameters);

            if (w.F.Has("dataset")) foreach (var spec in w.F.All("dataset")) await AddDatasetAsync(w.With(DatasetSpec(spec), quiet: true), def);
            else if (w.Interactive) await AskDatasetsAsync(w, def);

            if (w.F.Has("block")) foreach (var spec in w.F.All("block"))
            {
                if (spec == "auto") def.Blocks.AddRange(await w.SuggestBlocksAsync(def));
                else def.Blocks.Add(await w.With(Wizard.BlockFlags(spec), quiet: true).BlockAsync(def, null));
            }
            else if (w.Interactive) await AskBlocksAsync(w, def);
        }

        WriteSummary(output, def);
        if (!await w.YesAsync($"Create the report {def.Id}?"))
        {
            output.Info("Cancelled; nothing was saved.");
            return 0;
        }
        Saved(output, "Created", await Service.CreateReportAsync(Wizard.Node(def), caller, ct));
        output.Text($"Run it with: reports run {def.Id}");
        return 0;
    }

    private static Flags DatasetSpec(string spec)
    {
        var p = spec.Split(':', 4);
        if (p.Length < 3 || p.Any(x => x == "") && p.Length < 4) throw new ArgumentException($"--dataset needs id:provider:source[:query], got \"{spec}\"");
        var f = Flags.Of(("id", p[0]), ("provider", p[1]), ("source", p[2]));
        if (p.Length > 3 && p[3] != "") f.Add(p[3].TrimStart().StartsWith('{') ? "model" : "query", p[3]);
        return f;
    }

    private static void ApplyFlags(Wizard w, ReportDefinition def)
    {
        if (w.F.Get("id") is { } id) def.Id = id;
        if (w.F.Get("title") is { } title) def.Title = title;
        if (w.F.Has("category")) def.Category = w.F.Get("category") is { Length: > 0 } c ? c : null;
        if (w.F.Has("description")) def.Description = w.F.Get("description") is { Length: > 0 } d ? d : null;
        if (w.F.Has("required-permission")) def.RequiredPermission = w.F.Get("required-permission") is { Length: > 0 } p and not "none" ? p : null;
    }

    private static async Task DetailsAsync(Wizard w, ReportDefinition def)
    {
        while (true)
        {
            def.Id = (await w.TextAsync("id", "Report id (lower case letters, digits, . _ -)", required: true, placeholder: "sales-by-day"))!;
            if (!w.Interactive || w.F.Has("id") || ReportsModel.IdPattern().IsMatch(def.Id)) break;
            w.Out.Warning("The id must match ^[a-z0-9][a-z0-9._-]{0,63}$");
        }
        def.Title = (await w.TextAsync("title", "Title", w.Interactive ? Wizard.Titleize(def.Id) : null, required: true))!;
        def.Category = await w.CategoryAsync(null) is { Length: > 0 } category ? category : null;
        def.Description = await w.TextAsync("description", "Description (optional)") is { Length: > 0 } description ? description : null;
        def.RequiredPermission = await w.PermissionAsync(null) is { Length: > 0 } permission ? permission : null;
    }

    private static async Task AddDatasetAsync(Wizard w, ReportDefinition def)
    {
        if (await w.DatasetAsync(def) is { } ds) def.Datasets.Add(ds);
    }

    private static async Task AskDatasetsAsync(Wizard w, ReportDefinition def)
    {
        while (true)
        {
            var choice = await w.Out.SelectAsync(def.Datasets.Count == 0 ? "A dataset is the data of the report. Add one?" : "Add another dataset?", [new("Add a dataset", "add"), new("Done", "done")], def.Datasets.Count == 0 ? "add" : "done");
            if (choice == null) throw new WizardCancelled();
            if (choice == "done") return;
            await AddDatasetAsync(w.With(Flags.Of()), def);
        }
    }

    private static async Task AskBlocksAsync(Wizard w, ReportDefinition def)
    {
        if (def.Datasets.Count > 0)
        {
            var suggested = await w.SuggestBlocksAsync(def);
            w.Out.Info($"Suggested blocks: {string.Join("; ", suggested.Select(b => $"{b.Id} ({Wizard.Describe(b)})"))}");
            def.Blocks.AddRange(await w.ReviewSuggestionsAsync(def, suggested));
        }
        while (true)
        {
            var choice = await w.Out.SelectAsync("Add another block?", [new("Add a block", "add"), new("Done", "done")], "done");
            if (choice == null) throw new WizardCancelled();
            if (choice == "done") return;
            def.Blocks.Add(await w.With(Flags.Of()).BlockAsync(def, null));
        }
    }
}

// ------------------------------------------------------------------ edit and set

internal sealed class EditReport : ReportsAuthoringProcessor
{
    public EditReport(ReportsService service, IServiceProvider services) : base(service, services, "edit", "Edits a report from a menu: details, parameters, datasets, blocks, layout")
    {
        TakesValue();
        Parameters = [NoPreviewFlag];
        Documentation = "A menu in the web terminal (every change opens the same steps as reports create); the changes are saved together when you choose Save. In scripts use reports set, params, datasets and blocks.";
    }

    private static readonly List<CliPromptOption> Menu =
    [
        new("Details: title, category, description, permission", "details"), new("Parameters", "parameters"), new("Datasets", "datasets"), new("Blocks", "blocks"),
        new("Layout: width and order of the blocks", "layout"), new("Save the changes", "save"), new("Discard the changes", "discard"),
    ];

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "name the report: reports edit <id>");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        if (!w.Interactive) throw new CliPromptUnavailableException("What do you want to change? In scripts use reports set, params, datasets or blocks", null);
        var changed = false;
        while (true)
        {
            var choice = await output.SelectAsync($"Editing {def.Title} ({def.Id}). What do you want to change?", Menu, changed ? "save" : "details") ?? throw new WizardCancelled();
            if (choice == "discard")
            {
                output.Info("Discarded; nothing was saved.");
                return 0;
            }
            if (choice == "save")
            {
                if (!changed)
                {
                    output.Info("Nothing changed.");
                    return 0;
                }
                Saved(output, "Saved", await SaveAsync(def, caller, ct));
                return 0;
            }
            changed |= await ChangeAsync(w.With(Flags.Of()), def, choice);
        }
    }

    private static async Task<bool> ChangeAsync(Wizard w, ReportDefinition def, string part)
    {
        switch (part)
        {
            case "details":
                def.Title = (await w.TextAsync("title", "Title", def.Title, required: true))!;
                def.Category = await w.CategoryAsync(def.Category) is { Length: > 0 } c ? c : null;
                def.Description = await w.TextAsync("description", "Description (optional)", def.Description) is { Length: > 0 } d ? d : null;
                def.RequiredPermission = await w.PermissionAsync(def.RequiredPermission) is { } p ? p.Length > 0 ? p : null : def.RequiredPermission;
                return true;
            case "parameters":
            {
                var action = await Pick(w, "Parameters", def.Parameters.Count > 0 ? [new("Add a parameter", "add"), new("Remove a parameter", "rm")] : [new("Add a parameter", "add")]);
                if (action == "add") def.Parameters.Add(await w.ParameterAsync());
                else if (action == "rm")
                {
                    var key = await PickItem(w, "Parameter to remove", def.Parameters.Select(x => x.Key));
                    def.Parameters.RemoveAll(x => x.Key == key);
                }
                return action != null;
            }
            case "datasets":
            {
                var action = await Pick(w, "Datasets", def.Datasets.Count > 0 ? [new("Add a dataset", "add"), new("Edit a dataset", "edit"), new("Remove a dataset", "rm")] : [new("Add a dataset", "add")]);
                if (action == "add" && await w.DatasetAsync(def) is { } added) def.Datasets.Add(added);
                else if (action == "edit")
                {
                    var pick = await PickItem(w, "Dataset to edit", def.Datasets.Select(x => x.Id));
                    var which = def.Datasets.First(x => x.Id == pick);
                    w.Forget(which.Id);
                    if (await w.DatasetAsync(def, which) is { } edited) def.Datasets[def.Datasets.IndexOf(which)] = edited;
                }
                else if (action == "rm")
                {
                    var pick = await PickItem(w, "Dataset to remove", def.Datasets.Select(x => x.Id));
                    def.Datasets.RemoveAll(x => x.Id == pick);
                }
                return action != null;
            }
            case "blocks":
            {
                var action = await Pick(w, "Blocks", def.Blocks.Count > 0 ? [new("Add a block", "add"), new("Edit a block", "edit"), new("Remove a block", "rm")] : [new("Add a block", "add")]);
                if (action == "add") def.Blocks.Add(await w.BlockAsync(def, null));
                else if (action == "edit")
                {
                    var pick = await PickItem(w, "Block to edit", def.Blocks.Select(x => x.Id));
                    var which = def.Blocks.First(x => x.Id == pick);
                    def.Blocks[def.Blocks.IndexOf(which)] = await w.BlockAsync(def, which);
                }
                else if (action == "rm")
                {
                    var pick = await PickItem(w, "Block to remove", def.Blocks.Select(x => x.Id));
                    def.Blocks.RemoveAll(x => x.Id == pick);
                }
                return action != null;
            }
            case "layout":
            {
                if (def.Blocks.Count == 0) return false;
                var picked = await PickItem(w, "Block", def.Blocks.Select(x => x.Id));
                var which = def.Blocks.First(x => x.Id == picked);
                var action = await Pick(w, $"{which.Id}: width {which.Width?.ToString() ?? "default"}, position {def.Blocks.IndexOf(which) + 1} of {def.Blocks.Count}", [new("Change its width", "width"), new("Move it", "move")]);
                if (action == "width") which.Width = int.Parse((await w.Out.SelectAsync("Width on the 12 column grid", [new("Full width (12)", "12"), new("Two thirds (8)", "8"), new("Half (6)", "6"), new("A third (4)", "4"), new("A quarter (3)", "3")], which.Width?.ToString() ?? "12")) ?? throw new WizardCancelled());
                else if (action == "move")
                {
                    var to = int.Parse((await w.Out.SelectAsync("Move it to position", Enumerable.Range(1, def.Blocks.Count).Select(n => new CliPromptOption(n.ToString(), n.ToString())).ToList(), (def.Blocks.IndexOf(which) + 1).ToString())) ?? throw new WizardCancelled());
                    def.Blocks.Remove(which);
                    def.Blocks.Insert(to - 1, which);
                }
                return action != null;
            }
        }
        return false;
    }

    private static async Task<string?> Pick(Wizard w, string message, List<CliPromptOption> options) =>
        await w.Out.SelectAsync(message, [.. options, new("Back", "back")], "back") is { } a and not "back" ? a : null;

    private static async Task<string> PickItem(Wizard w, string message, IEnumerable<string> items) =>
        await w.Out.SelectAsync(message, items.Select(i => new CliPromptOption(i, i)).ToList()) ?? throw new WizardCancelled();
}

internal sealed class SetReport : ReportsAuthoringProcessor
{
    public SetReport(ReportsService service, IServiceProvider services) : base(service, services, "set", "Changes the details of a report: title, category, description, required permission")
    {
        TakesValue();
        Parameters = DetailFlags;
        Examples = [new("reports set sales --title \"Sales\" --category Finance --required-permission data:query", "Change three details")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports set <id> [--title ...] [--category ...] [--description ...] [--required-permission ...]");
        var f = Flags.From(command);
        if (!f.Any("title", "category", "description", "required-permission")) throw new ArgumentException("name what to change: --title, --category, --description or --required-permission");
        var def = await Service.GetReportAsync(id, caller, ct);
        string? Value(string name) => f.Get(name) is { Length: > 0 } v && v != "none" ? v : null;
        if (f.Has("title")) def.Title = f.Get("title")!;
        if (f.Has("category")) def.Category = Value("category");
        if (f.Has("description")) def.Description = f.Get("description") is { Length: > 0 } d ? d : null;
        if (f.Has("required-permission")) def.RequiredPermission = Value("required-permission");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

// ------------------------------------------------------------------ parameters, datasets, blocks

internal sealed class ParamsAdd : ReportsAuthoringProcessor
{
    public ParamsAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds a parameter to a report")
    {
        TakesValue();
        Parameters =
        [
            Flag("key", "The parameter key"), Flag("label", "The label"), Flag("type", "string, number, integer, boolean, date, datetime, dateRange, enum or multiEnum"),
            Flag("default", "The default value (a preset such as last-30-days for a dateRange)"), Flag("options", "enum, multiEnum: value[=Label] separated by |"), Switch("required", "A value is required"), Flag("min", "number: the least"), Flag("max", "number: the most"),
        ];
        Examples = [new("reports params add sales --key range --type dateRange --default last-30-days"), new("reports params add sales --key status --type enum --options open=Open|closed=Closed --default open")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports params add <id> --key k --type t [--default v]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        def.Parameters.Add(await w.ParameterAsync());
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class ParamsRemove : ReportsAuthoringProcessor
{
    public ParamsRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a parameter from a report")
    {
        TakesValue();
        Parameters = [Flag("key", "The parameter key")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports params rm <id> <key>");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "key");
        var def = await Service.GetReportAsync(id, caller, ct);
        var key = (await w.SelectAsync("key", "Parameter to remove", def.Parameters.Select(p => new CliPromptOption(p.Key, p.Key)).ToList()))!;
        if (def.Parameters.RemoveAll(p => p.Key == key) == 0) throw new ArgumentException($"the report has no parameter \"{key}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class DatasetsAdd : ReportsAuthoringProcessor
{
    public DatasetsAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds a dataset to a report")
    {
        TakesValue();
        Parameters = DatasetFlags;
        Examples =
        [
            new("reports datasets add sales --provider data-explorer --source main --id orders --query \"SELECT day, total FROM orders\""),
            new("reports datasets add sales --provider data-explorer --source main --id orders --table orders --column placed_at:day:day --column total:sum:total --where \"total > @min\" --order day --limit 100"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports datasets add <id> --provider p --source s [--query q]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        if (await w.DatasetAsync(def) is not { } ds)
        {
            output.Info("The dataset was not added.");
            return 0;
        }
        def.Datasets.Add(ds);
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class DatasetsEdit : ReportsAuthoringProcessor
{
    public DatasetsEdit(ReportsService service, IServiceProvider services) : base(service, services, "edit", "Changes a dataset of a report (the flags you give replace its values)")
    {
        TakesValue();
        Parameters = [Flag("dataset", "The dataset id"), .. DatasetFlags];
        Examples = [new("reports datasets edit sales orders --query \"SELECT day, total FROM orders WHERE total > @min\"")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports datasets edit <id> <dataset> [flags]");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "dataset");
        var def = await Service.GetReportAsync(id, caller, ct);
        var name = (await w.SelectAsync("dataset", "Dataset to edit", def.Datasets.Select(d => new CliPromptOption(d.Id, d.Id)).ToList()))!;
        var current = def.Datasets.FirstOrDefault(d => d.Id == name) ?? throw new ArgumentException($"the report has no dataset \"{name}\"");
        if (!w.F.Has("provider")) w.F.Add("provider", current.Source.Provider);
        if (!w.F.Has("source")) w.F.Add("source", current.Source.Source);
        w.Forget(name);
        if (await w.DatasetAsync(def, current) is not { } ds)
        {
            output.Info("The dataset was not changed.");
            return 0;
        }
        def.Datasets[def.Datasets.IndexOf(current)] = ds;
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class DatasetsRemove : ReportsAuthoringProcessor
{
    public DatasetsRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a dataset from a report (the blocks that show it must go first)")
    {
        TakesValue();
        Parameters = [Flag("dataset", "The dataset id")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports datasets rm <id> <dataset>");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "dataset");
        var def = await Service.GetReportAsync(id, caller, ct);
        var name = (await w.SelectAsync("dataset", "Dataset to remove", def.Datasets.Select(d => new CliPromptOption(d.Id, d.Id)).ToList()))!;
        if (def.Datasets.RemoveAll(d => d.Id == name) == 0) throw new ArgumentException($"the report has no dataset \"{name}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksAdd : ReportsAuthoringProcessor
{
    public BlocksAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds a block (stat, table, chart or text) to a report")
    {
        TakesValue();
        Parameters = BlockFlags;
        Examples =
        [
            new("reports blocks add sales --type table --dataset d --title Orders"),
            new("reports blocks add sales --type stat --dataset d --value n --aggregate sum --label Orders"),
            new("reports blocks add sales --type chart --dataset d --kind line --x day --series n:sum --bucket day"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports blocks add <id> --type table|stat|chart|text ...");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        def.Blocks.Add(await w.BlockAsync(def, null));
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksEdit : ReportsAuthoringProcessor
{
    public BlocksEdit(ReportsService service, IServiceProvider services) : base(service, services, "edit", "Changes a block of a report (the flags you give replace its values)")
    {
        TakesValue();
        Parameters = [Flag("block", "The block id"), .. BlockFlags];
        Examples = [new("reports blocks edit sales total --title \"All orders\" --width 4")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports blocks edit <id> <block> [flags]");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "block");
        var def = await Service.GetReportAsync(id, caller, ct);
        var name = (await w.SelectAsync("block", "Block to edit", def.Blocks.Select(b => new CliPromptOption(b.Id, b.Id)).ToList()))!;
        var current = def.Blocks.FirstOrDefault(b => b.Id == name) ?? throw new ArgumentException($"the report has no block \"{name}\"");
        w.F.Add("id", name);
        if (!w.F.Has("type")) w.F.Add("type", current.Type);
        if (!w.F.Has("dataset") && current.Dataset != null) w.F.Add("dataset", current.Dataset);
        def.Blocks[def.Blocks.IndexOf(current)] = await w.BlockAsync(def, current);
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksRemove : ReportsAuthoringProcessor
{
    public BlocksRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a block from a report")
    {
        TakesValue();
        Parameters = [Flag("block", "The block id")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports blocks rm <id> <block>");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "block");
        var def = await Service.GetReportAsync(id, caller, ct);
        var name = (await w.SelectAsync("block", "Block to remove", def.Blocks.Select(b => new CliPromptOption(b.Id, b.Id)).ToList()))!;
        if (def.Blocks.RemoveAll(b => b.Id == name) == 0) throw new ArgumentException($"the report has no block \"{name}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksMove : ReportsAuthoringProcessor
{
    public BlocksMove(ReportsService service, IServiceProvider services) : base(service, services, "move", "Moves a block to a position (1 is the first)")
    {
        TakesValue();
        Parameters = [Flag("block", "The block id"), Flag("to", "The position, 1 to the number of blocks")];
        Examples = [new("reports blocks move sales total --to 1")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports blocks move <id> <block> --to <position>");
        var w = KeyedBy(Start(command, output, caller, ct), command, 1, "block");
        var def = await Service.GetReportAsync(id, caller, ct);
        var name = (await w.SelectAsync("block", "Block to move", def.Blocks.Select(b => new CliPromptOption(b.Id, b.Id)).ToList()))!;
        var block = def.Blocks.FirstOrDefault(b => b.Id == name) ?? throw new ArgumentException($"the report has no block \"{name}\"");
        var to = (await w.SelectAsync("to", "Move it to position", Enumerable.Range(1, def.Blocks.Count).Select(n => new CliPromptOption(n.ToString(), n.ToString())).ToList(), (def.Blocks.IndexOf(block) + 1).ToString()))!;
        if (!int.TryParse(to, out var position) || position < 1 || position > def.Blocks.Count) throw new ArgumentException($"--to is a position from 1 to {def.Blocks.Count}");
        def.Blocks.Remove(block);
        def.Blocks.Insert(position - 1, block);
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

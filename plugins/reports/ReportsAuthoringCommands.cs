using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Reports;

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
        Flag("title", "The title"), Flag("category", "The category (empty: none)"), Flag("description", "The description"), Flag("icon", "An icon name"),
        Flag("required-permission", "A permission needed to see and run the report: a name of the server's permission catalog (a name outside it is accepted only here; none clears it)"),
    ];

    /// <summary>The flags that define parameters (<c>create</c>, <c>params add</c>).</summary>
    protected static readonly CliCommandParameterDescriptor[] ParamFlags =
    [
        Flag("param-def", "A parameter, key:type[:default] (repeat the flag; key* is required; types: string number integer boolean date datetime dateRange enum multiEnum)"),
        Flag("param-options", "Options of an enum parameter, key=a,b=Label (comma-separated values, each optionally value=Label; repeat the flag per parameter)"),
    ];

    /// <summary>The flags of a dataset: <c>--dataset &lt;id&gt;</c> starts one and the flags after it belong to it (<c>create</c>, <c>datasets add</c>, <c>datasets edit</c>).</summary>
    protected static readonly CliCommandParameterDescriptor[] DatasetFlags =
    [
        Flag("dataset", "Starts a dataset: its id (repeat the flag for more; the flags below belong to the dataset before them)"),
        Flag("provider", "The data provider (data-explorer, code, ...)"), Flag("source", "A source of the provider"),
        Flag("query", "The query in the source's language"), Flag("query-file", "A file with the query, read through the server's file storage"),
        Flag("table", "Builder: the table (schema.table)"), Flag("column", "Builder: a column, name[:function[:alias]] (a function is count, countDistinct, sum, avg, min, max or a bucket hour, day, week, month, quarter, year); repeat the flag"),
        Flag("where", "Builder: a filter, \"column op value\" or \"column op @parameter\" (repeat the flag; op: = != < <= > >= in notIn contains startsWith endsWith isNull isNotNull between inRange)"),
        Flag("order", "Builder: column[:desc] (repeat the flag)"), Flag("limit", "Builder: the row limit"), Flag("map", "queryParam=reportParam (repeat the flag)"), NoPreviewFlag,
    ];

    /// <summary>The flags of a block: <c>--block &lt;id&gt;</c> starts one and the flags after it belong to it (<c>create</c>, <c>blocks add</c>, <c>blocks edit</c>).</summary>
    protected static readonly CliCommandParameterDescriptor[] BlockFlags =
    [
        Flag("block", "Starts a block: its id (repeat the flag for more; the flags below belong to the block before them)"),
        Flag("type", "stat, table, chart or text"), Flag("on", "The dataset of the block"),
        Flag("kind", "chart: line, area, bar, donut, scatter or combo"), Flag("x", "chart: the X column"), Flag("y", "chart: series, column[:aggregate] (repeat the flag or separate with commas)"),
        Flag("split", "chart: split the series by this column"), Flag("bucket", "chart: hour, day, week, month, quarter or year"), Flag("format", "stat, chart: the value format"),
        Flag("value", "stat: the value column"), Flag("aggregate", "stat: sum, avg, count, min, max, first or last"), Flag("label", "stat: the label"), Switch("compare", "stat: compare with the previous period"),
        Flag("columns", "table: the columns to show, comma separated"), Flag("sort", "table: column[:desc]"), Flag("markdown", "text: the markdown"),
        Switch("stacked", "chart: stack the series"), Switch("horizontal", "chart: horizontal bars"), Switch("percent", "chart: percent of the total"), Flag("page-size", "table: rows per page"),
        Flag("block-title", "The block title"), Flag("width", "Width in columns, 1 to 12"), Switch("no-blocks", "Do not add the suggested blocks"),
    ];

    protected Wizard Start(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct) =>
        new(Service, Services, output, caller, Flags.From(command), ct) { NoPreview = Flag(command, "no-preview") };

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

    /// <summary>The positional words after the command (<c>&lt;id&gt; &lt;item&gt;</c>), or a usage error when fewer than <paramref name="count"/>.</summary>
    protected static List<string> Words(CliProcessCommand command, int count, string usage)
    {
        var words = QdValueHelpers.GetPositionals(command).ToList();
        if (words.Count < count) throw ReportException.Of("invalid_parameter", usage);
        return words;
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

    protected static string ErrorText(Exception ex) => ReportsProcessor.ErrorOf(ex);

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
    private static readonly string[] DatasetFlagNames = ["provider", "source", "query", "query-file", "table", "column", "where", "order", "limit", "map"];

    public CreateReport(ReportsService service, IServiceProvider services) : base(service, services, "create", "Creates a report: a wizard in the web terminal, flags in scripts")
    {
        Parameters =
        [
            Flag("id", "The report id (lower case letters, digits, . _ -)"), .. DetailFlags, .. ParamFlags, .. DatasetFlags, .. BlockFlags,
            Flag("json", "The whole definition as JSON (the flags above change it)"), Flag("definition-file", "A file with the definition as JSON, read through the server's file storage"), YesFlag,
        ];
        Documentation = """
            Creates a report. In an interactive terminal it asks for everything it was not given (id, title, category, permission, parameters, datasets with a preview, blocks, a summary and a confirmation).
            In scripts every value is a flag and the confirmation is --yes. The order of the flags matters: --dataset <id> and --block <id> start a group and the flags after them belong to it.
              --param-def key:type[:default] (repeat; key* is required)   --param-options key=a,b=Label
              --dataset <id> --provider p --source s (--query q | --query-file path | --table t --column c[:fn[:as]] --where "c op v|@param" --order c[:desc] --limit n) --map q=param
              --block <id> --type stat|table|chart|text --on <dataset> ... (stat: --value --aggregate --label --format; table: --columns --sort; chart: --kind --x --y --split --bucket; text: --markdown; all: --block-title --width)
              --no-blocks: no suggested blocks (without --block and a terminal the suggested blocks are added)
            Or give the whole definition with --json or --definition-file. The same permissions and validation as the API (reports:write and the rights to the sources).
            """;
        Examples =
        [
            new("reports create", "The wizard"),
            new("reports create --id orders --title Orders --dataset d --provider data-explorer --source main --query \"SELECT day, total FROM orders\" --block t --type table --on d --yes", "Flags only"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var w = Start(command, output, caller, ct);
        var json = w.F.Get("json") ?? (w.F.Get("definition-file") is { } path ? await w.ReadFileAsync(path, "definition-file") : null);
        var def = json != null ? ParseDefinition(json) : new ReportDefinition();
        if (json != null) ApplyFlags(w, def);
        else
        {
            await DetailsAsync(w, def);
            await w.ParametersStepAsync(def.Parameters);
            await DatasetsStepAsync(w, def);
            await BlocksStepAsync(w, def);
        }

        WriteSummary(output, def);
        if (!await w.YesAsync($"Create the report {def.Id}?"))
        {
            output.Info("Not created.");
            return 1;
        }
        Saved(output, "Created", await Service.CreateReportAsync(Wizard.Node(def), caller, ct));
        output.Text($"Run it with: reports run {def.Id}");
        return 0;
    }

    private static void ApplyFlags(Wizard w, ReportDefinition def)
    {
        if (w.F.Get("id") is { } id) def.Id = id;
        if (w.F.Get("title") is { } title) def.Title = title;
        if (w.F.Has("category")) def.Category = w.F.Get("category") is { Length: > 0 } c ? c : null;
        if (w.F.Has("description")) def.Description = w.F.Get("description") is { Length: > 0 } d ? d : null;
        if (w.F.Has("icon")) def.Icon = w.F.Get("icon") is { Length: > 0 } i ? i : null;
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
        if (w.F.Get("icon") is { Length: > 0 } icon) def.Icon = icon;
    }

    /// <summary>The datasets: one per <c>--dataset &lt;id&gt;</c> group (the flags before the first group make one more when they are dataset flags), else asked in a terminal.</summary>
    internal static async Task DatasetsStepAsync(Wizard w, ReportDefinition def)
    {
        var (before, groups) = w.F.Group("dataset");
        var specs = new List<(string Id, Flags Flags)>();
        if (DatasetFlagNames.Any(n => before.Has(n))) specs.Add(("", before));
        specs.AddRange(groups);
        if (specs.Count > 0)
        {
            foreach (var (id, flags) in specs)
                if (await w.With(flags).DatasetAsync(def, null, id) is { } ds) def.Datasets.Add(ds);
            return;
        }
        if (w.Interactive) await AskDatasetsAsync(w, def);
    }

    /// <summary>The blocks: one per <c>--block &lt;id&gt;</c> group, else (<c>--no-blocks</c> aside) the suggested ones: added as they are in a script, reviewed in a terminal.</summary>
    internal static async Task BlocksStepAsync(Wizard w, ReportDefinition def)
    {
        var (_, groups) = w.F.Group("block");
        if (groups.Count > 0)
        {
            foreach (var (id, flags) in groups) def.Blocks.Add(await w.With(flags).BlockAsync(def, null, id));
            return;
        }
        if (w.F.Has("no-blocks")) return;
        if (!w.Interactive)
        {
            def.Blocks.AddRange(await w.SuggestBlocksAsync(def));
            return;
        }
        await AskBlocksAsync(w, def);
    }

    private static async Task AskDatasetsAsync(Wizard w, ReportDefinition def)
    {
        while (true)
        {
            var choice = await w.Out.SelectAsync(def.Datasets.Count == 0 ? "A dataset is the data of the report. Add one?" : "Add another dataset?", [new("Add a dataset", "add"), new("Done", "done")], def.Datasets.Count == 0 ? "add" : "done");
            if (choice == null) throw new WizardCancelled();
            if (choice == "done") return;
            if (await w.With(Flags.Of()).DatasetAsync(def) is { } ds) def.Datasets.Add(ds);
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
        Documentation = "A menu in the web terminal (every change opens the same steps as reports create); the changes are saved together when you choose Save. It needs a terminal that can answer prompts: in scripts use reports set, params, datasets and blocks.";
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
        if (!w.Interactive) throw ReportException.Of("invalid_parameter", "reports edit needs an interactive terminal; script it with reports set, params, datasets and blocks");
        var def = await Service.GetReportAsync(id, caller, ct);
        var changed = false;
        while (true)
        {
            var choice = await output.SelectAsync($"Editing {def.Title} ({def.Id}). What do you want to change?", Menu, changed ? "save" : "details") ?? throw new WizardCancelled();
            if (choice == "discard")
            {
                output.Info("Nothing saved.");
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
            try
            {
                changed |= await ChangeAsync(w.With(Flags.Of()), def, choice);
            }
            catch (WizardCancelled)
            {
            }
            catch (Exception ex) when (ex is ReportException or ArgumentException)
            {
                output.Error($"Error: {ErrorText(ex)}");
            }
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
    public SetReport(ReportsService service, IServiceProvider services) : base(service, services, "set", "Changes the details of a report: title, category, description, required permission, icon")
    {
        TakesValue();
        Parameters = DetailFlags;
        Examples = [new("reports set sales --title \"Sales\" --category Finance --required-permission data:query", "Change three details")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports set <id> [--title ...] [--category ...] [--description ...] [--required-permission ...] [--icon ...]");
        var f = Flags.From(command);
        if (!f.Any("title", "category", "description", "required-permission", "icon")) throw ReportException.Of("invalid_parameter", "nothing to change: pass --title, --category, --description, --required-permission or --icon");
        var def = await Service.GetReportAsync(id, caller, ct);
        string? Value(string name) => f.Get(name) is { Length: > 0 } v && v != "none" ? v : null;
        if (f.Has("title")) def.Title = f.Get("title")!;
        if (f.Has("category")) def.Category = Value("category");
        if (f.Has("description")) def.Description = f.Get("description") is { Length: > 0 } d ? d : null;
        if (f.Has("icon")) def.Icon = f.Get("icon") is { Length: > 0 } i ? i : null;
        if (f.Has("required-permission")) def.RequiredPermission = Value("required-permission");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

// ------------------------------------------------------------------ parameters, datasets, blocks

internal sealed class ParamsAdd : ReportsAuthoringProcessor
{
    public ParamsAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds parameters to a report")
    {
        TakesValue();
        Parameters = ParamFlags;
        Examples = [new("reports params add sales --param-def range:dateRange:last-30-days"), new("reports params add sales --param-def status*:enum:open --param-options status=open=Open,closed=Closed")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports params add <id> --param-def key:type[:default]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        var before = def.Parameters.Count;
        await w.ParametersStepAsync(def.Parameters);
        if (def.Parameters.Count == before) throw ReportException.Of("invalid_parameter", "--param-def is required (key:type[:default])");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class ParamsRemove : ReportsAuthoringProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public ParamsRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a parameter from a report: reports params rm <id> <key>")
    {
        TakesValue();
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports params rm <id> <key>");
        var def = await Service.GetReportAsync(words[0], caller, ct);
        if (def.Parameters.RemoveAll(p => p.Key == words[1]) == 0) throw ReportException.Of("not_found", $"the report has no parameter \"{words[1]}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class DatasetsAdd : ReportsAuthoringProcessor
{
    public DatasetsAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds datasets to a report (a wizard; every step is a flag)")
    {
        TakesValue();
        Parameters = DatasetFlags;
        Examples =
        [
            new("reports datasets add sales --dataset orders --provider data-explorer --source main --query \"SELECT day, total FROM orders\""),
            new("reports datasets add sales --dataset orders --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --where \"total > @min\" --order day --limit 100"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports datasets add <id> --dataset <dataset-id> --provider p --source s [--query q]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        var before = def.Datasets.Count;
        var (flagsBefore, groups) = w.F.Group("dataset");
        if (groups.Count > 0 || flagsBefore.Any("provider", "source", "query", "query-file", "table", "column", "where", "order", "limit", "map")) await CreateReport.DatasetsStepAsync(w, def);
        else if (w.Interactive && await w.With(Flags.Of()).DatasetAsync(def) is { } ds) def.Datasets.Add(ds);
        if (def.Datasets.Count == before) throw ReportException.Of("invalid_parameter", "--provider and --source are required (and --query, or --table with --column)");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class DatasetsEdit : ReportsAuthoringProcessor
{
    public DatasetsEdit(ReportsService service, IServiceProvider services) : base(service, services, "edit", "Changes a dataset: reports datasets edit <id> <dataset-id> [flags of datasets add] (the flags you give replace its values)")
    {
        TakesValue();
        Parameters = DatasetFlags.Where(f => f.Name != "dataset").ToArray();
        Examples = [new("reports datasets edit sales orders --query \"SELECT day, total FROM orders WHERE total > @min\"")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports datasets edit <id> <dataset-id> [--provider ...] [--source ...] [--query ...]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(words[0], caller, ct);
        var current = def.Datasets.FirstOrDefault(d => d.Id == words[1]) ?? throw ReportException.Of("not_found", $"the report has no dataset \"{words[1]}\"");
        if (!w.F.Has("provider")) w.F.Add("provider", current.Source.Provider);
        if (!w.F.Has("source")) w.F.Add("source", current.Source.Source);
        w.Forget(current.Id);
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
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public DatasetsRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a dataset (the blocks that show it must go first): reports datasets rm <id> <dataset-id>")
    {
        TakesValue();
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports datasets rm <id> <dataset-id>");
        var def = await Service.GetReportAsync(words[0], caller, ct);
        if (def.Datasets.RemoveAll(d => d.Id == words[1]) == 0) throw ReportException.Of("not_found", $"the report has no dataset \"{words[1]}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksAdd : ReportsAuthoringProcessor
{
    public BlocksAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Adds a block (stat, table, chart or text) to a report (a wizard; every step is a flag)")
    {
        TakesValue();
        Parameters = BlockFlags.Where(f => f.Name != "no-blocks").ToArray();
        Examples =
        [
            new("reports blocks add sales --block orders --type table --on d --block-title Orders"),
            new("reports blocks add sales --block total --type stat --on d --value n --aggregate sum --label Orders"),
            new("reports blocks add sales --block trend --type chart --on d --kind line --x day --y n:sum --bucket day"),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports blocks add <id> --block <block-id> --type table --on <dataset>");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        var (before, groups) = w.F.Group("block");
        var scope = new Flags();
        foreach (var (name, value) in Enumerate(before)) scope.Add(name, value);
        if (groups.Count > 0) foreach (var (name, value) in Enumerate(groups[0].Flags)) scope.Add(name, value);
        def.Blocks.Add(await w.With(scope).BlockAsync(def, null, groups.Count > 0 ? groups[0].Id : ""));
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }

    private static IEnumerable<(string Name, string Value)> Enumerate(Flags flags) => flags.Items;
}

internal sealed class BlocksEdit : ReportsAuthoringProcessor
{
    public BlocksEdit(ReportsService service, IServiceProvider services) : base(service, services, "edit", "Changes a block: reports blocks edit <id> <block-id> [flags of blocks add] (what the flags do not mention stays)")
    {
        TakesValue();
        Parameters = BlockFlags.Where(f => f.Name is not ("block" or "no-blocks")).ToArray();
        Examples = [new("reports blocks edit sales total --block-title \"All orders\" --width 4")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports blocks edit <id> <block-id> [--type ...] [--on ...]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(words[0], caller, ct);
        var current = def.Blocks.FirstOrDefault(b => b.Id == words[1]) ?? throw ReportException.Of("not_found", $"the report has no block \"{words[1]}\"");
        // without prompts the flags change the block, so what they do not mention stays: the type and dataset default to the block's own
        if (!w.Interactive)
        {
            if (!w.F.Has("type")) w.F.Add("type", current.Type);
            if (!w.F.Has("on") && current.Dataset != null) w.F.Add("on", current.Dataset);
        }
        def.Blocks[def.Blocks.IndexOf(current)] = await w.BlockAsync(def, current);
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksRemove : ReportsAuthoringProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public BlocksRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Removes a block: reports blocks rm <id> <block-id>")
    {
        TakesValue();
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports blocks rm <id> <block-id>");
        var def = await Service.GetReportAsync(words[0], caller, ct);
        if (def.Blocks.RemoveAll(b => b.Id == words[1]) == 0) throw ReportException.Of("not_found", $"the report has no block \"{words[1]}\"");
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }
}

internal sealed class BlocksMove : ReportsAuthoringProcessor
{
    public BlocksMove(ReportsService service, IServiceProvider services) : base(service, services, "move", "Moves a block: reports blocks move <id> <block-id> --to <position, from 1> | --before <block> | --after <block>")
    {
        TakesValue();
        Parameters = [Flag("to", "The new position, from 1"), Flag("before", "Place it before this block"), Flag("after", "Place it after this block")];
        Examples = [new("reports blocks move sales total --to 1"), new("reports blocks move sales total --after trend")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = Words(command, 2, "usage: reports blocks move <id> <block-id> --to <position> | --before <block> | --after <block>");
        var f = Flags.From(command);
        var to = f.Get("to");
        var before = f.Get("before");
        var after = f.Get("after");
        if (to == null && before == null && after == null) throw ReportException.Of("invalid_parameter", "--to, --before or --after is required");
        var def = await Service.GetReportAsync(words[0], caller, ct);
        def.Blocks = MoveBlock(def.Blocks, words[1], to == null ? null : int.TryParse(to, out var n) ? n - 1 : throw ReportException.Of("invalid_parameter", "--to is a position from 1"), before, after);
        Saved(output, "Updated", await SaveAsync(def, caller, ct));
        return 0;
    }

    /// <summary>Moves the block <paramref name="id"/> to <paramref name="to"/> (0-based, kept within the list), or before or after another block.</summary>
    internal static List<ReportBlock> MoveBlock(List<ReportBlock> blocks, string id, int? to, string? before, string? after)
    {
        var block = blocks.FirstOrDefault(b => b.Id == id) ?? throw ReportException.Of("not_found", $"the report has no block \"{id}\"");
        var rest = blocks.Where(b => b != block).ToList();
        int at;
        if (to != null) at = Math.Max(0, Math.Min(rest.Count, to.Value));
        else
        {
            var reference = before ?? after;
            var i = rest.FindIndex(b => b.Id == reference);
            if (i < 0) throw ReportException.Of("not_found", $"the report has no block \"{reference}\"");
            at = before != null ? i : i + 1;
        }
        rest.Insert(at, block);
        return rest;
    }
}

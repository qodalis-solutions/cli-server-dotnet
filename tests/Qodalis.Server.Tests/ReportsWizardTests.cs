using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Creating and editing reports from the terminal: the wizards (prompts answered the way the web terminal does) and the flag grammar of scripts.</summary>
public sealed class ReportsWizardTests
{
    private static readonly string Root = $"{Admin},billing:view";

    private const string NoneValue = "__none__";

    private static readonly string Commander = $"admin;commands:execute,{All},data:query";

    private sealed class FakeExplorer : IQdDataExplorerService
    {
        public List<QdDataExplorerRequest> Requests { get; } = [];

        public IReadOnlyList<QdDataExplorerSource> Sources() =>
        [
            new() { Name = "main", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Postgres, Description = "The main database" },
            new() { Name = "docs", Language = DataExplorerLanguage.Json },
        ];

        public Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new DataExplorerSchemaResult
        {
            Source = name,
            Tables = [new DataExplorerSchemaTable { Name = "orders", Type = "table", Columns = [new() { Name = "id", Type = "integer" }, new() { Name = "placed_at", Type = "timestamptz" }, new() { Name = "total", Type = "numeric" }] }],
        });

        public Task<DataExplorerResult> ExecuteAsync(QdDataExplorerRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new DataExplorerResult
            {
                Success = true, Source = request.Source, Columns = ["day", "total"], Rows = [new object[] { "2026-12-10", 10.5 }, new object[] { "2026-12-11", 20.25 }], RowCount = 2,
            });
        }

        public bool CanQuery(DataExplorerCaller caller, string source) => caller.HasPermission == null || caller.HasPermission("data:query");
    }

    /// <summary>Answers the prompts in order and records what did not match (the test asserts there is none).</summary>
    private sealed class Script((string Match, object? Answer)[] rules)
    {
        private int _next;
        public List<string> Problems { get; } = [];
        public List<JsonElement> Prompts { get; } = [];

        public object? Answer(JsonElement prompt)
        {
            Prompts.Add(prompt);
            var message = prompt.GetProperty("message").GetString()!;
            if (_next >= rules.Length)
            {
                Problems.Add($"unexpected prompt: {message}");
                return null;
            }
            var (match, answer) = rules[_next++];
            if (!message.Contains(match, StringComparison.Ordinal))
            {
                Problems.Add($"expected a prompt with \"{match}\", got \"{message}\"");
                return null;
            }
            return answer;
        }

        public void AssertDone(string? text = null)
        {
            Assert.True(Problems.Count == 0, string.Join("\n", Problems) + "\n" + text);
            Assert.Equal(rules.Length, _next);
        }

        public string[] OptionValues(string messagePart) =>
            Prompts.First(p => p.GetProperty("message").GetString()!.Contains(messagePart)).GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()!).ToArray();

        public string[] OptionLabels(string messagePart) =>
            Prompts.First(p => p.GetProperty("message").GetString()!.Contains(messagePart)).GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetString()!).ToArray();
    }

    private static Script Ask(params (string, object?)[] rules) => new(rules);

    private static async Task<ReportsTestHost> HostAsync(FakeExplorer? explorer = null, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null)
    {
        var h = await StartAsync(qd: c => services?.Invoke(c.Services));
        if (explorer != null) h.Service.AddDataProvider(new DataExplorerReportProvider(() => explorer));
        return h;
    }

    private static void As(ReportsTestHost h, string? user = null)
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", user ?? Commander);
    }

    private static ICliCommandRegistry Registry(ReportsTestHost h) => h.Inner.Host.Services.GetRequiredService<ICliCommandRegistry>();

    /// <summary>A line as a script (a v1 client: no prompts): the exit code and the plain text.</summary>
    private static async Task<(int ExitCode, string Text)> Run(ReportsTestHost h, string line, string? user = null)
    {
        As(h, user);
        return await ConfigCommands.PlainAsync(h.Client, Registry(h), line);
    }

    private static async Task<string> Ok(ReportsTestHost h, string line)
    {
        var (code, text) = await Run(h, line);
        Assert.True(code == 0, $"{line}\n{text}");
        return text;
    }

    /// <summary>A line in the web terminal: every prompt is answered by <paramref name="script"/>.</summary>
    private static async Task<OutputCommands.Result> Terminal(ReportsTestHost h, string line, Script script, string? user = null)
    {
        As(h, user);
        var r = await OutputCommands.StreamAsync(h.Client, Registry(h), line, script.Answer);
        script.AssertDone(r.Text);
        return r;
    }

    private static async Task<JsonElement> Show(ReportsTestHost h, string id, string? user = null)
    {
        var (status, body) = await h.GetAsync($"{Api}/{id}", user ?? Admin);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private const string MineJson = """
    {"id":"mine","title":"Mine","category":"Sales","parameters":[{"key":"range","label":"Range","type":"dateRange","default":"last-7-days"}],
     "datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date","label":"Day"},{"key":"n","type":"integer","label":"Orders"}]}],
     "blocks":[{"id":"total","type":"stat","dataset":"d","value":"n","aggregate":"sum","label":"Orders"},{"id":"t","type":"table","dataset":"d"}]}
    """;

    private static async Task Seed(ReportsTestHost h, string json = MineJson)
    {
        var (status, _) = await h.PostAsync(Api, json, Admin);
        Assert.Equal(HttpStatusCode.Created, status);
    }

    // ------------------------------------------------------------ the wizards

    [Fact]
    public async Task Create_TheWizard_CodeSource_ParametersAndSuggestedBlocks()
    {
        await using var h = await HostAsync();
        var script = Ask(
            ("Report id", "orders-wiz"), ("Title", "Orders wizard"), ("Category", "Sales"), ("Description", ""), ("Permission needed", "reports:run"),
            ("Add one?", "add"), ("Parameter key", "range"), ("Label", ""), ("Type", "dateRange"), ("Default range", "last-7-days"), ("Is a value required?", false), ("Add another parameter?", "done"),
            ("Add one?", "add"), ("Provider", "code"), ("Source of code", "app.stats"), ("Dataset id", "stats"), ("Add another dataset?", "done"),
            ("table-stats", "accept"), ("chart-stats", "accept"), ("Add another block?", "done"),
            ("Create the report orders-wiz?", true));
        var r = await Terminal(h, "reports create", script);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Created the report orders-wiz", r.Text);
        Assert.Contains("reports run orders-wiz", r.Text);
        Assert.Contains("2026-12-11", r.Text); // the preview rows
        // the permission select is the server's catalog: label and name, the "no permission" option first
        Assert.Contains("reports:run", script.OptionValues("Permission needed"));
        Assert.Contains(script.OptionLabels("Permission needed"), l => l.Contains("Reports") && l.Contains("(reports:write)"));
        Assert.Equal(NoneValue, script.OptionValues("Permission needed")[0]);
        Assert.Contains("Sales", script.OptionValues("Category"));

        var def = await Show(h, "orders-wiz");
        Assert.Equal("Orders wizard", def.GetProperty("title").GetString());
        Assert.Equal("Sales", def.GetProperty("category").GetString());
        Assert.Equal("reports:run", def.GetProperty("requiredPermission").GetString());
        Assert.Equal("last-7-days", def.GetProperty("parameters")[0].GetProperty("default").GetString());
        Assert.Equal("app.stats", def.GetProperty("datasets")[0].GetProperty("source").GetProperty("source").GetString());
        var blocks = def.GetProperty("blocks");
        Assert.Equal(["table", "chart"], blocks.EnumerateArray().Select(b => b.GetProperty("type").GetString()!).ToArray());
        Assert.Equal("line", blocks[1].GetProperty("chart").GetProperty("kind").GetString());
        Assert.Equal("n", blocks[1].GetProperty("chart").GetProperty("series")[0].GetProperty("column").GetString());
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/orders-wiz/run", null, Admin)).Status);
    }

        [Fact]
    public async Task Create_TheWizard_VisualBuilderDataset_AgainstTheDataExplorer()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        var script = Ask(
            ("Report id", "byday"), ("Title", "By day"), ("Category", NoneValue), ("Description", "Orders per day"), ("Permission needed", NoneValue),
            ("Add one?", "done"),
            ("Add one?", "add"), ("Provider", "data-explorer"), ("Source of data-explorer", "main"), ("Dataset id", "orders"), ("How do you want to read", "builder"),
            ("Table", "orders"), ("Columns of orders", new[] { "placed_at", "total" }), ("What to do with placed_at?", "day"), ("What to do with total?", "sum"),
            ("Filter the rows?", "add"), ("Column", "total"), ("Operator", ">"), ("Value", "__new__"), ("Value (a value)", "5"), ("Add another filter?", "done"),
            ("Sort by", "placed_at"), ("Direction", "desc"), ("Row limit", "100"),
            ("Add another dataset?", "done"),
            ("table-orders", "accept"), ("chart-orders", "skip"), ("Add another block?", "done"),
            ("Create the report byday?", true));
        var r = await Terminal(h, "reports create", script);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Created the report byday", r.Text);
        // the preview compiled the model and ran it
        Assert.Contains("SUM(", explorer.Requests[0].Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026-12-10", r.Text);
        // the options come from the server's lists
        Assert.Equal(["code", "data-explorer"], script.OptionValues("Provider").Order().ToArray());
        Assert.Equal(["main", "docs"], script.OptionValues("Source of data-explorer"));
        Assert.Equal(["orders"], script.OptionValues("Table"));
        Assert.Equal(["id", "placed_at", "total"], script.OptionValues("Columns of orders"));
        Assert.Contains("countDistinct", script.OptionValues("What to do with total?"));
        Assert.Contains("day", script.OptionValues("What to do with total?"));
        Assert.Equal(["=", "!=", "<", "<=", ">", ">=", "in", "notIn", "contains", "startsWith", "endsWith", "isNull", "isNotNull", "between", "inRange"], script.OptionValues("Operator"));
        Assert.Equal(["total", "placed_at"], script.OptionValues("Sort by").Where(v => v != NoneValue).Order(StringComparer.Ordinal).Reverse().ToArray());

        var model = (await Show(h, "byday")).GetProperty("datasets")[0].GetProperty("source").GetProperty("model");
        Assert.Equal("orders", model.GetProperty("from").GetProperty("table").GetString());
        Assert.Equal("day", model.GetProperty("columns")[0].GetProperty("bucket").GetString());
        Assert.Equal("sum", model.GetProperty("columns")[1].GetProperty("aggregate").GetString());
        Assert.Equal((">", 5), (model.GetProperty("where")[0].GetProperty("op").GetString(), model.GetProperty("where")[0].GetProperty("value").GetInt32()));
        Assert.True(model.GetProperty("orderBy")[0].GetProperty("desc").GetBoolean());
        Assert.Equal(100, model.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task Create_TheWizard_AQueryOfSeveralLines_AndAParameterInTheBuilder()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        var script = Ask(
            ("Report id", "q"), ("Title", "Q"), ("Category", NoneValue), ("Description", ""), ("Permission needed", NoneValue),
            ("Add one?", "add"), ("Parameter key", "min"), ("Label", ""), ("Type", "number"), ("Default value", "3"), ("Is a value required?", false), ("Add another parameter?", "done"),
            ("Add one?", "add"), ("Provider", "data-explorer"), ("Source of data-explorer", "main"), ("Dataset id", "orders"), ("How do you want to read", "query"),
            ("Query (sql)", "SELECT day, total"), ("...", "FROM orders WHERE total > @min"), ("...", ""),
            ("Add another dataset?", "add"), ("Provider", "data-explorer"), ("Source of data-explorer", "main"), ("Dataset id", "big"), ("How do you want to read", "builder"),
            ("Table", "orders"), ("Columns of orders", new[] { "total" }), ("What to do with total?", NoneValue),
            ("Filter the rows?", "add"), ("Column", "total"), ("Operator", ">="), ("Value", "min"), ("Add another filter?", "done"),
            ("Sort by", NoneValue), ("Row limit", ""),
            ("Add another dataset?", "done"),
            ("Block table-orders", "skip"), ("Block chart-orders", "skip"), ("Block table-big", "skip"), ("Block chart-big", "skip"), ("Add another block?", "done"),
            ("Create the report q?", true));
        var r = await Terminal(h, "reports create", script);
        Assert.Equal(0, r.ExitCode);
        var datasets = (await Show(h, "q")).GetProperty("datasets");
        Assert.Equal("SELECT day, total\nFROM orders WHERE total > @min", datasets[0].GetProperty("source").GetProperty("query").GetString());
        Assert.Equal("min", datasets[1].GetProperty("source").GetProperty("model").GetProperty("where")[0].GetProperty("value").GetProperty("param").GetString());
        Assert.Contains("min", script.Prompts.Single(p => p.GetProperty("message").GetString() == "Value").GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()!));
    }

    [Fact]
    public async Task Create_TheWizard_Cancelled_SavesNothing()
    {
        await using var h = await HostAsync();
        var script = Ask(("Report id", "gone"), ("Title", null));
        As(h);
        var r = await OutputCommands.StreamAsync(h.Client, Registry(h), "reports create", script.Answer);
        Assert.True(script.Problems.Count == 0, string.Join("\n", script.Problems));
        Assert.Equal(1, r.ExitCode);
        Assert.Equal("Cancelled.", r.Text.Trim());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/gone", Admin)).Status);
    }

    [Fact]
    public async Task Edit_TheMenu_DetailsAndLayout_SaveOnce()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var script = Ask(
            ("What do you want to change?", "details"), ("Title", "Renamed"), ("Category", "Sales"), ("Description", "New description"), ("Permission needed", NoneValue),
            ("What do you want to change?", "layout"), ("Block", "total"), ("total: width", "width"), ("Width on the 12 column grid", "6"),
            ("What do you want to change?", "blocks"), ("Blocks", "rm"), ("Block to remove", "t"),
            ("What do you want to change?", "save"));
        var r = await Terminal(h, "reports edit mine", script);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Saved the report mine (version 2)", r.Text);
        var def = await Show(h, "mine");
        Assert.Equal("Renamed", def.GetProperty("title").GetString());
        Assert.Equal("New description", def.GetProperty("description").GetString());
        Assert.Equal(1, def.GetProperty("blocks").GetArrayLength());
        Assert.Equal(6, def.GetProperty("blocks")[0].GetProperty("width").GetInt32());
        Assert.Equal(2, def.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Edit_Discard_ChangesNothing_AndAStaleVersionIsOneErrorLine()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var discard = Ask(("What do you want to change?", "details"), ("Title", "Nope"), ("Category", NoneValue), ("Description", ""), ("Permission needed", NoneValue), ("What do you want to change?", "discard"));
        Assert.Contains("Nothing saved.", (await Terminal(h, "reports edit mine", discard)).Text);
        Assert.Equal("Mine", (await Show(h, "mine")).GetProperty("title").GetString());

        var concurrent = false;
        var stale = Ask(("What do you want to change?", "details"), ("Title", "Mine too"), ("Category", NoneValue), ("Description", ""), ("Permission needed", NoneValue), ("What do you want to change?", "save"));
        As(h);
        var r = await OutputCommands.StreamAsync(h.Client, Registry(h), "reports edit mine", p =>
        {
            if (p.GetProperty("message").GetString()!.Contains("What do you want to change?") && stale.Prompts.Count == 5 && !concurrent)
            {
                concurrent = true;
                var node = System.Text.Json.Nodes.JsonNode.Parse(MineJson)!;
                node["title"] = "Someone else";
                node["version"] = 1;
                h.Service.UpdateReportAsync("mine", node, ReportsCaller.System("test")).GetAwaiter().GetResult();
            }
            return stale.Answer(p);
        });
        Assert.True(stale.Problems.Count == 0, string.Join("\n", stale.Problems));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("Error: the report was changed by someone else", r.Text);
        Assert.Equal("Someone else", (await Show(h, "mine")).GetProperty("title").GetString());
    }

    [Fact]
    public async Task SchedulesAdd_TheWizard_PresetTimeZoneParamsFormatsAndDelivery()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var script = Ask(("Name of the schedule", "Weekly"), ("When should it run?", "0 8 * * 1"), ("Time zone", "Europe/Chisinau"), ("Range", "last-30-days"),
            ("Formats of the files", new[] { "csv", "html" }), ("Where should the files go?", "messaging"), ("Channel", "email"), ("Recipients", "ana@example.com, user:7"), ("Attach the files?", true));
        var r = await Terminal(h, "reports schedules add mine", script);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Scheduled \"Weekly\"", r.Text);
        Assert.Contains("Europe/Chisinau", script.OptionValues("Time zone"));
        Assert.Equal("UTC", script.OptionValues("Time zone")[0]);
        Assert.Contains("0 8 * * 1", script.OptionValues("When should it run?"));
        Assert.Contains("csv", script.OptionValues("Formats of the files"));
        Assert.Equal(["email", "sms", "push", "chat"], script.OptionValues("Channel"));
        var s = (await h.GetAsync($"{Api}/mine/schedules", Admin)).Body[0];
        Assert.Equal("0 8 * * 1", s.GetProperty("cron").GetString());
        Assert.Equal("Europe/Chisinau", s.GetProperty("timeZone").GetString());
        Assert.Equal("last-30-days", s.GetProperty("params").GetProperty("range").GetString());
        Assert.Equal(["csv", "html"], s.GetProperty("formats").EnumerateArray().Select(f => f.GetString()!).ToArray());
        Assert.Equal(["ana@example.com", "user:7"], s.GetProperty("delivery").GetProperty("to").EnumerateArray().Select(t => t.GetString()!).ToArray());
        Assert.True(s.GetProperty("delivery").GetProperty("attach").GetBoolean());
    }

    [Fact]
    public async Task SchedulesAdd_TheWizard_ACustomCron()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var script = Ask(("Name of the schedule", "Often"), ("When should it run?", "__new__"), ("Cron expression", "*/5 * * * *"), ("Time zone", "UTC"), ("Range", "__none__"),
            ("Formats of the files", new[] { "csv" }), ("Where should the files go?", "none"));
        await Terminal(h, "reports schedules add mine", script);
        var s = (await h.GetAsync($"{Api}/mine/schedules", Admin)).Body[0];
        Assert.Equal("*/5 * * * *", s.GetProperty("cron").GetString());
        Assert.False(s.TryGetProperty("delivery", out var d) && d.ValueKind == JsonValueKind.Object);
    }

    // ------------------------------------------------------------ the flags of scripts

    [Fact]
    public async Task Create_FlagsOnly_GroupedDatasetsAndBlocks_BuildAFullReport()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        var (code, text) = await Run(h, "reports create --id flag-rep --title \"Flag report\" --category Ops --description \"All flags\" --required-permission reports:run --icon chart"
            + " --param-def range:dateRange:last-7-days --param-def \"status*:enum:open\" --param-options status=open=Open,closed=Closed --param-def min:number:1"
            + " --dataset stats --provider code --source app.stats"
            + " --dataset byday --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --where \"total >= @min\" --where \"id in 1,2,3\" --order day:desc --limit 50"
            + " --dataset raw --provider data-explorer --source main --query \"SELECT day, total FROM orders\" --map min=min"
            + " --block t --type table --on stats --block-title Stats --width 6"
            + " --block c --type chart --on byday --kind bar --x day --y total:sum --y total:avg --bucket day --stacked"
            + " --block s --type stat --on raw --value total --aggregate sum --label Total --format currency"
            + " --yes");
        Assert.True(code == 0, text);
        Assert.Contains("Created the report flag-rep", text);
        Assert.Contains("2026-12-10", text); // the previews of the explorer datasets
        var def = await Show(h, "flag-rep");
        Assert.Equal(("Ops", "reports:run", "chart"), (def.GetProperty("category").GetString(), def.GetProperty("requiredPermission").GetString(), def.GetProperty("icon").GetString()));
        Assert.Equal(["range", "status", "min"], def.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("key").GetString()!).ToArray());
        var status = def.GetProperty("parameters")[1];
        Assert.True(status.GetProperty("required").GetBoolean());
        Assert.Equal("closed", status.GetProperty("options")[1].GetProperty("value").GetString());
        Assert.Equal("Closed", status.GetProperty("options")[1].GetProperty("label").GetString());
        Assert.Equal("open", status.GetProperty("default").GetString());
        Assert.Equal(1, def.GetProperty("parameters")[2].GetProperty("default").GetInt32());

        var datasets = def.GetProperty("datasets");
        Assert.Equal(["stats", "byday", "raw"], datasets.EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(("code", "app.stats"), (datasets[0].GetProperty("source").GetProperty("provider").GetString(), datasets[0].GetProperty("source").GetProperty("source").GetString()));
        var model = datasets[1].GetProperty("source").GetProperty("model");
        Assert.Equal("orders", model.GetProperty("from").GetProperty("table").GetString());
        Assert.Equal(("day", "day"), (model.GetProperty("columns")[0].GetProperty("bucket").GetString(), model.GetProperty("columns")[0].GetProperty("as").GetString()));
        Assert.Equal("sum", model.GetProperty("columns")[1].GetProperty("aggregate").GetString());
        Assert.Equal("min", model.GetProperty("where")[0].GetProperty("value").GetProperty("param").GetString());
        Assert.Equal([1, 2, 3], model.GetProperty("where")[1].GetProperty("value").EnumerateArray().Select(v => v.GetInt32()).ToArray());
        Assert.True(model.GetProperty("orderBy")[0].GetProperty("desc").GetBoolean());
        Assert.Equal(50, model.GetProperty("limit").GetInt32());
        Assert.Equal("SELECT day, total FROM orders", datasets[2].GetProperty("source").GetProperty("query").GetString());
        Assert.Equal("min", datasets[2].GetProperty("params").GetProperty("min").GetString());

        var blocks = def.GetProperty("blocks");
        Assert.Equal(["t", "c", "s"], blocks.EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(("table", "stats", "Stats", 6), (blocks[0].GetProperty("type").GetString(), blocks[0].GetProperty("dataset").GetString(), blocks[0].GetProperty("title").GetString(), blocks[0].GetProperty("width").GetInt32()));
        var chart = blocks[1].GetProperty("chart");
        Assert.Equal(("bar", "day", "day"), (chart.GetProperty("kind").GetString(), chart.GetProperty("x").GetString(), chart.GetProperty("bucket").GetString()));
        Assert.Equal(["sum", "avg"], chart.GetProperty("series").EnumerateArray().Select(x => x.GetProperty("aggregate").GetString()!).ToArray());
        Assert.True(chart.GetProperty("stacked").GetBoolean());
        Assert.Equal(("raw", "total", "sum", "Total", "currency"), (blocks[2].GetProperty("dataset").GetString(), blocks[2].GetProperty("value").GetString(), blocks[2].GetProperty("aggregate").GetString(), blocks[2].GetProperty("label").GetString(), blocks[2].GetProperty("format").GetString()));
        Assert.Equal("completed", (await h.PostAsync($"{Api}/flag-rep/run", null, Admin)).Body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Create_FlagOrderMatters_AFlagBelongsToTheDatasetOrBlockBeforeIt()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        // swap the two datasets' flags: each takes the flags that follow its own --dataset
        var (code, text) = await Run(h, "reports create --id ordered --title Ordered --no-preview"
            + " --dataset first --provider code --source app.stats"
            + " --dataset second --provider data-explorer --source main --query \"SELECT 1\""
            + " --block a --type table --on first --block b --type text --markdown Hello --yes");
        Assert.True(code == 0, text);
        var def = await Show(h, "ordered");
        Assert.Equal(("code", "data-explorer"), (def.GetProperty("datasets")[0].GetProperty("source").GetProperty("provider").GetString(), def.GetProperty("datasets")[1].GetProperty("source").GetProperty("provider").GetString()));
        Assert.Equal(["table", "text"], def.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()!).ToArray());
        Assert.Equal("Hello", def.GetProperty("blocks")[1].GetProperty("markdown").GetString());

        // flags written before a --dataset belong to the group before it: the second dataset is left with no provider
        var (swapped, swappedText) = await Run(h, "reports create --id swapped --title Swapped --no-preview --no-blocks"
            + " --dataset first --provider code --source app.stats"
            + " --provider data-explorer --source main --query \"SELECT 1\" --dataset second --yes");
        Assert.Equal(1, swapped);
        Assert.Contains("needs an answer", swappedText);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/swapped", Admin)).Status);

        // the grouping itself: what comes before the first start flag stays apart, the rest goes to the start before it
        var flags = Flags.Of(("title", "T"), ("dataset", "a"), ("column", "x"), ("dataset", "b"), ("column", "y"), ("column", "z"), ("limit", "5"));
        var (before, groups) = flags.Group("dataset");
        Assert.Equal(["T"], before.All("title"));
        Assert.Equal(["a", "b"], groups.Select(g => g.Id).ToArray());
        Assert.Equal(["x"], groups[0].Flags.All("column"));
        Assert.Equal(["y", "z"], groups[1].Flags.All("column"));
        Assert.Equal("5", groups[1].Flags.Get("limit"));
        Assert.False(groups[0].Flags.Has("limit"));
    }

    [Fact]
    public void Flags_ScanTheRawLineInOrder_ASwitchNeverSwallowsTheNextWord()
    {
        var command = new Qodalis.Server.Abstractions.CliProcessCommand { RawCommand = "reports blocks add mine --no-preview --block a --y n:sum,m --y k --width=6 --compare total --markdown \"two words\"" };
        var f = Flags.From(command);
        Assert.Equal(["a"], f.All("block"));
        Assert.Equal(["n:sum", "m", "k"], f.List("y"));
        Assert.Equal("6", f.Get("width"));
        Assert.Equal("true", f.Get("compare"));
        Assert.Equal("two words", f.Get("markdown"));
        Assert.Equal(["no-preview", "block", "y", "y", "width", "compare", "markdown"], f.Items.Select(i => i.Name).ToArray());
    }

    [Fact]
    public async Task Create_FlagsOnly_TheSuggestedBlocksAreAdded_UnlessNoBlocks()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        var (code, text) = await Run(h, "reports create --id auto --title Auto --dataset orders --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --no-preview --yes");
        Assert.True(code == 0, text);
        var def = await Show(h, "auto");
        Assert.Equal("orders", def.GetProperty("datasets")[0].GetProperty("source").GetProperty("model").GetProperty("from").GetProperty("table").GetString());
        Assert.Equal(["table", "chart"], def.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()!).ToArray());
        var (none, noneText) = await Run(h, "reports create --id none --title None --dataset orders --provider data-explorer --source main --query \"SELECT day, total FROM orders\" --no-preview --no-blocks --yes");
        Assert.True(none == 0, noneText);
        Assert.Equal(0, (await Show(h, "none")).GetProperty("blocks").GetArrayLength());
    }

    [Fact]
    public async Task Create_WithoutAnAnswer_IsTheOneFrameworkErrorNamingTheFlag()
    {
        await using var h = await HostAsync();
        var (code, text) = await Run(h, "reports create --id nothing");
        Assert.Equal(1, code);
        Assert.Contains("This command needs an answer (Title). Run it in an interactive terminal", text);
        Assert.Equal(1, text.Split('\n').Count(l => l.Contains("needs an answer")));
        var (noId, idText) = await Run(h, "reports create --title T");
        Assert.Equal(1, noId);
        Assert.Contains("(Report id", idText);
        var (noYes, yesText) = await Run(h, "reports create --id nothing --title T");
        Assert.Equal(1, noYes);
        Assert.Contains("or pass --yes", yesText);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/nothing", Admin)).Status);
        // a v2 client that cannot answer prompts gets the same one error
        As(h);
        var v2 = await OutputCommands.StreamAsync(h.Client, Registry(h), "reports create --id nothing", interactive: false);
        Assert.Equal(1, v2.ExitCode);
        Assert.Equal("This command needs an answer (Title). Run it in an interactive terminal, or pass --title", v2.Text.Trim());
        // the edit menu is terminal-only: without one a usage error points to the scriptable forms
        var (edit, editText) = await Run(h, "reports edit sales");
        Assert.Equal(1, edit);
        Assert.Equal("Error: reports edit needs an interactive terminal; script it with reports set, params, datasets and blocks", editText.Trim());
        var (noSource, sourceText) = await Run(h, "reports create --id x --title T --dataset d --provider data-explorer --source main --yes");
        Assert.Equal(1, noSource);
        Assert.Contains("Error:", sourceText);
    }

    [Fact]
    public async Task Create_FromJson_WithFlagOverrides_AndAnErrorIsOneLine()
    {
        await using var h = await HostAsync();
        var json = MineJson.Replace("\n", "").Replace("\"id\":\"mine\"", "\"id\":\"from-json\"");
        var (code, text) = await Run(h, $"reports create --json '{json}' --title Overridden --yes");
        Assert.True(code == 0, text);
        Assert.Contains("Created the report from-json", text);
        Assert.Equal("Overridden", (await Show(h, "from-json")).GetProperty("title").GetString());
        var (taken, takenText) = await Run(h, $"reports create --json '{json}' --yes");
        Assert.Equal(1, taken);
        Assert.Contains("Error: the id \"from-json\" is taken", takenText);
        var (bad, badText) = await Run(h, "reports create --json '{nope' --yes");
        Assert.Equal(1, bad);
        Assert.StartsWith("Error: the definition is not valid JSON", badText.Trim());
    }

    [Fact]
    public async Task RequiredPermission_IsOneSelectOfTheCatalog_AValueOutsideItOnlyByTheFlag()
    {
        await using var h = await HostAsync();
        var (code, text) = await Run(h, "reports create --id odd --title Odd --required-permission billing:view --yes");
        Assert.True(code == 0, text);
        Assert.Equal("billing:view", (await Show(h, "odd", Root)).GetProperty("requiredPermission").GetString());
        var catalog = h.Inner.Host.Services.GetRequiredService<Qodalis.Server.Security.IQdPermissionCatalog>();
        Assert.DoesNotContain(catalog.All, p => p.Name == "billing:view");
        var script = Ask(("What do you want to change?", "details"), ("Title", "Odd"), ("Category", NoneValue), ("Description", ""), ("Permission needed", "reports:write"), ("What do you want to change?", "save"));
        await Terminal(h, "reports edit odd", script, $"{Commander},billing:view");
        // the value outside the catalog is kept as an option so editing does not lose it, and the select lists every catalog entry
        Assert.Contains("billing:view", script.OptionValues("Permission needed"));
        Assert.All(catalog.All, p => Assert.Contains(p.Name, script.OptionValues("Permission needed")));
        Assert.Equal("reports:write", (await Show(h, "odd", Root)).GetProperty("requiredPermission").GetString());
        await Ok(h, "reports set odd --required-permission none");
        Assert.False((await Show(h, "odd", Root)).TryGetProperty("requiredPermission", out _));
    }

    [Fact]
    public async Task Set_Params_Datasets_Blocks_AreScriptable_AndGoThroughTheCurrentVersion()
    {
        await using var h = await HostAsync();
        await Seed(h);
        await Ok(h, "reports set mine --title \"Mine, set\" --category Finance --description \"Described\"");
        var def = await Show(h, "mine");
        Assert.Equal(("Mine, set", "Finance", "Described", 2), (def.GetProperty("title").GetString(), def.GetProperty("category").GetString(), def.GetProperty("description").GetString(), def.GetProperty("version").GetInt32()));
        Assert.Equal(1, (await Run(h, "reports set mine")).ExitCode);

        await Ok(h, "reports params add mine --param-def \"min*:number:5\"");
        var p = (await Show(h, "mine")).GetProperty("parameters")[1];
        Assert.Equal((5, true), (p.GetProperty("default").GetInt32(), p.GetProperty("required").GetBoolean()));
        var (dup, dupText) = await Run(h, "reports params add mine --param-def min:number");
        Assert.Equal(1, dup);
        Assert.Contains("duplicate parameter", dupText);
        await Ok(h, "reports params rm mine min");
        Assert.Equal(1, (await Show(h, "mine")).GetProperty("parameters").GetArrayLength());
        Assert.Equal(1, (await Run(h, "reports params rm mine ghost")).ExitCode);
        var (noParam, noParamText) = await Run(h, "reports params add mine");
        Assert.Equal(1, noParam);
        Assert.Contains("--param-def is required", noParamText);
        var (badType, badTypeText) = await Run(h, "reports params add mine --param-def x:nope");
        Assert.Equal(1, badType);
        Assert.Contains("the type is one of", badTypeText);
        var (noOptions, noOptionsText) = await Run(h, "reports params add mine --param-def kind:enum");
        Assert.Equal(1, noOptions);
        Assert.Contains("--param-options", noOptionsText);

        // --param-options key=a,b=Label: comma-separated values, each optionally value=Label (a bare value is its own label)
        await Ok(h, "reports params add mine --param-def country:multiEnum --param-options country=MD,ro=Romania,DE");
        var country = (await Show(h, "mine")).GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("key").GetString() == "country");
        Assert.Equal(["MD:MD", "ro:Romania", "DE:DE"], country.GetProperty("options").EnumerateArray().Select(o => $"{o.GetProperty("value").GetString()}:{o.GetProperty("label").GetString()}").ToArray());
        await Ok(h, "reports params rm mine country");

        await Ok(h, "reports datasets add mine --dataset second --provider code --source app.stats --no-preview");
        Assert.Equal(["d", "second"], (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray());
        await Ok(h, "reports blocks add mine --block second-table --type table --on second --block-title Second --width 6");
        await Ok(h, "reports blocks add mine --block byday --type chart --on d --kind bar --x day --y n:avg --block-title \"By day\"");
        await Ok(h, "reports blocks edit mine second-table --block-title \"Second table\" --width 4");
        var blocks = (await Show(h, "mine")).GetProperty("blocks");
        Assert.Equal(["total", "t", "second-table", "byday"], blocks.EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(("Second table", 4), (blocks[2].GetProperty("title").GetString(), blocks[2].GetProperty("width").GetInt32()));
        Assert.Equal("avg", blocks[3].GetProperty("chart").GetProperty("series")[0].GetProperty("aggregate").GetString());

        await Ok(h, "reports blocks move mine byday --to 1");
        Assert.Equal("byday", (await Show(h, "mine")).GetProperty("blocks")[0].GetProperty("id").GetString());
        // a position past the end puts the block last; --before and --after name a block
        await Ok(h, "reports blocks move mine byday --to 9");
        Assert.Equal("byday", (await Show(h, "mine")).GetProperty("blocks").EnumerateArray().Last().GetProperty("id").GetString());
        await Ok(h, "reports blocks move mine byday --before second-table");
        Assert.Equal(["total", "t", "byday", "second-table"], (await Show(h, "mine")).GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToArray());
        await Ok(h, "reports blocks move mine total --after second-table");
        Assert.Equal("total", (await Show(h, "mine")).GetProperty("blocks").EnumerateArray().Last().GetProperty("id").GetString());
        Assert.Equal(1, (await Run(h, "reports blocks move mine total")).ExitCode);
        Assert.Equal(1, (await Run(h, "reports blocks move mine total --before ghost")).ExitCode);
        // a dataset that blocks show cannot go: the validation names the path
        var (inUse, inUseText) = await Run(h, "reports datasets rm mine second");
        Assert.Equal(1, inUse);
        Assert.Contains("Error:", inUseText);
        Assert.Contains("second", inUseText);
        await Ok(h, "reports blocks rm mine second-table");
        await Ok(h, "reports datasets rm mine second");
        Assert.Equal(1, (await Show(h, "mine")).GetProperty("datasets").GetArrayLength());
        await Ok(h, "reports datasets edit mine d --provider code --source app.stats --no-preview");
    }

    [Fact]
    public async Task Datasets_TheBuilderAndQueryByFlags_AndTheEditKeepsWhatYouDoNotChange()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        await Seed(h);
        await Ok(h, "reports params add mine --param-def min:number:1");
        var (code, text) = await Run(h, "reports datasets add mine --dataset orders --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --where \"total >= @min\" --where \"id in 1,2,3\" --order day:desc --limit 50");
        Assert.True(code == 0, text);
        Assert.Contains("Updated the report mine", text);
        Assert.Contains("2026-12-10", text); // the preview
        // the filter names a parameter the report does not have: the validation says so
        var (bad, badText) = await Run(h, "reports datasets add mine --dataset bad --provider data-explorer --source main --table orders --column total --where \"total > @ghost\" --no-preview");
        Assert.Equal(1, bad);
        Assert.Contains("ghost", badText);
        await Ok(h, "reports datasets add mine --dataset orders2 --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --where \"total >= @min\" --where \"id in 1,2,3\" --order day:desc --limit 50 --no-preview");
        var model = (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Last().GetProperty("source").GetProperty("model");
        Assert.Equal("min", model.GetProperty("where")[0].GetProperty("value").GetProperty("param").GetString());
        Assert.Equal([1, 2, 3], model.GetProperty("where")[1].GetProperty("value").EnumerateArray().Select(v => v.GetInt32()).ToArray());
        Assert.Equal(50, model.GetProperty("limit").GetInt32());

        // editing only the limit keeps the table, columns and filters
        await Ok(h, "reports datasets edit mine orders2 --limit 10 --no-preview");
        var edited = (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Last().GetProperty("source").GetProperty("model");
        Assert.Equal(10, edited.GetProperty("limit").GetInt32());
        Assert.Equal(2, edited.GetProperty("columns").GetArrayLength());
        Assert.Equal(2, edited.GetProperty("where").GetArrayLength());

        var (queryCode, _) = await Run(h, "reports datasets add mine --dataset docs --provider data-explorer --source docs --query \"{}\" --no-preview");
        Assert.Equal(0, queryCode);
        Assert.Equal("{}", (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Last().GetProperty("source").GetProperty("query").GetString());
        var (noQuery, noQueryText) = await Run(h, "reports datasets add mine --dataset docs2 --provider data-explorer --source docs --no-preview");
        Assert.Equal(1, noQuery);
        Assert.Contains("--query", noQueryText);
    }

    [Fact]
    public async Task Definition_Duplicate_Preview_Rm_AndAnUnsavedPreviewStoresNoRun()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var (_, json) = await Run(h, "reports definition mine");
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("mine", parsed.RootElement.GetProperty("id").GetString());
        Assert.Equal(1, (await Run(h, "reports definition ghost")).ExitCode);

        var (dupCode, dup) = await Run(h, "reports duplicate mine --id copy --title \"The copy\"");
        Assert.Equal(0, dupCode);
        Assert.Contains("Created the report copy", dup);
        Assert.Equal("The copy", (await Show(h, "copy")).GetProperty("title").GetString());
        await Ok(h, "reports duplicate mine");
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/mine-copy", Admin)).Status);

        var (previewCode, preview) = await Run(h, "reports preview mine --param range=last-30-days --tz Europe/Chisinau");
        Assert.Equal(0, previewCode);
        Assert.Contains("Orders", preview);
        Assert.Contains("2026-12-11", preview);
        Assert.Equal(0, (await h.GetAsync($"{Api}/mine/runs", Admin)).Body.GetProperty("total").GetInt32());
        Assert.Contains("\"status\": \"completed\"", (await Run(h, "reports preview mine --json")).Text);

        var (noYes, noYesText) = await Run(h, "reports rm copy");
        Assert.Equal(1, noYes);
        Assert.Contains("or pass --yes", noYesText);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/copy", Admin)).Status);
        await Ok(h, "reports rm copy --yes");
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/copy", Admin)).Status);
        var script = Ask(("Delete the report", true));
        Assert.Contains("Deleted the report mine-copy", (await Terminal(h, "reports rm mine-copy", script)).Text);
        var no = Ask(("Delete the report", false));
        Assert.Contains("Not deleted", (await Terminal(h, "reports rm mine", no)).Text);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/mine", Admin)).Status);
    }

    /// <summary>Answers every request with <paramref name="answer"/>; records the urls.</summary>
    private sealed class StubHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : IReportsFetchClient
    {
        public List<string> Urls { get; } = [];

        public Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct) => answer(request, ct);

        public static StubHttp Json(string body, string expectedUrl) => new((request, _) => Task.FromResult(request.RequestUri!.ToString() == expectedUrl
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request }
            : new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }));

        public HttpClient Create() => new(new Handler(this));

        private sealed class Handler(StubHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Urls.Add(request.RequestUri!.ToString());
                return owner.Answer(request, cancellationToken);
            }
        }
    }

    /// <summary>Resolves a few names (a literal address is itself) so no test needs a network.</summary>
    private sealed class FakeResolver : IReportsHostResolver
    {
        private static readonly Dictionary<string, string[]> Hosts = new()
        {
            ["example.com"] = ["93.184.216.34"],
            ["intranet.example.com"] = ["192.168.1.5"],
            ["mixed.example.com"] = ["93.184.216.34", "10.0.0.7"],
            ["v6.example.com"] = ["fd00::1"],
            ["mapped.example.com"] = ["::ffff:127.0.0.1"],
            ["empty.example.com"] = [],
        };

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(IPAddress.TryParse(host, out var ip) ? [ip] : Hosts[host].Select(IPAddress.Parse).ToArray());
    }

    private static Task<ReportsTestHost> ImportHostAsync(StubHttp http, ReportsImportLimits? limits = null) => HostAsync(services: s =>
    {
        s.AddSingleton<IReportsFetchClient>(http);
        s.AddSingleton<IReportsHostResolver>(new FakeResolver());
        if (limits != null) s.AddSingleton(limits);
    });

    [Fact]
    public async Task Import_Json_Url_AndOverwrite_HttpsOnly()
    {
        var http = StubHttp.Json(MineJson.Replace("\"id\":\"mine\"", "\"id\":\"imported\""), "https://example.com/r.json");
        await using var h = await ImportHostAsync(http);
        var one = MineJson.Replace("\n", "").Replace("\"id\":\"mine\"", "\"id\":\"inline\"");
        var (code, text) = await Run(h, $"reports import --json '{one}'");
        Assert.True(code == 0, text);
        Assert.Contains("Imported the report inline", text);
        var (again, againText) = await Run(h, $"reports import --json '{one}'");
        Assert.Equal(1, again);
        Assert.Contains("is taken", againText);
        await Ok(h, $"reports import --json '{one.Replace("\"Mine\"", "\"Replaced\"")}' --overwrite");
        Assert.Equal(("Replaced", 2), ((await Show(h, "inline")).GetProperty("title").GetString(), (await Show(h, "inline")).GetProperty("version").GetInt32()));

        await Ok(h, "reports import --url https://example.com/r.json");
        Assert.Equal(["https://example.com/r.json"], http.Urls);
        Assert.Equal("imported", (await Show(h, "imported")).GetProperty("id").GetString());
        Assert.Equal(1, (await Run(h, "reports import --url https://example.com/missing.json")).ExitCode);
        var (none, noneText) = await Run(h, "reports import");
        Assert.Equal(1, none);
        Assert.Contains("--json", noneText);
        Assert.Equal(1, (await Run(h, "reports import --json '{\"id\":\"BAD ID\",\"title\":\"x\"}'")).ExitCode);
    }

    [Theory]
    [InlineData("http://example.com/r.json", "https")]
    [InlineData("ftp://example.com/r.json", "https")]
    [InlineData("not a url", "not a URL")]
    [InlineData("https://localhost/r.json", "local or private")]
    [InlineData("https://LocalHost/r.json", "local or private")]
    [InlineData("https://printer.local/r.json", "local or private")]
    [InlineData("https://db.internal/r.json", "local or private")]
    [InlineData("https://127.0.0.1/r.json", "local or private")]
    [InlineData("https://10.1.2.3/r.json", "local or private")]
    [InlineData("https://172.20.0.1/r.json", "local or private")]
    [InlineData("https://192.168.0.10/r.json", "local or private")]
    [InlineData("https://169.254.169.254/latest", "local or private")]
    [InlineData("https://[::1]/r.json", "local or private")]
    [InlineData("https://[fd00::1]/r.json", "local or private")]
    [InlineData("https://intranet.example.com/r.json", "local or private")] // a public name that resolves to a private address
    [InlineData("https://mixed.example.com/r.json", "local or private")] // one private address among the public ones is enough
    [InlineData("https://v6.example.com/r.json", "local or private")]
    [InlineData("https://mapped.example.com/r.json", "local or private")] // ::ffff:127.0.0.1
    [InlineData("https://empty.example.com/r.json", "cannot be resolved")]
    public async Task Import_Url_Refusals_NeverTouchTheNetwork(string url, string reason)
    {
        var http = StubHttp.Json("{}", "https://example.com/r.json");
        await using var h = await ImportHostAsync(http);
        var (code, text) = await Run(h, $"reports import --url \"{url}\"");
        Assert.Equal(1, code);
        Assert.StartsWith("Error:", text.Trim());
        Assert.Contains(reason, text);
        Assert.Empty(http.Urls);
    }

    [Fact]
    public async Task Import_Url_RedirectsAreRefused_AndTheSizeAndTimeAreLimited()
    {
        var big = new string('x', 1_000_001);
        var http = new StubHttp(async (request, ct) => request.RequestUri!.AbsolutePath switch
        {
            "/redirect" => new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request, Headers = { Location = new Uri("https://intranet.example.com/secret") } },
            "/followed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}"), RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.com/other") },
            "/big" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(big), RequestMessage = request },
            "/streamed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(big))), RequestMessage = request },
            "/slow" => await Slow(ct),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request },
        });
        await using var h = await ImportHostAsync(http, new ReportsImportLimits(TimeSpan.FromMilliseconds(300), 1_000_000));

        var (redirect, redirectText) = await Run(h, "reports import --url https://example.com/redirect");
        Assert.Equal(1, redirect);
        Assert.Contains("redirect", redirectText);
        Assert.Equal(["https://example.com/redirect"], http.Urls); // the target was never asked
        var (followed, followedText) = await Run(h, "reports import --url https://example.com/followed");
        Assert.Equal(1, followed);
        Assert.Contains("redirect", followedText);
        foreach (var path in new[] { "big", "streamed" })
        {
            var (code, text) = await Run(h, $"reports import --url https://example.com/{path}");
            Assert.Equal(1, code);
            Assert.Contains("larger than 1 MB", text);
        }
        var (slow, slowText) = await Run(h, "reports import --url https://example.com/slow");
        Assert.Equal(1, slow);
        Assert.Contains("did not answer within 1 seconds", slowText);

        static async Task<HttpResponseMessage> Slow(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public void Import_Url_TheDefaultLimitsAreFifteenSecondsAndOneMegabyte()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), ReportsImportLimits.Default.Timeout);
        Assert.Equal(1_000_000, ReportsImportLimits.Default.MaxBytes);
    }

    // ------------------------------------------------------------ files, errors

    /// <summary>A file storage with a few files (the filesystem plugin's contract; only reading is used).</summary>
    private sealed class FakeStorage(Dictionary<string, string> files) : Qodalis.Server.Plugin.FileSystem.IFileStorageProvider
    {
        public string Name => "fake";
        public Task<string> ReadFileAsync(string path, CancellationToken ct = default) => Task.FromResult(files[path]);
        public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Task.FromResult(files.ContainsKey(path));
        public Task<List<Qodalis.Server.Plugin.FileSystem.FileEntry>> ListAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WriteFileAsync(string path, string content, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Qodalis.Server.Plugin.FileSystem.FileStat> StatAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CopyAsync(string src, string dest, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MoveAsync(string src, string dest, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReadFile_GoesThroughTheServersFileStorage_AndIsRefusedWithoutOne()
    {
        var storage = new FakeStorage(new() { ["/reports/q.sql"] = "SELECT day, total FROM orders\n" });
        var withStorage = new ServiceCollection().AddSingleton<Qodalis.Server.Plugin.FileSystem.IFileStorageProvider>(storage).BuildServiceProvider();
        Assert.Equal("SELECT day, total FROM orders\n", await Wizard.ReadStoredFileAsync(withStorage, "/reports/q.sql", "query-file", default));
        var missing = await Assert.ThrowsAsync<ReportException>(() => Wizard.ReadStoredFileAsync(withStorage, "/nope.sql", "query-file", default));
        Assert.Contains("does not exist", missing.Message);

        var without = new ServiceCollection().BuildServiceProvider();
        var refused = await Assert.ThrowsAsync<ReportException>(() => Wizard.ReadStoredFileAsync(without, "/reports/q.sql", "query-file", default));
        Assert.Contains("no file storage", refused.Message);
        Assert.Contains("--query-file", refused.Message);
    }

    [Fact]
    public async Task QueryFile_DefinitionFile_AndImportFile_ReadTheFileStorage_NotTheDisk()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        await Seed(h);
        var storage = h.Inner.Host.Services.GetRequiredService<Qodalis.Server.Plugin.FileSystem.IFileStorageProvider>();
        await storage.MkdirAsync("/reports");
        await storage.WriteFileAsync("/reports/q.sql", "SELECT day, total\nFROM orders\n");
        await storage.WriteFileAsync("/reports/def.json", MineJson.Replace("\"id\":\"mine\"", "\"id\":\"from-file\""));
        await storage.WriteFileAsync("/reports/imp.json", MineJson.Replace("\"id\":\"mine\"", "\"id\":\"imp-file\""));
        await Ok(h, "reports datasets add mine --dataset fromfile --provider data-explorer --source main --query-file /reports/q.sql --no-preview");
        Assert.Equal("SELECT day, total\nFROM orders", (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Last().GetProperty("source").GetProperty("query").GetString());
        await Ok(h, "reports create --definition-file /reports/def.json --yes");
        Assert.Equal("from-file", (await Show(h, "from-file")).GetProperty("id").GetString());
        await Ok(h, "reports import --file /reports/imp.json");
        Assert.Equal("imp-file", (await Show(h, "imp-file")).GetProperty("id").GetString());

        var (missing, missingText) = await Run(h, "reports datasets add mine --dataset again --provider data-explorer --source main --query-file /reports/none.sql --no-preview");
        Assert.Equal(1, missing);
        Assert.Contains("does not exist in the file storage", missingText);
        // a path of the disk that the storage does not have is not read, whatever the old path whitelist said
        var onDisk = Path.GetTempFileName();
        await File.WriteAllTextAsync(onDisk, "SELECT 1");
        try
        {
            Assert.Equal(1, (await Run(h, $"reports datasets add mine --dataset disk --provider data-explorer --source main --query-file {onDisk} --no-preview")).ExitCode);
        }
        finally
        {
            File.Delete(onDisk);
        }
    }

    [Fact]
    public async Task ADefinitionError_IsErrorPathMessage_AndAPromptCancelledIsCancelled()
    {
        await using var h = await HostAsync();
        var bad = MineJson.Replace("\n", "").Replace("\"id\":\"mine\"", "\"id\":\"bad\"").Replace("\"value\":\"n\"", "\"value\":\"nope\"");
        var (code, text) = await Run(h, $"reports create --json '{bad}' --yes");
        Assert.Equal(1, code);
        var errors = text.Split('\n').Where(l => l.StartsWith("Error:")).ToArray();
        Assert.Single(errors);
        Assert.Matches(@"^Error: blocks\[0\]\.value: .*nope", errors[0]);
        // an error with no path is just Error: <message>
        var (taken, takenText) = await Run(h, "reports duplicate sales --id sales");
        Assert.Equal(1, taken);
        Assert.StartsWith("Error: ", takenText.Trim());
        Assert.DoesNotContain("(code", takenText);

        var script = Ask(("Report id", "x"), ("Title", null));
        As(h);
        var cancelled = await OutputCommands.StreamAsync(h.Client, Registry(h), "reports create", script.Answer);
        Assert.Equal(1, cancelled.ExitCode);
        Assert.Equal("Cancelled.", cancelled.Text.Trim());
    }

    [Fact]
    public async Task Schedules_AddRmEnableDisableRun_ByFlags_AndTheListStillWorks()
    {
        await using var h = await HostAsync();
        await Seed(h);
        Assert.Contains("No schedules", (await Run(h, "reports schedules mine")).Text);
        var (code, text) = await Run(h, "reports schedules add mine --name Daily --cron \"0 8 * * *\" --tz Europe/Chisinau --format csv --param range=last-30-days --delivery messaging --channel email --to ana@example.com,bob@example.com --attach");
        Assert.True(code == 0, text);
        Assert.Contains("Scheduled \"Daily\"", text);
        var s = (await h.GetAsync($"{Api}/mine/schedules", Admin)).Body[0];
        var sid = s.GetProperty("id").GetString()!;
        Assert.Equal(("0 8 * * *", "Europe/Chisinau", "last-30-days"), (s.GetProperty("cron").GetString(), s.GetProperty("timeZone").GetString(), s.GetProperty("params").GetProperty("range").GetString()));
        Assert.Equal(2, s.GetProperty("delivery").GetProperty("to").GetArrayLength());
        Assert.Contains("Daily", (await Run(h, "reports schedules mine")).Text);

        Assert.Contains("is off", (await Run(h, $"reports schedules disable {sid}")).Text);
        Assert.False((await h.GetAsync($"{Api}/mine/schedules", Admin)).Body[0].GetProperty("enabled").GetBoolean());
        Assert.Contains("is on", (await Run(h, $"reports schedules enable mine {sid}")).Text);
        Assert.True((await h.GetAsync($"{Api}/mine/schedules", Admin)).Body[0].GetProperty("enabled").GetBoolean());
        var (runCode, ran) = await Run(h, $"reports schedules run {sid}");
        Assert.Equal(0, runCode);
        Assert.Contains("completed", ran);
        Assert.Contains("completed", (await Run(h, $"reports schedule run mine {sid}")).Text);

        var (noYes, noYesText) = await Run(h, $"reports schedules rm {sid}");
        Assert.Equal(1, noYes);
        Assert.Contains("or pass --yes", noYesText);
        await Ok(h, $"reports schedules rm {sid} --yes");
        Assert.Contains("No schedules", (await Run(h, "reports schedules mine")).Text);
        var (ghost, ghostText) = await Run(h, "reports schedules enable no-such-schedule");
        Assert.Equal(1, ghost);
        Assert.Contains("does not exist", ghostText);
    }

    [Fact]
    public async Task Schedules_AddByFlags_NeedsTheCron_AndAnInvalidOneIsOneErrorLine()
    {
        await using var h = await HostAsync();
        await Seed(h);
        var (code, text) = await Run(h, "reports schedules add mine --name Daily");
        Assert.Equal(1, code);
        Assert.Contains("--cron", text);
        var (bad, badText) = await Run(h, "reports schedules add mine --name Daily --cron nope");
        Assert.Equal(1, bad);
        Assert.Contains("Error: cron: cron needs five fields", badText); // a definition error leads with its path
        var (zone, zoneText) = await Run(h, "reports schedules add mine --name Daily --cron \"0 8 * * *\" --tz Mars/Base");
        Assert.Equal(1, zone);
        Assert.Contains("unknown time zone", zoneText);
    }

    [Fact]
    public async Task Permissions_AreTheApis_AndACodeReportCannotBeChanged()
    {
        await using var h = await HostAsync();
        var reader = "r;commands:execute,reports:read,reports:run";
        As(h, reader);
        var (status, _, body) = await ConfigCommands.RunAsync(h.Client, Registry(h), "reports create --id nope --title Nope --yes");
        Assert.Equal(403, status);
        Assert.Contains("reports:write", body.GetRawText());
        var (set, setText) = await Run(h, "reports set sales --title Hacked");
        Assert.Equal(1, set);
        Assert.Contains("comes from code", setText);
        As(h, "w;commands:execute,reports:read,reports:write");
        Assert.Equal(403, (await ConfigCommands.RunAsync(h.Client, Registry(h), "reports schedules add sales --name x --cron \"0 8 * * *\"")).Status);
        // a source the caller may not use cannot be put in a report
        var explorer = new FakeExplorer();
        await using var h2 = await HostAsync(explorer);
        var (denied, deniedText) = await Run(h2, "reports create --id d --title D --dataset d --provider data-explorer --source main --query \"SELECT 1\" --no-preview --yes", $"w;commands:execute,reports:read,reports:write");
        Assert.Equal(1, denied);
        Assert.Contains("Error:", deniedText);
        Assert.Contains("main", deniedText);
    }
}

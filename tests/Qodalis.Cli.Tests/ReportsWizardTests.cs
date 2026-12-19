using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;
using static Qodalis.Cli.Tests.ReportsTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>Creating and editing reports from the terminal: the wizards (prompts answered the way the web terminal does) and the flag grammar of scripts.</summary>
public sealed class ReportsWizardTests
{
    private static readonly string Root = $"{Admin},billing:view";

    private const string NoneValue = "__none__";

    private static readonly string Commander = $"admin;commands:execute,{All},data:query";

    private sealed class FakeExplorer : ICliDataExplorerService
    {
        public List<CliDataExplorerRequest> Requests { get; } = [];

        public IReadOnlyList<CliDataExplorerSource> Sources() =>
        [
            new() { Name = "main", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Postgres, Description = "The main database" },
            new() { Name = "docs", Language = DataExplorerLanguage.Json },
        ];

        public Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new DataExplorerSchemaResult
        {
            Source = name,
            Tables = [new DataExplorerSchemaTable { Name = "orders", Type = "table", Columns = [new() { Name = "id", Type = "integer" }, new() { Name = "placed_at", Type = "timestamptz" }, new() { Name = "total", Type = "numeric" }] }],
        });

        public Task<DataExplorerResult> ExecuteAsync(CliDataExplorerRequest request, CancellationToken cancellationToken = default)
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
        var h = await StartAsync(cli: c => services?.Invoke(c.Services));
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
            ("Report id", "by-day"), ("Title", "By day"), ("Category", NoneValue), ("Description", "Orders per day"), ("Permission needed", NoneValue),
            ("Add one?", "done"),
            ("Add one?", "add"), ("Provider", "data-explorer"), ("Source of data-explorer", "main"), ("Dataset id", "orders"), ("How do you want to read", "builder"),
            ("Table", "orders"), ("Columns of orders", new[] { "placed_at", "total" }), ("What to do with placed_at?", "day"), ("What to do with total?", "sum"),
            ("Filter the rows?", "add"), ("Column", "total"), ("Operator", ">"), ("Value", "__new__"), ("Value (a value)", "5"), ("Add another filter?", "done"),
            ("Sort by", "placed_at"), ("Direction", "desc"), ("Row limit", "100"),
            ("Add another dataset?", "done"),
            ("table-orders", "accept"), ("chart-orders", "skip"), ("Add another block?", "done"),
            ("Create the report by-day?", true));
        var r = await Terminal(h, "reports create", script);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Created the report by-day", r.Text);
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

        var model = (await Show(h, "by-day")).GetProperty("datasets")[0].GetProperty("source").GetProperty("model");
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
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Cancelled", r.Text);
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
        Assert.Contains("Discarded", (await Terminal(h, "reports edit mine", discard)).Text);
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
    public async Task Create_FlagsOnly_BuildsAFullReport()
    {
        await using var h = await HostAsync();
        var (code, text) = await Run(h, "reports create --id flag-rep --title \"Flag report\" --category Ops --description \"All flags\" --required-permission reports:run --param-def range:dateRange:last-7-days --param-def status:enum:open:open=Open|closed=Closed --dataset d:code:app.stats --block table:d:Stats --block chart:line:d:day:n:Orders --block stat:d:n:sum:Total --block text:Hello --yes");
        Assert.True(code == 0, text);
        Assert.Contains("Created the report flag-rep", text);
        var def = await Show(h, "flag-rep");
        Assert.Equal("Ops", def.GetProperty("category").GetString());
        Assert.Equal("reports:run", def.GetProperty("requiredPermission").GetString());
        Assert.Equal(["range", "status"], def.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("key").GetString()!).ToArray());
        Assert.Equal("closed", def.GetProperty("parameters")[1].GetProperty("options")[1].GetProperty("value").GetString());
        Assert.Equal("open", def.GetProperty("parameters")[1].GetProperty("default").GetString());
        var blocks = def.GetProperty("blocks");
        Assert.Equal(["table", "chart", "stat", "text"], blocks.EnumerateArray().Select(b => b.GetProperty("type").GetString()!).ToArray());
        Assert.Equal("Orders", blocks[1].GetProperty("title").GetString());
        Assert.Equal("Hello", blocks[3].GetProperty("markdown").GetString());
        Assert.Equal("completed", (await h.PostAsync($"{Api}/flag-rep/run", null, Admin)).Body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Create_FlagsOnly_AutoBlocks_AndTheDataExplorerBuilderThroughAJsonModel()
    {
        var explorer = new FakeExplorer();
        await using var h = await HostAsync(explorer);
        var model = "{\"from\":{\"table\":\"orders\"},\"columns\":[{\"column\":\"placed_at\",\"bucket\":\"day\",\"as\":\"day\"},{\"column\":\"total\",\"aggregate\":\"sum\",\"as\":\"total\"}]}";
        var (code, text) = await Run(h, $"reports create --id auto --title Auto --dataset 'orders:data-explorer:main:{model}' --block auto --no-preview --yes");
        Assert.True(code == 0, text);
        Assert.Contains("Created the report auto", text);
        var def = await Show(h, "auto");
        Assert.Equal("orders", def.GetProperty("datasets")[0].GetProperty("source").GetProperty("model").GetProperty("from").GetProperty("table").GetString());
        Assert.Equal(["table", "chart"], def.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()!).ToArray());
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
        var (edit, editText) = await Run(h, "reports edit sales");
        Assert.Equal(1, edit);
        Assert.Contains("needs an answer", editText);
        var (noSource, sourceText) = await Run(h, "reports create --id x --title T --dataset d:data-explorer:main --yes");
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
        var catalog = h.Inner.Host.Services.GetRequiredService<Qodalis.Cli.Security.ICliPermissionCatalog>();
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

        await Ok(h, "reports params add mine --key min --type number --default 5 --required");
        var p = (await Show(h, "mine")).GetProperty("parameters")[1];
        Assert.Equal((5, true), (p.GetProperty("default").GetInt32(), p.GetProperty("required").GetBoolean()));
        var (dup, dupText) = await Run(h, "reports params add mine --key min --type number");
        Assert.Equal(1, dup);
        Assert.Contains("duplicate parameter", dupText);
        await Ok(h, "reports params rm mine min");
        Assert.Equal(1, (await Show(h, "mine")).GetProperty("parameters").GetArrayLength());
        Assert.Equal(1, (await Run(h, "reports params rm mine ghost")).ExitCode);

        await Ok(h, "reports datasets add mine --provider code --source app.stats --id second --no-preview");
        Assert.Equal(["d", "second"], (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray());
        await Ok(h, "reports blocks add mine --type table --dataset second --title Second --width 6 --id second-table");
        await Ok(h, "reports blocks add mine --type chart --dataset d --kind bar --x day --series n:avg --id by-day --title \"By day\"");
        await Ok(h, "reports blocks edit mine second-table --title \"Second table\" --width 4");
        var blocks = (await Show(h, "mine")).GetProperty("blocks");
        Assert.Equal(["total", "t", "second-table", "by-day"], blocks.EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(("Second table", 4), (blocks[2].GetProperty("title").GetString(), blocks[2].GetProperty("width").GetInt32()));
        Assert.Equal("avg", blocks[3].GetProperty("chart").GetProperty("series")[0].GetProperty("aggregate").GetString());

        await Ok(h, "reports blocks move mine by-day --to 1");
        Assert.Equal("by-day", (await Show(h, "mine")).GetProperty("blocks")[0].GetProperty("id").GetString());
        Assert.Equal(1, (await Run(h, "reports blocks move mine by-day --to 9")).ExitCode);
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
        await Ok(h, "reports params add mine --key min --type number --default 1");
        var (code, text) = await Run(h, "reports datasets add mine --provider data-explorer --source main --id orders --table orders --column placed_at:day:day --column total:sum:total --where \"total >= @min\" --where \"id in 1,2,3\" --order day:desc --limit 50");
        Assert.True(code == 0, text);
        Assert.Contains("Updated the report mine", text);
        Assert.Contains("2026-12-10", text); // the preview
        // the filter names a parameter the report does not have: the validation says so
        var (bad, badText) = await Run(h, "reports datasets add mine --provider data-explorer --source main --id bad --table orders --column total --where \"total > @ghost\" --no-preview");
        Assert.Equal(1, bad);
        Assert.Contains("ghost", badText);
        await Ok(h, "reports datasets add mine --provider data-explorer --source main --id orders2 --table orders --column placed_at:day:day --column total:sum:total --where \"total >= @min\" --where \"id in 1,2,3\" --order day:desc --limit 50 --no-preview");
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

        var (queryCode, _) = await Run(h, "reports datasets add mine --provider data-explorer --source docs --id docs --query \"{}\" --no-preview");
        Assert.Equal(0, queryCode);
        Assert.Equal("{}", (await Show(h, "mine")).GetProperty("datasets").EnumerateArray().Last().GetProperty("source").GetProperty("query").GetString());
        var (noQuery, noQueryText) = await Run(h, "reports datasets add mine --provider data-explorer --source docs --id docs2 --no-preview");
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

    private sealed class FakeHttp(string body, string expectedUrl) : IHttpClientFactory
    {
        public string Body { get; } = body;
        public string ExpectedUrl { get; } = expectedUrl;
        public List<string> Urls { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(FakeHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Urls.Add(request.RequestUri!.ToString());
                return Task.FromResult(request.RequestUri!.ToString() == owner.ExpectedUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(owner.Body, Encoding.UTF8, "application/json"), RequestMessage = request }
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }
        }
    }

    [Fact]
    public async Task Import_Json_Url_AndOverwrite_HttpsOnly()
    {
        var http = new FakeHttp(MineJson.Replace("\"id\":\"mine\"", "\"id\":\"imported\""), "https://example.com/r.json");
        await using var h = await HostAsync(services: s => s.AddSingleton<IHttpClientFactory>(http));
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
        var (plain, plainText) = await Run(h, "reports import --url http://example.com/r.json");
        Assert.Equal(1, plain);
        Assert.Contains("https", plainText);
        Assert.Equal(1, (await Run(h, "reports import --url https://127.0.0.1/r.json")).ExitCode);
        Assert.Equal(1, (await Run(h, "reports import --url https://example.com/missing.json")).ExitCode);
        Assert.Equal(1, http.Urls.Count(u => u.EndsWith("r.json")));
        var (none, noneText) = await Run(h, "reports import");
        Assert.Equal(1, none);
        Assert.Contains("--json", noneText);
        Assert.Equal(1, (await Run(h, "reports import --json '{\"id\":\"BAD ID\",\"title\":\"x\"}'")).ExitCode);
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
        Assert.Contains("Error: cron needs five fields", badText);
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
        var (denied, deniedText) = await Run(h2, "reports create --id d --title D --dataset d:data-explorer:main:\"SELECT 1\" --no-preview --yes", $"w;commands:execute,reports:read,reports:write");
        Assert.Equal(1, denied);
        Assert.Contains("Error:", deniedText);
        Assert.Contains("main", deniedText);
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Mcp;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using static Qodalis.Cli.Tests.ReportsTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>Report definition sources (contract 2026-12-20-report-definition-sources-design.md): the shared vectors and every built-in source with its modes, reloads, conflicts and errors.</summary>
public sealed class ReportsDefinitionSourcesTests : IDisposable
{
    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "reports", "2026-12-20-report-definition-sources-vectors.json")))!.AsObject();
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
        {
            try
            {
                if (Directory.Exists(d)) Directory.Delete(d, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qcli-defsrc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static string Doc(string id, string title = "") =>
        $$"""{"id":"{{id}}","title":"{{(title == "" ? $"Report {id}" : title)}}","parameters":[],"datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date"},{"key":"n","type":"integer"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}""";

    private static string W(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static Task<ReportsTestHost> Host(Action<ReportsOptions> options, Action<CliBuilder>? cli = null, bool sales = false) =>
        StartAsync(o =>
        {
            o.DefinitionDebounceMilliseconds = 50;
            options(o);
        }, cli: cli, sales: sales);

    private static async Task<JsonElement> SourceRow(ReportsTestHost h, string id)
    {
        var (status, list) = await h.GetAsync($"{Api}/definition-sources", Admin);
        Assert.Equal(HttpStatusCode.OK, status);
        return list.EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);
    }

    private static async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"timed out waiting for {what}");
    }

    // ------------------------------------------------------------ the shared vectors

    public static IEnumerable<object[]> ContentCases() => Vectors["contents"]!.AsArray().Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> ConfigurationCases() => Vectors["configuration"]!.AsArray().Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> ConfigurationErrorCases() => Vectors["configurationErrors"]!.AsArray().Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    [Theory]
    [MemberData(nameof(ContentCases))]
    public void Vector_Content(int i, string name)
    {
        var c = Vectors["contents"]![i]!;
        var content = c["content"]!.GetValue<string>();
        var expected = c["expected"]!;
        if (expected["error"] is JsonObject error)
        {
            var ex = Assert.Throws<ReportDefinitionSourceException>(() => ReportsDefinitionContent.Parse(content, "x.json"));
            Assert.Equal(error["path"]!.GetValue<string>(), ex.Path);
            Assert.Equal(error["message"]!.GetValue<string>(), ex.Reason);
            Assert.Equal("x.json", ex.Detail);
        }
        else
        {
            var ids = ReportsDefinitionContent.Parse(content, "x.json").Select(d => d.Id).ToArray();
            Assert.Equal(expected["ids"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(), ids);
        }
    }

    private static IConfigurationSection SectionOf(JsonObject c)
    {
        var entries = c["entries"]!.AsObject().ToDictionary(e => e.Key.Replace("__", ":"), e => (string?)e.Value!.GetValue<string>());
        return new ConfigurationBuilder().AddInMemoryCollection(entries).Build().GetSection(c["section"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(ConfigurationCases))]
    public void Vector_Configuration(int i, string name)
    {
        var c = Vectors["configuration"]![i]!.AsObject();
        var converted = ReportsConfigurationConverter.Convert(SectionOf(c));
        var expected = c["expected"]!.AsArray();
        Assert.Equal(expected.Count, converted.Count);
        for (var n = 0; n < expected.Count; n++) ReportsJsonAssert.Equal(expected[n], converted[n].Json);
        if (c["keys"] is JsonArray keys) Assert.Equal(keys.Select(k => k!.GetValue<string>()).ToArray(), converted.Select(d => d.Key).ToArray());
    }

    [Theory]
    [MemberData(nameof(ConfigurationErrorCases))]
    public void Vector_ConfigurationError(int i, string name)
    {
        var c = Vectors["configurationErrors"]![i]!.AsObject();
        var ex = Assert.Throws<ReportDefinitionSourceException>(() => ReportsConfigurationConverter.Convert(SectionOf(c)));
        Assert.Equal(c["expected"]!["error"]!["key"]!.GetValue<string>(), ex.Detail);
        Assert.Equal(c["expected"]!["error"]!["message"]!.GetValue<string>(), ex.Reason);
    }

    [Fact]
    public void TheVectorsFile_HasEveryCase()
    {
        Assert.Equal(24, Vectors["contents"]!.AsArray().Count);
        Assert.Equal(12, Vectors["configuration"]!.AsArray().Count);
        Assert.Equal(2, Vectors["configurationErrors"]!.AsArray().Count);
    }

    // ------------------------------------------------------------ configuration

    private const string Sales = """
    {"id":"sales","title":"Sales","category":"Sales","description":"007",
     "parameters":[{"key":"range","label":"Range","type":"dateRange","default":"last-7-days"},{"key":"min","label":"Min","type":"integer","default":2,"min":0,"max":50,"required":true}],
     "datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date","label":"Day"},{"key":"n","type":"integer","label":"Orders","decimals":0}]}],
     "blocks":[{"id":"total","type":"stat","dataset":"d","value":"n","aggregate":"sum","label":"Orders","width":4},{"id":"t","type":"table","dataset":"d","pageSize":10,"sort":{"column":"n","desc":true},"totals":["n"]}]}
    """;

    private static async Task<string> LoadAsync(IReportDefinitionSource source)
    {
        var ctx = new ReportDefinitionLoadContext { Logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Services = new ServiceCollection().BuildServiceProvider(), ContentRoot = Directory.GetCurrentDirectory() };
        var defs = await source.LoadAsync(ctx, CancellationToken.None);
        foreach (var d in defs) d.OriginDetail = null;
        return JsonSerializer.Serialize(defs.Single(), ReportsJson.Options);
    }

    [Fact]
    public async Task Configuration_AppsettingsJson_EnvironmentVariables_AndAJsonString_GiveTheDefinitionOfTheFileForm()
    {
        var fromFile = ReportsDefinitionContent.Parse(Sales, "sales.json").Single();
        fromFile.OriginDetail = null;
        var expected = JsonSerializer.Serialize(fromFile, ReportsJson.Options);

        // appsettings.json: arrays become numbered keys, numbers and booleans become text
        var appsettings = "{\"Qcli\":{\"Reports\":{\"Definitions\":{\"sales\":" + Sales + "}}}}";
        var json = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(appsettings))).Build();
        Assert.Equal(expected, await LoadAsync(new ConfigurationDefinitionSource("configuration", _ => json.GetSection("Qcli:Reports:Definitions"), ReportDefinitionMode.Code)));

        // environment variables: __ separates the levels
        var prefix = $"QCLIDEF{Guid.NewGuid():N}_"[..14] + "_";
        var names = new List<string>();
        void Env(string name, string value)
        {
            names.Add(prefix + name);
            Environment.SetEnvironmentVariable(prefix + name, value);
        }
        try
        {
            Env("QCLI__REPORTS__DEFINITIONS__0__ID", "sales");
            Env("QCLI__REPORTS__DEFINITIONS__0__TITLE", "Sales");
            Env("QCLI__REPORTS__DEFINITIONS__0__CATEGORY", "Sales");
            Env("QCLI__REPORTS__DEFINITIONS__0__DESCRIPTION", "007");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__0__KEY", "range");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__0__LABEL", "Range");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__0__TYPE", "dateRange");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__0__DEFAULT", "last-7-days");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__KEY", "min");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__LABEL", "Min");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__TYPE", "integer");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__DEFAULT", "2");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__MIN", "0");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__MAX", "50");
            Env("QCLI__REPORTS__DEFINITIONS__0__PARAMETERS__1__REQUIRED", "true");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__ID", "d");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__SOURCE__PROVIDER", "code");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__SOURCE__SOURCE", "app.stats");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__0__KEY", "day");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__0__TYPE", "date");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__0__LABEL", "Day");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__1__KEY", "n");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__1__TYPE", "integer");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__1__LABEL", "Orders");
            Env("QCLI__REPORTS__DEFINITIONS__0__DATASETS__0__COLUMNS__1__DECIMALS", "0");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__ID", "total");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__TYPE", "stat");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__DATASET", "d");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__VALUE", "n");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__AGGREGATE", "sum");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__LABEL", "Orders");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__0__WIDTH", "4");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__ID", "t");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__TYPE", "table");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__DATASET", "d");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__PAGESIZE", "10");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__SORT__COLUMN", "n");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__SORT__DESC", "true");
            Env("QCLI__REPORTS__DEFINITIONS__0__BLOCKS__1__TOTALS__0", "n");
            var env = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();
            Assert.Equal(expected, await LoadAsync(new ConfigurationDefinitionSource("configuration", _ => env.GetSection("Qcli:Reports:Definitions"), ReportDefinitionMode.Code)));
        }
        finally
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
        }

        // the JSON string form (one variable, a secret store)
        var text = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Qcli:Reports:Definitions:sales"] = Sales }).Build();
        Assert.Equal(expected, await LoadAsync(new ConfigurationDefinitionSource("configuration", _ => text.GetSection("Qcli:Reports:Definitions"), ReportDefinitionMode.Code)));
    }

    [Fact]
    public async Task Configuration_Source_LoadsReloadsAndNamesTheKeyOfAFault()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Reports:0:id"] = "cfg-a", ["Reports:0:title"] = "A",
            ["Reports:0:datasets:0:id"] = "d", ["Reports:0:datasets:0:source:provider"] = "code", ["Reports:0:datasets:0:source:source"] = "app.stats",
        }).Build();
        await using var h = await Host(o => o.AddDefinitionsFromConfiguration(config.GetSection("Reports")));
        var (_, report) = await h.GetAsync($"{Api}/cfg-a", Admin);
        Assert.Equal("code", report.GetProperty("origin").GetString());
        Assert.Equal("configuration", report.GetProperty("originSource").GetString());
        Assert.Equal("Reports:0", report.GetProperty("originDetail").GetString());

        // a change: the configuration reloads, the report follows
        config["Reports:0:title"] = "A changed";
        config["Reports:1:id"] = "cfg-b";
        config["Reports:1:title"] = "B";
        config["Reports:1:datasets:0:id"] = "d";
        config["Reports:1:datasets:0:source:provider"] = "code";
        config["Reports:1:datasets:0:source:source"] = "app.stats";
        ((IConfigurationRoot)config).Reload();
        await Eventually(async () => (await h.GetAsync($"{Api}/cfg-b", Admin)).Status == HttpStatusCode.OK, "the configuration reload");
        Assert.Equal("A changed", (await h.GetAsync($"{Api}/cfg-a", Admin)).Body.GetProperty("title").GetString());
        Assert.Equal(2, (await SourceRow(h, "configuration")).GetProperty("reports").GetInt32());

        // a fault on a reload keeps the previous set and names the key
        config["Reports:1:blocks:0:type"] = "text";
        config["Reports:1:blocks:0:id"] = "b";
        config["Reports:1:blocks:0:width"] = "wide";
        ((IConfigurationRoot)config).Reload();
        await Eventually(async () => (await SourceRow(h, "configuration")).TryGetProperty("error", out _), "the error");
        var error = (await SourceRow(h, "configuration")).GetProperty("error").GetString()!;
        Assert.Contains("Reports:1:blocks:0:width", error);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/cfg-b", Admin)).Status);
    }

    [Fact]
    public async Task Configuration_TheDefaultSection_IsReadFromTheHostsConfiguration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Qcli:Reports:Definitions:0"] = Doc("from-default-section"),
        }).Build();
        await using var h = await Host(o => o.AddDefinitionsFromConfiguration(), c => c.Services.AddSingleton<IConfiguration>(config));
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/from-default-section", Admin)).Status);
    }

    // ------------------------------------------------------------ files and directory

    [Fact]
    public async Task Files_CodeMode_LoadsPatterns_ReportsOriginFields_AndTheReportIsReadOnly()
    {
        var dir = Temp();
        W(dir, "sales/a.json", Doc("file-a"));
        W(dir, "sales/deep/b.json", Doc("file-b"));
        W(dir, "sales/notes.txt", "not a definition");
        W(dir, "single.json", Doc("file-single"));
        await using var h = await Host(o => o.AddDefinitionFiles(["sales/**/*.json", "single.json"], baseDir: dir));

        var (_, list) = await h.GetAsync($"{Api}?origin=files&size=100", Admin);
        Assert.Equal(["file-a", "file-b", "file-single"], list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Order().ToArray());
        var item = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "file-a");
        Assert.Equal("code", item.GetProperty("origin").GetString());
        Assert.Equal("files", item.GetProperty("originSource").GetString());
        Assert.Equal("sales/a.json", item.GetProperty("originDetail").GetString());
        Assert.Equal("sales/deep/b.json", (await h.GetAsync($"{Api}/file-b", Admin)).Body.GetProperty("originDetail").GetString());
        Assert.Equal(0, (await h.GetAsync($"{Api}?origin=nothing", Admin)).Body.GetProperty("total").GetInt32());

        // read-only: edit and delete answer 409 code_report, a duplicate is an editable Console copy
        var (put, putBody) = await h.PutAsync($"{Api}/file-a", JsonNode.Parse(Doc("file-a"))!, Admin);
        Assert.Equal(HttpStatusCode.Conflict, put);
        Assert.Equal("code_report", Code(putBody));
        Assert.Equal("code_report", Code((await h.DeleteAsync($"{Api}/file-a", Admin)).Body));
        var (dup, copy) = await h.PostAsync($"{Api}/file-a/duplicate", null, Admin);
        Assert.Equal(HttpStatusCode.Created, dup);
        Assert.Equal("ui", copy.GetProperty("origin").GetString());
        Assert.False(copy.TryGetProperty("originSource", out _));

        var row = await SourceRow(h, "files");
        Assert.Equal("files", row.GetProperty("kind").GetString());
        Assert.Equal("code", row.GetProperty("mode").GetString());
        Assert.Equal("files", row.GetProperty("title").GetString());
        Assert.Equal(3, row.GetProperty("reports").GetInt32());
        Assert.False(row.TryGetProperty("error", out _));
        Assert.True(row.TryGetProperty("lastLoadedAt", out _));
        Assert.Equal(["code", "plugins", "files"], (await h.GetAsync($"{Api}/definition-sources", Admin)).Body.EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray());
    }

    [Fact]
    public async Task Files_Reload_AddChangeRemove_ByTheRouteAndByTheWatcher()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("watch-a", "A"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir));
        Assert.Equal("A", (await h.GetAsync($"{Api}/watch-a", Admin)).Body.GetProperty("title").GetString());

        // by the route: add, change
        W(dir, "b.json", Doc("watch-b"));
        W(dir, "a.json", Doc("watch-a", "A2"));
        var (status, row) = await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, row.GetProperty("reports").GetInt32());
        Assert.Equal("A2", (await h.GetAsync($"{Api}/watch-a", Admin)).Body.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/watch-b", Admin)).Status);

        // by the watcher: remove, add, change (debounced)
        File.Delete(Path.Combine(dir, "b.json"));
        await Eventually(async () => (await h.GetAsync($"{Api}/watch-b", Admin)).Status == HttpStatusCode.NotFound, "the removal");
        W(dir, "c.json", Doc("watch-c"));
        await Eventually(async () => (await h.GetAsync($"{Api}/watch-c", Admin)).Status == HttpStatusCode.OK, "the new file");
        W(dir, "a.json", Doc("watch-a", "A3"));
        await Eventually(async () => (await h.GetAsync($"{Api}/watch-a", Admin)).Body.GetProperty("title").GetString() == "A3", "the change");
    }

    [Fact]
    public async Task Files_ARemovedReport_KeepsItsRunsSchedulesAndFavorites()
    {
        var dir = Temp();
        var file = W(dir, "a.json", Doc("keeps"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir));
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/keeps/run", null, Admin)).Status);
        File.Delete(file);
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/keeps", Admin)).Status);
        Assert.Equal(1, (await h.Store.ListRunsAsync("keeps", 0, 10)).Total);
    }

    [Fact]
    public async Task Directory_TakesEveryJsonOfTheFolder_RecursiveOnRequest()
    {
        var dir = Temp();
        W(dir, "drop/one.json", Doc("dir-one"));
        W(dir, "drop/sub/two.json", Doc("dir-two"));
        W(dir, "drop/readme.md", "ignored");
        await using var flat = await Host(o => o.AddDefinitionDirectory(Path.Combine(dir, "drop")));
        Assert.Equal(HttpStatusCode.OK, (await flat.GetAsync($"{Api}/dir-one", Admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await flat.GetAsync($"{Api}/dir-two", Admin)).Status);
        Assert.Equal("one.json", (await flat.GetAsync($"{Api}/dir-one", Admin)).Body.GetProperty("originDetail").GetString());
        var row = await SourceRow(flat, "directory");
        Assert.Equal("directory", row.GetProperty("kind").GetString());
        Assert.Equal("directory", row.GetProperty("title").GetString());

        await using var deep = await Host(o => o.AddDefinitionDirectory(Path.Combine(dir, "drop"), recursive: true));
        Assert.Equal(HttpStatusCode.OK, (await deep.GetAsync($"{Api}/dir-two", Admin)).Status);
    }

    [Fact]
    public async Task Directory_AMissingFolderAndAMissingFileAreErrors_TheFilesAreNamedRelativeToTheFolder()
    {
        var missing = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionDirectory("no-such-folder-for-reports")));
        Assert.Contains("Reports: source directory: no-such-folder-for-reports: directory not found", missing.ToString());
        var dir = Temp();
        W(dir, "drop/sub/two.json", Doc("rel-two"));
        var previous = Directory.GetCurrentDirectory();
        await using var rel = await Host(o => o.AddDefinitionDirectory(Path.Combine(dir, "drop"), recursive: true));
        Assert.Equal("sub/two.json", (await rel.GetAsync($"{Api}/rel-two", Admin)).Body.GetProperty("originDetail").GetString());
        Assert.Equal(previous, Directory.GetCurrentDirectory());
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionFiles(["no-such-file.json"], baseDir: Temp())));
        Assert.Contains("Reports: source files: no-such-file.json: file not found", ex.ToString());
    }

    // ------------------------------------------------------------ seed mode

    [Fact]
    public async Task Seed_ImportsOnce_NeverTouchesAnExistingId_AndIsNotMadeAgainAfterADelete()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("seed-a", "Seeded A"));
        W(dir, "b.json", Doc("seed-b", "Seeded B"));
        await using var h = await Host(o =>
        {
            o.AddDefinitionFiles(["*.json"], baseDir: dir, mode: ReportDefinitionMode.Seed);
        }, sales: true);

        var (_, seeded) = await h.GetAsync($"{Api}/seed-a", Admin);
        Assert.Equal("ui", seeded.GetProperty("origin").GetString());
        Assert.Equal("files", seeded.GetProperty("originSource").GetString());
        Assert.Equal("a.json", seeded.GetProperty("originDetail").GetString());
        Assert.Equal(1, seeded.GetProperty("version").GetInt32());
        var row = await SourceRow(h, "files");
        Assert.Equal("seed", row.GetProperty("mode").GetString());
        Assert.Equal(2, row.GetProperty("reports").GetInt32());

        // editable in the Console; the source changing does not touch it
        var edited = JsonNode.Parse(seeded.GetRawText())!.AsObject();
        edited["title"] = "Edited in the Console";
        var (put, updated) = await h.PutAsync($"{Api}/seed-a", edited, Admin);
        Assert.Equal(HttpStatusCode.OK, put);
        Assert.Equal("files", updated.GetProperty("originSource").GetString());
        W(dir, "a.json", Doc("seed-a", "Changed in the file"));
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal("Edited in the Console", (await h.GetAsync($"{Api}/seed-a", Admin)).Body.GetProperty("title").GetString());

        // an id that exists is never touched
        await h.Store.SaveDefinitionAsync(ReportsTestHost.Def(Doc("seed-c", "Mine")), null);
        W(dir, "c.json", Doc("seed-c", "From the file"));
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal("Mine", (await h.GetAsync($"{Api}/seed-c", Admin)).Body.GetProperty("title").GetString());

        // deleted in the Console, not made again by the next load
        Assert.Equal(HttpStatusCode.NoContent, (await h.DeleteAsync($"{Api}/seed-b", Admin)).Status);
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/seed-b", Admin)).Status);
    }

    [Fact]
    public async Task Seed_AnIdThatIsACodeReport_IsSkipped()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("sales", "From the file"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir, mode: ReportDefinitionMode.Seed), sales: true);
        var (_, sales) = await h.GetAsync($"{Api}/sales", Admin);
        Assert.Equal("code", sales.GetProperty("origin").GetString());
        Assert.Equal("Sales", sales.GetProperty("title").GetString());
        Assert.Null(await h.Store.GetDefinitionAsync("sales"));
    }

    [Fact]
    public async Task Seed_TheListIsKeptInTheStateFolder_SoANewProcessDoesNotMakeItAgain()
    {
        var dir = Temp();
        var state = Temp();
        W(dir, "a.json", Doc("state-seed"));
        SharedStore.Inner = new InMemoryReportsStore();
        await using (var first = await Host(o =>
        {
            o.StateDir = state;
            o.AddDefinitionFiles(["*.json"], baseDir: dir, mode: ReportDefinitionMode.Seed);
        }, c => c.SetReportsStore<SharedStore>()))
        {
            Assert.Equal(HttpStatusCode.OK, (await first.GetAsync($"{Api}/state-seed", Admin)).Status);
        }
        var kept = File.ReadAllText(Path.Combine(state, "seeded.json"));
        Assert.Contains("\"seeded:files\":[\"state-seed\"]", kept);
        // the report is deleted behind the plugin's back (as in the Console, after the process ended): the id is still remembered
        await SharedStore.Inner.DeleteDefinitionAsync("state-seed");
        await using var second = await Host(o =>
        {
            o.StateDir = state;
            o.AddDefinitionFiles(["*.json"], baseDir: dir, mode: ReportDefinitionMode.Seed);
        }, c => c.SetReportsStore<SharedStore>());
        Assert.Equal(HttpStatusCode.NotFound, (await second.GetAsync($"{Api}/state-seed", Admin)).Status);
    }

    [Fact]
    public async Task Seed_WithTheInMemoryStore_NothingIsKept_BecauseTheReportsDoNotSurviveARestart()
    {
        var dir = Temp();
        var state = Temp();
        W(dir, "a.json", Doc("volatile-seed"));
        await using var h = await Host(o =>
        {
            o.StateDir = state;
            o.AddDefinitionFiles(["*.json"], baseDir: dir, mode: ReportDefinitionMode.Seed);
        });
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/volatile-seed", Admin)).Status);
        Assert.False(File.Exists(Path.Combine(state, "seeded.json")));
    }

    /// <summary>A store that lives as long as the test (the in-memory one, shared between two hosts), so the plugin sees a durable store.</summary>
    private sealed class SharedStore : IReportsStore
    {
        public static InMemoryReportsStore Inner { get; set; } = new();
        public Task EnsureReadyAsync(CancellationToken c = default) => Inner.EnsureReadyAsync(c);
        public Task<IReadOnlyList<ReportDefinition>> ListDefinitionsAsync(CancellationToken c = default) => Inner.ListDefinitionsAsync(c);
        public Task<ReportDefinition?> GetDefinitionAsync(string id, CancellationToken c = default) => Inner.GetDefinitionAsync(id, c);
        public Task<bool> SaveDefinitionAsync(ReportDefinition d, int? expectedVersion = null, CancellationToken c = default) => Inner.SaveDefinitionAsync(d, expectedVersion, c);
        public Task<bool> DeleteDefinitionAsync(string id, CancellationToken c = default) => Inner.DeleteDefinitionAsync(id, c);
        public Task SaveRunAsync(StoredRun run, CancellationToken c = default) => Inner.SaveRunAsync(run, c);
        public Task UpdateRunAsync(string id, List<ReportFile>? files, Dictionary<string, List<object?[]>>? data, CancellationToken c = default) => Inner.UpdateRunAsync(id, files, data, c);
        public Task<StoredRun?> GetRunAsync(string id, CancellationToken c = default) => Inner.GetRunAsync(id, c);
        public Task ReplaceRunAsync(StoredRun run, CancellationToken c = default) => Inner.ReplaceRunAsync(run, c);
        public Task<IReadOnlyList<StoredRun>> ListWorkAsync(IReadOnlyCollection<string> statuses, int limit, CancellationToken c = default) => Inner.ListWorkAsync(statuses, limit, c);
        public Task<bool> ClaimRunAsync(string id, string worker, CancellationToken c = default) => Inner.ClaimRunAsync(id, worker, c);
        public Task SaveWorkerAsync(ReportWorker worker, CancellationToken c = default) => Inner.SaveWorkerAsync(worker, c);
        public Task DeleteWorkerAsync(string id, CancellationToken c = default) => Inner.DeleteWorkerAsync(id, c);
        public Task<IReadOnlyList<ReportWorker>> ListWorkersAsync(CancellationToken c = default) => Inner.ListWorkersAsync(c);
        public Task<(IReadOnlyList<StoredRun> Items, int Total)> ListRunsAsync(string reportId, int skip, int take, CancellationToken c = default) => Inner.ListRunsAsync(reportId, skip, take, c);
        public Task<IReadOnlyList<string>> DeleteRunsAsync(string? before = null, string? reportId = null, CancellationToken c = default) => Inner.DeleteRunsAsync(before, reportId, c);
        public Task<IReadOnlyList<ReportSchedule>> ListSchedulesAsync(string? reportId = null, CancellationToken c = default) => Inner.ListSchedulesAsync(reportId, c);
        public Task<ReportSchedule?> GetScheduleAsync(string id, CancellationToken c = default) => Inner.GetScheduleAsync(id, c);
        public Task SaveScheduleAsync(ReportSchedule schedule, CancellationToken c = default) => Inner.SaveScheduleAsync(schedule, c);
        public Task<bool> DeleteScheduleAsync(string id, CancellationToken c = default) => Inner.DeleteScheduleAsync(id, c);
        public Task<IReadOnlyList<string>> ListFavoritesAsync(string userId, CancellationToken c = default) => Inner.ListFavoritesAsync(userId, c);
        public Task SetFavoriteAsync(string userId, string reportId, bool favorite, CancellationToken c = default) => Inner.SetFavoriteAsync(userId, reportId, favorite, c);
        public Task DeleteFavoritesAsync(string reportId, CancellationToken c = default) => Inner.DeleteFavoritesAsync(reportId, c);
    }

    // ------------------------------------------------------------ embedded

    [Fact]
    public async Task Embedded_LoadsTheResourcesEndingReportJson_WithAnOptionalPrefix()
    {
        var assembly = typeof(ReportsDefinitionSourcesTests).Assembly;
        await using var h = await Host(o => o.AddEmbeddedDefinitions(assembly, "reports-embedded."));
        foreach (var id in new[] { "embedded-inventory", "embedded-a", "embedded-b" }) Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/{id}", Admin)).Status);
        var report = (await h.GetAsync($"{Api}/embedded-inventory", Admin)).Body;
        Assert.Equal("code", report.GetProperty("origin").GetString());
        Assert.Equal("embedded.qodalis.cli.tests", report.GetProperty("originSource").GetString());
        Assert.Equal("reports-embedded.inventory.report.json", report.GetProperty("originDetail").GetString());
        Assert.Equal("embedded", (await SourceRow(h, "embedded.qodalis.cli.tests")).GetProperty("kind").GetString());

        await using var none = await Host(o => o.AddEmbeddedDefinitions(assembly, "no-such-prefix."));
        Assert.Equal(HttpStatusCode.NotFound, (await none.GetAsync($"{Api}/embedded-inventory", Admin)).Status);

        await using var seed = await Host(o => o.AddEmbeddedDefinitions(assembly, "reports-embedded.", mode: ReportDefinitionMode.Seed));
        Assert.Equal("ui", (await seed.GetAsync($"{Api}/embedded-a", Admin)).Body.GetProperty("origin").GetString());
    }

    // ------------------------------------------------------------ url

    private sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> answerWith) : IReportsFetchClient
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer = answerWith;
        public List<string> Urls { get; } = [];
        public List<string?> Authorization { get; } = [];
        public HttpClient Create() => new(new Handler(this));

        private sealed class Handler(StubHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Urls.Add(request.RequestUri!.ToString());
                owner.Authorization.Add(request.Headers.Authorization?.ToString());
                var response = owner._answer(request);
                response.RequestMessage ??= request;
                return Task.FromResult(response);
            }
        }
    }

    private sealed class FakeResolver : IReportsHostResolver
    {
        private static readonly Dictionary<string, string[]> Hosts = new() { ["example.com"] = ["93.184.216.34"], ["intranet.example.com"] = ["192.168.1.5"], ["mixed.example.com"] = ["93.184.216.34", "10.0.0.7"] };

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(IPAddress.TryParse(host, out var ip) ? [ip] : Hosts[host].Select(IPAddress.Parse).ToArray());
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Action<CliBuilder> Net(StubHttp http) => c =>
    {
        c.Services.AddSingleton<IReportsFetchClient>(http);
        c.Services.AddSingleton<IReportsHostResolver>(new FakeResolver());
    };

    [Fact]
    public async Task Url_LoadsAndRefreshes_WithTheAddressChecks_AndKeepsAnErrorWithoutLosingTheReports()
    {
        var body = Doc("url-a", "First");
        var fail = false;
        var http = new StubHttp(_ => fail ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Ok(body));
        await using var h = await Host(o => o.AddDefinitionSource(new UrlDefinitionSource("url.example.com", "https://example.com/r.json?token=secret", TimeSpan.FromMinutes(15), null, ReportDefinitionMode.Code).WithRefresh(TimeSpan.FromMilliseconds(300)), failOnError: false), Net(http));
        var (_, report) = await h.GetAsync($"{Api}/url-a", Admin);
        Assert.Equal("First", report.GetProperty("title").GetString());
        Assert.Equal("https://example.com/r.json", report.GetProperty("originDetail").GetString()); // no query

        body = Doc("url-a", "Second");
        await Eventually(async () => (await h.GetAsync($"{Api}/url-a", Admin)).Body.GetProperty("title").GetString() == "Second", "the refresh");

        fail = true;
        await Eventually(async () => (await SourceRow(h, "url.example.com")).TryGetProperty("error", out _), "the error");
        Assert.Equal("Second", (await h.GetAsync($"{Api}/url-a", Admin)).Body.GetProperty("title").GetString());
        var error = (await SourceRow(h, "url.example.com")).GetProperty("error").GetString()!;
        Assert.StartsWith("Reports: source url.example.com: ", error);
        Assert.DoesNotContain("secret", error);
        fail = false;
        body = Doc("url-a", "Third");
        Assert.False((await h.PostAsync($"{Api}/definition-sources/url.example.com/reload", null, Admin)).Body.TryGetProperty("error", out _));
        Assert.Equal("Third", (await h.GetAsync($"{Api}/url-a", Admin)).Body.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("http://example.com/r.json", "must be an https URL")]
    [InlineData("https://localhost/r.json", "may not point to a local or private address")]
    [InlineData("https://intranet.example.com/r.json", "may not point to a local or private address")]
    [InlineData("https://mixed.example.com/r.json", "may not point to a local or private address")]
    [InlineData("https://10.1.2.3/r.json", "may not point to a local or private address")]
    public async Task Url_RefusesWhatImportRefuses(string url, string message)
    {
        var http = new StubHttp(_ => Ok(Doc("never")));
        await using var h = await Host(o => o.AddDefinitionUrl(url), Net(http));
        Assert.Empty(http.Urls);
        var error = (await SourceRow(h, $"url.{new Uri(url).Host}")).GetProperty("error").GetString()!;
        Assert.Contains(message, error);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/never", Admin)).Status);
    }

    [Fact]
    public async Task Url_RedirectsAreRefused_AndAFaultAtStartStopsTheServerWhenFailOnErrorIsTrue()
    {
        var http = new StubHttp(r => new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = r });
        await using var h = await Host(o => o.AddDefinitionUrl("https://example.com/r.json"), Net(http));
        Assert.Contains("redirect", (await SourceRow(h, "url.example.com")).GetProperty("error").GetString());
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionUrl("https://example.com/r.json", failOnError: true), Net(http)));
        Assert.Contains("Reports: source url.example.com", ex.ToString());
    }

    [Fact]
    public async Task Url_TheLastGoodCopyServesAtStartWhenTheUrlIsDown()
    {
        var state = Temp();
        var up = true;
        var http = new StubHttp(_ => up ? Ok(Doc("url-cached", "From the URL")) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using (var first = await Host(o =>
        {
            o.StateDir = state;
            o.AddDefinitionUrl("https://example.com/r.json");
        }, Net(http)))
        {
            Assert.Equal("From the URL", (await first.GetAsync($"{Api}/url-cached", Admin)).Body.GetProperty("title").GetString());
        }
        up = false;
        await using var second = await Host(o =>
        {
            o.StateDir = state;
            o.AddDefinitionUrl("https://example.com/r.json");
        }, Net(http));
        Assert.Equal("From the URL", (await second.GetAsync($"{Api}/url-cached", Admin)).Body.GetProperty("title").GetString());
        // without a copy there is nothing to use
        await using var third = await Host(o =>
        {
            o.StateDir = Temp();
            o.AddDefinitionUrl("https://example.com/r.json");
        }, Net(http));
        Assert.Equal(HttpStatusCode.NotFound, (await third.GetAsync($"{Api}/url-cached", Admin)).Status);
        Assert.True((await SourceRow(third, "url.example.com")).TryGetProperty("error", out _));
    }

    // ------------------------------------------------------------ custom sources

    private sealed class MutableSource(string id) : IReportDefinitionSource
    {
        public string Id => id;
        public string? Title => "From the app";
        public ReportDefinitionMode Mode { get; init; } = ReportDefinitionMode.Code;
        public List<ReportDefinition> Set { get; set; } = [];
        public Exception? Throw { get; set; }
        private CancellationTokenSource _changed = new();

        public Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken) =>
            Throw != null ? Task.FromException<IReadOnlyList<ReportDefinition>>(Throw) : Task.FromResult<IReadOnlyList<ReportDefinition>>(Set.Select(d => ReportsTestHost.Def(JsonSerializer.Serialize(d, ReportsJson.Options))).ToList());

        public IChangeToken? Watch() => new CancellationChangeToken(_changed.Token);

        public void Changed()
        {
            var old = _changed;
            _changed = new CancellationTokenSource();
            old.Cancel();
        }
    }

    private static ReportDefinition Typed(string id, string title = "") => ReportsTestHost.Def(Doc(id, title));

    [Fact]
    public async Task Custom_ASourceOfTheHost_ByInstance_ByType_AndFromDI_WithAChangeToken()
    {
        var source = new MutableSource("my-store") { Set = [Typed("custom-a", "A")] };
        await using var h = await Host(o => o.AddDefinitionSource(source), c => c.Services.AddSingleton<IReportDefinitionSource>(new MutableSource("from-di") { Set = [Typed("di-a")] }));
        var (_, report) = await h.GetAsync($"{Api}/custom-a", Admin);
        Assert.Equal("my-store", report.GetProperty("originSource").GetString());
        Assert.Equal("code", report.GetProperty("origin").GetString());
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/di-a", Admin)).Status);
        var row = await SourceRow(h, "my-store");
        Assert.Equal("custom", row.GetProperty("kind").GetString());
        Assert.Equal("From the app", row.GetProperty("title").GetString());

        source.Set = [Typed("custom-a", "A2"), Typed("custom-b")];
        source.Changed();
        await Eventually(async () => (await h.GetAsync($"{Api}/custom-b", Admin)).Status == HttpStatusCode.OK, "the change token");
        Assert.Equal("A2", (await h.GetAsync($"{Api}/custom-a", Admin)).Body.GetProperty("title").GetString());
        source.Set = [Typed("custom-b")];
        source.Changed();
        await Eventually(async () => (await h.GetAsync($"{Api}/custom-a", Admin)).Status == HttpStatusCode.NotFound, "the removal");

        await using var byType = await Host(o => o.AddDefinitionSource<TypedSource>());
        Assert.Equal(HttpStatusCode.OK, (await byType.GetAsync($"{Api}/by-type", Admin)).Status);
    }

    private sealed class TypedSource : IReportDefinitionSource
    {
        public string Id => "typed";
        public Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReportDefinition>>([Typed("by-type")]);
    }

    [Fact]
    public async Task Custom_ASourceThatReturnsAnInvalidDefinition_IsRefusedLikeAddReport()
    {
        var bad = Typed("bad-one");
        bad.Datasets[0].Source.Provider = "BAD PROVIDER";
        bad.OriginDetail = "row 7";
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(new MutableSource("s") { Set = [bad] })));
        Assert.Contains("Reports: source s: row 7: datasets[0].source.provider: the provider must match", ex.ToString());
        var duplicate = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(new MutableSource("dup") { Set = [Typed("x"), Typed("x")] })));
        Assert.Contains("duplicate id \"x\"", duplicate.ToString());
        var twice = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(new MutableSource("same")).AddDefinitionSource(new MutableSource("same"))));
        Assert.Contains("\"same\" is used twice", twice.ToString());
        var badId = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(new MutableSource("Bad Id"))));
        Assert.Contains("not a valid definition source id", badId.ToString());
    }

    // ------------------------------------------------------------ conflicts and errors

    [Fact]
    public async Task Conflicts_TwoCodeSources_OrASourceAndAddReport_AreAStartupErrorNamingBothOrigins()
    {
        var one = new MutableSource("one") { Set = [Typed("clash")] };
        var two = new MutableSource("two") { Set = [Typed("clash")] };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(one).AddDefinitionSource(two)));
        Assert.Contains("Reports: source two:", ex.ToString());
        Assert.Contains("the id \"clash\" is also defined by source one", ex.ToString());

        var code = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddReport(Typed("clash")).AddDefinitionSource(one)));
        Assert.Contains("Reports: source one:", code.ToString());
        Assert.Contains("also defined by code", code.ToString());

        // failOnError: false leaves the later source out and starts
        await using var h = await Host(o => o.AddDefinitionSource(one).AddDefinitionSource(two, failOnError: false));
        Assert.Equal("one", (await h.GetAsync($"{Api}/clash", Admin)).Body.GetProperty("originSource").GetString());
        Assert.Contains("also defined by", (await SourceRow(h, "two")).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Conflicts_OnAReload_TheNewDuplicateIsRefused_AndThePreviousStateStays()
    {
        var one = new MutableSource("one") { Set = [Typed("mine", "Mine")] };
        var two = new MutableSource("two") { Set = [Typed("other", "Other")] };
        await using var h = await Host(o => o.AddDefinitionSource(one).AddDefinitionSource(two));
        two.Set = [Typed("other", "Other 2"), Typed("mine", "Stolen")];
        var (refused, body) = await h.PostAsync($"{Api}/definition-sources/two/reload", null, Admin);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused);
        Assert.Equal("source_error", Code(body));
        Assert.Equal("two", body.GetProperty("source").GetString());
        Assert.Contains("the id \"mine\" is also defined by source one", body.GetProperty("error").GetString());
        Assert.Contains("the id \"mine\" is also defined by source one", (await SourceRow(h, "two")).GetProperty("error").GetString());
        Assert.Equal("Mine", (await h.GetAsync($"{Api}/mine", Admin)).Body.GetProperty("title").GetString());
        Assert.Equal("Other", (await h.GetAsync($"{Api}/other", Admin)).Body.GetProperty("title").GetString());
        two.Set = [Typed("other", "Other 2")];
        Assert.False((await h.PostAsync($"{Api}/definition-sources/two/reload", null, Admin)).Body.TryGetProperty("error", out _));
        Assert.Equal("Other 2", (await h.GetAsync($"{Api}/other", Admin)).Body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Errors_AnInvalidFileAtStart_NamesTheSourceTheFileAndThePath()
    {
        var dir = Temp();
        W(dir, "ok.json", Doc("fine"));
        W(dir, "broken.json", """{"id":"broken","title":"B","parameters":[{"key":"1bad","label":"x","type":"string"}],"datasets":[{"id":"d","source":{"provider":"code","source":"x"}}]}""");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir)));
        Assert.Contains("Reports: source files: broken.json: parameters[0].key: the key must match ^[a-zA-Z][a-zA-Z0-9_]{0,63}$", ex.ToString());

        W(dir, "broken.json", "{ not json");
        var json = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir)));
        Assert.Contains("Reports: source files: broken.json: is not valid JSON", json.ToString());

        File.WriteAllBytes(Path.Combine(dir, "broken.json"), [0xFF, 0xFE, 0x41, 0x00, 0xC3]);
        var utf8 = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir)));
        Assert.Contains("broken.json: is not UTF-8 text", utf8.ToString());

        // failOnError: false logs and goes on without that source's reports
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir, failOnError: false));
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/fine", Admin)).Status);
        Assert.Contains("broken.json", (await SourceRow(h, "files")).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Errors_OnAReload_ThePreviousSetStays_AnAttentionItemAndAnEventAreRaised_AndTheNextGoodLoadClearsThem()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("reload-a", "Good"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir));
        var events = new List<JsonObject>();
        using var subscription = h.Inner.Host.Services.GetRequiredService<ICliEventBus>().Subscribe(ReportsService.SourceErrorEvent, (e, _) =>
        {
            events.Add(JsonNode.Parse(JsonSerializer.Serialize(e.Data))!.AsObject());
            return Task.CompletedTask;
        });
        var attention = h.Inner.Host.Services.GetServices<ICliAttentionProvider>().Single(p => p.Source == "reports.source");
        Assert.Empty(await attention.GetAsync(CancellationToken.None));

        W(dir, "a.json", """{"id":"reload-a"}""");
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin); // the same error again: logged and raised once
        Assert.Equal("Good", (await h.GetAsync($"{Api}/reload-a", Admin)).Body.GetProperty("title").GetString());
        var row = await SourceRow(h, "files");
        Assert.Contains("Reports: source files: a.json: title: is required", row.GetProperty("error").GetString());
        var item = Assert.Single(await attention.GetAsync(CancellationToken.None));
        Assert.Equal("reports.source:files", item.Id);
        Assert.Equal(CliAttentionLevels.Error, item.Level);
        Assert.Equal("reports.source", item.Source);
        Assert.Contains("a.json", item.Detail);
        var published = Assert.Single(events);
        Assert.Equal("files", published["source"]!.GetValue<string>());
        Assert.Contains("a.json", published["message"]!.GetValue<string>());

        W(dir, "a.json", Doc("reload-a", "Fixed"));
        await h.PostAsync($"{Api}/definition-sources/files/reload", null, Admin);
        Assert.Equal("Fixed", (await h.GetAsync($"{Api}/reload-a", Admin)).Body.GetProperty("title").GetString());
        Assert.False((await SourceRow(h, "files")).TryGetProperty("error", out _));
        Assert.Empty(await attention.GetAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Errors_ASourceThatThrows_IsAFaultOfThatSource()
    {
        var source = new MutableSource("flaky") { Set = [Typed("flaky-a")] };
        await using var h = await Host(o => o.AddDefinitionSource(source));
        source.Throw = new InvalidOperationException("the store is down");
        var (status, body) = await h.PostAsync($"{Api}/definition-sources/flaky/reload", null, Admin);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal("Reports: source flaky: the store is down", body.GetProperty("error").GetString());
        Assert.Equal("Reports: source flaky: the store is down", (await SourceRow(h, "flaky")).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/flaky-a", Admin)).Status);
        var start = await Assert.ThrowsAnyAsync<Exception>(() => Host(o => o.AddDefinitionSource(new MutableSource("down") { Throw = new IOException("no route") })));
        Assert.Contains("Reports: source down: no route", start.ToString());
    }

    // ------------------------------------------------------------ the settings

    private sealed class LiveSettings
    {
        public ReportsSettings Value { get; set; } = new();
    }

    [Fact]
    public async Task Settings_BuildSourcesLive_RelativePathsAreUnderTheDataDirectory_AndTheTokenIsSent()
    {
        var data = Temp();
        W(data, "defs/one.json", Doc("set-one"));
        W(data, "drop/two.json", Doc("set-two"));
        var live = new LiveSettings();
        var http = new StubHttp(r => r.RequestUri!.Host == "example.com" ? Ok(Doc("set-url")) : new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var h = await Host(o =>
        {
            o.DataDir = data;
            o.LiveSettings = () => live.Value;
        }, Net(http));
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/set-one", Admin)).Status);

        live.Value = new ReportsSettings { DefinitionFiles = ["defs/*.json"], DefinitionDirectory = "drop", DefinitionUrls = ["https://example.com/r.json"], DefinitionUrlToken = "tok-123" };
        var (status, sources) = await h.GetAsync($"{Api}/definition-sources", Admin); // the list applies the settings that changed
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["code", "plugins", "settings.files", "settings.directory", "settings.url.example.com"], sources.EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray());
        Assert.Equal("settings.files", (await h.GetAsync($"{Api}/set-one", Admin)).Body.GetProperty("originSource").GetString());
        Assert.Equal("code", (await h.GetAsync($"{Api}/set-two", Admin)).Body.GetProperty("origin").GetString());
        Assert.Equal("code", (await h.GetAsync($"{Api}/set-url", Admin)).Body.GetProperty("origin").GetString());
        Assert.Equal("Bearer tok-123", http.Authorization.First());

        // changed again: the sources are rebuilt, what they no longer have is gone
        live.Value = new ReportsSettings { DefinitionFiles = ["defs/*.json"], DefinitionMode = "seed" };
        await h.Service.SyncSettingsSourcesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/set-two", Admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/set-url", Admin)).Status);
        var seeded = (await h.GetAsync($"{Api}/set-one", Admin)).Body;
        Assert.Equal("ui", seeded.GetProperty("origin").GetString()); // seed mode: the earlier code copy is gone, a Console copy is made
        Assert.Equal("seed", (await SourceRow(h, "settings.files")).GetProperty("mode").GetString());

        live.Value = new ReportsSettings();
        await h.Service.SyncSettingsSourcesAsync();
        Assert.Equal(["code", "plugins"], (await h.GetAsync($"{Api}/definition-sources", Admin)).Body.EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray());
    }

    [Fact]
    public void Settings_TheEntryDefinesTheDefinitionSettings()
    {
        var keys = ReportsPluginEntry.Settings.ToDictionary(s => s.Key);
        Assert.Equal("string[]", keys["definitionFiles"].Type);
        Assert.Equal("string", keys["definitionDirectory"].Type);
        Assert.Equal("string[]", keys["definitionUrls"].Type);
        Assert.Equal("secret", keys["definitionUrlToken"].Type);
        Assert.Equal("enum", keys["definitionMode"].Type);
        Assert.Equal("code", keys["definitionMode"].Default?.ToString());
        Assert.Equal(["code", "seed"], keys["definitionMode"].Validation!.Options);
        Assert.All(new[] { "definitionFiles", "definitionDirectory", "definitionUrls", "definitionUrlToken", "definitionMode" }, k => Assert.False(keys[k].RequiresRestart));
    }

    // ------------------------------------------------------------ API, terminal and MCP

    [Fact]
    public async Task Api_TheSourcesAndTheReloadNeedAdmin_AnUnknownSourceIs404_AndTheIdIsReserved()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("perm-a"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/definition-sources", "w;reports:read,reports:write")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync($"{Api}/definition-sources/files/reload", null, "w;reports:read,reports:write")).Status);
        var (status, body) = await h.PostAsync($"{Api}/definition-sources/nope/reload", null, Admin);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("not_found", Code(body));
        var notReloadable = await h.PostAsync($"{Api}/definition-sources/code/reload", null, Admin);
        Assert.Equal(HttpStatusCode.Conflict, notReloadable.Status);
        Assert.Equal("not_reloadable", Code(notReloadable.Body));
        var reserved = await h.PostAsync(Api, JsonNode.Parse(Doc("definition-sources"))!, Admin);
        Assert.Equal(HttpStatusCode.BadRequest, reserved.Status);
        Assert.Equal("id", reserved.Body.GetProperty("path").GetString());
        // the rows of code and plugins count what they hold
        var rows = (await h.GetAsync($"{Api}/definition-sources", Admin)).Body.EnumerateArray().ToList();
        Assert.True(rows[0].GetProperty("reports").GetInt32() >= 0);
        Assert.Equal("plugins", rows[1].GetProperty("id").GetString());
        Assert.True(rows[1].GetProperty("reports").GetInt32() > 0); // the jobs and audit plugins ship reports
    }

    [Fact]
    public async Task OriginTitle_IsOnItemsAndOnTheReport_ForAReaderWithoutAdmin_AndExportsLeaveTheOriginOut()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("titled"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir).AddDefinitionSource(new MutableSource("my-store") { Set = [Typed("custom-t")] }), sales: true);
        const string reader = "reader;reports:read";
        var (_, list) = await h.GetAsync($"{Api}?origin=files", reader);
        Assert.Equal("files", list.GetProperty("items")[0].GetProperty("originTitle").GetString());
        Assert.Equal("files", (await h.GetAsync($"{Api}/titled", reader)).Body.GetProperty("originTitle").GetString());
        Assert.Equal("From the app", (await h.GetAsync($"{Api}/custom-t", reader)).Body.GetProperty("originTitle").GetString());
        Assert.Equal("code", (await h.GetAsync($"{Api}/sales", reader)).Body.GetProperty("originTitle").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/definition-sources", reader)).Status);
        var export = (await h.GetAsync($"{Api}/titled/definition", reader)).Body;
        Assert.False(export.TryGetProperty("originSource", out _));
        Assert.False(export.TryGetProperty("originTitle", out _));
        Assert.False(export.TryGetProperty("originDetail", out _));
    }

    [Fact]
    public async Task Api_ReportsOfPluginsAndCode_CarryTheirSource()
    {
        await using var h = await Host(_ => { }, sales: true);
        Assert.Equal("code", (await h.GetAsync($"{Api}/sales", Admin)).Body.GetProperty("originSource").GetString());
        var jobs = (await h.GetAsync($"{Api}?size=100")).Body.GetProperty("items").EnumerateArray().First(i => i.GetProperty("category").GetString() == "Jobs");
        Assert.Equal("plugins", jobs.GetProperty("originSource").GetString());
        Assert.False(jobs.TryGetProperty("originDetail", out _));
        Assert.True((await h.GetAsync($"{Api}?origin=plugins&size=100")).Body.GetProperty("total").GetInt32() >= 2);
    }

    private static async Task<(int Code, string Text)> Run(ReportsTestHost h, string line, string user = "admin;reports:read,reports:write,reports:admin")
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", user);
        return await ConfigCommands.PlainAsync(h.Client, h.Inner.Host.Services.GetRequiredService<ICliCommandRegistry>(), line);
    }

    [Fact]
    public async Task Terminal_ReportsOrigins_ListsTheSources_AndReloadsOne()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("term-a", "Before"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir));
        var (code, text) = await Run(h, "reports origins");
        Assert.Equal(0, code);
        Assert.Contains("files", text);
        Assert.Contains("code", text);
        Assert.Contains("plugins", text);
        var (_, json) = await Run(h, "reports origins --json");
        Assert.Equal(3, JsonDocument.Parse(json).RootElement.GetArrayLength());

        W(dir, "a.json", Doc("term-a", "After"));
        var (reload, reloaded) = await Run(h, "reports origins reload files");
        Assert.Equal(0, reload);
        Assert.Contains("Reloaded files: 1 report(s)", reloaded);
        Assert.Equal("After", (await h.GetAsync($"{Api}/term-a", Admin)).Body.GetProperty("title").GetString());

        W(dir, "a.json", "{ nope");
        var (failed, failure) = await Run(h, "reports origins reload files");
        Assert.Equal(1, failed);
        Assert.Contains("is not valid JSON", failure);
        Assert.Equal(1, (await Run(h, "reports origins reload ghost")).Code);
    }

    private static async Task<string[]> Listed(ReportsTestHost h, string permissions)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Mcp.Path) { Content = new StringContent(Mcp.Request("tools/list", null), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", $"u;{permissions}");
        var response = JsonSerializer.Deserialize<JsonElement>(await (await h.Client.SendAsync(request)).Content.ReadAsStringAsync());
        return response.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();
    }

    [Fact]
    public async Task Mcp_ReportsOrigins_IsAReadTool_ForAdmin()
    {
        var dir = Temp();
        W(dir, "a.json", Doc("mcp-a"));
        await using var h = await Host(o => o.AddDefinitionFiles(["*.json"], baseDir: dir), c => c.AddMcp(o => { }));
        var provider = h.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        var admin = new McpToolContext(new CliPrincipal("u", "mcp-user", ["reports:read", "reports:admin"]), h.Inner.Host.Services);
        var tool = (await provider.GetToolsAsync(admin, CancellationToken.None)).Single(t => t.Name == "reports_origins");
        Assert.True(tool.Annotations!.ReadOnlyHint);
        var result = await tool.CallAsync([], admin, CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Contains("files (files, code): 1 report(s)", result.Text);
        var items = result.Structured!["sources"]!.AsArray();
        Assert.Contains(items, i => i!["id"]!.GetValue<string>() == "files");
        var list = (await provider.GetToolsAsync(admin, CancellationToken.None)).Single(t => t.Name == "reports_list");
        var filtered = await list.CallAsync(new JsonObject { ["origin"] = "files" }, admin, CancellationToken.None);
        Assert.Equal(["mcp-a"], filtered.Structured!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToArray());
        Assert.Contains("reports_origins", await Listed(h, "reports:read,reports:admin"));
        Assert.DoesNotContain("reports_origins", await Listed(h, "reports:read,reports:run,reports:write"));
    }

    // ------------------------------------------------------------ the pinned connection

    private sealed class RecordingConnector : IReportsConnector
    {
        public List<IPEndPoint> Endpoints { get; } = [];

        public Task<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        {
            Endpoints.Add(endpoint);
            throw new IOException("connection refused by the test");
        }
    }

    /// <summary>Answers the check with a public address; the name would resolve to a private one a second time (a rebinding server).</summary>
    private sealed class RebindingResolver : IReportsHostResolver
    {
        public int Calls { get; private set; }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult<IPAddress[]>(++Calls == 1 ? [IPAddress.Parse("93.184.216.34")] : [IPAddress.Parse("127.0.0.1")]);
    }

    [Fact]
    public async Task Url_TheConnectionGoesToTheCheckedAddress_NeverToANameResolvedAgain()
    {
        var connector = new RecordingConnector();
        var resolver = new RebindingResolver();
        await using var h = await Host(o => o.AddDefinitionUrl("https://rebind.example.net:8443/r.json"), c =>
        {
            c.Services.AddSingleton<IReportsHostResolver>(resolver);
            c.Services.AddSingleton<IReportsConnector>(connector);
        });
        Assert.Equal(1, resolver.Calls); // resolved once, for the check
        Assert.Equal([new IPEndPoint(IPAddress.Parse("93.184.216.34"), 8443)], connector.Endpoints);
        Assert.Contains("could not be fetched", (await SourceRow(h, "url.rebind.example.net")).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Url_APrivateAddressIsRefusedBeforeAnyConnection()
    {
        var connector = new RecordingConnector();
        await using var h = await Host(o => o.AddDefinitionUrl("https://intranet.example.com/r.json"), c =>
        {
            c.Services.AddSingleton<IReportsHostResolver>(new FakeResolver());
            c.Services.AddSingleton<IReportsConnector>(connector);
        });
        Assert.Empty(connector.Endpoints);
        Assert.Contains("local or private address", (await SourceRow(h, "url.intranet.example.com")).GetProperty("error").GetString());
    }

    // ------------------------------------------------------------ a source added after the start

    [Fact]
    public async Task ASourceAddedAfterTheStart_IsLoadedAtOnce_WithReloadSemantics()
    {
        await using var h = await Host(_ => { });
        var reports = h.Inner.Host.Services.GetRequiredService<ICliReports>();
        var late = new MutableSource("late") { Set = [Typed("late-a", "Late")] };
        await reports.AddDefinitionSourceAsync(late);
        var (_, report) = await h.GetAsync($"{Api}/late-a", Admin);
        Assert.Equal("late", report.GetProperty("originSource").GetString());
        Assert.Equal("code", report.GetProperty("origin").GetString());
        Assert.Equal(1, (await SourceRow(h, "late")).GetProperty("reports").GetInt32());

        // watched like the others
        late.Set = [Typed("late-a", "Late 2")];
        late.Changed();
        await Eventually(async () => (await h.GetAsync($"{Api}/late-a", Admin)).Body.GetProperty("title").GetString() == "Late 2", "the change token");

        // a fault is recorded on the source, it does not throw; a taken id is refused
        await reports.AddDefinitionSourceAsync(new MutableSource("broken") { Throw = new IOException("no route") });
        Assert.Equal("Reports: source broken: no route", (await SourceRow(h, "broken")).GetProperty("error").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reports.AddDefinitionSourceAsync(new MutableSource("late")));
        // a conflict with an existing report is refused like a reload conflict
        await reports.AddDefinitionSourceAsync(new MutableSource("thief") { Set = [Typed("late-a")] });
        Assert.Contains("is also defined by source late", (await SourceRow(h, "thief")).GetProperty("error").GetString());
        Assert.Equal("Late 2", (await h.GetAsync($"{Api}/late-a", Admin)).Body.GetProperty("title").GetString());
    }
}

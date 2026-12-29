using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The Docker Overview (qodalis-console#99): the pure history buffer and event counter against the vectors of
/// <c>fixtures/overview</c> (a copy of Node's, the same answers as parsed JSON), and the sampler, <c>GET /stats/history</c> and
/// <c>GET /events/summary</c> against the fake engine. A port of Node's <c>docker-overview.test.ts</c>.
/// </summary>
public class DockerOverviewTests
{
    private static readonly string OverviewDir = Path.Combine(FakeEngine.FixturesDir, "overview");

    private static JsonArray ReadVectors(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(OverviewDir, file)))!.AsArray();

    public static IEnumerable<object[]> HistoryNames() => ReadVectors("history-vectors.json").Select(v => new object[] { v!["name"]!.GetValue<string>() });

    public static IEnumerable<object[]> EventsNames() => ReadVectors("events-vectors.json").Select(v => new object[] { v!["name"]!.GetValue<string>() });

    private static JsonNode Vector(string file, string name) => ReadVectors(file).First(v => v!["name"]!.GetValue<string>() == name)!;

    /// <summary>The same JSON by value (numbers by their value, objects without regard to the order of keys).</summary>
    private static bool Same(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.ContainsKey(p.Key) && Same(p.Value, y[p.Key]));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second));
            case (JsonValue x, JsonValue y):
                if (x.GetValueKind() == System.Text.Json.JsonValueKind.Number && y.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                    return double.Parse(x.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) == double.Parse(y.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
                return x.ToJsonString() == y.ToJsonString();
            default: return false;
        }
    }

    private static JsonNode Reparse(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

    private static JsonNode AnswerHistory(JsonNode v)
    {
        var history = new DockerStatsHistory(v["historyHours"]!.GetValue<int>());
        foreach (var tick in v["ticks"]!.AsArray())
        {
            var samples = tick!["stats"]!.AsArray().Select(s => new StatsSampleInput(
                s!["id"]!.GetValue<string>(), s["name"]!.GetValue<string>(), s["cpuPercent"]!.GetValue<double>(), s["memoryBytes"]!.GetValue<double>(), s["memoryLimitBytes"]!.GetValue<double>(),
                s["netRxBytes"]!.GetValue<double>(), s["netTxBytes"]!.GetValue<double>(), s["blockReadBytes"]!.GetValue<double>(), s["blockWriteBytes"]!.GetValue<double>()));
            history.Tick(tick["t"]!.GetValue<double>(), samples);
        }
        var q = v["query"]!;
        var ids = q["ids"]?.AsArray().Select(i => i!.GetValue<string>()).ToList();
        try
        {
            return Reparse(history.Answer(new StatsHistoryQuery(ids, q["from"]?.DeepClone(), q["to"]?.DeepClone(), q["step"]?.DeepClone()), v["now"]!.GetValue<double>(), v["intervalSeconds"]!.GetValue<double>()));
        }
        catch (StatsInputException ex)
        {
            return new JsonObject { ["status"] = ex.Status, ["error"] = ex.Message };
        }
    }

    private static JsonNode AnswerEvents(JsonNode v)
    {
        var historyHours = v["historyHours"]!.GetValue<int>();
        try
        {
            var hours = DockerStatsHistory.ParseSummaryHours(v["hours"]?.DeepClone(), historyHours, 24);
            var counter = new DockerEventCounter(historyHours);
            counter.Add(v["events"]!.AsArray().Select(e => new CountedEvent(
                e!["time"]!.GetValue<double>(), e["type"]!.GetValue<string>(), e["action"]!.GetValue<string>(), e["id"]!.GetValue<string>(),
                e["attributes"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()))), v["hidden"]!.AsArray().Select(h => h!.GetValue<string>()));
            counter.Drop(v["now"]!.GetValue<double>());
            return Reparse(counter.Summary(v["now"]!.GetValue<double>(), hours));
        }
        catch (StatsInputException ex)
        {
            return new JsonObject { ["status"] = ex.Status, ["error"] = ex.Message };
        }
    }

    // -----------------------------------------------------------------------------------------------------------
    // the vectors
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheVectorFiles_HaveTheCases()
    {
        Assert.True(ReadVectors("history-vectors.json").Count >= 19);
        Assert.True(ReadVectors("events-vectors.json").Count >= 13);
    }

    [Theory]
    [MemberData(nameof(HistoryNames))]
    public void HistoryVectors_GiveTheExpectedAnswer(string name)
    {
        var v = Vector("history-vectors.json", name);
        var actual = AnswerHistory(v);
        Assert.True(Same(v["expected"], actual), $"{name}\nexpected {v["expected"]!.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }

    [Theory]
    [MemberData(nameof(EventsNames))]
    public void EventsVectors_GiveTheExpectedAnswer(string name)
    {
        var v = Vector("events-vectors.json", name);
        var actual = AnswerEvents(v);
        Assert.True(Same(v["expected"], actual), $"{name}\nexpected {v["expected"]!.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }

    private static JsonNode Expected(string file, string name) => Vector(file, name)["expected"]!;

    [Fact]
    public void Rounding_IsHalfUpOnExactHalves()
    {
        // by hand: 0.375 -> 0.38, 1.5 -> 2, 0.1875 -> 0.19, 3.5 -> 4, total 0.38 + 0.19 -> 0.57
        var e = Expected("history-vectors.json", "rounding-half-up");
        var byName = e["series"]!.AsArray().ToDictionary(s => s!["name"]!.GetValue<string>(), s => s!["points"]!);
        Assert.True(Same(JsonNode.Parse("[[1796382840, 0.38, 2, 1073741824, 200, 100, 8192, 1024]]"), byName["web"]));
        Assert.True(Same(JsonNode.Parse("[[1796382840, 0.19, 4, 1073741824, 200, 100, 8192, 1024]]"), byName["db"]));
        Assert.True(Same(JsonNode.Parse("[[1796382840, 0.57, 6, 0, 400, 200, 16384, 2048]]"), e["totals"]));
        Assert.Equal(new double[] { 0, 0.38, 2, 7, 2, 2, 2, 2 }, DockerStatsHistory.FoldPoints(0, [[1, 0.25, 1, 9, 1, 1, 1, 1], [2, 0.5, 2, 7, 2, 2, 2, 2]]));
    }

    [Fact]
    public void Compaction_FoldsWholeBucketsOlderThanAnHourOnce_AndKeepsTheStraddlingBucketRaw()
    {
        var e = Expected("history-vectors.json", "compaction-past-one-hour");
        var web = e["series"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == "web")!["points"]!.AsArray();
        Assert.Equal(
            [1796378700d, 1796379000, 1796379300, 1796379400, 1796379500, 1796379600, 1796379700, 1796379800, 1796379900],
            web.Select(p => p![0]!.GetValue<double>()).ToArray());
        Assert.True(Same(JsonNode.Parse("[1796379000, 1.5, 1002000, 1073741824, 300, 150, 12288, 1536]"), web[1]));
        Assert.True(Same(JsonNode.Parse("[1796379300, 2, 1004000, 1073741824, 400, 200, 16384, 2048]"), web[2]));
    }

    [Fact]
    public void Totals_SumEverySeriesEvenWhenIdsLeavesSomeOut()
    {
        var e = Expected("history-vectors.json", "totals-over-series-left-out");
        Assert.Equal(["web"], e["series"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()));
        Assert.True(Same(JsonNode.Parse("[1796382840, 3.5, 3300000, 0, 0, 0, 0, 0]"), e["totals"]![0]));
    }

    [Fact]
    public void Events_SortOrder_CapOf20_HourBoundaries_AndTheHiddenContainer()
    {
        Assert.Equal(["alpha", "zeta", "aaa", "beta", "mid", "only-start"], Expected("events-vectors.json", "sort-order-with-ties")["containers"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
        Assert.Equal(20, Expected("events-vectors.json", "more-than-20-containers")["containers"]!.AsArray().Count);
        Assert.Equal([2, 2, 1], Expected("events-vectors.json", "hour-boundaries-and-older-than-hours")["buckets"]!.AsArray().Select(b => b!["die"]!.GetValue<int>()));
        Assert.Equal(["web"], Expected("events-vectors.json", "hidden-container")["containers"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void ASeriesBeyond500_IsNotTracked_AndASeriesWithoutPointsIsRemoved()
    {
        var h = new DockerStatsHistory(24);
        static StatsSampleInput Sample(int i) => new($"id{i}", $"n{i}", 1, 1, 1, 0, 0, 0, 0);
        h.Tick(1000, Enumerable.Range(0, 501).Select(Sample));
        Assert.Equal(500, h.SeriesCount);
        h.Tick(1000 + 25 * 3600, [Sample(0)]);
        Assert.Equal(1, h.SeriesCount);
    }

    [Fact]
    public void TheCounter_DropsHoursOlderThanTheHistory()
    {
        var c = new DockerEventCounter(2);
        IReadOnlyDictionary<string, string> Name(string n) => new Dictionary<string, string> { ["name"] = n };
        c.Add([new CountedEvent(1796378400 - 7200, "container", "die", "a", Name("a")), new CountedEvent(1796378400, "container", "die", "b", Name("b"))]);
        c.Drop(1796378400 + 10);
        Assert.Equal(["b"], c.Summary(1796378400 + 10, 2)["containers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void PointsSerialiseWithWholeNumbersWithoutAFraction()
    {
        var h = new DockerStatsHistory(24);
        h.Tick(1796379300, [new StatsSampleInput("a", "a", 1.25, 52428800, 1073741824, 1200, 800, 4096, 0)]);
        var text = h.Answer(new StatsHistoryQuery(), 1796379300, 30).ToJsonString();
        Assert.Contains("[1796379300,1.25,52428800,1073741824,1200,800,4096,0]", text);
        Assert.Contains("\"from\":1796375700,\"to\":1796379300,\"step\":30", text);
    }

    // -----------------------------------------------------------------------------------------------------------
    // the sampler
    // -----------------------------------------------------------------------------------------------------------

    private static readonly long T0 = FakeEngine.FixtureNow.ToUnixTimeSeconds(); // 1796379300

    private sealed class Clocked(DockerHarness h, DockerApi api)
    {
        public long Seconds = T0;
        public DockerHarness H => h;
        public DockerApi Api => api;
        public DockerService Service => h.Service;
        public Task<DockerRes> Get(string path) => api.Get(path);
        public Task<SampleResult> Tick(long seconds, string? host = null)
        {
            Seconds = seconds;
            return Service.SampleTickAsync(host);
        }
    }

    private static async Task<(Clocked C, DockerHarness H)> Start(Func<DockerSettings, DockerSettings>? settings = null, FakeEngine.Options? engine = null, bool sampler = false)
    {
        Clocked? clocked = null;
        var h = await DockerHarness.StartAsync(new DockerHarnessOptions
        {
            Settings = settings,
            Engine = engine,
            Sampler = sampler,
            Now = () => DateTimeOffset.FromUnixTimeSeconds(Volatile.Read(ref clocked!.Seconds)),
        });
        clocked = new Clocked(h, new DockerApi(h));
        return (clocked, h);
    }

    private static bool IsStatsRequest(FakeEngine.RecordedRequest r) => r.Path.StartsWith("/containers/", StringComparison.Ordinal) && r.Path.EndsWith("/stats", StringComparison.Ordinal) && r.Query.GetValueOrDefault("one-shot") == "1";

    private static JsonNode Sample(string name, int n) => JsonNode.Parse(File.ReadAllText(Path.Combine(FakeEngine.EngineFixtures, $"stats-{name}.json")))![n]!;

    private static List<string> Names(JsonNode? series) => series!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();

    [Fact]
    public async Task Points_AppearFromTheSecondTick_ComputedFromThePreviousTickAsFirst()
    {
        var (c, h) = await Start();
        await using var _ = h;
        Assert.Equal(SampleResult.Ok, await c.Tick(T0));
        var answer = (await c.Get($"/stats/history?from={T0 - 600}&to={T0}")).Body!;
        Assert.Equal("local", (string?)answer["host"]);
        Assert.True(Same(JsonNode.Parse($$"""{"enabled":true,"intervalSeconds":30,"from":{{T0 - 600}},"to":{{T0}},"step":30,"series":[],"totals":[]}"""), answer.AsObject().Where(p => p.Key != "host").Aggregate(new JsonObject(), (o, p) => { o[p.Key] = p.Value!.DeepClone(); return o; })));
        Assert.Equal(SampleResult.Ok, await c.Tick(T0 + 30));
        answer = (await c.Get($"/stats/history?from={T0 - 600}&to={T0 + 30}")).Body!;
        var names = Names(answer["series"]);
        Assert.Equal(["db", "internal-agent", "postgres-prod", "scheduler", "toolbox", "web"], names);
        var expected = DockerShapes.MapStats("x", "web", Sample("web", 0), Sample("web", 1));
        var web = answer["series"]!.AsArray().First(s => (string?)s!["name"] == "web")!["points"]!;
        Assert.True(Same(new JsonArray(new JsonArray(T0 + 30, expected.CpuPercent, expected.MemoryBytes, expected.MemoryLimitBytes, expected.NetRxBytes, expected.NetTxBytes, expected.BlockReadBytes, expected.BlockWriteBytes)), Reparse(web)));
        Assert.Single(answer["totals"]!.AsArray());
        Assert.Equal(T0 + 30, (long)answer["totals"]![0]![0]!);
        Assert.Equal(0, (long)answer["totals"]![0]![3]!);
        // one engine sample per container per tick (no second sample inside a tick)
        Assert.Equal(12, h.Engine.Requests.Count(IsStatsRequest));
    }

    [Fact]
    public async Task Ids_SelectSeriesByNameIdAndPrefix_TotalsKeepEverySeries()
    {
        var (c, h) = await Start();
        await using var _ = h;
        foreach (var dt in new[] { 0, 30, 60 }) await c.Tick(T0 + dt);
        var range = $"from={T0 - 60}&to={T0 + 60}";
        var all = (await c.Get($"/stats/history?{range}")).Body!;
        var web = all["series"]!.AsArray().First(s => (string?)s!["name"] == "web")!;
        Assert.Equal(2, web["points"]!.AsArray().Count);
        var id = (string)web["id"]!;
        var byName = (await c.Get($"/stats/history?ids=web&{range}")).Body!;
        Assert.Equal(["web"], Names(byName["series"]));
        Assert.True(Same(all["totals"], byName["totals"]));
        var byPrefix = (await c.Get($"/stats/history?ids={id[..12]},nope&{range}")).Body!;
        Assert.Equal([id], byPrefix["series"]!.AsArray().Select(s => (string)s!["id"]!));
        Assert.Empty((await c.Get($"/stats/history?ids={id[..11]}&{range}")).Body!["series"]!.AsArray());
    }

    [Fact]
    public async Task AHiddenContainer_IsNeverSampledCountedOrListed()
    {
        var (c, h) = await Start(s => s with { Hide = ["internal-*"] });
        await using var _ = h;
        await c.Tick(T0);
        await c.Tick(T0 + 30);
        var answer = (await c.Get($"/stats/history?from={T0 - 60}&to={T0 + 30}")).Body!;
        Assert.DoesNotContain("internal-agent", Names(answer["series"]));
        var hidden = JsonNode.Parse(File.ReadAllText(Path.Combine(FakeEngine.EngineFixtures, "containers.json")))!.AsArray().First(x => (string?)x!["Names"]![0] == "/internal-agent")!["Id"]!.GetValue<string>();
        Assert.DoesNotContain(h.Engine.Requests, r => r.Path.Contains(hidden) && r.Path.EndsWith("/stats"));
        var summary = (await c.Get("/events/summary?hours=3")).Body!;
        Assert.Equal(["worker", "scheduler"], Names(summary["containers"]));
    }

    private static DockerSettings WithDeadHost(DockerSettings s) => s with { Hosts = new Dictionary<string, DockerHostConfig?> { ["dead"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };

    [Fact]
    public async Task AnUnreachableHost_FailedTicksRecordNothing_NeverThrow_AndBackOffToOnceEvery300sAfterThree()
    {
        var (c, h) = await Start(WithDeadHost);
        await using var _ = h;
        var results = new List<SampleResult>();
        foreach (var dt in new[] { 0, 30, 60, 90, 120, 359, 360, 389, 390, 420, 659, 660 }) results.Add(await c.Tick(T0 + dt, "dead"));
        // three failures (0, 30, 60); then one attempt every 300 s after the last attempt: 360 (fails, window to 660)
        var (f, s) = (SampleResult.Failed, SampleResult.Skipped);
        Assert.Equal([f, f, f, s, s, s, f, s, s, s, s, f], results);
        Assert.Empty((await c.Get($"/stats/history?host=dead&from={T0 - 60}&to={T0 + 700}")).Body!["series"]!.AsArray());
    }

    [Fact]
    public async Task AHostThatComesBack_ResetsTheFailuresAndSamplesAgain()
    {
        var failing = new List<FakeEngine.FailRequest> { new() { Method = "GET", Path = new System.Text.RegularExpressions.Regex(@"^/containers/json$"), Message = "engine is down" } };
        var (c, h) = await Start(engine: new FakeEngine.Options { FailRequests = failing });
        await using var _ = h;
        var results = new List<SampleResult>();
        foreach (var dt in new[] { 0, 30, 60 }) results.Add(await c.Tick(T0 + dt));
        failing.Clear();
        results.Add(await c.Tick(T0 + 100)); // inside the back-off window
        results.Add(await c.Tick(T0 + 360));
        results.Add(await c.Tick(T0 + 390));
        Assert.Equal([SampleResult.Failed, SampleResult.Failed, SampleResult.Failed, SampleResult.Skipped, SampleResult.Ok, SampleResult.Ok], results);
    }

    [Fact]
    public async Task ATickThatIsStillRunning_MakesTheNextOneSkip()
    {
        var (c, h) = await Start(engine: new FakeEngine.Options { StatsDelayMs = 150 });
        await using var _ = h;
        c.Seconds = T0;
        var first = c.Service.SampleTickAsync();
        Assert.Equal(SampleResult.Skipped, await c.Service.SampleTickAsync());
        Assert.Equal(SampleResult.Ok, await first);
    }

    [Fact]
    public async Task StatsIntervalSeconds0_EnabledFalse_EmptyAnswers_NoTicksAndNoTimers()
    {
        var (c, h) = await Start(s => s with { StatsIntervalSeconds = 0 }, sampler: true);
        await using var _ = h;
        Assert.Equal(SampleResult.Off, await c.Tick(T0));
        Assert.Empty(c.Service.SamplerTimers());
        var answer = (await c.Get("/stats/history")).Body!;
        Assert.False((bool)answer["enabled"]!);
        Assert.Equal(0, (int)answer["intervalSeconds"]!);
        Assert.Equal(30, (int)answer["step"]!);
        Assert.Empty(answer["series"]!.AsArray());
        Assert.Empty(answer["totals"]!.AsArray());
        Assert.DoesNotContain(h.Engine.Requests, r => r.Path.EndsWith("/stats"));
    }

    [Fact]
    public async Task OneToFourSeconds_AreUsedAsFive_TheAnswerSaysSo()
    {
        var (c, h) = await Start(s => s with { StatsIntervalSeconds = 2 });
        await using var _ = h;
        var answer = (await c.Get("/stats/history")).Body!;
        Assert.True((bool)answer["enabled"]!);
        Assert.Equal(5, (int)answer["intervalSeconds"]!);
        Assert.Equal(60, (int)answer["step"]!);
    }

    [Fact]
    public async Task AChangeOfTheTwoSettings_EmptiesTheBuffer_ATimerRunsPerHostWithThePlugin_AndStopsOnDispose()
    {
        var (c, h) = await Start(s => s with { Hosts = new Dictionary<string, DockerHostConfig?> { ["second"] = new() { Endpoint = "tcp://127.0.0.1:1" } } }, sampler: true);
        await using var _ = h;
        Assert.Equal(["local", "second"], c.Service.SamplerTimers());
        foreach (var dt in new[] { 0, 30 }) await c.Tick(T0 + dt);
        var range = $"from={T0 - 60}&to={T0 + 90}";
        Assert.NotEmpty((await c.Get($"/stats/history?{range}")).Body!["series"]!.AsArray());
        h.Settings = h.Settings with { StatsHistoryHours = 12 };
        Assert.Empty((await c.Get($"/stats/history?{range}")).Body!["series"]!.AsArray());
        foreach (var dt in new[] { 60, 90 }) await c.Tick(T0 + dt);
        Assert.NotEmpty((await c.Get($"/stats/history?{range}")).Body!["series"]!.AsArray());
        h.Settings = h.Settings with { StatsIntervalSeconds = 60 };
        Assert.Empty((await c.Get($"/stats/history?{range}")).Body!["series"]!.AsArray());
        h.Settings = h.Settings with { StatsIntervalSeconds = 0 };
        await c.Get("/stats/history");
        Assert.Empty(c.Service.SamplerTimers());
        h.Settings = h.Settings with { StatsIntervalSeconds = 30 };
        await c.Get("/stats/history");
        Assert.Equal(["local", "second"], c.Service.SamplerTimers());
        c.Service.Dispose();
        Assert.Empty(c.Service.SamplerTimers());
    }

    // -----------------------------------------------------------------------------------------------------------
    // events
    // -----------------------------------------------------------------------------------------------------------

    // the fixture events: start internal-agent (1796376600), start worker (1796379000), die worker (1796379120), health_status: unhealthy scheduler (1796379240)
    private static readonly long Hour = T0 / 3600 * 3600;

    private static List<int[]> Rows(JsonNode summary, params string[] keys) =>
        summary["buckets"]!.AsArray().Select(b => keys.Select(k => (int)b![k]!).ToArray()).ToList();

    private static void AssertRows(int[][] expected, List<int[]> actual) => Assert.Equal(expected.Select(r => string.Join(",", r)), actual.Select(r => string.Join(",", r)));

    [Fact]
    public async Task Events_AreCountedBetweenTicks_Once_ThePreviousReadsEndWasTMinus1()
    {
        var (c, h) = await Start();
        await using var _ = h;
        await c.Tick(1796379121); // reads up to 1796379120, the second of the `die`
        var summary = (await c.Get("/events/summary?hours=3")).Body!;
        Assert.Equal(3, (int)summary["hours"]!);
        Assert.Equal(Hour - 7200, (long)summary["from"]!);
        Assert.Equal(Hour + 3600, (long)summary["to"]!);
        Assert.Equal(3600, (int)summary["step"]!);
        Assert.Equal(["start", "stop", "die", "oom", "restart", "health_status"], summary["actions"]!.AsArray().Select(a => (string)a!));
        Assert.Equal([-7200L, -3600, 0], summary["buckets"]!.AsArray().Select(b => (long)b!["t"]! - Hour));
        AssertRows([[0, 0, 0], [1, 0, 0], [1, 1, 0]], Rows(summary, "start", "die", "health_status"));
        var first = h.Engine.Requests.Last(r => r.Path == "/events");
        Assert.Equal((1796379121 - 24 * 3600).ToString(), first.Query["since"]);
        Assert.Equal("1796379120", first.Query["until"]);
        await c.Tick(T0); // reads 1796379121 .. T0 - 1: the die is not read again; the health_status is new
        var second = h.Engine.Requests.Last(r => r.Path == "/events");
        Assert.Equal("1796379121", second.Query["since"]);
        Assert.Equal((T0 - 1).ToString(), second.Query["until"]);
        summary = (await c.Get("/events/summary?hours=3")).Body!;
        AssertRows([[0, 0, 0], [1, 0, 0], [1, 1, 1]], Rows(summary, "start", "die", "health_status"));
        Assert.Equal([("worker", 1, 1, 0), ("internal-agent", 1, 0, 0), ("scheduler", 0, 0, 1)], summary["containers"]!.AsArray().Select(x => ((string)x!["name"]!, (int)x["start"]!, (int)x["die"]!, (int)x["health_status"]!)));
        await c.Tick(T0 + 30);
        AssertRows([[0, 0, 0], [1, 0, 0], [1, 1, 1]], Rows((await c.Get("/events/summary?hours=3")).Body!, "start", "die", "health_status"));
    }

    [Fact]
    public async Task ATickInTheSameSecondAsThePreviousOne_ReadsNoEvents()
    {
        var (c, h) = await Start();
        await using var _ = h;
        await c.Tick(T0);
        var reads = h.Engine.Requests.Count(r => r.Path == "/events");
        await c.Tick(T0); // until = T0 - 1 < since = T0: skipped
        Assert.Equal(reads, h.Engine.Requests.Count(r => r.Path == "/events"));
    }

    [Fact]
    public async Task AFailedEventsRead_LeavesSinceWhereItWas_AndDoesNotFailTheTick()
    {
        var failing = new List<FakeEngine.FailRequest> { new() { Method = "GET", Path = new System.Text.RegularExpressions.Regex(@"^/events$"), Message = "no events" } };
        var (c, h) = await Start(engine: new FakeEngine.Options { FailRequests = failing });
        await using var _ = h;
        Assert.Equal(SampleResult.Ok, await c.Tick(1796379121));
        failing.Clear();
        Assert.Equal(SampleResult.Ok, await c.Tick(T0));
        var read = h.Engine.Requests.Last(r => r.Path == "/events");
        // nothing was read before, so the window is the whole history of the second tick
        Assert.Equal((T0 - 24 * 3600).ToString(), read.Query["since"]);
        Assert.Equal((T0 - 1).ToString(), read.Query["until"]);
        AssertRows([[0, 0, 0], [1, 0, 0], [1, 1, 1]], Rows((await c.Get("/events/summary?hours=3")).Body!, "start", "die", "health_status"));
    }

    [Fact]
    public async Task WithTheSamplerOff_TheRouteCountsOnDemand_24HoursAtMost()
    {
        var (c, h) = await Start(s => s with { StatsIntervalSeconds = 0 });
        await using var _ = h;
        var summary = (await c.Get("/events/summary?hours=3")).Body!;
        AssertRows([[0, 0, 0], [1, 0, 0], [1, 1, 1]], Rows(summary, "start", "die", "health_status"));
        Assert.Equal(["worker", "internal-agent", "scheduler"], Names(summary["containers"]));
        var asked = h.Engine.Requests.Last(r => r.Path == "/events");
        Assert.Equal((Hour - 7200).ToString(), asked.Query["since"]);
        Assert.Equal(T0.ToString(), asked.Query["until"]);
        Assert.Equal(24, (int)(await c.Get("/events/summary")).Body!["hours"]!);
        var tooMany = await c.Get("/events/summary?hours=25");
        Assert.Equal(400, tooMany.Status);
        Assert.Equal("hours must be a whole number from 1 to 24", tooMany.Error);
    }

    [Fact]
    public async Task Hours_IsValidatedAgainstTheHistory_Default24OrTheHistoryWhenLower()
    {
        var (c, h) = await Start(s => s with { StatsHistoryHours = 6 });
        await using var _ = h;
        Assert.Equal(6, (int)(await c.Get("/events/summary")).Body!["hours"]!);
        Assert.Equal("hours must be a whole number from 1 to 6", (await c.Get("/events/summary?hours=7")).Error);
        foreach (var bad in new[] { "0", "-1", "1.5", "x" }) Assert.Equal((bad, 400), (bad, (await c.Get($"/events/summary?hours={bad}")).Status));
        var (wide, h2) = await Start(s => s with { StatsHistoryHours = 48 });
        await using var _2 = h2;
        Assert.Equal(48, (await wide.Get("/events/summary?hours=48")).Body!["buckets"]!.AsArray().Count);
        Assert.Equal(24, (int)(await wide.Get("/events/summary")).Body!["hours"]!);
    }

    // -----------------------------------------------------------------------------------------------------------
    // robustness
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASettingsReadThatThrows_NeverThrowsOutOfTheSamplerOrItsStart_ItStartsOnceTheSettingIsReadable()
    {
        await using var h = await DockerHarness.StartAsync();
        var broken = true;
        using var probe = new DockerService(
            new DockerPluginOptions { Settings = () => broken ? throw new InvalidOperationException("bad configuration") : h.Settings, StatsGap = TimeSpan.Zero },
            new ServiceCollection().BuildServiceProvider());
        probe.StartSampler();
        Assert.Empty(probe.SamplerTimers());
        Assert.Equal(SampleResult.Failed, await probe.SampleTickAsync());
        broken = false;
        probe.StartSampler();
        Assert.Equal(["local"], probe.SamplerTimers());
        probe.StopSampler();
        Assert.Empty(probe.SamplerTimers());
    }

    [Fact]
    public async Task InvalidHostsAreIgnoredBytheSampler_AndFixedLater()
    {
        var (c, h) = await Start(sampler: true);
        await using var _ = h;
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["Bad Name"] = new() { Endpoint = "tcp://a:1" }, ["empty"] = null } };
        Assert.Equal(200, (await c.Get("/stats/history")).Status);
        Assert.Equal(["local"], c.Service.SamplerTimers());
    }

    [Fact]
    public async Task RequestsDuringTicks_NeverSeeAHalfUpdatedBufferOrThrow()
    {
        var (c, h) = await Start();
        await using var _ = h;
        var done = false;
        var writer = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 120; i++) await c.Tick(T0 + 30L * i);
            }
            finally
            {
                done = true;
            }
        });
        var reader = Task.Run(async () =>
        {
            var calls = 0;
            while (!Volatile.Read(ref done) || calls < 20)
            {
                var history = await c.Get($"/stats/history?from={T0 - 600}&to={T0 + 30L * 130}&step=30");
                Assert.Equal(200, history.Status);
                Assert.IsType<JsonArray>(history.Body!["series"]);
                Assert.IsType<JsonArray>(history.Body["totals"]);
                foreach (var s in history.Body["series"]!.AsArray()) Assert.Equal(8, s!["points"]![0]!.AsArray().Count);
                var summary = await c.Get("/events/summary?hours=3");
                Assert.Equal(200, summary.Status);
                Assert.Equal(3, summary.Body!["buckets"]!.AsArray().Count);
                calls++;
            }
        });
        await Task.WhenAll(writer, reader);
    }

    [Fact]
    public async Task AnUnknownHost_NeverThrowsOutOfATick()
    {
        var (c, h) = await Start();
        await using var _ = h;
        Assert.Equal(SampleResult.Failed, await c.Tick(T0, "nope"));
    }

    // -----------------------------------------------------------------------------------------------------------
    // the settings and the routes
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSettings_AreDeclaredWithTheirRanges_AndReadClampedWithTheDefaults()
    {
        var def = DockerSettingsReader.Definitions;
        var interval = def.First(d => d.Key == "statsIntervalSeconds");
        var history = def.First(d => d.Key == "statsHistoryHours");
        Assert.Equal("Stats sampling interval (seconds)", interval.Label);
        Assert.Equal("Seconds between two samples of the running containers (the Overview charts); 0 turns the sampler off, 1-4 are used as 5", interval.Description);
        Assert.Equal(30, (int)interval.Default!);
        Assert.Equal((0d, 3600d), (interval.Validation!.Min!.Value, interval.Validation.Max!.Value));
        Assert.Equal("Stats history (hours)", history.Label);
        Assert.Equal("How long samples and event counts are kept in memory", history.Description);
        Assert.Equal(24, (int)history.Default!);
        Assert.Equal((1d, 168d), (history.Validation!.Min!.Value, history.Validation.Max!.Value));
        DockerSettings Read(JsonNode? i, JsonNode? hh) => DockerSettingsReader.Read(k => k == "statsIntervalSeconds" ? i : k == "statsHistoryHours" ? hh : null);
        var zero = Read(JsonValue.Create(0), JsonValue.Create(500));
        Assert.Equal((0d, 168d), (zero.StatsIntervalSeconds, zero.StatsHistoryHours));
        var high = Read(JsonValue.Create(9999), JsonValue.Create(0));
        Assert.Equal((3600d, 1d), (high.StatsIntervalSeconds, high.StatsHistoryHours));
        var bad = Read(JsonValue.Create(""), JsonValue.Create("x"));
        Assert.Equal((30d, 24d), (bad.StatsIntervalSeconds, bad.StatsHistoryHours));
        var none = DockerSettingsReader.Read(_ => null);
        Assert.Equal((30d, 24d), (none.StatsIntervalSeconds, none.StatsHistoryHours));
    }

    [Fact]
    public async Task TheRoutes_Answer400ForBadValues_404ForAnUnknownHost_403ForAnUnsignedCaller_LikeStats()
    {
        var (c, h) = await Start();
        await using var _ = h;
        var bad = new (string Path, string Error)[]
        {
            ("/stats/history?from=abc", "from must be a whole number of seconds"),
            ("/stats/history?to=1.5", "to must be a whole number of seconds"),
            ($"/stats/history?from={T0}&to={T0}", "from must be before to"),
            ("/stats/history?step=0", "step must be a whole number of seconds from 1 to 86400"),
            ("/stats/history?step=86401", "step must be a whole number of seconds from 1 to 86400"),
            ("/stats/history?step=x", "step must be a whole number of seconds"),
            ($"/stats/history?ids={string.Join(",", Enumerable.Range(0, 101).Select(i => $"c{i}"))}", "too many ids (100 at most)"),
        };
        foreach (var (path, error) in bad)
        {
            var res = await c.Get(path);
            Assert.Equal((path, 400, error), (path, res.Status, res.Error));
        }
        Assert.Equal(404, (await c.Get("/stats/history?host=nope")).Status);
        Assert.Equal(404, (await c.Get("/events/summary?host=nope")).Status);
        h.Settings = h.Settings with { AllowUnprotected = false };
        Assert.Equal(403, (await c.Get("/stats/history")).Status);
        Assert.Equal(403, (await c.Get("/events/summary")).Status);
    }

    [Fact]
    public async Task TheDefaultStep_AndTheKeptHistory_ApplyToTheRoute()
    {
        var (c, h) = await Start(s => s with { StatsHistoryHours = 1 });
        await using var _ = h;
        // from older than the kept history is raised to now - 1 h; the span is 1 h at an interval of 30 s: 120 points
        var answer = (await c.Get($"/stats/history?from={T0 - 86400}&to={T0}")).Body!;
        Assert.Equal(T0 - 3600, (long)answer["from"]!);
        Assert.Equal(30, (int)answer["step"]!);
        // to older than the history: from > to, no points
        var old = (await c.Get($"/stats/history?from={T0 - 86400}&to={T0 - 7200}")).Body!;
        Assert.Equal(T0 - 3600, (long)old["from"]!);
        Assert.Equal(T0 - 7200, (long)old["to"]!);
        Assert.Empty(old["series"]!.AsArray());
    }
}

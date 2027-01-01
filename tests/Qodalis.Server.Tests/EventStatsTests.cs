using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The numbers of the events (contract 27.1 and 27.2): the shared vectors, counters, history, rates, the routes, the command and the policy.</summary>
public sealed class EventStatsTests
{
    private const string E = "/api/v1/qd/events";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, QdGroupGauges> NoGauges = new Dictionary<string, QdGroupGauges>();

    // ------------------------------------------------------------------ the vectors shared with the other servers

    private static JsonObject Vectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-event-stats-vectors.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static JsonArray Section(string name) => (JsonArray)Vectors()[name]!;

    public static IEnumerable<object[]> Cases(string section) => Section(section).Select((c, i) => new object[] { i, (string)c!["name"]! });
    public static IEnumerable<object[]> FoldCases() => Cases("fold");
    public static IEnumerable<object[]> RateCases() => Cases("rates");
    public static IEnumerable<object[]> HistoryCases() => Cases("history");
    public static IEnumerable<object[]> OrderingCases() => Cases("ordering");
    public static IEnumerable<object[]> BusiestCases() => Cases("busiest");
    public static IEnumerable<object[]> WindowCases() => Cases("windows");
    public static IEnumerable<object[]> BusiestTierCases() => Cases("busiestTiers");

    private static QdStatsPoint Point(JsonNode p) => new((long)p[0]!, (long)p[1]!, (long)p[2]!, (long)p[3]!, (long)p[4]!, (long)p[5]!, (long)p[6]!);

    private static JsonNode PointJson(QdStatsPoint p) => new JsonArray(p.T, p.Published, p.Delivered, p.Failed, p.Pending, p.InFlight, p.Dead);

    private static void SameJson(JsonNode? expected, JsonNode? actual, string name) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}\nexpected {expected?.ToJsonString()}\nactual   {actual?.ToJsonString()}");

    [Theory]
    [MemberData(nameof(FoldCases))]
    public void Vectors_Fold(int index, string name)
    {
        var c = Section("fold")[index]!;
        var folded = QdEventStatsMath.Fold((long)c["start"]!, [.. ((JsonArray)c["points"]!).Select(p => Point(p!))]);
        SameJson(c["expected"], PointJson(folded), name);
    }

    [Theory]
    [MemberData(nameof(RateCases))]
    public void Vectors_Rate(int index, string name)
    {
        var c = Section("rates")[index]!;
        Assert.Equal((double)c["expected"]!, QdEventStatsMath.RateOf([.. ((JsonArray)c["deltas"]!).Select(d => (long)d!)], (int)c["intervalSeconds"]!));
        _ = name;
    }

    [Theory]
    [MemberData(nameof(HistoryCases))]
    public void Vectors_History(int index, string name)
    {
        var c = Section("history")[index]!;
        // The points of every case: two hours, one every 10 seconds (the file says how they are made)
        var series = new QdStatsSeries();
        for (var i = 0; i < 720; i++) series.Add(new QdStatsPoint(1_000_000_200 + i * 10, 1, 2, i % 100 == 0 ? 1 : 0, i, 0, 0));
        series.Compact((long)c["compactAt"]!);
        var q = c["query"]!;
        var actual = new JsonArray([.. series.Range((long)q["from"]!, (long)q["to"]!, (int)q["step"]!).Select(PointJson)]);
        SameJson(c["expected"], actual, name);
    }

    [Theory]
    [MemberData(nameof(OrderingCases))]
    public void Vectors_Ordering(int index, string name)
    {
        var c = Section("ordering")[index]!;
        var types = c["types"]!.Deserialize<List<QdTypeStatsRow>>(Web)!;
        var subscribers = c["subscribers"]!.Deserialize<List<QdSubscriberStatsRow>>(Web)!;
        var limits = c["limits"]!;
        var actual = new JsonObject
        {
            ["types"] = JsonSerializer.SerializeToNode(QdEventStatsMath.OrderTypes(types, limits["includeInternal"]?.GetValue<bool>() ?? true).Take((int)limits["types"]!).ToList(), Web),
            ["subscribers"] = JsonSerializer.SerializeToNode(QdEventStatsMath.OrderSubscribers(subscribers).Take((int)limits["subscribers"]!).ToList(), Web),
        };
        SameJson(c["expected"], actual, name);
    }

    [Theory]
    [MemberData(nameof(BusiestCases))]
    public void Vectors_Busiest(int index, string name)
    {
        var c = Section("busiest")[index]!;
        var candidates = ((JsonArray)c["candidates"]!).Select(x => ((string)x!["name"]!, (long)x["activity"]!, (long)x["backlog"]!)).ToList();
        var busiest = QdEventStatsMath.Busiest(candidates, x => x.Item1, x => x.Item2, x => x.Item3, (int)c["n"]!);
        var actual = new JsonArray([.. busiest.Select(b => (JsonNode)new JsonObject { ["name"] = b.Item1, ["activity"] = b.Item2, ["backlog"] = b.Item3 })]);
        SameJson(c["expected"], actual, name);
    }

    [Theory]
    [MemberData(nameof(BusiestTierCases))]
    public void Vectors_BusiestTiers(int index, string name)
    {
        var c = Section("busiestTiers")[index]!;
        var tiers = ((JsonArray)c["tiers"]!).Select(t => ((JsonArray)t!).Select(x => ((string)x!["name"]!, (long)x["activity"]!, (long)x["backlog"]!)).ToList()).ToList();
        var busiest = QdEventStatsMath.BusiestTiered(tiers, x => x.Item1, x => x.Item2, x => x.Item3, (int)c["n"]!);
        var actual = new JsonArray([.. busiest.Select(b => (JsonNode)new JsonObject { ["name"] = b.Item1, ["activity"] = b.Item2, ["backlog"] = b.Item3 })]);
        SameJson(c["expected"], actual, name);
    }

    private static string? Text(JsonNode? v) => v == null ? null : v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v.ToJsonString();

    [Theory]
    [MemberData(nameof(WindowCases))]
    public void Vectors_Window(int index, string name)
    {
        var c = Section("windows")[index]!;
        var q = c["query"]!;
        var now = (long)c["now"]!;
        if (c["error"] is { } error)
        {
            var thrown = Assert.Throws<QdStatsInputException>(() => QdEventStatsMath.HistoryWindow(Text(q["from"]), Text(q["to"]), Text(q["step"]), now));
            Assert.Equal((string)error["field"]!, thrown.Field);
            return;
        }
        var (from, to, step) = QdEventStatsMath.HistoryWindow(Text(q["from"]), Text(q["to"]), Text(q["step"]), now);
        SameJson(c["expected"], new JsonObject { ["from"] = from, ["to"] = to, ["step"] = step }, name);
    }

    // ------------------------------------------------------------------ the counters

    private const long T0 = 1_700_000_000_000;

    [Fact]
    public void CountsPerTypeAndPerSubscriberKey_WithTheLastErrorCut()
    {
        var stats = new QdEventStats(T0);
        stats.Publish("a:one", T0);
        stats.Publish("a:one", T0 + 5);
        stats.TypeDelivered("a:one");
        var c = stats.Subscriber("grp", new QdSubscriberMeta("handler", "core", "a:*", "grp"));
        stats.DeliveredTo(c, T0 + 6);
        stats.FailedFor(c, T0 + 7, new string('x', 1000));
        stats.RetriedFor(c);
        stats.DeadFor(c);
        var type = stats.TypeCounter("a:one")!;
        Assert.Equal((2L, 1L, T0 + 5), (type.Published, type.Delivered, type.LastPublishedAt));
        Assert.Equal((1L, 1L, 1L, 1L, T0 + 6, T0 + 7), (c.Delivered, c.Failed, c.Retried, c.DeadLettered, c.LastDeliveredAt, c.LastFailedAt));
        Assert.Equal(300, c.LastError!.Length);
        Assert.Equal(300, QdEventStatsMath.MaxErrorChars);
        var totals = stats.Totals();
        Assert.Equal((2L, 1L, 1L), (totals.Published, totals.Delivered, totals.Failed));
    }

    [Fact]
    public void KeepsAtMost2000TypesAnd2000SubscriberKeys_TheLeastRecentlyUsedLeave()
    {
        var stats = new QdEventStats(T0);
        Assert.Equal((2000, 2000), (QdEventStatsMath.MaxCountedTypes, QdEventStatsMath.MaxCountedSubscribers));
        stats.Publish("keep:me", T0);
        for (var i = 0; i < 2100; i++)
        {
            stats.Publish($"t:{i}", T0 + i);
            stats.Publish("keep:me", T0 + i); // used all the time
        }
        Assert.True(stats.TypeCount <= 2000);
        Assert.NotNull(stats.TypeCounter("keep:me"));
        Assert.Null(stats.TypeCounter("t:0"));
        Assert.NotNull(stats.TypeCounter("t:2099"));
        for (var i = 0; i < 2100; i++) stats.Subscriber($"s{i}", new QdSubscriberMeta("handler", "core"));
        Assert.True(stats.SubscriberCount <= 2000);
        Assert.NotNull(stats.SubscriberCounter("s2099"));
        Assert.Null(stats.SubscriberCounter("s0"));
    }

    [Fact]
    public void RatesArePerSecondOverTheLastMinute_AndHistoryPointsHoldTheCountsOfTheirInterval()
    {
        var stats = new QdEventStats(T0);
        for (var i = 0; i < 8; i++)
        {
            for (var n = 0; n < 6; n++) stats.Publish("a:one", T0 + i * 10_000);
            stats.Sample(new QdStatsSampleInput(T0 + (i + 1) * 10_000, NoGauges));
        }
        // 8 intervals of 6: the rate looks at the last 6 only
        Assert.Equal(0.6, stats.Totals().RatePublished);
        Assert.Equal(0.6, stats.TypeRow(stats.TypeCounter("a:one")!).Rate);
        var t = T0 / 1000;
        var points = stats.History(QdStatsKind.Total, null, t, t + 100, 10)!;
        Assert.Equal(8, points.Count);
        Assert.Equal(new QdStatsPoint(t + 10, 6, 0, 0, 0, 0, 0), points[0]);
        // the type has its own series; a type nobody published has none
        Assert.Equal(8, stats.History(QdStatsKind.Type, "a:one", t, t + 100, 10)!.Count);
        Assert.Null(stats.History(QdStatsKind.Type, "never:seen", t, t + 100, 10));
    }

    [Fact]
    public void RecordsTheGaugesOfTheSamplerAndOnlyThe50BusiestTypesAndSubscribersOfAnInterval()
    {
        var stats = new QdEventStats(T0);
        for (var i = 0; i < 60; i++)
        {
            for (var n = 0; n <= i; n++) stats.Publish($"t:{i:00}", T0);
            var c = stats.Subscriber($"k{i:00}", new QdSubscriberMeta("handler", "core"));
            for (var n = 0; n <= i; n++) stats.DeliveredTo(c, T0);
        }
        stats.Sample(new QdStatsSampleInput(T0 + 10_000, new Dictionary<string, QdGroupGauges> { ["k59"] = new(4, 1, 2) }));
        var from = T0 / 1000;
        Assert.Equal(50, QdEventStatsMath.BusiestPerInterval);
        Assert.Single(stats.History(QdStatsKind.Type, "t:59", from, from + 20, 10)!);
        Assert.Single(stats.History(QdStatsKind.Type, "t:10", from, from + 20, 10)!);
        Assert.Null(stats.History(QdStatsKind.Type, "t:09", from, from + 20, 10)); // the 10 least busy have no series
        Assert.Equal(new QdStatsPoint(from + 10, 0, 60, 0, 4, 1, 2), stats.History(QdStatsKind.Subscriber, "k59", from, from + 20, 10)![0]);
        Assert.Null(stats.History(QdStatsKind.Subscriber, "k00", from, from + 20, 10));
        Assert.Equal(new QdStatsPoint(from + 10, 1830, 0, 0, 4, 1, 2), stats.History(QdStatsKind.Total, null, from, from + 20, 10)![0]);
        // but every type still has its counters
        Assert.Equal(1, stats.TypeCounter("t:00")!.Published);
    }

    [Fact]
    public async Task TheSamplerIsATimerOnTheBusClock_AndStopsWithTheBus()
    {
        var time = new FakeTimeProvider();
        await using var bus = new QdEventBus(null, time);
        await bus.StartAsync();
        // The sampler, and the sweep that releases scheduled events
        Assert.Equal(2, time.ActiveTimers);
        await bus.PublishAsync("a:one");
        time.Advance(TimeSpan.FromSeconds(35));
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var points = await UntilAsync(() => bus.Stats!.History(QdStatsKind.Total, null, now - 100, now, 10)!, p => p.Count == 3);
        Assert.Equal(3, points.Count);
        Assert.Equal(1, points[0].Published);
        await bus.StopAsync();
        Assert.Equal(0, time.ActiveTimers);
        time.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(50);
        Assert.Equal(3, bus.Stats!.History(QdStatsKind.Total, null, now - 100, now + 100, 10)!.Count);
    }

    private static async Task<T> UntilAsync<T>(Func<T> read, Func<T, bool> done, int ms = 5000)
    {
        var value = read();
        for (var i = 0; i < ms / 10 && !done(value); i++)
        {
            await Task.Delay(10);
            value = read();
        }
        return value;
    }

    // ------------------------------------------------------------------ the bus counts deliveries

    [Fact]
    public async Task Bus_HandlersGroupsRetriesAndDeadLettersOfAFailingGroup()
    {
        await using var bus = new QdEventBus(null, null, new QdEventBusOptions { Transport = new MemoryEventTransport(new MemoryEventTransportOptions { RetryDelay = _ => TimeSpan.FromMilliseconds(5) }) });
        var broadcast = 0;
        bus.Subscribe("a:*", (_, _) => { broadcast++; return Task.CompletedTask; }, new QdEventSubscribeOptions { Source = "plug" });
        bus.Subscribe("a:*", (_, _) => throw new InvalidOperationException(new string('y', 500)), new QdEventSubscribeOptions { Source = "plug2" });
        bus.Subscribe("a:*", (_, _) => throw new InvalidOperationException("always fails"), new QdEventSubscribeOptions { Group = "test.fails", MaxAttempts = 2, Source = "plug" });
        bus.Subscribe("a:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.fine", Source = "plug" });
        await bus.StartAsync();
        await bus.PublishAsync("a:one");
        await bus.PublishAsync("b:other");
        var s = bus.Stats!;
        await UntilAsync(() => s.SubscriberCounter("test.fails"), c => c is { DeadLettered: 1 });
        await bus.IdleAsync();
        await bus.StopAsync();
        var one = s.TypeCounter("a:one")!;
        Assert.Equal((1L, 2L), (one.Published, one.Delivered)); // plug broadcast + test.fine (the failing ones are not deliveries)
        Assert.Equal((1L, 0L), (s.SubscriberCounter("plug~a%3A%2A")!.Delivered, s.SubscriberCounter("plug~a%3A%2A")!.Failed));
        var thrower = s.SubscriberCounter("plug2~a%3A%2A")!;
        Assert.Equal((0L, 1L), (thrower.Delivered, thrower.Failed));
        Assert.Equal(300, thrower.LastError!.Length);
        var fails = s.SubscriberCounter("test.fails")!;
        Assert.Equal((0L, 2L, 1L, 1L, "always fails"), (fails.Delivered, fails.Failed, fails.Retried, fails.DeadLettered, fails.LastError));
        Assert.Equal((1L, 0L), (s.SubscriberCounter("test.fine")!.Delivered, s.SubscriberCounter("test.fine")!.Failed));
        var other = s.TypeCounter("b:other")!;
        Assert.Equal((1L, 0L), (other.Published, other.Delivered));
        Assert.Equal(1, broadcast);
    }

    [Fact]
    public async Task Bus_TurnedOff_NothingIsCounted()
    {
        await using var bus = new QdEventBus(null, null, new QdEventBusOptions { Stats = false });
        bus.Subscribe("a:*", (_, _) => Task.CompletedTask);
        await bus.PublishAsync("a:one");
        Assert.Null(bus.Stats);
        var time = new FakeTimeProvider();
        var off = new QdEventBus(null, time, new QdEventBusOptions { Stats = false });
        await off.StartAsync();
        // Only the sweep of scheduled events: no sampler
        Assert.Equal(1, time.ActiveTimers);
    }

    /// <summary>200,000 publishes, three rounds a side (20 s on CI): scale and timing by purpose, run by <c>--filter Category=Heavy</c>; the 5,000 publishes below are the same check on every pull request.</summary>
    [Fact]
    [Trait("Category", "Heavy")]
    public Task Counting_AddsLittleToAPublish_200000PublishesWithAHandler() => CountingAddsLittleToAPublish(200_000);

    [Fact]
    public Task Counting_AddsLittleToAPublish_5000PublishesWithAHandler() => CountingAddsLittleToAPublish(5_000);

    private static async Task CountingAddsLittleToAPublish(int publishes)
    {
        async Task<double> Run(bool stats)
        {
            var bus = new QdEventBus(null, null, new QdEventBusOptions { Stats = stats });
            bus.Subscribe("perf:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Source = "core" });
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            for (var i = 0; i < publishes; i++) await bus.PublishAsync("perf:tick");
            return System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        await Run(true); // warm up
        // The best of three, interleaved, so a busy machine (the whole suite runs in parallel) hits both sides alike
        double on = double.MaxValue, off = double.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            on = Math.Min(on, await Run(true));
            off = Math.Min(off, await Run(false));
        }
        // Integer increments and dictionary lookups: a generous bound so a busy machine does not flake
        Assert.True(on < off * 2 + 500, $"on {on:0} ms, off {off:0} ms");
    }

    [Fact]
    public void TheOption_AndTheEnvironmentVariable_TurnTheNumbersOff()
    {
        var previous = Environment.GetEnvironmentVariable("QD_EVENT_STATS");
        try
        {
            Environment.SetEnvironmentVariable("QD_EVENT_STATS", null);
            Assert.True(new QdServerOptions().EventStatsEnabled());
            Assert.False(new QdServerOptions { EventStats = false }.EventStatsEnabled());
            Environment.SetEnvironmentVariable("QD_EVENT_STATS", "0");
            Assert.False(new QdServerOptions().EventStatsEnabled());
            Assert.True(new QdServerOptions { EventStats = true }.EventStatsEnabled());
            Environment.SetEnvironmentVariable("QD_EVENT_STATS", "1");
            Assert.True(new QdServerOptions().EventStatsEnabled());
        }
        finally
        {
            Environment.SetEnvironmentVariable("QD_EVENT_STATS", previous);
        }
    }

    // ------------------------------------------------------------------ the routes

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Get(HttpClient client, string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static JsonElement Row(JsonElement body, string list, string name, string value) => body.GetProperty(list).EnumerateArray().Single(r => r.GetProperty(name).GetString() == value);

    [Fact]
    public async Task AnswersTheNumbersPerTypeAndPerSubscriber_AfterAFewPublishes()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var bus = h.Service<QdEventBus>();
        bus.ForSource("shop")!.Subscribe("order:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Title = "Counts orders" });
        // The server publishes a few events of its own while it starts: the totals are counted from here
        var (_, before) = await Get(h.Client, $"{E}/stats");
        for (var i = 0; i < 3; i++) await bus.PublishAsync("order:created", new { n = i });
        await bus.PublishAsync("order:paid", new { });
        await bus.SampleAsync();
        var (status, body) = await Get(h.Client, $"{E}/stats");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.Equal((bus.InstanceId, 1), (body.GetProperty("instanceId").GetString(), body.GetProperty("instances").GetInt32()));
        Assert.True(DateTimeOffset.TryParse(body.GetProperty("since").GetString(), out _));
        var totals = body.GetProperty("totals");
        var was = before.GetProperty("totals");
        Assert.Equal(was.GetProperty("published").GetInt64() + 4, totals.GetProperty("published").GetInt64());
        Assert.Equal(was.GetProperty("delivered").GetInt64() + 4, totals.GetProperty("delivered").GetInt64());
        Assert.Equal((0, 0, 0, 0, 0, 0), (totals.GetProperty("failed").GetInt32(), totals.GetProperty("pending").GetInt32(), totals.GetProperty("inFlight").GetInt32(), totals.GetProperty("dead").GetInt32(), totals.GetProperty("socketsSent").GetInt32(), totals.GetProperty("connections").GetInt32()));
        Assert.True(totals.GetProperty("rates").GetProperty("published").GetDouble() >= 0.4);
        var created = Row(body, "types", "type", "order:created");
        Assert.Equal((3, 3), (created.GetProperty("published").GetInt32(), created.GetProperty("delivered").GetInt32()));
        Assert.True(created.TryGetProperty("lastPublishedAt", out _));
        Assert.Equal(["order:created", "order:paid"], body.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("type").GetString()!).Where(t => t.StartsWith("order:")));
        var shop = Row(body, "subscribers", "key", "shop~order%3A%2A");
        Assert.Equal(("handler", "shop", "Counts orders", 4, 0), (shop.GetProperty("kind").GetString(), shop.GetProperty("source").GetString(), shop.GetProperty("title").GetString(), shop.GetProperty("delivered").GetInt32(), shop.GetProperty("failed").GetInt32()));
        var (_, limited) = await Get(h.Client, $"{E}/stats?types=1&subscribers=1");
        Assert.Equal((1, 1), (limited.GetProperty("types").GetArrayLength(), limited.GetProperty("subscribers").GetArrayLength()));
        var bad = await Get(h.Client, $"{E}/stats?types=0");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal("invalid_request", bad.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(h.Client, $"{E}/stats?subscribers=101")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(h.Client, $"{E}/stats?types=abc")).Status);
    }

    [Fact]
    public async Task AnswersTheHistoryOfTheTotalsOfOneTypeAndOfOneSubscriber_NoHistoryWhenNeverAmongTheBusiest()
    {
        var time = new FakeTimeProvider();
        await using var h = await ConfigTestHost.StartAsync(qd => qd.Services.AddSingleton<TimeProvider>(time));
        var bus = h.Service<QdEventBus>();
        bus.ForSource("shop")!.Subscribe("order:*", (_, _) => Task.CompletedTask);
        await bus.PublishAsync("order:created", new { });
        time.Advance(TimeSpan.FromSeconds(10));
        await bus.SampleAsync();
        await bus.PublishAsync("order:created", new { });
        await bus.PublishAsync("order:created", new { });
        time.Advance(TimeSpan.FromSeconds(10));
        await bus.SampleAsync();
        var (_, total) = await Get(h.Client, $"{E}/stats/history");
        Assert.True(total.GetProperty("enabled").GetBoolean());
        Assert.Equal(10, total.GetProperty("step").GetInt32());
        Assert.Equal(["t", "published", "delivered", "failed", "pending", "inFlight", "dead"], total.GetProperty("points")[0].EnumerateObject().Select(p => p.Name));
        var (_, type) = await Get(h.Client, $"{E}/stats/history?type=order:created");
        Assert.Equal([1, 2], type.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("published").GetInt32()));
        var (_, sub) = await Get(h.Client, $"{E}/stats/history?subscriber=shop~order%253A%252A");
        Assert.Equal([1, 2], sub.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("delivered").GetInt32()));
        var missing = await Get(h.Client, $"{E}/stats/history?type=never:published");
        Assert.Equal((HttpStatusCode.NotFound, "no_history"), (missing.Status, missing.Body.GetProperty("code").GetString()));
        var field = await Get(h.Client, $"{E}/stats/history?from=abc");
        Assert.Equal((HttpStatusCode.BadRequest, "from", "invalid_request"), (field.Status, field.Body.GetProperty("field").GetString(), field.Body.GetProperty("code").GetString()));
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(h.Client, $"{E}/stats/history?from={now}&to={now - 5}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(h.Client, $"{E}/stats/history?type=a:b&subscriber=x")).Status);
        // an older window answers 5-minute buckets
        Assert.Equal(300, (await Get(h.Client, $"{E}/stats/history?from={now - 7200}")).Body.GetProperty("step").GetInt32());
    }

    [Fact]
    public async Task TheNumbersOfOneTypeAndOneSubscriber_AlsoWhenNotAmongTheBusiest()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var bus = h.Service<QdEventBus>();
        var shop = bus.ForSource("shop")!;
        shop.Subscribe("order:*", (_, _) => Task.CompletedTask);
        await bus.PublishAsync("order:created", new { });
        var (_, type) = await Get(h.Client, $"{E}/types/order:created/stats");
        Assert.Equal(("order:created", 1, 1, 10, 0), (type.GetProperty("type").GetString(), type.GetProperty("published").GetInt32(), type.GetProperty("delivered").GetInt32(), type.GetProperty("step").GetInt32(), type.GetProperty("points").GetArrayLength()));
        Assert.True(type.TryGetProperty("lastPublishedAt", out _));
        await bus.SampleAsync();
        Assert.Equal(1, (await Get(h.Client, $"{E}/types/order:created/stats")).Body.GetProperty("points").GetArrayLength());
        // a declared type that was never published answers zeros; an unknown one is 404
        var (_, declared) = await Get(h.Client, $"{E}/types/events:types-changed/stats");
        Assert.Equal((0, 0, 0d, 0), (declared.GetProperty("published").GetInt32(), declared.GetProperty("delivered").GetInt32(), declared.GetProperty("rate").GetDouble(), declared.GetProperty("points").GetArrayLength()));
        Assert.False(declared.TryGetProperty("lastPublishedAt", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await Get(h.Client, $"{E}/types/nobody:knows/stats")).Status);

        const string key = "shop~order%3A%2A";
        var (_, sub) = await Get(h.Client, $"{E}/subscribers/{key}/stats");
        Assert.Equal((key, "handler", "shop", 1, 10), (sub.GetProperty("key").GetString(), sub.GetProperty("kind").GetString(), sub.GetProperty("source").GetString(), sub.GetProperty("delivered").GetInt32(), sub.GetProperty("step").GetInt32()));
        // a client that encoded the key once more finds it too
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, $"{E}/subscribers/{Uri.EscapeDataString(key)}/stats")).Status);
        // a subscriber nothing was delivered to answers zeros; an unknown key is 404
        shop.Subscribe("quiet:*", (_, _) => Task.CompletedTask);
        var (_, quiet) = await Get(h.Client, $"{E}/subscribers/shop~quiet%3A%2A/stats");
        Assert.Equal((0, 0, 0d), (quiet.GetProperty("delivered").GetInt32(), quiet.GetProperty("failed").GetInt32(), quiet.GetProperty("rate").GetDouble()));
        var unknown = await Get(h.Client, $"{E}/subscribers/nothing~here/stats");
        Assert.Equal((HttpStatusCode.NotFound, "unknown_subscriber"), (unknown.Status, unknown.Body.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task ShowsTheRetriesAndDeadLettersOfAGroupFromTheTransport()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var bus = h.Service<QdEventBus>();
        var shop = bus.ForSource("shop")!;
        shop.Subscribe("a:*", (_, _) => throw new InvalidOperationException("nope"), new QdEventSubscribeOptions { Group = "test.fails", MaxAttempts = 1 });
        shop.Subscribe("a:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.fine" });
        await bus.PublishAsync("a:one", new { });
        await UntilAsync(() => bus.Stats!.SubscriberCounter("test.fails"), c => c is { DeadLettered: 1 });
        await bus.IdleAsync();
        await bus.SampleAsync();
        var (_, body) = await Get(h.Client, $"{E}/stats?subscribers=100");
        var totals = body.GetProperty("totals");
        Assert.Equal((1, 1), (totals.GetProperty("failed").GetInt32(), totals.GetProperty("dead").GetInt32()));
        // the ones with failures or dead letters come first
        var first = body.GetProperty("subscribers")[0];
        Assert.Equal(("test.fails", 1, 1, 1, "nope"), (first.GetProperty("key").GetString(), first.GetProperty("failed").GetInt32(), first.GetProperty("deadLettered").GetInt32(), first.GetProperty("dead").GetInt32(), first.GetProperty("lastError").GetString()));
        var fine = Row(body, "subscribers", "key", "test.fine");
        Assert.Equal((1, 0), (fine.GetProperty("delivered").GetInt32(), fine.GetProperty("dead").GetInt32()));
        var (_, history) = await Get(h.Client, $"{E}/stats/history?subscriber=test.fails");
        var point = history.GetProperty("points")[0];
        Assert.Equal((1, 1), (point.GetProperty("failed").GetInt32(), point.GetProperty("dead").GetInt32()));
    }

    [Fact]
    public async Task FlowsAndJobsReportStartedResumedAndFailedThroughTheService_EachIsListedUnderItsOwnKey()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var registry = h.Service<QdEventSubscribersRegistry>();
        var flows = registry.ForSource("flows");
        flows.Register("flows.triggers", _ => Task.FromResult<IReadOnlyList<QdEventSubscriberDraft>>([new("flow", "user:created", "f1", "welcome", "/flows/f1")]));
        flows.Count("f1", QdEventSubscriberOutcome.Started);
        flows.Count("f1", QdEventSubscriberOutcome.Started);
        flows.Count("f1", QdEventSubscriberOutcome.Resumed);
        flows.Count("f1", QdEventSubscriberOutcome.Failed);
        flows.Count("gone", QdEventSubscriberOutcome.Started); // a flow that is not listed (deleted): not shown
        var jobs = registry.ForSource("jobs");
        jobs.Register("jobs.events", _ => Task.FromResult<IReadOnlyList<QdEventSubscriberDraft>>([new("job", "job:failed", "def:on-fail", "Tell on failure")]));
        jobs.Count("def:on-fail", QdEventSubscriberOutcome.Started);
        var (_, body) = await Get(h.Client, $"{E}/stats?subscribers=100");
        var flow = Row(body, "subscribers", "key", "flow~f1");
        Assert.Equal(("flow", "f1", "welcome", 3, 1, "flows"), (flow.GetProperty("kind").GetString(), flow.GetProperty("id").GetString(), flow.GetProperty("title").GetString(), flow.GetProperty("delivered").GetInt32(), flow.GetProperty("failed").GetInt32(), flow.GetProperty("source").GetString()));
        var job = Row(body, "subscribers", "key", "job~def%3Aon-fail");
        Assert.Equal(("job", "Tell on failure", 1), (job.GetProperty("kind").GetString(), job.GetProperty("title").GetString(), job.GetProperty("delivered").GetInt32()));
        Assert.DoesNotContain(body.GetProperty("subscribers").EnumerateArray(), r => r.GetProperty("key").GetString() == "flow~gone");
        // a plugin that is neither flows nor jobs and names no kind is not counted; one that names the kind is
        registry.ForSource("other").Count("x", QdEventSubscriberOutcome.Started);
        Assert.Null(h.Service<QdEventBus>().Stats!.SubscriberCounter("flow~x"));
        registry.ForSource("other").Count("y", QdEventSubscriberOutcome.Started, "flow");
        Assert.Equal(1, h.Service<QdEventBus>().Stats!.SubscriberCounter("flow~y")!.Delivered);
    }

    [Fact]
    public async Task ADeliveredAndAFailedStart_AreReportedByTheFlowTriggers()
    {
        var counted = new List<(string Id, QdEventSubscriberOutcome Outcome)>();
        await using var e = new TriggersEnv(new TriggersEnvOptions { Count = (id, outcome) => { lock (counted) counted.Add((id, outcome)); } });
        var flow = await e.EventFlow("shop:order");
        await e.Triggers.StartAsync();
        await e.Emit("shop:order", TriggersEnv.D(("n", 1)));
        await e.Settle();
        Assert.Equal([(flow.Id, QdEventSubscriberOutcome.Started)], counted);
        e.Store.OnInsertRuns = _ => throw new InvalidOperationException("database away");
        await e.Emit("shop:order", TriggersEnv.D(("n", 2)));
        await e.Settle();
        Assert.Contains((flow.Id, QdEventSubscriberOutcome.Failed), counted);
    }

    [Fact]
    public async Task DoesNotShowAFlowToACallerWhoMayNotReadFlows()
    {
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        var full = await h.UserWithPermissionsAsync(root, "full", "events:read", "events:admin", "flows:read");
        var flows = h.Service<QdEventSubscribersRegistry>().ForSource("flows");
        flows.Register("flows.triggers", _ => Task.FromResult<IReadOnlyList<QdEventSubscriberDraft>>([new("flow", "user:created", "secret-id", "secret flow", null, ReadPermission: "flows:read")]));
        flows.Count("secret-id", QdEventSubscriberOutcome.Started);
        async Task<List<string>> Keys(string token) => [.. (await Get(h.Client, $"{E}/stats?subscribers=100", token)).Body.GetProperty("subscribers").EnumerateArray().Select(s => s.GetProperty("key").GetString()!)];
        Assert.DoesNotContain("flow~secret-id", await Keys(admin));
        Assert.DoesNotContain("secret", (await Get(h.Client, $"{E}/stats?subscribers=100", admin)).Body.GetRawText());
        Assert.Contains("flow~secret-id", await Keys(full));
        Assert.Equal(HttpStatusCode.NotFound, (await Get(h.Client, $"{E}/subscribers/flow~secret-id/stats", admin)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, $"{E}/subscribers/flow~secret-id/stats", full)).Status);
    }

    [Fact]
    public async Task TheRoutesAreKnownToThePolicy_AndNeedEventsAdminThroughTheUsersMiddleware()
    {
        string[] paths = ["/stats", "/stats/history", "/types/a:b/stats", "/subscribers/x~y/stats", "/history?subscriber=x"];
        foreach (var path in paths.Where(p => !p.StartsWith("/history")))
        {
            Assert.Equal(QdRoutePolicy.EventsAdmin, QdRoutePolicy.Resolve("GET", E + path).Permission);
            Assert.True(QdRoutePolicy.IsQdPath(E + path));
        }
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "reader", "events:read");
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        foreach (var path in paths)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(h.Client, E + path)).Status);
            var denied = await Get(h.Client, E + path, reader);
            Assert.True(denied.Status == HttpStatusCode.Forbidden, $"{path}: {denied.Status}");
            Assert.Contains("events:admin", denied.Body.GetRawText());
        }
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, E + "/stats", admin)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, E + "/stats/history", admin)).Status);
        // the plain history stays events:read
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, E + "/history", reader)).Status);
    }

    [Fact]
    public async Task AnswersEnabledFalse_WhenTheNumbersAreOff()
    {
        await using var h = await ConfigTestHost.StartAsync(qd => qd.ServerOptions.EventStats = false);
        await h.Service<QdEventBus>().PublishAsync("a:one", new { });
        Assert.Null(h.Service<QdEventBus>().Stats);
        foreach (var path in new[] { "/stats", "/stats/history", "/types/a:one/stats", "/subscribers/core~x/stats" })
        {
            var (status, body) = await Get(h.Client, E + path);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("""{"enabled":false}""", body.GetRawText());
        }
    }

    [Fact]
    public async Task HistoryOfASubscriber_SaysThatTheTransportDoesNotRecordDeliveries()
    {
        await using var h = await ConfigTestHost.StartAsync();
        h.Service<QdEventBus>().ForSource("shop")!.Subscribe("a:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.fine" });
        var (status, body) = await Get(h.Client, $"{E}/history?subscriber=test.fine");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"items":[],"total":0,"recorded":false}""", body.GetRawText());
        var unknown = await Get(h.Client, $"{E}/history?subscriber=nothing");
        Assert.Equal((HttpStatusCode.NotFound, "unknown_subscriber"), (unknown.Status, unknown.Body.GetProperty("code").GetString()));
    }

    // ------------------------------------------------------------------ the command

    private static async Task<JsonElement> Command(HttpClient client, string? token, Dictionary<string, object>? args = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute")
        {
            Content = JsonContent.Create(new { command = "events", chainCommands = new[] { "stats" }, rawCommand = "events stats", value = "", positionals = Array.Empty<string>(), args = args ?? [] }),
        };
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task TheCommandEventsStats_PrintsTheSameNumbers_Json_AndNeedsEventsAdmin()
    {
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "reader", "events:read", "commands:execute");
        var bus = h.Service<QdEventBus>();
        bus.ForSource("shop")!.Subscribe("order:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Title = "Counts orders" });
        await bus.PublishAsync("order:created", new { });
        var table = await Command(h.Client, root);
        Assert.Equal(0, table.GetProperty("exitCode").GetInt32());
        var text = table.GetRawText();
        Assert.Contains("order:created", text);
        Assert.Contains("Counts orders", text);
        Assert.Contains("Published", text);
        var json = (await Command(h.Client, root, new() { ["json"] = true })).GetProperty("outputs")[0].GetProperty("value");
        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.True(json.GetProperty("totals").GetProperty("published").GetInt32() >= 1);
        var type = (await Command(h.Client, root, new() { ["type"] = "order:created", ["json"] = true })).GetProperty("outputs")[0].GetProperty("value");
        Assert.Equal(("order:created", 1), (type.GetProperty("type").GetString(), type.GetProperty("published").GetInt32()));
        var sub = (await Command(h.Client, root, new() { ["subscriber"] = "shop~order%3A%2A", ["json"] = true })).GetProperty("outputs")[0].GetProperty("value");
        Assert.Equal(("shop~order%3A%2A", 1), (sub.GetProperty("key").GetString(), sub.GetProperty("delivered").GetInt32()));
        Assert.Contains("no event type", (await Command(h.Client, root, new() { ["type"] = "nobody:knows" })).GetRawText());
        var forbidden = await Command(h.Client, reader);
        Assert.False(forbidden.TryGetProperty("exitCode", out var code) && code.GetInt32() == 0, forbidden.GetRawText());
        Assert.Contains("events:admin", forbidden.GetRawText());
    }

    // ------------------------------------------------------------------ one entry per key

    [Fact]
    public async Task TheSubscribersList_HasOneEntryPerKey_WithTheirCount()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var bus = h.Service<QdEventBus>();
        bus.ForSource("cache")!.Subscribe("user:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Title = "Forgets cached sign-ins", System = true });
        bus.ForSource("cache")!.Subscribe("user:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Title = "Drops the cached list", System = true });
        bus.ForSource("other")!.Subscribe("user:*", (_, _) => Task.CompletedTask);
        var (_, body) = await Get(h.Client, $"{E}/subscribers?q=user:*&size=100");
        var cache = body.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("key").GetString() == "cache~user%3A%2A").ToList();
        var one = Assert.Single(cache);
        Assert.Equal((2, "Forgets cached sign-ins"), (one.GetProperty("count").GetInt32(), one.GetProperty("title").GetString()));
        Assert.False(body.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "other~user%3A%2A").TryGetProperty("count", out _));
    }

    // ------------------------------------------------------------------ internal traffic (contract 27)

    [Fact]
    public void TheBusiest50History_PrefersDeclaredPublicTypes_ThenDeclaredInternal_ThenUndeclared()
    {
        var stats = new QdEventStats(T0) { Declared = _ => true, Internal = type => type.StartsWith("int:", StringComparison.Ordinal) };
        for (var i = 0; i < 30; i++) for (var n = 0; n < 100; n++) stats.Publish($"int:{i}", T0);
        for (var i = 0; i < 45; i++) stats.Publish($"pub:{i}", T0);
        stats.Sample(new QdStatsSampleInput(T0 + 10_000, NoGauges));
        var t = T0 / 1000;
        bool Has(string type) => stats.History(QdStatsKind.Type, type, t, t + 100, 10) != null;
        Assert.All(Enumerable.Range(0, 45), i => Assert.True(Has($"pub:{i}")));
        Assert.Equal(QdEventStatsMath.BusiestPerInterval - 45, Enumerable.Range(0, 30).Count(i => Has($"int:{i}")));
    }

    [Fact]
    public async Task ALocalEvent_IsNotPublishedTraffic_NoCounterNoTotal()
    {
        await using var bus = new QdEventBus();
        var seen = 0;
        bus.Subscribe("log:*", (_, _) => { seen++; return Task.CompletedTask; });
        await bus.PublishAsync("log:entry", new { level = "INFO" }, null, new QdEventPublishOptions(Local: true));
        await bus.PublishAsync("real:event");
        Assert.Equal(1, seen);
        Assert.Null(bus.Stats!.TypeCounter("log:entry"));
        Assert.Equal((1L, 0L), (bus.Stats.Totals().Published, bus.Stats.Totals().Delivered));
        Assert.Equal(1, bus.Stats.TypeCounter("real:event")!.Published);
    }

    [Fact]
    public async Task TheRows_CarryInternalForADeclaredInternalType_AndInternalZeroLeavesThemOut_ButNotOutOfTheTotals()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var bus = h.Service<QdEventBus>();
        for (var i = 0; i < 5; i++) await bus.PublishAsync("server:heartbeat", new { n = i });
        await bus.PublishAsync("order:created", new { });
        static JsonElement? Row(JsonElement body, string type) => body.GetProperty("types").EnumerateArray().Cast<JsonElement?>().FirstOrDefault(r => r!.Value.GetProperty("type").GetString() == type);
        var (_, all) = await Get(h.Client, $"{E}/stats?types=100");
        Assert.True(Row(all, "server:heartbeat")!.Value.GetProperty("internal").GetBoolean());
        Assert.NotNull(Row(all, "order:created"));
        Assert.False(Row(all, "order:created")!.Value.TryGetProperty("internal", out _));
        foreach (var q in new[] { "internal=0", "internal=false" })
        {
            var (_, body) = await Get(h.Client, $"{E}/stats?types=100&{q}");
            Assert.Null(Row(body, "server:heartbeat"));
            Assert.NotNull(Row(body, "order:created"));
            Assert.Equal(all.GetProperty("totals").GetProperty("published").GetInt64(), body.GetProperty("totals").GetProperty("published").GetInt64());
        }
        foreach (var q in new[] { "internal=1", "internal=true" })
            Assert.NotNull(Row((await Get(h.Client, $"{E}/stats?types=100&{q}")).Item2, "server:heartbeat"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(h.Client, $"{E}/stats?internal=maybe")).Status);
        var (_, one) = await Get(h.Client, $"{E}/types/server:heartbeat/stats");
        Assert.True(one.GetProperty("internal").GetBoolean());
    }
}

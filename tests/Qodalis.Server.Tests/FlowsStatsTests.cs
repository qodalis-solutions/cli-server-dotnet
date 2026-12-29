using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>GET /flows/stats</c> (contract 25.1) at the service: the shared vectors (2026-12-26-flows-stats-vectors.json) on the memory store and on EF Core on SQLite, each
/// case compared whole; the range and permission rules; the 5,000 sample cap.
/// </summary>
public sealed class FlowsStatsTests : IAsyncLifetime
{
    private const string File = "2026-12-26-flows-stats-vectors.json";

    private static readonly QdPrincipal Reader = new("u1", "alice", ["flows:read"]);
    private static readonly QdPrincipal Nobody = new("u2", "bob", []);

    private readonly List<ServiceProvider> _providers = [];
    private readonly List<string> _files = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in _files) System.IO.File.Delete(f);
    }

    private static JsonObject Vectors => FlowVectors.Load(File);

    public static IEnumerable<object[]> Cases()
    {
        var count = ((JsonArray)Vectors["cases"]!).Count;
        foreach (var store in new[] { "memory", "sqlite" })
            for (var i = 0; i < count; i++) yield return [store, i];
    }

    private IFlowsStore Make(string kind)
    {
        if (kind == "memory") return new InMemoryFlowsStore();
        var file = Path.Combine(Path.GetTempPath(), $"qd-flows-stats-{Guid.NewGuid():N}.db");
        _files.Add(file);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={file}")));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    private static FlowsService ServiceOver(IFlowsStore store, string now) => new(new FlowsServiceOptions
    {
        Store = store, Registry = new FlowStepRegistry(), EventBus = new RecordingBus(), HasPermission = _ => true, TimeProvider = new FakeTimeProvider(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)),
    });

    private static string? S(JsonNode? n) => n?.GetValue<string>();

    private static async Task SeedAsync(IFlowsStore store, IEnumerable<JsonNode?> runs, JsonArray? flowsOf = null)
    {
        await store.ReadyAsync();
        foreach (var f in flowsOf ?? (JsonArray)Vectors["flows"]!)
            await store.InsertFlowAsync(new FlowRecord
            {
                Id = S(f!["id"])!, Name = S(f["name"])!, Title = S(f["name"])!, Enabled = f["enabled"]!.GetValue<bool>(), HasDraftChanges = true, CreatedAt = "2026-12-01T00:00:00.000Z", CreatedBy = "root", UpdatedAt = "2026-12-01T00:00:00.000Z", UpdatedBy = "root",
                Draft = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() }), ["edges"] = new JsonArray() },
            });
        var records = runs.Select(r => new FlowRunRecord
        {
            Id = S(r!["id"])!, FlowId = S(r["flowId"])!, FlowName = S(r["flowName"])!, FlowVersion = 1, Status = S(r["status"])!, CorrelationId = $"c-{S(r["id"])}", CreatedAt = S(r["createdAt"])!,
            StartedAt = S(r["startedAt"]), CompletedAt = S(r["completedAt"]), WaitSince = S(r["waitSince"]), Debug = r["debug"]?.GetValue<bool>() == true,
            Error = r["error"] is JsonObject e ? (JsonObject)e.DeepClone() : null,
        }).ToList();
        for (var i = 0; i < records.Count; i += 100) await store.InsertRunsAsync(records.Skip(i).Take(100).ToList());
    }

    private static JsonNode Answer(FlowStatsAnswer answer) => JsonSerializer.SerializeToNode(answer, FlowsJsonAttribute.Options)!;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheSharedVectors_WholeAnswer(string kind, int index)
    {
        var c = (JsonObject)((JsonArray)Vectors["cases"]!)[index]!;
        var store = Make(kind);
        var noRuns = c["noRuns"]?.GetValue<bool>() == true;
        await SeedAsync(store, noRuns ? [] : (JsonArray)Vectors["runs"]!);
        var answer = Answer(await ServiceOver(store, S(Vectors["now"])!).StatsAsync(Reader, [S(c["range"])!]));
        Assert.True(FlowVectors.Same(c["expected"], answer), $"{kind} {S(c["range"])}{(noRuns ? " noRuns" : "")}:\nexpected {c["expected"]!.ToJsonString()}\nactual   {answer.ToJsonString()}");
    }

    public static IEnumerable<object[]> Rules()
    {
        var count = ((JsonArray)Vectors["rules"]!).Count;
        foreach (var store in new[] { "memory", "sqlite" })
            for (var i = 0; i < count; i++) yield return [store, i];
    }

    /// <summary>The rules of the review of 2026-12-26 (the key <c>rules</c>): the average on .5, a negative duration, now off a bucket boundary, debug runs, equal failure times, equal names and counts, waiting without waitSince.</summary>
    [Theory]
    [MemberData(nameof(Rules))]
    public async Task TheRuleScenarios_WholeAnswers(string kind, int index)
    {
        var sc = (JsonObject)((JsonArray)Vectors["rules"]!)[index]!;
        var store = Make(kind);
        await SeedAsync(store, (JsonArray)sc["runs"]!, (JsonArray)sc["flows"]!);
        var service = ServiceOver(store, S(sc["now"])!);
        foreach (var c in (JsonArray)sc["cases"]!)
        {
            var answer = Answer(await service.StatsAsync(Reader, [S(c!["range"])!]));
            Assert.True(FlowVectors.Same(c["expected"], answer), $"{kind} {S(sc["name"])} {S(c["range"])}:\nexpected {c["expected"]!.ToJsonString()}\nactual   {answer.ToJsonString()}");
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task NoRange_IsTheLastDay(string kind)
    {
        var store = Make(kind);
        await SeedAsync(store, (JsonArray)Vectors["runs"]!);
        var service = ServiceOver(store, S(Vectors["now"])!);
        var none = Answer(await service.StatsAsync(Reader, null));
        Assert.True(JsonNode.DeepEquals(none, Answer(await service.StatsAsync(Reader, ["24h"]))));
        Assert.True(JsonNode.DeepEquals(none, Answer(await service.StatsAsync(Reader, [""]))));
    }

    [Fact]
    public async Task NoFlowsRead_IsForbiddenBeforeTheRangeIsLookedAt_AndABadOrRepeatedRangeIs400InvalidField()
    {
        var service = ServiceOver(new InMemoryFlowsStore(), S(Vectors["now"])!);
        var denied = await Assert.ThrowsAsync<FlowsException>(() => service.StatsAsync(Nobody, ["nonsense"]));
        Assert.Equal(403, denied.Status);
        foreach (var range in new[] { new[] { "2h" }, ["30d"], ["abc"], ["1H"], ["1h", "24h"], ["24h", "24h"] })
        {
            var ex = await Assert.ThrowsAsync<FlowsException>(() => service.StatsAsync(Reader, range));
            Assert.Equal(400, ex.Status);
            Assert.Equal("invalid_field", ex.Code);
            Assert.Equal("range", ex.Field);
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task RunsOfAValueThatNamesNoFlow_AreTheRunsOfThatFlowId_ADeletedFlowsRuns_OrAnEmptyPage(string kind)
    {
        var store = Make(kind);
        var runs = (JsonArray)Vectors["runs"]!;
        await SeedAsync(store, runs);
        var flows = ((JsonArray)Vectors["flows"]!).Select(f => S(f!["id"])).ToHashSet();
        var gone = runs.First(r => !flows.Contains(S(r!["flowId"])))!;
        var service = ServiceOver(store, S(Vectors["now"])!);
        var page = await service.RunsAsync(Reader, new FlowQuery { Flow = S(gone["flowId"]) });
        Assert.Equal(runs.Count(r => S(r!["flowId"]) == S(gone["flowId"])), page.Total);
        Assert.Equal(0, (await service.RunsAsync(Reader, new FlowQuery { Flow = "no-such-flow" })).Total);
    }

    [Fact]
    public async Task TheDurationSample_HoldsTheMostRecentlyCompleted5000FinishedRuns()
    {
        var store = Make("sqlite");
        await store.ReadyAsync();
        await store.InsertFlowAsync(new FlowRecord
        {
            Id = "f01", Name = "alpha", Title = "alpha", HasDraftChanges = true, CreatedAt = "2026-12-01T00:00:00.000Z", UpdatedAt = "2026-12-01T00:00:00.000Z",
            Draft = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() },
        });
        var baseTime = DateTimeOffset.Parse("2026-12-26T09:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
        string Iso(DateTimeOffset t) => FlowTime.Iso(t);
        // 5,100 finished runs a second apart; run i lasts i ms, so the 100 oldest (lasting 0..99 ms) fall out of the sample
        var runs = Enumerable.Range(0, 5100).Select(i =>
        {
            var created = baseTime.AddSeconds(i);
            return new FlowRunRecord { Id = $"c{i:D5}", FlowId = "f01", FlowName = "alpha", Status = "completed", CorrelationId = $"c{i}", CreatedAt = Iso(created), StartedAt = Iso(created), CompletedAt = Iso(created.AddMilliseconds(i)) };
        }).ToList();
        for (var i = 0; i < runs.Count; i += 100) await store.InsertRunsAsync(runs.Skip(i).Take(100).ToList());
        var answer = await ServiceOver(store, "2026-12-26T10:50:00.000Z").StatsAsync(Reader, ["24h"]);
        Assert.Equal(5100, answer.Runs.Total);
        Assert.Equal(5000, answer.DurationMs.Sample);
        Assert.Equal(5099, answer.DurationMs.Max);
        var avg = (long)Math.Floor((100 + 5099) / 2.0 + 0.5);
        Assert.Equal(avg, answer.DurationMs.Avg);
        Assert.Equal(5100, answer.TopFlows[0].Runs);
        Assert.Equal(avg, answer.TopFlows[0].AvgMs);
    }
}

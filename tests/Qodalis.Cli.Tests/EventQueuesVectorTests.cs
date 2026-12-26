using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

/// <summary>The shared vectors of groups as queues (contract 28 and 30): <c>2026-12-26-event-queues-vectors.json</c>, every case compared as a whole JSON value.</summary>
public sealed class EventQueuesVectorTests
{
    private static readonly Lazy<JsonObject> File = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-event-queues-vectors.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    });

    private static JsonNode Section(string name) => File.Value[name]!;

    [Fact]
    public void TokenBucket_EveryTimeline()
    {
        foreach (var node in (JsonArray)Section("tokenBucket"))
        {
            var c = (JsonObject)node!;
            var bucket = new CliEventTokenBucket((double)c["ratePerSecond"]!, 0);
            foreach (var stepNode in (JsonArray)c["steps"]!)
            {
                var step = (JsonObject)stepNode!;
                var at = (double)step["at"]!;
                if (step["msUntilToken"] != null)
                {
                    // asked before the take, as the vector's order says: the answer after the take of this step
                    var taken = bucket.Take((int)step["take"]!, at);
                    Assert.True((int)step["expect"]! == taken, $"{c["name"]} at {at}: took {taken}");
                    Assert.Equal((double)step["msUntilToken"]!, bucket.MsUntilToken(at));
                }
                else Assert.True((int)step["expect"]! == bucket.Take((int)step["take"]!, at), $"{c["name"]} at {at}");
            }
        }
    }

    [Fact]
    public void SystemGroups_TheOfficialList()
    {
        foreach (var node in (JsonArray)Section("systemGroups"))
        {
            var c = (JsonObject)node!;
            var d = CliEventGroupDeclarations.OfficialFor((string)c["group"]!)!;
            var actual = new JsonObject { ["group"] = (string)c["group"]!, ["title"] = d.Title, ["system"] = d.System, ["purge"] = d.Purge, ["pauseEffect"] = d.PauseEffect };
            Assert.True(FlowVectors.Same(c, actual), (string)c["group"]!);
        }
        Assert.Equal(((JsonArray)Section("systemGroups")).Count, CliEventGroupDeclarations.Official.Count);
    }

    [Fact]
    public void ScheduledValidation_EveryCase()
    {
        var section = (JsonObject)Section("scheduledValidation");
        var now = DateTimeOffset.Parse((string)section["now"]!, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var node in (JsonArray)section["cases"]!)
        {
            var c = (JsonObject)node!;
            var input = (JsonObject)c["input"]!;
            var result = CliScheduledEvents.ResolveDelay(input["notBefore"]?.DeepClone(), input["delaySeconds"]?.DeepClone(), now);
            var actual = new JsonObject { ["ok"] = result.Ok };
            if (result.NotBefore is { } due) actual["notBefore"] = CliScheduledEvents.Iso(due);
            if (result.Code != null) actual["code"] = result.Code;
            Assert.True(FlowVectors.Same(c["expected"], actual), $"{c["name"]}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void ScheduledRelease_EveryCase()
    {
        foreach (var node in (JsonArray)Section("scheduledRelease")["cases"]!)
        {
            var c = (JsonObject)node!;
            var r = (JsonObject)c["row"]!;
            var row = new CliScheduledEvent
            {
                Id = (string)r["id"]!, Type = (string)r["type"]!, Data = (JsonObject)r["data"]!.DeepClone(), Audience = (JsonObject)r["audience"]!.DeepClone(), Source = (string)r["source"]!,
                CorrelationId = (string?)r["correlationId"], CausationId = (string?)r["causationId"], Hops = (int)r["hops"]!, NotBefore = (string)r["notBefore"]!, RequestedAt = (string)r["requestedAt"]!,
            };
            var e = CliScheduledEvents.Release(row, DateTime.Parse((string)c["releasedAt"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal));
            var actual = new JsonObject
            {
                ["id"] = e.Id, ["type"] = e.Type, ["timestamp"] = CliEventWire.FormatTime(e.Timestamp), ["requestedAt"] = e.RequestedAt, ["data"] = CliEventWire.DataToJson(e.Data),
                ["audience"] = CliEventWire.AudienceToJson(e.Audience), ["source"] = e.Source, ["hops"] = e.Hops,
            };
            if (e.CorrelationId != null) actual["correlationId"] = e.CorrelationId;
            if (e.CausationId != null) actual["causationId"] = e.CausationId;
            Assert.True(FlowVectors.Same(c["expected"], actual), $"{c["name"]}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void ScheduledLimits_AreTheSharedOnes()
    {
        var l = (JsonObject)Section("scheduledLimits");
        var actual = new JsonObject
        {
            ["memory"] = CliScheduledEvents.MaxMemory, ["database"] = CliScheduledEvents.MaxDatabase, ["maxDelayMs"] = (long)CliScheduledEvents.MaxDelay.TotalMilliseconds,
            ["sweepMs"] = (long)CliScheduledEvents.SweepInterval.TotalMilliseconds, ["claimMs"] = (long)CliScheduledEvents.ClaimDuration.TotalMilliseconds, ["dataBytes"] = CliScheduledEvents.MaxDataBytes,
            ["perCaller"] = CliScheduledEvents.MaxPerCaller, ["memoryBytes"] = CliScheduledEvents.MaxMemoryBytes, ["claimPage"] = CliScheduledEvents.Page, ["claimMarginMs"] = (long)CliScheduledEvents.ClaimMargin.TotalMilliseconds,
        };
        Assert.True(FlowVectors.Same(l, actual), actual.ToJsonString());
    }

    [Fact]
    public void EventTypeValidation_ControlCharactersAreRefused()
    {
        foreach (var node in (JsonArray)Section("eventTypeValidation")["cases"]!)
        {
            var c = (JsonObject)node!;
            var type = (string)c["type"]!;
            Assert.True((bool)c["refused"]! == (CliEventPolicy.LimitProblem(type, null) != null), type);
        }
    }

    [Fact]
    public async Task GroupDeclarations_ThePlaceTheyAreTakenFrom_AndTheAnswersOfTheActions()
    {
        var bus = new CliEventBus();
        var section = (JsonObject)Section("groupDeclarations");
        foreach (var node in (JsonArray)section["cases"]!)
        {
            var c = (JsonObject)node!;
            // A group this copy never subscribed: the transport knows it (another copy registered it), nothing else says what it is
            await bus.StartAsync();
            var d = bus.DeclarationOf((string)c["group"]!);
            Assert.True(FlowVectors.Same(c["expected"], new JsonObject { ["title"] = d.Title, ["system"] = d.System, ["purge"] = d.Purge }), (string)c["group"]!);
        }
        var transport = new MemoryEventTransport();
        var other = new CliEventBus(options: new CliEventBusOptions { Transport = transport });
        await other.StartAsync();
        await transport.AddGroupAsync(new CliEventGroup("identity.links", "user:deleted", 5, "identity", (_, _) => Task.CompletedTask, Consume: false));
        await transport.AddGroupAsync(new CliEventGroup("mystery.work", "x:*", 5, "mystery", (_, _) => Task.CompletedTask, Consume: false));
        var missing = await Assert.ThrowsAsync<CliEventGroupException>(() => other.SetGroupStateAsync("identity.links", true));
        Assert.Equal(((int)section["actions"]!["missingConfirm"]!["status"]!, (string)section["actions"]!["missingConfirm"]!["code"]!), (missing.Status, missing.Code));
        var notPurgeable = await Assert.ThrowsAsync<CliEventGroupException>(() => other.PurgeGroupAsync("identity.links", "identity.links"));
        Assert.Equal(((int)section["actions"]!["notPurgeable"]!["status"]!, (string)section["actions"]!["notPurgeable"]!["code"]!), (notPurgeable.Status, notPurgeable.Code));
        // an unknown group is treated as system: it needs confirm too
        Assert.Equal("confirm_required", (await Assert.ThrowsAsync<CliEventGroupException>(() => other.PurgeGroupAsync("mystery.work"))).Code);
        await other.PurgeGroupAsync("mystery.work", "mystery.work");
    }

    [Fact]
    public async Task DeadLetterRuns_ABeforeTimeEndsARunWhoseHandlerFailsAtOnce()
    {
        foreach (var node in (JsonArray)Section("deadLetterRuns")["cases"]!)
        {
            var c = (JsonObject)node!;
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
            var transport = new MemoryEventTransport(new MemoryEventTransportOptions { Time = time, MaxDeadLetters = 10_000 });
            var bus = new CliEventBus(null, time, new CliEventBusOptions { Transport = transport });
            bus.Subscribe("fail:*", (_, _) => throw new InvalidOperationException("nope"), new CliEventSubscribeOptions { Group = "test.runs", MaxAttempts = 1 });
            await bus.StartAsync();
            for (var i = 0; i < (int)c["dead"]!; i++) await bus.PublishAsync("fail:x", new { n = i });
            await bus.IdleAsync();
            Assert.Equal((int)c["dead"]!, (await bus.DeadLettersAsync("test.runs", 1, 1)).Total);
            time.Advance(TimeSpan.FromSeconds(5));
            string? before = null;
            foreach (var callNode in (JsonArray)c["calls"]!)
            {
                var call = (JsonObject)callNode!;
                var run = await bus.ActOnAllDeadLettersAsync("test.runs", replay: true, before: before);
                await bus.IdleAsync();
                Assert.True(FlowVectors.Same(call, new JsonObject { ["count"] = run.Count, ["more"] = run.More }), $"{c["name"]}: {run.Count} {run.More}");
                before = run.Before;
            }
        }
    }

    [Fact]
    public void UndeclaredTypes_ShareTheirCounters_AndNeverEvictADeclaredOne()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-event-stats-vectors.json")!;
        var section = (JsonObject)JsonNode.Parse(stream)!["undeclaredTypes"]!;
        Assert.Equal((int)section["maxUndeclared"]!, CliEventStatsMath.MaxUndeclaredTypes);
        Assert.Equal((string)section["other"]!, CliEventStatsMath.OtherUndeclaredType);
        foreach (var node in (JsonArray)section["cases"]!)
        {
            var c = (JsonObject)node!;
            var declared = ((JsonArray)c["declared"]!).Select(x => (string)x!).ToList();
            bool IsDeclared(string type) => declared.Any(d => d == type || (d.EndsWith("{i}", StringComparison.Ordinal) && type.StartsWith(d[..^3], StringComparison.Ordinal)));
            var stats = new CliEventStats(0) { Declared = IsDeclared };
            foreach (var runNode in (JsonArray)c["publish"]!)
            {
                var run = (JsonObject)runNode!;
                if (run["pattern"] != null)
                    for (var i = 0; i < (int)run["count"]!; i++) stats.Publish(((string)run["pattern"]!).Replace("{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)), 0);
                else
                    for (var i = 0; i < (int)run["times"]!; i++) stats.Publish((string)run["type"]!, 0);
            }
            foreach (var (name, want) in (JsonObject)c["expected"]!)
            {
                if (name == "counters") Assert.Equal((int)want!, stats.TypeCount);
                else if (want == null) Assert.True(stats.TypeCounter(name) == null, $"{c["name"]}: {name}");
                else Assert.True((long)want == stats.TypeCounter(name)?.Published, $"{c["name"]}: {name}");
            }
        }
    }
}

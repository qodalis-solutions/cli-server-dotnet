using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Every copy is visible (contract 29.1): heartbeats, the copies list, summed numbers, problems and forwarded logs, on a clock the tests drive.</summary>
public sealed class EventCopiesTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<CliEventBus> _buses = [];
    private readonly List<CliCopiesService> _services = [];
    private readonly List<CliRemoteLogs> _logs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var l in _logs) l.Stop();
        foreach (var s in _services) s.Stop();
        foreach (var b in _buses) await b.StopAsync();
    }

    private static CliCopiesSource Source(Action<CliCopiesSourceBuilder>? tweak = null)
    {
        var b = new CliCopiesSourceBuilder();
        tweak?.Invoke(b);
        return new CliCopiesSource
        {
            Version = b.Version, Host = "host-x", Plugins = () => ["jobs@1.0.0"], Runs = () => b.Runs(), Failing = () => b.Failing(), Status = () => { b.StatusReads++; return (2, 100); },
            EventsFailing = () => b.EventsFailing(), Report = b.Report,
        };
    }

    private sealed class CliCopiesSourceBuilder
    {
        public string Version = "1.0.0";
        public Func<(bool? Jobs, bool? Flows, bool? Outbox)> Runs = () => (true, null, null);
        public Func<IReadOnlyList<CliHeartbeatHealth>> Failing = () => [];
        public Func<bool> EventsFailing = () => false;
        public Action<string, string, bool, string?>? Report;
        public int StatusReads;
    }

    /// <summary>Section 32: the CPU is sampled once per beat and kept; building an answer (a heartbeat, the copies list) never samples.</summary>
    [Fact]
    public async Task TheCpuIsSampledOncePerBeat_NeverWhenAnAnswerIsBuilt()
    {
        CliCopiesSourceBuilder? source = null;
        var (_, a) = await Copy(null, "a", b => source = b);
        var after = source!.StatusReads;
        Assert.True(after >= 1);
        for (var i = 0; i < 10; i++)
        {
            a.Build();
            a.Heartbeats();
            a.Copies();
        }
        Assert.Equal(after, source.StatusReads);
        Assert.Equal(2, a.Build().Cpu);
        await Advance(TimeSpan.FromSeconds(16), a);
        Assert.Equal(after + 1, source.StatusReads);
    }

    private async Task<(CliEventBus Bus, CliCopiesService Service)> Copy(CopiesHub? hub, string id, Action<CliCopiesSourceBuilder>? tweak = null, bool start = true)
    {
        var catalog = new CliEventCatalog();
        var declarations = new CliEventCatalogBuilder();
        CliCoreEvents.Declare(declarations);
        catalog.Add(CliCoreEvents.Source, declarations.Entries);
        var bus = new CliEventBus(null, _time, new CliEventBusOptions { InstanceId = id, Catalog = () => catalog, Transport = hub == null ? null : new CopiesHubTransport(hub, _time) });
        _buses.Add(bus);
        await bus.StartAsync();
        var service = new CliCopiesService(bus, Source(tweak));
        _services.Add(service);
        if (start)
        {
            service.Start();
            await service.SettleAsync();
        }
        return (bus, service);
    }

    /// <summary>Moves the clock and lets the beats it started end.</summary>
    private async Task Advance(TimeSpan span, params CliCopiesService[] services)
    {
        _time.Advance(span);
        foreach (var s in services) await s.SettleAsync();
    }

    [Fact]
    public async Task AHeartbeat_IsSentAtOnceAndEvery15Seconds_WithWhatTheCopyRunsAndItsHealth()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a", t => { t.Runs = () => (true, false, null); t.Failing = () => [new("db", "Database", "down")]; }, start: false);
        var (busB, b) = await Copy(hub, "b");
        var received = 0;
        busB.SubscribeUnlisted(CliCopyLimits.HeartbeatEvent, (e, _) =>
        {
            if (e.Data["instanceId"] is JsonNode n && (string?)n == "a") Interlocked.Increment(ref received);
            return Task.CompletedTask;
        });
        a.Start();
        await a.SettleAsync();
        Assert.Equal(1, received);
        for (var i = 0; i < 3; i++) await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs), a, b);
        Assert.Equal(4, received);
        var seen = b.Copies().Single(c => c.InstanceId == "a");
        Assert.False(seen.Self);
        Assert.Equal(("all", "1.0.0", "host-x"), (seen.Role, seen.Version, seen.Host));
        Assert.Equal(["jobs@1.0.0"], seen.Plugins);
        Assert.Equal((true, false, null), (seen.Runs.Jobs, seen.Runs.Flows, seen.Runs.Outbox));
        Assert.Equal([new CliHeartbeatHealth("db", "Database", "down")], seen.Health);
        Assert.Equal((2, 100), (seen.Cpu, seen.Memory));
        Assert.True(seen.HeartbeatAge < 15);
        var own = b.Copies()[0];
        Assert.Equal(("b", true, 0), (own.InstanceId, own.Self, own.HeartbeatAge));
    }

    [Fact]
    public async Task AHeartbeat_IsInternal_NotKeptInTheHistory_AndTriggersNothing()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a");
        var (busB, _) = await Copy(hub, "b");
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs), a);
        var seen = new List<CliEvent>();
        busB.Subscribe(CliCopyLimits.HeartbeatEvent, (e, _) => { seen.Add(e); return Task.CompletedTask; });
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs), a);
        // this copy's own beat is seen too, and so is the one of the other copy
        Assert.True(Assert.Single(seen, e => (string?)(JsonNode?)e.Data["instanceId"] == "a").Audience.Internal);
        Assert.DoesNotContain(busB.History(), e => e.Type == CliCopyLimits.HeartbeatEvent);
        Assert.Equal(2, a.Copies().Count);
    }

    [Fact]
    public async Task OnTheMemoryTransport_NothingIsSent_AndTheCopyStillListsItself()
    {
        var (bus, a) = await Copy(null, "solo");
        var sent = 0;
        bus.SubscribeUnlisted(CliCopyLimits.HeartbeatEvent, (_, _) => { sent++; return Task.CompletedTask; });
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs * 2), a);
        Assert.Equal(0, sent);
        Assert.Equal(["solo"], a.Copies().Select(c => c.InstanceId));
    }

    [Fact]
    public async Task TheLastHeartbeatOfACopy_IsKeptFor2Minutes_ByTheReceivingCopysClock()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a");
        var (_, b) = await Copy(hub, "b");
        await a.TickAsync();
        a.Stop();
        _time.Advance(TimeSpan.FromMilliseconds(CliCopyLimits.CopyTtlMs - 5000));
        Assert.Contains("a", b.Copies().Select(c => c.InstanceId));
        Assert.True(b.Copies().Single(c => c.InstanceId == "a").HeartbeatAge >= 114);
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(["b"], b.Copies().Select(c => c.InstanceId));
        Assert.Null(b.HeartbeatOf("a"));
    }

    [Fact]
    public async Task TheHeartbeat_CarriesTheNumbersOfTheGroupsThisCopyConsumes_AndTheBusiestTypes()
    {
        var hub = new CopiesHub();
        var (bus, a) = await Copy(hub, "a");
        var n = 0;
        bus.Subscribe("w:*", (_, _) => { Interlocked.Increment(ref n); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "x.work" });
        for (var i = 0; i < 5; i++) await bus.PublishAsync("w:one");
        await bus.IdleAsync();
        var hb = a.Build();
        Assert.Equal(["x.work"], hb.Runs.Groups);
        var group = Assert.Single(hb.Groups);
        Assert.Equal(("x.work", 5d, 0d), (group.Group, group.Delivered, group.Failed));
        Assert.Contains(hb.Types, t => t.Type == "w:one" && t.Published == 5);
        Assert.Equal(5, n);
    }

    private static async Task Raw(CliEventBus bus, object data) => await bus.PublishAsync(CliCopyLimits.HeartbeatEvent, data);

    [Fact]
    public async Task AHeartbeat_MalformedOrOver64KB_IsDroppedAndCounted()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a");
        var (evil, _) = await Copy(hub, "evil", start: false);
        await Raw(evil, new Dictionary<string, object?> { ["hello"] = "there" });
        await Raw(evil, new Dictionary<string, object?> { ["instanceId"] = "z", ["role"] = "all", ["version"] = "1", ["startedAt"] = _time.GetUtcNow().ToString("o"), ["host"] = new string('x', 70_000) });
        Assert.Equal(2, a.DroppedHeartbeats);
        Assert.Equal(["a"], a.Copies().Select(c => c.InstanceId));
    }

    [Fact]
    public async Task AtMost200CopiesAreRemembered_AndAnotherCopyCannotTakeThisCopysId()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a");
        var (peer, _) = await Copy(hub, "peer", start: false);
        Dictionary<string, object?> Hb(string id, string host = "") => new() { ["instanceId"] = id, ["role"] = "all", ["version"] = "1", ["startedAt"] = _time.GetUtcNow().ToString("o"), ["host"] = host == "" ? id : host };
        for (var i = 0; i < CliCopyLimits.MaxCopies + 20; i++) await Raw(peer, Hb($"c{i}"));
        Assert.Equal(CliCopyLimits.MaxCopies + 1, a.Copies().Count);
        // Full of copies, the stalest is replaced (section 32): a new copy is never refused
        Assert.Equal(0, a.DroppedHeartbeats);
        var known = a.Copies().Select(c => c.InstanceId).ToHashSet();
        Assert.Contains($"c{CliCopyLimits.MaxCopies + 19}", known);
        Assert.DoesNotContain("c0", known);
        await Raw(peer, Hb("a", "impostor"));
        Assert.Equal(("a", "host-x"), (a.Copies()[0].InstanceId, a.Copies()[0].Host));
        // A copy that is already known may still send a new one
        await Raw(peer, Hb("c3", "moved"));
        Assert.Equal("moved", a.Copies().Single(c => c.InstanceId == "c3").Host);
    }

    [Fact]
    public async Task AGroupWithABacklogNoCopyConsumes_IsReportedAfter60Seconds_AndEndsWhenACopyConsumesIt()
    {
        var hub = new CopiesHub { Groups = [new CliEventGroupStats { Group = "mail.send", Pattern = "m:*", Source = "test", Pending = 3 }] };
        var reports = new List<(string Key, bool Failing)>();
        var (busA, a) = await Copy(hub, "a", t => t.Report = (key, _, failing, _) => reports.Add((key, failing)));
        var (busB, b) = await Copy(hub, "b");
        await Advance(TimeSpan.FromSeconds(45), a, b);
        Assert.Empty(a.Problems());
        await Advance(TimeSpan.FromSeconds(15), a, b);
        Assert.Equal(["no_consumer:mail.send"], a.Problems().Select(p => p.Key));
        Assert.Contains(("no_consumer:mail.send", true), reports);
        Assert.Equal(0, busA.ConsumersOf!("mail.send"));
        busB.Subscribe("m:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "mail.send" });
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs * 2), b, a);
        Assert.Equal(1, busA.ConsumersOf!("mail.send"));
        Assert.Empty(a.Problems());
        Assert.Contains(("no_consumer:mail.send", false), reports);
    }

    [Fact]
    public async Task CopiesOnDifferentVersions_AreReportedAfter60Seconds_AndNothingWhileTheEventsServiceFails()
    {
        var hub = new CopiesHub();
        var failing = false;
        var (_, a) = await Copy(hub, "a", t => t.EventsFailing = () => failing);
        var (_, b) = await Copy(hub, "b", t => t.Version = "2.0.0");
        await Advance(TimeSpan.FromSeconds(60), a, b);
        Assert.Empty(a.Problems());
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs), a, b);
        Assert.Equal(["versions"], a.Problems().Select(p => p.Key));
        failing = true;
        await Advance(TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs), a, b);
        Assert.Empty(a.Problems());
    }

    [Fact]
    public async Task NoProblemIsReported_WhileTheTransportDoesNotAnswer()
    {
        var hub = new CopiesHub();
        var (_, a) = await Copy(hub, "a", t => t.Runs = () => (false, null, null));
        hub.StatsFail = true;
        await Advance(TimeSpan.FromSeconds(120), a);
        Assert.Empty(a.Problems());
        hub.StatsFail = false;
        await Advance(TimeSpan.FromSeconds(45), a);
        Assert.Empty(a.Problems());
        await Advance(TimeSpan.FromSeconds(30), a);
        Assert.Equal(["jobs_not_run"], a.Problems().Select(p => p.Key));
    }

    // ---- forwarded log lines ---------------------------------------------------------------------------------------------

    private async Task<(CliEventBus Bus, List<CliRemoteLogEntry> Got, CliRemoteLogs Remote, Func<string, string, object?, Task> Line)> Node(CopiesHub? hub, string id)
    {
        var bus = new CliEventBus(null, _time, new CliEventBusOptions { InstanceId = id, Transport = hub == null ? null : new CopiesHubTransport(hub, _time) });
        _buses.Add(bus);
        await bus.StartAsync();
        var got = new List<CliRemoteLogEntry>();
        var remote = new CliRemoteLogs(bus, () => entry => { lock (got) got.Add(entry); });
        remote.Start();
        _logs.Add(remote);
        // log:entry is a local event of the admin plugin: published here without a declaration it is the host's own (undeclared, still seen by this copy's subscribers)
        return (bus, got, remote, (level, message, extra) => bus.PublishAsync("log:entry", Merge(new Dictionary<string, object?> { ["level"] = level, ["message"] = message, ["source"] = "svc" }, extra), null, new CliEventPublishOptions(Local: true)));
    }

    private static Dictionary<string, object?> Merge(Dictionary<string, object?> data, object? extra)
    {
        if (extra is Dictionary<string, object?> more) foreach (var (k, v) in more) data[k] = v;
        return data;
    }

    [Fact]
    public async Task WarnAndErrorLines_AreForwardedWithTheCopysName_NotInfoLines_AndNotLinesThatCameFromAnotherCopy()
    {
        var hub = new CopiesHub();
        var a = await Node(hub, "a");
        var b = await Node(hub, "b");
        await a.Line("WARN", "disk almost full", null);
        await a.Line("ERROR", "it broke", null);
        await a.Line("INFO", "hello", null);
        await a.Line("WARN", "echo", new Dictionary<string, object?> { ["copy"] = "elsewhere" });
        Assert.Equal([("WARN", "disk almost full", "a"), ("ERROR", "it broke", "a")], b.Got.Select(e => (e.Level, e.Message, e.InstanceId)));
        Assert.NotEmpty(b.Got[0].Copy);
        Assert.Empty(a.Got);
    }

    [Fact]
    public async Task OnTheMemoryTransport_NoLineIsForwarded()
    {
        var a = await Node(null, "a");
        var forwarded = 0;
        a.Bus.SubscribeUnlisted(CliCopyLimits.LogRemoteEvent, (_, _) => { forwarded++; return Task.CompletedTask; });
        await a.Line("ERROR", "x", null);
        Assert.Equal(0, forwarded);
    }

    [Fact]
    public async Task AtMost20LinesASecondAreForwarded_AndAgainTheNextSecond()
    {
        var hub = new CopiesHub();
        var a = await Node(hub, "a");
        var b = await Node(hub, "b");
        for (var i = 0; i < 50; i++) await a.Line("ERROR", $"e{i}", null);
        Assert.Equal(CliRemoteLogs.PerSecond, b.Got.Count);
        Assert.Equal(30, a.Remote.Skipped);
        _time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 5; i++) await a.Line("ERROR", $"again{i}", null);
        Assert.Equal(CliRemoteLogs.PerSecond + 5, b.Got.Count);
    }

    [Fact]
    public async Task APeerThatSendsMoreThan20ASecond_IsCutOffByTheReceiverToo_AndBadLinesAreDropped()
    {
        var hub = new CopiesHub();
        var b = await Node(hub, "b");
        var rude = await Node(hub, "rude");
        // The sender's own limit is bypassed by publishing the forwarded type directly
        for (var i = 0; i < 40; i++) await rude.Bus.PublishAsync(CliCopyLimits.LogRemoteEvent, new Dictionary<string, object?> { ["instanceId"] = "rude", ["host"] = "h", ["level"] = "ERROR", ["message"] = $"m{i}" });
        await rude.Bus.PublishAsync(CliCopyLimits.LogRemoteEvent, new Dictionary<string, object?> { ["instanceId"] = "rude2", ["level"] = "INFO", ["message"] = "not a warning" });
        Assert.Equal(CliRemoteLogs.PerSecond, b.Got.Count);
        var clean = CliRemoteLogs.Validate(JsonNode.Parse("""{"instanceId":"x","level":"warn","message":"a\u001b[0mb","host":"h\nx"}"""), DateTime.UtcNow)!;
        Assert.Equal(("WARN", "a [0mb", "h x"), (clean.Level, clean.Message, clean.Copy));
        Assert.Null(CliRemoteLogs.Validate(JsonNode.Parse("""{"instanceId":"x","level":"debug","message":"m"}"""), DateTime.UtcNow));
    }
}

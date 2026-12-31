using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Qodalis.Server.Security;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A bus that delivers in process, to prove what the plugin does with the events of the other copies.</summary>
internal sealed class AiTestBus : IQdEventBus
{
    private readonly List<(string Pattern, Func<QdEvent, CancellationToken, Task> Handler)> _subscribers = [];
    public List<(string Type, object? Data)> Published { get; } = [];

    public async Task PublishAsync(string type, object? data = null, QdEventAudience? audience = null, CancellationToken cancellationToken = default)
    {
        Published.Add((type, data));
        var dictionary = data as IDictionary<string, object?> ?? new Dictionary<string, object?>();
        var e = new QdEvent { Type = type, Timestamp = DateTime.UtcNow, Data = new Dictionary<string, object?>(dictionary) };
        foreach (var (pattern, handler) in _subscribers.ToList())
            if (pattern == type || pattern == "*") await handler(e, cancellationToken);
    }

    public IDisposable Subscribe(string pattern, Func<QdEvent, CancellationToken, Task> handler)
    {
        var entry = (pattern, handler);
        _subscribers.Add(entry);
        return new Unsubscribe(() => _subscribers.Remove(entry));
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>An identity the test steers: the person as they are now, or nobody.</summary>
internal sealed class ScriptedIdentity(Func<DateTimeOffset> now) : AiIdentity(() => new AiCaller { UserId = "anonymous", UserName = "Anonymous", Permissions = ["*"] }, now)
{
    public Func<AiCaller?> Next { get; set; } = () => AiHarness.Ann;
    public int Asked { get; private set; }

    public override Task<AiCaller?> CurrentAsync(JsonObject stored)
    {
        Asked++;
        return Task.FromResult(Next());
    }
}

internal sealed class RecordingShell : IAiShell
{
    public List<QdToolOrigin> Stopped { get; } = [];

    public Task StopStartedByAsync(QdToolOrigin origin)
    {
        Stopped.Add(origin);
        return Task.CompletedTask;
    }
}

/// <summary>The owner, the lease, the takeover and the shutdown of a turn (port of Node's <c>ai-takeover.test.ts</c> and the lease part of <c>ai-turn.test.ts</c>).</summary>
public class AiOwnershipTests
{
    private static AiScriptStep Call(string callId, string name, JsonNode args) => new[] { AiChatEvent.ToolCall(callId, name, args), AiChatEvent.End("tool-calls") };

    private static AiScriptStep Say(string text) => new[] { AiChatEvent.Text(text), AiChatEvent.End("stop") };

    private static async Task Eventually(Func<Task<bool>> condition, int ms = 8000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return;
            await Task.Delay(10);
        }
        Assert.True(await condition(), "the condition did not become true in time");
    }

    private static AiLease NewLease(AiHarness h, string owner, AiLeaseOptions? options = null) =>
        new(h.Store, () => h.Clock, owner, () => 0, null, options);

    private sealed class Handlers : IAiLeaseHandlers
    {
        public List<string> Running { get; } = [];
        public List<string> LostIds { get; } = [];
        public List<AiConversation> Interrupted { get; } = [];
        public List<AiConversation> Restarted { get; } = [];
        public int Halts { get; private set; }

        IReadOnlyList<string> IAiLeaseHandlers.Running() => Running;
        void IAiLeaseHandlers.Lost(string conversationId) => LostIds.Add(conversationId);
        Task IAiLeaseHandlers.InterruptedAsync(AiConversation conversation) { Interrupted.Add(conversation); return Task.CompletedTask; }
        Task IAiLeaseHandlers.RestartedAsync(AiConversation conversation) { Restarted.Add(conversation); return Task.CompletedTask; }
        Task IAiLeaseHandlers.HaltAsync() { Halts++; return Task.CompletedTask; }
    }

    private static async Task<AiConversation> RunningAsync(AiHarness h, string status, string? owner, DateTimeOffset leaseUntil)
    {
        var c = AiTestHelpers.Conversation(x =>
        {
            x.Status = status; x.OwnerId = owner; x.LeaseUntil = AiBudget.Iso(leaseUntil); x.CreatedAt = AiBudget.Iso(h.Clock); x.UpdatedAt = AiBudget.Iso(h.Clock);
            x.Auth = new JsonObject { ["context"] = AiHarness.Ann.ToContext(), ["at"] = AiBudget.Iso(h.Clock) };
        });
        await h.Store.Conversations.CreateAsync(c);
        return c;
    }

    // ---- the lease ---------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_lease_gives_the_fields_of_a_minute_and_an_expired_end_one_millisecond_in_the_past()
    {
        await using var h = await AiHarness.StartAsync();
        using var lease = NewLease(h, "A");
        Assert.Equal(AiBudget.Iso(h.Clock.AddMilliseconds(60_000)), lease.LeaseUntil());
        Assert.Equal(AiBudget.Iso(h.Clock.AddMilliseconds(-1)), lease.Expired());
        Assert.Equal("A", lease.OwnerId);
        Assert.False(lease.Closing);
        Assert.NotEqual(NewLease(h, null!).OwnerId, lease.OwnerId);
    }

    [Fact]
    public async Task Holding_a_conversation_renews_its_lease_until_released()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new Handlers();
        using var lease = NewLease(h, "A", new AiLeaseOptions { RenewMs = 20 });
        lease.Bind(handlers);
        var c = await RunningAsync(h, "running", "A", h.Clock);
        var release = lease.Hold(c.Id);
        h.Clock = h.Clock.AddSeconds(30);
        var expected = AiBudget.Iso(h.Clock.AddMilliseconds(60_000));
        await Eventually(async () => (await h.Store.Conversations.GetAsync(c.Id))!.LeaseUntil == expected);
        release();
        h.Clock = h.Clock.AddSeconds(30);
        await Task.Delay(150);
        Assert.Equal(expected, (await h.Store.Conversations.GetAsync(c.Id))!.LeaseUntil);
        Assert.Empty(handlers.LostIds);
    }

    [Fact]
    public async Task A_renewal_that_finds_another_owner_tells_the_runner_the_conversation_is_lost_and_writes_nothing()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new Handlers();
        using var lease = NewLease(h, "A", new AiLeaseOptions { RenewMs = 20 });
        lease.Bind(handlers);
        var c = await RunningAsync(h, "running", "B", h.Clock);
        var before = (await h.Store.Conversations.GetAsync(c.Id))!.LeaseUntil;
        lease.Hold(c.Id);
        await Eventually(() => Task.FromResult(handlers.LostIds.Contains(c.Id)));
        Assert.Equal(before, (await h.Store.Conversations.GetAsync(c.Id))!.LeaseUntil);
        Assert.Equal("B", (await h.Store.Conversations.GetAsync(c.Id))!.OwnerId);
    }

    [Fact]
    public async Task Take_over_takes_the_expired_running_and_restarting_ones_and_leaves_the_live_ones()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new Handlers();
        using var lease = NewLease(h, "B");
        lease.Bind(handlers);
        var crashed = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        var restarting = await RunningAsync(h, "restarting", null, h.Clock.AddSeconds(-5));
        var alive = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(30));
        var idle = await RunningAsync(h, "idle", null, h.Clock.AddSeconds(-5));
        await lease.TakeOverAsync();
        Assert.Equal([crashed.Id], handlers.Interrupted.Select(c => c.Id));
        Assert.Equal([restarting.Id], handlers.Restarted.Select(c => c.Id));
        Assert.All(handlers.Interrupted.Concat(handlers.Restarted), c => Assert.Equal("B", c.OwnerId));
        Assert.Equal("A", (await h.Store.Conversations.GetAsync(alive.Id))!.OwnerId);
        Assert.Null((await h.Store.Conversations.GetAsync(idle.Id))!.OwnerId);
    }

    [Fact]
    public async Task Of_two_copies_that_look_at_once_exactly_one_takes_a_conversation()
    {
        await using var h = await AiHarness.StartAsync();
        var a = new Handlers();
        var b = new Handlers();
        using var leaseA = NewLease(h, "A");
        using var leaseB = NewLease(h, "B");
        leaseA.Bind(a);
        leaseB.Bind(b);
        for (var i = 0; i < 10; i++) await RunningAsync(h, "running", "Z", h.Clock.AddSeconds(-5));
        await Task.WhenAll(leaseA.TakeOverAsync(), leaseB.TakeOverAsync());
        Assert.Equal(10, a.Interrupted.Count + b.Interrupted.Count);
        Assert.Empty(a.Interrupted.Select(c => c.Id).Intersect(b.Interrupted.Select(c => c.Id)));
    }

    [Fact]
    public async Task A_conversation_this_copy_runs_is_not_taken_and_a_failing_handler_does_not_stop_the_scan()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new FailingHandlers();
        using var lease = NewLease(h, "B");
        lease.Bind(handlers);
        var mine = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        var other = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        handlers.Mine.Add(mine.Id);
        await lease.TakeOverAsync();
        Assert.Equal("A", (await h.Store.Conversations.GetAsync(mine.Id))!.OwnerId);
        Assert.Equal([other.Id], handlers.Seen);
    }

    private sealed class FailingHandlers : IAiLeaseHandlers
    {
        public List<string> Mine { get; } = [];
        public List<string> Seen { get; } = [];
        IReadOnlyList<string> IAiLeaseHandlers.Running() => Mine;
        void IAiLeaseHandlers.Lost(string conversationId) { }
        Task IAiLeaseHandlers.InterruptedAsync(AiConversation conversation) { Seen.Add(conversation.Id); throw new InvalidOperationException("boom"); }
        Task IAiLeaseHandlers.RestartedAsync(AiConversation conversation) => Task.CompletedTask;
        Task IAiLeaseHandlers.HaltAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task Maintain_deletes_old_conversations_but_never_a_running_one_and_prunes_old_events()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new Handlers();
        using var lease = new AiLease(h.Store, () => h.Clock, "A", () => 30, null, null);
        lease.Bind(handlers);
        var old = AiTestHelpers.Conversation(x => { x.Status = "idle"; x.UpdatedAt = AiBudget.Iso(h.Clock.AddDays(-40)); });
        var oldRunning = AiTestHelpers.Conversation(x => { x.Status = "running"; x.OwnerId = "A"; x.LeaseUntil = AiBudget.Iso(h.Clock.AddDays(1)); x.UpdatedAt = AiBudget.Iso(h.Clock.AddDays(-40)); });
        var fresh = AiTestHelpers.Conversation(x => { x.Status = "idle"; x.UpdatedAt = AiBudget.Iso(h.Clock.AddDays(-1)); });
        foreach (var c in new[] { old, oldRunning, fresh }) await h.Store.Conversations.CreateAsync(c);
        await h.Store.Events.AppendAsync(fresh.Id, "turn", new JsonObject());
        // The store stamps an event with the wall clock, so the jump starts from the real now (a jump from the harness clock depends on today's date)
        h.Clock = DateTimeOffset.UtcNow.AddDays(2);
        await lease.MaintainAsync();
        Assert.Null(await h.Store.Conversations.GetAsync(old.Id));
        Assert.NotNull(await h.Store.Conversations.GetAsync(oldRunning.Id));
        Assert.NotNull(await h.Store.Conversations.GetAsync(fresh.Id));
        Assert.Empty(await h.Store.Events.AfterAsync(fresh.Id, 0, 10));
    }

    [Fact]
    public async Task Start_scans_at_once_and_again_on_the_timer_and_shutdown_halts_the_runner_and_stops_everything()
    {
        await using var h = await AiHarness.StartAsync();
        var handlers = new Handlers();
        using var lease = NewLease(h, "B", new AiLeaseOptions { ScanMs = 30 });
        lease.Bind(handlers);
        var first = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        lease.Start();
        await Eventually(() => Task.FromResult(handlers.Interrupted.Any(c => c.Id == first.Id)));
        var second = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        await Eventually(() => Task.FromResult(handlers.Interrupted.Any(c => c.Id == second.Id)));
        await lease.ShutdownAsync();
        Assert.True(lease.Closing);
        Assert.Equal(1, handlers.Halts);
        var third = await RunningAsync(h, "running", "A", h.Clock.AddSeconds(-5));
        await Task.Delay(150);
        Assert.DoesNotContain(handlers.Interrupted, c => c.Id == third.Id);
        Assert.Equal("A", (await h.Store.Conversations.GetAsync(third.Id))!.OwnerId);
    }

    // ---- identity ----------------------------------------------------------------------------------------------------------------------------------

    private sealed class FakeBridge(Func<QdPrincipal, QdPrincipal?> revalidate, string? serverAccess = null) : IQdAuthBridge
    {
        public string? ServerAccessPermission { get; } = serverAccess;
        public int Asked { get; private set; }
        public Task<QdAuthLogin> LoginAsync(Microsoft.AspNetCore.Http.HttpContext context, string username, string password) => throw new NotSupportedException();
        public Task<QdPrincipal?> AuthenticateAsync(Microsoft.AspNetCore.Http.HttpContext context) => Task.FromResult<QdPrincipal?>(null);
        public Task LogoutAsync(Microsoft.AspNetCore.Http.HttpContext context, string token) => Task.CompletedTask;

        public Task<QdPrincipal?> RevalidateAsync(QdPrincipal principal, bool touch)
        {
            Asked++;
            return Task.FromResult(revalidate(principal));
        }
    }

    private static JsonObject Stored(DateTimeOffset at, string? session = null, string? token = null, string[]? permissions = null)
    {
        var ctx = new AiCaller { UserId = "u1", UserName = "Ann", Permissions = permissions ?? ["a:b"], SessionId = session, TokenId = token }.ToContext();
        return new JsonObject { ["context"] = ctx, ["at"] = AiBudget.Iso(at) };
    }

    private static AiIdentity Real(AiHarness? h, IQdAuthBridge? bridge, bool protect, Func<DateTimeOffset>? now = null) =>
        new(() => new AiCaller { UserId = "anonymous", UserName = "Anonymous", Permissions = ["*"] }, now ?? (() => h!.Clock), () => bridge, () => protect);

    [Fact]
    public async Task On_an_open_server_the_person_is_an_open_caller_whom_no_tool_sees_as_a_person()
    {
        await using var h = await AiHarness.StartAsync();
        var current = await Real(h, null, false).CurrentAsync(Stored(h.Clock));
        Assert.True(current!.Open);
        Assert.Null(current.ToPrincipal());
        // an anonymous capture is the administrator
        var captured = Real(h, null, false).Capture(null);
        Assert.Equal("anonymous", captured["context"]!["userId"]!.GetValue<string>());
        Assert.True(AiIdentity.IsStored(captured));
        Assert.False(AiIdentity.IsStored(new JsonObject { ["userId"] = "u1" }));
    }

    [Fact]
    public async Task A_session_or_token_is_asked_again_with_the_permissions_of_now_and_nothing_back_ends_the_identity()
    {
        await using var h = await AiHarness.StartAsync();
        var bridge = new FakeBridge(p => new QdPrincipal(p.UserId, p.UserName, ["now:only"], p.SessionId, p.TokenId));
        var identity = Real(h, bridge, true);
        var session = await identity.CurrentAsync(Stored(h.Clock, session: "s1"));
        Assert.Equal(["now:only"], session!.Permissions);
        Assert.False(session.Open);
        Assert.Equal("s1", session.SessionId);
        Assert.Equal(["now:only"], (await identity.CurrentAsync(Stored(h.Clock, token: "t1")))!.Permissions);
        // a session on a server that protects nothing is still a real person
        Assert.Equal(["now:only"], (await Real(h, bridge, false).CurrentAsync(Stored(h.Clock, session: "s1")))!.Permissions);
        Assert.Equal(3, bridge.Asked);
        var gone = Real(h, new FakeBridge(_ => null), true);
        Assert.Null(await gone.CurrentAsync(Stored(h.Clock, session: "s1")));
        Assert.Null(await gone.CurrentAsync(Stored(h.Clock, token: "t1")));
    }

    [Fact]
    public async Task An_identity_that_cannot_be_asked_again_is_used_for_fifteen_minutes_and_then_ends()
    {
        await using var h = await AiHarness.StartAsync();
        var bridge = new FakeBridge(p => p);
        var identity = Real(h, bridge, true);
        var stored = Stored(h.Clock);
        Assert.Equal(["a:b"], (await identity.CurrentAsync(stored))!.Permissions);
        h.Clock = h.Clock.AddMinutes(15);
        Assert.NotNull(await identity.CurrentAsync(stored));
        h.Clock = h.Clock.AddSeconds(1);
        Assert.Null(await identity.CurrentAsync(stored));
        Assert.Equal(0, bridge.Asked);
        // with no auth provider at all a protected server keeps the stored context
        Assert.Equal(["a:b"], (await Real(h, null, true).CurrentAsync(Stored(h.Clock, session: "s1")))!.Permissions);
    }

    // ---- the turn with an identity ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_identity_is_asked_before_every_model_call_and_every_tool_call_and_the_permissions_of_now_apply()
    {
        await using var h = await AiHarness.StartAsync(script: [new[] { AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.ToolCall("c2", "t_read", new JsonObject()), AiChatEvent.End("tool-calls") }, Say("done")],
            identity: null);
        var identity = new ScriptedIdentity(() => h.Clock);
        await using var g = await AiHarness.StartAsync(script: [new[] { AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.ToolCall("c2", "t_read", new JsonObject()), AiChatEvent.End("tool-calls") }, Say("done")], identity: identity);
        var c = await g.ConversationAsync();
        await g.SendAsync(c.Id, "go");
        // two model calls, two tool calls
        Assert.True(identity.Asked >= 4, $"asked {identity.Asked} times");
        Assert.Equal(2, g.Calls.Count);
    }

    [Fact]
    public async Task When_the_identity_ends_between_two_calls_the_turn_stops_with_identity_ended_and_the_commands_it_started_stop()
    {
        var shell = new RecordingShell();
        var identity = new ScriptedIdentity(() => DateTimeOffset.UtcNow);
        await using var h = await AiHarness.StartAsync(script: [new[] { AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.ToolCall("c2", "t_change", new JsonObject { ["v"] = "1" }), AiChatEvent.End("tool-calls") }, Say("never")], identity: identity, shell: shell);
        var calls = 0;
        identity.Next = () => ++calls <= 2 ? AiHarness.Ann : null;
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("identity_ended", done.Data!["code"]!.GetValue<string>());
        Assert.Equal(AiSentences.IdentityEnded, done.Data["message"]!.GetValue<string>());
        Assert.Equal("interrupted", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        // the call that was not run got the sentence, the one that ran has its result
        var results = (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).ToDictionary(m => m.Result!.CallId, m => m.Result!.Text);
        Assert.Equal("read:", results["c1"]);
        Assert.Equal(AiSentences.IdentityEndedCall, results["c2"]);
        Assert.Equal(new QdToolOrigin("ai", c.Id), Assert.Single(shell.Stopped));
        Assert.Single(h.Scripted.Requests);
    }

    [Fact]
    public async Task Continue_after_an_ended_identity_runs_the_decided_calls_with_the_new_identity()
    {
        var identity = new ScriptedIdentity(() => DateTimeOffset.UtcNow);
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Say("done")], identity: identity);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        // the person decides, and then the identity ends before the call runs
        identity.Next = () => null;
        await h.DecideAsync(c.Id, "c1", true);
        Assert.Equal("interrupted", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        Assert.Empty(h.Calls);
        identity.Next = () => AiHarness.Ann;
        await h.Runner.ContinueAsync(c.Id, AiHarness.Ann);
        await h.Runner.IdleAsync(c.Id);
        Assert.Single(h.Calls);
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
    }

    // ---- the owner of a turn -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_that_starts_is_owned_by_this_copy_and_lets_go_when_it_ends()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_gate", new JsonObject()), Say("done")], lease: g => NewLease(g, "A"));
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await h.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var running = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal(("running", "A"), (running.Status, running.OwnerId));
        Assert.NotNull(running.LeaseUntil);
        h.Gate.SetResult();
        await h.Runner.IdleAsync(c.Id);
        var done = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal(("idle", null, null), (done.Status, done.OwnerId, done.LeaseUntil));
    }

    [Fact]
    public async Task A_copy_that_lost_the_conversation_between_a_read_and_its_final_write_writes_nothing_more()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_gate", new JsonObject()), Say("never")], lease: g => NewLease(g, "A"));
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await h.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var before = (await h.Store.Messages.AllAsync(c.Id)).Count;
        var eventsBefore = (await h.EventsAsync(c.Id)).Count;
        // another copy took the conversation over
        Assert.True(await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { OwnerId = "B" }));
        h.Gate.SetResult();
        await h.Runner.IdleAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(before, (await h.Store.Messages.AllAsync(c.Id)).Count);
        Assert.Equal(eventsBefore, (await h.EventsAsync(c.Id)).Count);
        var now = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal(("running", "B"), (now.Status, now.OwnerId));
        Assert.Single(h.Scripted.Requests);
    }

    // ---- shutdown ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_graceful_shutdown_leaves_a_turn_restarting_with_its_lease_over_and_the_provider_call_made_again_by_the_next_copy()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new AiTurnTests.HangingProviderForTests(started), lease: g => NewLease(g, "A"));
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.HaltAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.IdleAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        var now = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal("restarting", now.Status);
        Assert.Null(now.OwnerId);
        Assert.True(string.CompareOrdinal(now.LeaseUntil, AiBudget.Iso(h.Clock)) < 0);
        Assert.Contains(await h.EventsAsync(c.Id), e => e.Type == "restarting");
        Assert.DoesNotContain(await h.EventsAsync(c.Id), e => e.Type == "done");
        // a message to it is refused while the next copy takes it, and no new turn starts on this copy
        var e = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "x" }));
        Assert.Equal(("turn_running", 409), (e.Code, e.Status));
        var fresh = await h.ConversationAsync();
        var down = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(fresh.Id, AiHarness.Ann, new AiSendMessage { Text = "x" }));
        Assert.Equal(("shutting_down", 503), (down.Code, down.Status));
    }

    [Fact]
    public async Task A_shutdown_does_not_wait_without_limit_for_a_tool_that_ignores_its_signal()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_deaf", new JsonObject()), Say("never")], lease: g => NewLease(g, "A"), graceMs: 100, forceMs: 100);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await h.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await h.Runner.HaltAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(watch.ElapsedMilliseconds < 5000, $"the shutdown took {watch.ElapsedMilliseconds} ms");
        // and the turn is left restarting, the owner let go and the lease over, so the next copy takes it at once and says the outcome of the call is unknown
        var now = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal("restarting", now.Status);
        Assert.Null(now.OwnerId);
        Assert.True(string.CompareOrdinal(now.LeaseUntil, AiBudget.Iso(h.Clock)) < 0);
        Assert.Contains(await h.EventsAsync(c.Id), e => e.Type == "restarting");
        Assert.DoesNotContain(await h.EventsAsync(c.Id), e => e.Type == "done");
        // the call that never came back has no result: the next copy closes it
        Assert.DoesNotContain(await h.Store.Messages.AllAsync(c.Id), m => m.Result is not null);
    }

    [Fact]
    public async Task The_next_copy_interrupts_a_turn_a_crash_left_running_keeping_the_pending_approvals_open()
    {
        await using var h = await AiHarness.StartAsync(script: [new[] { AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.ToolCall("c2", "t_change", new JsonObject { ["v"] = "1" }), AiChatEvent.End("tool-calls") }]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        // c1 ran, c2 waits. A crash left a third call open
        var message = new AiStoredMessage { Id = "m9", ConversationId = c.Id, Role = "assistant", Parts = [new JsonObject { ["kind"] = "tool-call", ["callId"] = "c3", ["name"] = "t_read", ["args"] = new JsonObject() }], CreatedAt = AiBudget.Iso(h.Clock) };
        await h.Store.Messages.AppendAsync(message);
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Status = "running" });
        var taken = (await h.Store.Conversations.GetAsync(c.Id))!;
        await h.Runner.TakenInterruptedAsync(taken);
        var after = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal("interrupted", after.Status);
        var results = (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).ToDictionary(m => m.Result!.CallId, m => m.Result!.Text);
        Assert.Equal(AiSentences.Interrupted, results["c3"]);
        Assert.False(results.ContainsKey("c2"));
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("interrupted", done.Data!["code"]!.GetValue<string>());
        Assert.Equal(AiSentences.InterruptedTurn, done.Data["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_next_copy_goes_on_with_a_restarting_turn_while_the_identity_lasts_and_ends_it_when_it_does_not()
    {
        var identity = new ScriptedIdentity(() => DateTimeOffset.UtcNow);
        await using var h = await AiHarness.StartAsync(script: [Say("again")], identity: identity, lease: g => NewLease(g, "B"));
        var c = await RunningAsync(h, "restarting", "B", h.Clock.AddSeconds(-1));
        await h.Store.Messages.AppendAsync(AiTestHelpers.Message(c.Id));
        await h.Runner.TakenRestartedAsync((await h.Store.Conversations.GetAsync(c.Id))!);
        await h.Runner.IdleAsync(c.Id);
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        Assert.Contains(await h.EventsAsync(c.Id), e => e.Type == "turn");

        var ended = await RunningAsync(h, "restarting", "B", h.Clock.AddSeconds(-1));
        identity.Next = () => null;
        await h.Runner.TakenRestartedAsync((await h.Store.Conversations.GetAsync(ended.Id))!);
        Assert.Equal("interrupted", (await h.Store.Conversations.GetAsync(ended.Id))!.Status);
        Assert.Equal("identity_ended", (await h.LastDoneAsync(ended.Id)).Data!["code"]!.GetValue<string>());
    }

    // ---- the bus -----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stop_event_stops_the_turn_this_copy_runs_and_one_for_another_conversation_does_nothing()
    {
        var bus = new AiTestBus();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new AiTurnTests.HangingProviderForTests(started), bus: bus);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await bus.PublishAsync(AiEvents.Stop, new Dictionary<string, object?> { ["conversationId"] = "someone-else" });
        await Task.Delay(100);
        Assert.Equal("running", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        await bus.PublishAsync(AiEvents.Stop, new Dictionary<string, object?> { ["conversationId"] = c.Id });
        await h.Runner.IdleAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stopped", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stopping_a_turn_another_copy_runs_publishes_the_stop_event_for_that_copy()
    {
        var bus = new AiTestBus();
        await using var h = await AiHarness.StartAsync(bus: bus);
        var c = await h.ConversationAsync();
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Status = "running", OwnerId = "other" });
        await h.Runner.StopAsync(c.Id);
        Assert.Contains(bus.Published, p => p.Type == AiEvents.Stop);
    }

    [Fact]
    public async Task A_decided_event_resumes_a_conversation_that_waited_for_that_decision_alone_and_nobody_runs()
    {
        var bus = new AiTestBus();
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Say("done")], bus: bus);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        // the decision was written by another copy: the approval is decided, the conversation still waits
        var approval = await h.ApprovalOfAsync(c.Id, "c1");
        await h.Store.Approvals.DecideAsync(approval.Id, new AiDecision { Status = "approved", Scope = "once", DecidedBy = "u1", DecidedAt = AiBudget.Iso(h.Clock) });
        await bus.PublishAsync(AiEvents.Decided, new Dictionary<string, object?> { ["conversationId"] = c.Id, ["userId"] = "u1" });
        await Eventually(async () => (await h.Store.Conversations.GetAsync(c.Id))!.Status == "idle");
        await h.Runner.IdleAsync(c.Id);
        Assert.Single(h.Calls);
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Deciding_publishes_the_decided_event_and_the_declared_internal_events_are_in_the_catalog_with_no_history_or_triggers()
    {
        var bus = new AiTestBus();
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Say("done")], bus: bus);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        await h.DecideAsync(c.Id, "c1", true);
        Assert.Contains(bus.Published, p => p.Type == AiEvents.Decided);
        var declared = new Qodalis.Server.Events.QdEventCatalogBuilder();
        AiEvents.Declare(declared);
        var all = declared.Entries.Where(e => e.Type != AiEvents.ConversationUpdated).ToList();
        Assert.Equal([AiEvents.Stop, AiEvents.Decided], all.Select(e => e.Type));
        Assert.All(all, e => { Assert.Equal(QdEventAudienceSpec.Internal, e.Audience); Assert.False(e.Triggers); Assert.False(e.History); });
    }

    [Fact]
    public async Task A_deleted_user_loses_the_conversations_but_the_usage_stays()
    {
        var bus = new AiTestBus();
        await using var h = await AiHarness.StartAsync(bus: bus);
        using var cleanup = AiUserCleanup.Subscribe(bus, h.Store, null);
        var mine = await h.ConversationAsync("u9");
        var other = await h.ConversationAsync("u1");
        await h.Store.Usage.AddAsync(new AiUsageRow { UserId = "u9", Purpose = "assistant", ProviderType = "t", Model = "m", Input = 5, At = AiBudget.Iso(h.Clock) });
        await bus.PublishAsync("user:deleted", new Dictionary<string, object?> { ["userId"] = "u9", ["username"] = "bob" });
        await Eventually(async () => await h.Store.Conversations.GetAsync(mine.Id) is null);
        Assert.NotNull(await h.Store.Conversations.GetAsync(other.Id));
        Assert.Equal(5, await h.Store.Usage.SumBillableAsync("u9", "0000", "9999"));
    }

    // ---- fix round 1 -------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_account_that_lost_the_server_access_permission_ends_the_identity_and_one_that_holds_it_by_group_keeps_it()
    {
        await using var h = await AiHarness.StartAsync();
        var lost = Real(h, new FakeBridge(p => new QdPrincipal(p.UserId, p.UserName, ["other:x"], p.SessionId, p.TokenId), "admin:access"), true);
        Assert.Null(await lost.CurrentAsync(Stored(h.Clock, session: "s1")));
        Assert.Null(await lost.CurrentAsync(Stored(h.Clock, token: "t1")));
        var kept = Real(h, new FakeBridge(p => new QdPrincipal(p.UserId, p.UserName, ["admin:access"], p.SessionId, p.TokenId), "admin:access"), true);
        Assert.NotNull(await kept.CurrentAsync(Stored(h.Clock, session: "s1")));
        // access by group (the account's permissions do not say it)
        var byGroup = Real(h, new FakeBridge(p => new QdPrincipal(p.UserId, p.UserName, ["shell:execute"], p.SessionId, p.TokenId) { ServerAccessGranted = true, Groups = ["admin"] }, "admin:access"), true);
        var caller = await byGroup.CurrentAsync(Stored(h.Clock, session: "s1"));
        Assert.NotNull(caller);
        var principal = caller!.ToPrincipal()!;
        Assert.True(principal.ServerAccessGranted);
        Assert.Equal(["admin"], principal.Groups);
        Assert.True(QdServerAccess.Holds(principal, "admin:access"));
        // what the conversation stores survives a round trip
        var again = AiCaller.FromContext(caller.ToContext()).ToPrincipal()!;
        Assert.True(again.ServerAccessGranted);
        Assert.Equal(["admin"], again.Groups);
    }

    [Fact]
    public async Task A_turn_ends_with_identity_ended_when_the_account_loses_the_server_access_between_two_calls()
    {
        FakeBridge? bridge = null;
        bridge = new FakeBridge(p => new QdPrincipal(p.UserId, p.UserName, bridge!.Asked <= 2 ? ["admin:access", "*"] : ["other:x"], p.SessionId, p.TokenId), "admin:access");
        await using var h = await AiHarness.StartAsync(script: [new[] { AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.ToolCall("c2", "t_read", new JsonObject()), AiChatEvent.End("tool-calls") }, Say("never")],
            identity: Real(null, bridge, true, () => DateTimeOffset.UtcNow));
        var c = await h.ConversationAsync();
        var session = new AiCaller { UserId = "u1", UserName = "Ann", Permissions = ["*", "admin:access"], SessionId = "s1" };
        await h.Runner.SendAsync(c.Id, session, new AiSendMessage { Text = "go" });
        await h.Runner.IdleAsync(c.Id);
        var done = await h.LastDoneAsync(c.Id);
        Assert.True(done.Data!["code"] is not null, done.Data.ToJsonString() + $" asked={bridge.Asked} calls={h.Calls.Count} reqs={h.Scripted.Requests.Count}");
        Assert.Equal("identity_ended", done.Data["code"]!.GetValue<string>());
        Assert.Equal("interrupted", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        Assert.Single(h.Calls);
        Assert.Single(h.Scripted.Requests);
    }
}

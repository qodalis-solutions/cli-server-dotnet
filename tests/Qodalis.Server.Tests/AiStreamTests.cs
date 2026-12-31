using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The event stream of a conversation (spec 4.6): server-sent events with the sequence as id, reconnection with <c>after</c>, comments, the turn without a client, and the shutdown (port of Node's <c>ai-stream.test.ts</c> and Python's <c>test_ai_stream.py</c>).</summary>
public sealed class AiStreamTests
{
    private static readonly AiChatEvent EndStop = AiChatEvent.End("stop");
    private static readonly AiChatEvent EndCalls = AiChatEvent.End("tool-calls");

    private static AiScriptStep S(params AiChatEvent[] events) => events;

    private static AiChatEvent T(string text) => AiChatEvent.Text(text);

    private static AiChatEvent Call(string callId, string name, JsonObject? args = null) => AiChatEvent.ToolCall(callId, name, args ?? new JsonObject());

    private static Task<AiApiHost> StartAsync(IEnumerable<AiScriptStep>? script = null, int commentMs = 5000, int? graceMs = null, int? forceMs = null, AiServerMode mode = AiServerMode.Protected) =>
        AiApiHost.StartAsync(new AiHostOptions { Kestrel = true, Script = script, CommentMs = commentMs, PollMs = 20, ShutdownGraceMs = graceMs, ForceMs = forceMs, Mode = mode });

    private static async Task<List<AiSse.Item>> UntilDoneAsync(AiSse stream)
    {
        var seen = new List<AiSse.Item>();
        for (var e = await stream.EventAsync(); e is not null; e = await stream.EventAsync())
        {
            seen.Add(e);
            if (e.Event == "done") break;
        }
        return seen;
    }

    [Fact]
    public async Task Writes_each_event_with_event_the_type_id_the_seq_and_data_JSON()
    {
        await using var s = await StartAsync([S(T("Hel"), T("lo"), EndStop)]);
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "hi");
        await using var stream = await s.OpenStreamAsync("ann", id, "?after=0");
        Assert.Equal(200, (int)stream.Status);
        Assert.Contains("text/event-stream", stream.ContentType);
        var seen = await UntilDoneAsync(stream);
        Assert.Equal(["turn", "text", "text", "done"], seen.Select(e => e.Event));
        var stored = await s.Store.Events.AfterAsync(id, 0, 100);
        Assert.Equal(stored.Select(e => e.Seq), seen.Select(e => int.Parse(e.Id!)));
        Assert.Equal("Hel", seen[1].Data!["delta"]!.GetValue<string>());
        Assert.Equal("completed", seen[3].Data!["status"]!.GetValue<string>());
        Assert.Single(seen[3].Data!.AsObject());
    }

    [Fact]
    public async Task Review_Focus_4_a_client_that_reads_three_events_leaves_and_comes_back_with_after_3_gets_exactly_the_later_ones_once()
    {
        await using var s = await StartAsync([S(T("a"), T("b"), T("c"), T("d"), EndStop)]);
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "hi");
        var got = new List<int>();
        await using (var first = await s.OpenStreamAsync("ann", id))
            for (var i = 0; i < 3; i++) got.Add(int.Parse((await first.EventAsync())!.Id!));
        Assert.Equal([1, 2, 3], got);
        await using var second = await s.OpenStreamAsync("ann", id, "?after=3");
        var later = await UntilDoneAsync(second);
        var all = await s.Store.Events.AfterAsync(id, 0, 100);
        Assert.Equal(all.Where(e => e.Seq > 3).Select(e => e.Seq), later.Select(e => int.Parse(e.Id!)));
        Assert.Equal(later.Count, later.Select(e => e.Id).Distinct().Count());
        // Last-Event-ID does the same for a browser's own reconnect
        await using var third = await s.OpenStreamAsync("ann", id, "", ("Last-Event-ID", "3"));
        Assert.Equal(4, int.Parse((await third.EventAsync())!.Id!));
    }

    [Fact]
    public async Task After_beyond_the_last_seq_waits_then_gets_the_next_event_once_it_is_written()
    {
        await using var s = await StartAsync();
        var id = await s.ConversationAsync("ann");
        await using var stream = await s.OpenStreamAsync("ann", id, "?after=2");
        var waiting = stream.EventAsync(5000);
        await s.Store.Events.AppendAsync(id, "turn", new JsonObject { ["turnId"] = "t" });
        await s.Store.Events.AppendAsync(id, "text", new JsonObject { ["messageId"] = "m", ["delta"] = "a" });
        await Task.Delay(100);
        await s.Store.Events.AppendAsync(id, "text", new JsonObject { ["messageId"] = "m", ["delta"] = "b" });
        var next = await waiting;
        Assert.Equal(3, int.Parse(next!.Id!));
        Assert.Equal("b", next.Data!["delta"]!.GetValue<string>());
    }

    [Fact]
    public async Task Sends_a_comment_line_when_nothing_happens()
    {
        await using var s = await StartAsync(commentMs: 30);
        var id = await s.ConversationAsync("ann");
        await using var stream = await s.OpenStreamAsync("ann", id);
        var item = await stream.NextAsync(2000);
        Assert.NotNull(item);
        Assert.NotNull(item!.Comment);
        Assert.Null(item.Event);
    }

    [Fact]
    public async Task Another_person_is_refused_404_an_auditor_may_read_and_a_bad_after_is_400()
    {
        await using var s = await StartAsync();
        var id = await s.ConversationAsync("ann");
        Assert.Equal(404, (await s.GetAsync("dan", $"/conversations/{id}/events")).Code);
        Assert.Equal(400, (await s.GetAsync("ann", $"/conversations/{id}/events?after=-1")).Code);
        var bad = await s.GetAsync("ann", $"/conversations/{id}/events?after=x");
        Assert.Equal(400, bad.Code);
        Assert.Equal("bad_request", bad.Error);
        Assert.Equal("after", bad.Body["field"]!.GetValue<string>());
        await using var audit = await s.OpenStreamAsync("bob", id);
        Assert.Equal(200, (int)audit.Status);
    }

    [Fact]
    public async Task The_turn_completes_with_no_client_connected_and_a_client_that_arrives_later_reads_all_of_it()
    {
        await using var s = await StartAsync([S(T("quiet"), EndStop)]);
        var id = await s.ConversationAsync("ann");
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "hi" })).Code);
        await s.SettledAsync(id);
        Assert.Equal("idle", (await s.Store.Conversations.GetAsync(id))!.Status);
        Assert.Equal(["turn", "text", "done"], (await s.Store.Events.AfterAsync(id, 0, 100)).Select(e => e.Type));
        await using var stream = await s.OpenStreamAsync("ann", id);
        Assert.Equal(["turn", "text", "done"], (await UntilDoneAsync(stream)).Select(e => e.Event));
    }

    [Fact]
    public async Task A_message_during_a_turn_is_409_turn_running_and_the_second_decision_on_one_approval_is_409_approval_stale()
    {
        await using var s = await StartAsync([S(Call("c1", "t_slow"), EndCalls), S(Call("c2", "t_change", new JsonObject { ["v"] = "1" }), EndCalls), S(T("ok"), EndStop)]);
        var id = await s.ConversationAsync("ann");
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "go" })).Code);
        await s.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var busy = await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "again" });
        Assert.Equal((409, "turn_running"), (busy.Code, busy.Error));
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/stop")).Code);
        await s.SettledAsync(id);
        // a fresh turn that waits for an approval
        await s.SayAsync("ann", id, "change");
        var approval = (await s.GetAsync("ann", $"/conversations/{id}")).Body["approvals"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{approval}", new JsonObject { ["decision"] = "approve" })).Code);
        var again = await s.PostAsync("ann", $"/conversations/{id}/approvals/{approval}", new JsonObject { ["decision"] = "approve" });
        Assert.Equal((409, "approval_stale"), (again.Code, again.Error));
        await s.SettledAsync(id);
    }

    [Fact]
    public async Task Carries_the_events_the_API_contract_names_including_restarting_approval_decided_expired_and_done_interrupted()
    {
        await using var s = await StartAsync();
        var id = await s.ConversationAsync("ann");
        await s.Store.Events.AppendAsync(id, "restarting", new JsonObject());
        await s.Store.Events.AppendAsync(id, "approval-decided", new JsonObject { ["approvalId"] = "a", ["status"] = "expired" });
        await s.Store.Events.AppendAsync(id, "done", new JsonObject { ["status"] = "error", ["code"] = "interrupted" });
        await using var stream = await s.OpenStreamAsync("ann", id);
        var seen = new[] { await stream.EventAsync(), await stream.EventAsync(), await stream.EventAsync() };
        Assert.Equal(["restarting", "approval-decided", "done"], seen.Select(e => e!.Event));
        Assert.Equal("expired", seen[1]!.Data!["status"]!.GetValue<string>());
        Assert.Equal("interrupted", seen[2]!.Data!["code"]!.GetValue<string>());
    }

    // ---- the shutdown ------------------------------------------------------------------------------------------------------------------------------

    private static async Task<(AiApiHost Host, string Id, AiSse Stream)> RunningTurnAsync()
    {
        var s = await StartAsync([S(Call("c1", "t_slow"), EndCalls), S(T("never"), EndStop)], graceMs: 200, forceMs: 200);
        var id = await s.ConversationAsync("ann");
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "go" })).Code);
        await s.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stream = await s.OpenStreamAsync("ann", id);
        // the turn started, the tool is running: the stream has what happened so far
        Assert.Equal("turn", (await stream.EventAsync())!.Event);
        return (s, id, stream);
    }

    private static async Task<List<string?>> ReadToTheEndAsync(AiSse stream, int timeoutMs = 20_000)
    {
        var names = new List<string?>();
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var item = await stream.NextAsync(2000);
            if (item is null) return names;
            if (item.Event is not null) names.Add(item.Event);
        }
        throw new TimeoutException($"the stream did not end: {string.Join(",", names)}");
    }

    [Fact]
    public async Task A_plain_stop_of_the_host_writes_restarting_to_an_open_stream_and_ends_it_and_the_host_stops_while_the_client_is_still_connected()
    {
        var (s, id, stream) = await RunningTurnAsync();
        await using var _ = s;
        await using var __ = stream;
        var stop = Task.Run(() => s.Host.StopAsync());
        var names = await ReadToTheEndAsync(stream);
        await stop.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("restarting", names);
        Assert.DoesNotContain("done", names);
        var stored = (await s.Store.Conversations.GetAsync(id))!;
        Assert.Equal("restarting", stored.Status);
        Assert.Null(stored.OwnerId);
        Assert.Equal(0, s.Service.Runner!.Running().Count);
    }

    [Fact]
    public async Task A_stop_that_starts_with_the_applications_lifetime_ends_the_stream_before_the_host_itself_is_asked_to_stop()
    {
        var (s, id, stream) = await RunningTurnAsync();
        await using var _ = s;
        await using var __ = stream;
        // what a restart of the server does: it asks the application to stop, then the web server drains its connections
        s.Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var names = await ReadToTheEndAsync(stream);
        Assert.Contains("restarting", names);
        Assert.Equal("restarting", (await s.Store.Conversations.GetAsync(id))!.Status);
    }

    [Fact]
    public async Task A_host_without_a_tool_service_still_ends_an_open_stream_when_the_application_stops()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Mode = AiServerMode.Open, NoTools = true, Kestrel = true });
        Assert.Null(s.Service.Runner);
        var id = await s.ConversationAsync("anonymous");
        await s.Store.Events.AppendAsync(id, "turn", new JsonObject { ["turnId"] = "t" });
        await using var stream = await s.OpenStreamAsync("anonymous", id);
        Assert.Equal("turn", (await stream.EventAsync())!.Event);
        s.Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Null(await stream.NextAsync(10000));
    }

    [Fact]
    public async Task A_stream_opened_while_the_host_stops_reads_what_is_stored_and_ends()
    {
        await using var s = await StartAsync();
        var id = await s.ConversationAsync("ann");
        await s.Store.Events.AppendAsync(id, "turn", new JsonObject { ["turnId"] = "t" });
        s.Host.Services.GetRequiredService<AiStreams>().CloseAll();
        await using var stream = await s.OpenStreamAsync("ann", id);
        Assert.Equal("turn", (await stream.EventAsync())!.Event);
        Assert.Null(await stream.NextAsync(5000));
    }

    [Fact]
    public async Task A_client_that_leaves_leaves_no_stream_behind()
    {
        await using var s = await StartAsync();
        var id = await s.ConversationAsync("ann");
        var streams = s.Host.Services.GetRequiredService<AiStreams>();
        var stream = await s.OpenStreamAsync("ann", id);
        await EventuallyAsync(() => streams.OpenCount == 1);
        await stream.DisposeAsync();
        await EventuallyAsync(() => streams.OpenCount == 0);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }
}

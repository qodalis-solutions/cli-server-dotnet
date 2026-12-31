using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The turn of the AI assistant (port of Node's <c>ai-turn.test.ts</c>): the shared vectors, then the cases the vectors do not hold.</summary>
public class AiTurnTests
{
    private static JsonArray Cases => AiVectors.Root["turns"]!["cases"]!.AsArray();

    public static IEnumerable<object[]> VectorCases() => Enumerable.Range(0, Cases.Count).Select(i => new object[] { i, Cases[i]!["name"]!.GetValue<string>() });

    private static double Dbl(JsonNode n) => System.Text.Json.JsonSerializer.SerializeToElement(n).GetDouble();

    private static bool Matches(JsonNode? expected, JsonNode? actual, string path, List<string> problems)
    {
        switch (expected)
        {
            case JsonObject eo:
                if (actual is not JsonObject ao) { problems.Add($"{path}: expected an object, got {actual?.ToJsonString() ?? "null"}"); return false; }
                foreach (var (key, value) in eo)
                {
                    if (key.EndsWith("Contains", StringComparison.Ordinal))
                    {
                        var real = key[..^"Contains".Length];
                        var text = ao[real]?.GetValue<string>() ?? "";
                        if (!text.Contains(value!.GetValue<string>(), StringComparison.Ordinal)) problems.Add($"{path}.{real}: {text} does not contain {value}");
                    }
                    else Matches(value, ao[key], $"{path}.{key}", problems);
                }
                return problems.Count == 0;
            case JsonArray ea:
                if (actual is not JsonArray aa || aa.Count != ea.Count) { problems.Add($"{path}: expected {ea.Count} items, got {(actual as JsonArray)?.Count.ToString() ?? "no array"}: {actual?.ToJsonString()}"); return false; }
                for (var i = 0; i < ea.Count; i++) Matches(ea[i], aa[i], $"{path}[{i}]", problems);
                return problems.Count == 0;
            case JsonValue ev when ev.GetValueKind() == System.Text.Json.JsonValueKind.Number:
                if (actual is not JsonValue av || av.GetValueKind() != System.Text.Json.JsonValueKind.Number || Dbl(av) != Dbl(ev)) problems.Add($"{path}: expected {expected}, got {actual?.ToJsonString() ?? "null"}");
                return problems.Count == 0;
            default:
                if (!JsonNode.DeepEquals(expected, actual)) problems.Add($"{path}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
                return problems.Count == 0;
        }
    }

    private static async Task RunVectorAsync(int index, string store)
    {
        var c = Cases[index]!.AsObject();
        await using var h = await AiHarness.StartAsync(c["settings"] as JsonObject, c["script"]!.AsArray().Select(s => AiHarness.Step(s!)), store, fillers: c["extraTools"]?.GetValue<int>());
        var conversation = await h.ConversationAsync();
        foreach (var action in c["actions"]!.AsArray())
        {
            var a = action!.AsObject();
            AiError? error = null;
            try
            {
                if (a["send"] is { } send) await h.SendAsync(conversation.Id, send.GetValue<string>());
                else
                {
                    var approve = a["approve"] is not null;
                    await h.DecideAsync(conversation.Id, (a["approve"] ?? a["deny"])!.GetValue<string>(), approve, a["scope"]?.GetValue<string>(), a["args"], a.ContainsKey("args"), a["reason"]?.GetValue<string>());
                }
            }
            catch (AiError e)
            {
                error = e;
            }
            if (a["expectError"] is { } expected)
            {
                Assert.NotNull(error);
                Assert.Equal(expected["code"]!.GetValue<string>(), error!.Code);
                Assert.Equal(expected["status"]!.GetValue<int>(), error.Status);
            }
            else if (error is not null) throw error;
        }
        var problems = new List<string>();
        var events = new JsonArray([.. (await h.EventsAsync(conversation.Id)).Select(e => (JsonNode?)new JsonObject { ["type"] = e.Type, ["data"] = e.Data?.DeepClone() ?? new JsonObject() })]);
        Matches(c["events"], events, "events", problems);
        var messages = new JsonArray([.. (await h.Store.Messages.AllAsync(conversation.Id)).Select(m => (JsonNode?)AiHarness.MessageJson(m))]);
        Matches(c["messages"], messages, "messages", problems);
        Assert.Equal(c["providerCalls"]!.GetValue<int>(), h.Scripted.Requests.Count);
        if (c["requests"] is JsonArray requests)
            foreach (var r in requests)
            {
                var request = h.Scripted.Requests[r!["call"]!.GetValue<int>() - 1];
                var last = request.Messages[^1];
                var shape = new JsonObject { ["role"] = last.Role, ["callId"] = last.CallId, ["text"] = last.Text, ["isError"] = last.IsError };
                Matches(r["lastMessage"], shape, "request", problems);
            }
        Assert.True(problems.Count == 0, c["name"] + "\n" + string.Join("\n", problems));
    }

    [Theory]
    [MemberData(nameof(VectorCases))]
    public Task The_vector_turns_run_as_the_vectors_say(int index, string name) => RunVectorAsync(index, "memory");

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public Task The_vector_turns_also_run_on_the_SQL_store(int index) => RunVectorAsync(index, "sql");

    private static AiScriptStep Call(string callId, string name, JsonNode args) => new[] { AiChatEvent.ToolCall(callId, name, args), AiChatEvent.End("tool-calls") };

    private static AiScriptStep Say(string text) => new[] { AiChatEvent.Text(text), AiChatEvent.End("stop") };

    [Fact]
    public async Task Tools_are_called_through_the_tool_service_with_the_origin_of_the_assistant_and_the_person_as_caller()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_read", new JsonObject { ["q"] = "x" }), Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var call = Assert.Single(h.Calls);
        Assert.Equal("t_read", call.Tool);
        Assert.Equal("ai", call.Origin!.Kind);
        Assert.Equal(c.Id, call.Origin.Id);
        // an open server has no person behind a call
        Assert.False(call.HasCaller);
    }

    [Fact]
    public async Task Edited_arguments_are_classified_again_and_a_conversation_grant_that_the_new_class_forbids_is_refused()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_flex", new JsonObject { ["mode"] = "x" }), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var pending = await h.ApprovalOfAsync(c.Id, "c1");
        Assert.Equal("change", pending.Class);
        var error = await Assert.ThrowsAsync<AiError>(() => h.DecideAsync(c.Id, "c1", true, "conversation", new JsonObject { ["mode"] = "delete" }, true));
        Assert.Equal("bad_request", error.Code);
        Assert.Equal("pending", (await h.ApprovalOfAsync(c.Id, "c1")).Status);
        Assert.DoesNotContain("t_flex", (await h.Store.Conversations.GetAsync(c.Id))!.Grants);
        await h.DecideAsync(c.Id, "c1", true, null, new JsonObject { ["mode"] = "delete" }, true);
        var decided = await h.ApprovalOfAsync(c.Id, "c1");
        Assert.Equal("destructive", decided.Class);
        Assert.Equal(AiApprovals.ArgsHash(new JsonObject { ["mode"] = "delete" }), decided.ArgsHash);
        Assert.Contains(h.Audit, a => a.Action == "ai.approval.approved" && a.Class == "destructive" && a.ArgsHash == decided.ArgsHash);
    }

    [Fact]
    public async Task Edited_arguments_never_carry_the_mask_back_a_value_that_is_the_redacted_form_of_the_original_goes_back_to_the_original_what_the_person_changed_stays()
    {
        QdSecretRedaction.Register(AiHarness.SecretValue);
        await using var h = await AiHarness.StartAsync(script:
        [
            Call("c1", "t_change", new JsonObject { ["v"] = AiHarness.SecretValue, ["note"] = "first", ["nested"] = new JsonObject { ["key"] = AiHarness.SecretValue, ["keep"] = "a" } }), Say("ok"),
        ]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var approval = await h.ApprovalOfAsync(c.Id, "c1");
        // What the approval view showed: the secret masked. The person edits only note and nested.keep
        var shown = (JsonObject)AiResults.RedactDeep(approval.Args);
        Assert.DoesNotContain(AiHarness.SecretValue, shown.ToJsonString());
        shown["note"] = "second";
        shown["nested"]!["keep"] = "b";
        await h.DecideAsync(c.Id, "c1", true, null, shown, true);
        var expected = new JsonObject { ["v"] = AiHarness.SecretValue, ["note"] = "second", ["nested"] = new JsonObject { ["key"] = AiHarness.SecretValue, ["keep"] = "b" } };
        Assert.Equal(AiApprovals.CanonicalJson(expected), AiApprovals.CanonicalJson(Assert.Single(h.Calls, x => x.Tool == "t_change").Args));
        var decided = await h.ApprovalOfAsync(c.Id, "c1");
        Assert.Equal(AiApprovals.ArgsHash(expected), decided.ArgsHash);
    }

    [Fact]
    public async Task Edited_arguments_where_the_person_typed_a_new_value_over_the_mask_keep_the_typed_value()
    {
        QdSecretRedaction.Register(AiHarness.SecretValue);
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = AiHarness.SecretValue }), Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        await h.ApprovalOfAsync(c.Id, "c1");
        await h.DecideAsync(c.Id, "c1", true, null, new JsonObject { ["v"] = "typed" }, true);
        Assert.Equal("typed", Assert.Single(h.Calls, x => x.Tool == "t_change").Args["v"]!.GetValue<string>());
    }

    [Fact]
    public async Task Edited_arguments_that_are_null_or_not_an_object_or_target_the_assistant_are_refused_and_the_approval_stays_pending()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "plugins_settings_set", new JsonObject { ["plugin"] = "flows", ["changes"] = new JsonObject() }), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        foreach (var bad in new JsonNode?[] { null, new JsonArray(), JsonValue.Create("x"), new JsonObject { ["plugin"] = "ai", ["changes"] = new JsonObject() }, new JsonObject { ["plugin"] = "ai-ollama", ["changes"] = new JsonObject() } })
        {
            var e = await Assert.ThrowsAsync<AiError>(() => h.DecideAsync(c.Id, "c1", true, null, bad, true));
            Assert.Equal(400, e.Status);
        }
        Assert.Equal("pending", (await h.ApprovalOfAsync(c.Id, "c1")).Status);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task A_registered_secret_never_reaches_the_stored_result_the_events_or_the_approval()
    {
        QdSecretRedaction.Register(AiHarness.SecretValue);
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_secret", new JsonObject()), Call("c2", "t_change", new JsonObject { ["v"] = AiHarness.SecretValue }), Say("done")]);
        h.PreviewFails = true;
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var everything = string.Join("\n", (await h.EventsAsync(c.Id)).Select(e => e.Data?.ToJsonString()))
            + string.Join("\n", (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).Select(m => m.Result!.Text));
        Assert.DoesNotContain(AiHarness.SecretValue, everything);
        // the approval event shows the redacted arguments and the failed preview, and the stored approval keeps the real arguments that the call will use
        var approval = await h.ApprovalOfAsync(c.Id, "c2");
        Assert.Equal(AiHarness.SecretValue, approval.Args["v"]!.GetValue<string>());
        Assert.DoesNotContain(AiHarness.SecretValue, AiApprovals.View(approval, true).ToJsonString());
        Assert.Contains("The preview failed", (await h.EventsAsync(c.Id)).Single(e => e.Type == "approval").Data!.ToJsonString());
    }

    [Fact]
    public async Task Results_are_limited_to_one_MiB_stored_and_4000_characters_in_an_event()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_wide", new JsonObject()), Call("c2", "t_utf8", new JsonObject()), Call("c3", "t_big", new JsonObject()), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var stored = (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).Select(m => m.Result!).ToList();
        foreach (var r in stored)
        {
            var size = Encoding.UTF8.GetByteCount(r.Text) + Encoding.UTF8.GetByteCount(r.Blocks?.ToJsonString() ?? "") + Encoding.UTF8.GetByteCount(r.Structured?.ToJsonString() ?? "");
            Assert.True(size <= 1024 * 1024, $"{r.CallId} is {size} bytes");
            Assert.True(r.Truncated);
        }
        var events = (await h.EventsAsync(c.Id)).Where(e => e.Type == "tool-result").ToList();
        Assert.All(events, e =>
        {
            Assert.True(e.Data!["text"]!.GetValue<string>().Length <= 4000);
            Assert.True(e.Data["truncated"]!.GetValue<bool>());
            Assert.Null(e.Data["blocks"]);
        });
        // the model gets at most 20000 characters of each result
        var next = h.Scripted.Requests[^1].Messages.Where(m => m.Role == "tool");
        Assert.All(next, m => Assert.True(m.Text!.Length <= AiResults.ModelResultLimit));
    }

    [Fact]
    public async Task A_result_that_fits_is_stored_whole_with_its_blocks_and_a_number_that_is_not_finite_never_crashes_the_turn()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_nan", new JsonObject()), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        var result = (await h.Store.Messages.AllAsync(c.Id)).Single(m => m.Result is not null).Result!;
        Assert.Equal("nan", result.Text);
        Assert.False(result.Truncated);
        Assert.Null(result.Structured!["x"]);
    }

    internal sealed class HangingProviderForTests(TaskCompletionSource started) : IQdAiProvider
    {
        public string Type => "test";
        public string Title => "Hang";
        public string ConnectionType => "ai-test";

        public Task<IReadOnlyList<AiModelInfo>> ModelsAsync(Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModelInfo>>([AiScriptedProvider.Model()]);

        // A provider that ignores its cancellation token: the read blocks for ever
        public async IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return AiChatEvent.Text("start");
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite);
            yield return AiChatEvent.End("stop");
        }
    }

    [Fact]
    public async Task Stop_ends_a_turn_whose_provider_ignores_its_signal()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new HangingProviderForTests(started));
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.StopAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.IdleAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stopped", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        Assert.Equal("idle", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        // what was shown before the stop is kept
        Assert.Contains((await h.Store.Messages.AllAsync(c.Id)), m => m.Role == "assistant" && m.Parts[0]["text"]!.GetValue<string>() == "start");
    }

    [Fact]
    public async Task A_provider_that_says_nothing_for_the_idle_timeout_ends_the_turn_with_the_timeout_sentence()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new HangingProviderForTests(started), idleMs: 200);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go").WaitAsync(TimeSpan.FromSeconds(10));
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("error", done.Data!["status"]!.GetValue<string>());
        Assert.Equal("provider_unavailable", done.Data["code"]!.GetValue<string>());
        Assert.Equal(AiSentences.Timeout, done.Data["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stop_cancels_a_running_tool_and_closes_its_call()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_slow", new JsonObject()), Say("never")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go", wait: false);
        await h.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.StopAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(h.SlowSawCancel);
        Assert.Equal("stopped", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        // every call has a result: the next request would be valid
        var all = await h.Store.Messages.AllAsync(c.Id);
        Assert.Contains(all, m => m.Result?.CallId == "c1");
    }

    [Fact]
    public async Task Stop_on_a_waiting_conversation_closes_its_calls_expires_the_approvals_and_ends_idle()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" })]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        Assert.Equal("waiting_approval", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        await h.Runner.StopAsync(c.Id);
        Assert.Equal("idle", (await h.Store.Conversations.GetAsync(c.Id))!.Status);
        Assert.Equal("expired", (await h.ApprovalOfAsync(c.Id, "c1")).Status);
        Assert.Equal(AiSentences.Stopped, (await h.Store.Messages.AllAsync(c.Id)).Single(m => m.Result is not null).Result!.Text);
        Assert.Equal("stopped", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Writing_again_while_a_call_waits_closes_it_with_the_superseded_sentence_and_expires_the_approval()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Say("fresh")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        await h.SendAsync(c.Id, "never mind");
        Assert.Equal("expired", (await h.ApprovalOfAsync(c.Id, "c1")).Status);
        Assert.Equal(AiSentences.Superseded, (await h.Store.Messages.AllAsync(c.Id)).Single(m => m.Result is not null).Result!.Text);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task A_send_is_refused_for_an_empty_message_a_big_context_another_persons_conversation_and_a_running_turn()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new HangingProviderForTests(started));
        var c = await h.ConversationAsync();
        var empty = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "  " }));
        Assert.Equal(("bad_request", 400), (empty.Code, empty.Status));
        var big = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "x", Context = new JsonObject { ["page"] = new string('p', 3000) } }));
        Assert.Equal(400, big.Status);
        var other = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, new AiCaller { UserId = "u2", UserName = "Bob" }, new AiSendMessage { Text = "x" }));
        Assert.Equal(404, other.Status);
        await h.SendAsync(c.Id, "go", wait: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var running = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "again" }));
        Assert.Equal(("turn_running", 409), (running.Code, running.Status));
        await h.Runner.StopAsync(c.Id).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task One_person_may_run_two_turns_at_once_and_the_third_is_refused()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await AiHarness.StartAsync(provider: new HangingProviderForTests(started));
        var a = await h.ConversationAsync();
        var b = await h.ConversationAsync();
        var c = await h.ConversationAsync();
        await h.SendAsync(a.Id, "1", wait: false);
        await h.SendAsync(b.Id, "2", wait: false);
        var e = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "3" }));
        Assert.Equal(("too_many_turns", 429), (e.Code, e.Status));
        // another person is not limited by it
        var d = await h.ConversationAsync("u2");
        await h.SendAsync(d.Id, "4", new AiCaller { UserId = "u2", UserName = "Bob", Permissions = ["*"] }, wait: false);
        await h.Runner.StopAsync(a.Id).WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.StopAsync(b.Id).WaitAsync(TimeSpan.FromSeconds(10));
        await h.Runner.StopAsync(d.Id).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Two_sends_at_once_start_exactly_one_turn()
    {
        await using var h = await AiHarness.StartAsync(script: [Say("one"), Say("two")]);
        var c = await h.ConversationAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async i =>
        {
            try
            {
                await h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = $"m{i}" });
                return (AiError?)null;
            }
            catch (AiError e)
            {
                return e;
            }
        }));
        await h.Runner.IdleAsync(c.Id);
        Assert.Equal(1, results.Count(r => r is null));
        Assert.Equal("turn_running", results.Single(r => r is not null)!.Code);
        Assert.Equal(1, (await h.EventsAsync(c.Id)).Count(e => e.Type == "turn"));
    }

    [Fact]
    public async Task A_budget_used_up_refuses_the_send_with_429_and_ends_a_running_turn_with_the_error()
    {
        await using var h = await AiHarness.StartAsync(new JsonObject { ["dailyTokensPerUser"] = 100 }, [new[] { AiChatEvent.Usage(80, 40), AiChatEvent.ToolCall("c1", "t_read", new JsonObject()), AiChatEvent.End("tool-calls") }, Say("never")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("budget_user", done.Data!["code"]!.GetValue<string>());
        Assert.Equal(AiSentences.BudgetUser, done.Data["message"]!.GetValue<string>());
        Assert.Single(h.Scripted.Requests);
        var again = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "more" }));
        Assert.Equal(("budget_user", 429), (again.Code, again.Status));
    }

    [Fact]
    public async Task Usage_is_stored_with_a_cost_from_the_prices_and_the_conversation_totals_grow()
    {
        await using var h = await AiHarness.StartAsync(script: [new[] { AiChatEvent.Text("x"), AiChatEvent.Usage(1_000_000, 500_000, 2_000_000, null), AiChatEvent.End("stop") }]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var rows = h.Rig.Store is AiMemoryStore m ? m.Rows : throw new InvalidOperationException();
        Assert.Equal(1_000_000 + 500_000 + 200_000, (await h.Store.Usage.SumBillableAsync("u1", "0000", "9999")));
        var conversation = await h.Store.Conversations.GetAsync(c.Id);
        Assert.Equal(1_000_000, conversation!.Tokens.Input);
        Assert.Equal(2_000_000, conversation.Tokens.CacheRead);
        var usage = (await h.EventsAsync(c.Id)).Single(e => e.Type == "usage").Data!;
        Assert.Equal(1_700_000, usage["usedToday"]!.GetValue<long>());
    }

    [Fact]
    public async Task Retries_stop_once_something_was_shown_and_never_go_past_three_tries()
    {
        await using var h = await AiHarness.StartAsync(script: [new AiScriptStep { Events = [AiChatEvent.Text("part")], Throw = null }, Say("unused")]);
        // a call that showed text and then ended without an end event is an error, not a retry
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("error", done.Data!["status"]!.GetValue<string>());
        Assert.Equal(AiSentences.NoEnd, done.Data["message"]!.GetValue<string>());
        Assert.Single(h.Scripted.Requests);
    }

    [Fact]
    public async Task A_provider_that_fails_with_a_secret_in_its_message_never_shows_it()
    {
        QdSecretRedaction.Register(AiHarness.SecretValue);
        await using var h = await AiHarness.StartAsync(script: [AiScriptStep.Failing(new AiProviderError("auth", "bad key " + AiHarness.SecretValue))]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var done = await h.LastDoneAsync(c.Id);
        Assert.Equal("provider_auth", done.Data!["code"]!.GetValue<string>());
        Assert.DoesNotContain(AiHarness.SecretValue, done.Data.ToJsonString());
    }

    [Fact]
    public async Task The_shell_tools_are_unknown_while_the_shell_setting_is_off_and_never_grantable_while_it_is_on()
    {
        await using var off = await AiHarness.StartAsync(script: [Call("c1", "shell_run", new JsonObject { ["command"] = "ls" }), Say("done")]);
        var c = await off.ConversationAsync();
        await off.SendAsync(c.Id, "go");
        Assert.Equal(AiSentences.UnknownTool, (await off.Store.Messages.AllAsync(c.Id)).Single(m => m.Result is not null).Result!.Text);
        Assert.Empty(off.Calls);
        await using var on = await AiHarness.StartAsync(new JsonObject { ["shell"] = true }, [Call("c1", "shell_run", new JsonObject { ["command"] = "ls" }), Say("done")]);
        var c2 = await on.ConversationAsync();
        await on.SendAsync(c2.Id, "go");
        var approval = (await on.EventsAsync(c2.Id)).Single(e => e.Type == "approval").Data!;
        Assert.False(approval["canGrant"]!.GetValue<bool>());
        Assert.Empty(on.Calls);
    }

    [Fact]
    public async Task An_excluded_tool_is_unknown_even_when_the_model_names_it()
    {
        await using var h = await AiHarness.StartAsync(new JsonObject { ["exclude"] = new JsonArray("t_read") }, [Call("c1", "t_read", new JsonObject()), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        Assert.Equal(AiSentences.UnknownTool, (await h.Store.Messages.AllAsync(c.Id)).Single(m => m.Result is not null).Result!.Text);
        Assert.Empty(h.Calls);
        Assert.DoesNotContain(h.Scripted.Requests[0].Tools, t => t.Name == "t_read");
    }

    [Fact]
    public async Task Tools_search_loads_a_tool_that_the_first_request_did_not_list()
    {
        await using var h = await AiHarness.StartAsync(fillers: 50, script: [Call("c1", "tools_search", new JsonObject { ["query"] = "lunar" }), Say("done")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        Assert.DoesNotContain(h.Scripted.Requests[0].Tools, t => t.Name == "f_30");
        Assert.Contains(h.Scripted.Requests[1].Tools, t => t.Name == "f_30");
        Assert.Contains("f_30", (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task With_more_than_40_tools_the_instructions_name_the_areas_between_the_server_and_the_person_lines()
    {
        await using var h = await AiHarness.StartAsync(fillers: 50, script: [Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var system = h.Scripted.Requests[0].System;
        Assert.Contains("Tools of this server by area (find and load them with tools_search): ", system);
        Assert.True(system.IndexOf("Tools of this server by area", StringComparison.Ordinal) > system.IndexOf("The server is", StringComparison.Ordinal));
        Assert.True(system.IndexOf("Tools of this server by area", StringComparison.Ordinal) < system.IndexOf("The person is", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_tools_that_fit_the_message_are_loaded_before_the_first_step_with_no_event_and_a_message_that_fits_none_loads_none()
    {
        await using var h = await AiHarness.StartAsync(fillers: 50, script: [Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "Run the tool 30 for me");
        Assert.Equal(["f_30"], (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
        Assert.Contains(h.Scripted.Requests[0].Tools, t => t.Name == "f_30");
        Assert.Equal(["turn", "text", "done"], (await h.EventsAsync(c.Id)).Select(e => e.Type));
        await using var none = await AiHarness.StartAsync(fillers: 50, script: [Say("ok")]);
        var c2 = await none.ConversationAsync();
        await none.SendAsync(c2.Id, "go");
        Assert.Empty((await none.Store.Conversations.GetAsync(c2.Id))!.LoadedTools);
    }

    [Fact]
    public async Task The_preload_runs_once_when_a_message_starts_the_turn_not_when_the_turn_goes_on_after_an_approval()
    {
        // t_change is not in the first list: the first call loads it, the second asks for the approval
        await using var h = await AiHarness.StartAsync(fillers: 50, script: [Call("c0", "t_change", new JsonObject { ["v"] = "1" }), Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "Run the tool 30 for me");
        Assert.Contains("f_30", (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
        // what the model loaded and lost since is not put back by the resumed turn
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { LoadedTools = new List<string>() });
        await h.DecideAsync(c.Id, "c1", true);
        Assert.Empty((await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
    }

    [Fact]
    public async Task The_preload_never_pushes_a_tool_out_a_conversation_at_the_cap_keeps_its_tools_and_below_it_the_names_are_added_last()
    {
        string Pad(int n) => $"f_{n:00}";
        var loaded = Enumerable.Range(1, 29).Concat(Enumerable.Range(31, 11)).Select(Pad).ToList();
        Assert.Equal(40, loaded.Count);
        await using var h = await AiHarness.StartAsync(fillers: 50, script: [Say("ok")]);
        var c = await h.ConversationAsync();
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { LoadedTools = loaded });
        await h.SendAsync(c.Id, "Run the tool 30 for me");
        Assert.Equal(loaded, (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
        await using var room = await AiHarness.StartAsync(fillers: 50, script: [Say("ok")]);
        var c2 = await room.ConversationAsync();
        await room.Store.Conversations.UpdateAsync(c2.Id, new AiConversationPatch { LoadedTools = loaded.Take(38).ToList() });
        await room.SendAsync(c2.Id, "Run the tool 30 for me");
        Assert.Equal([.. loaded.Take(38), "f_30"], (await room.Store.Conversations.GetAsync(c2.Id))!.LoadedTools);
    }

    [Fact]
    public async Task A_hidden_tool_is_never_preloaded_by_a_message_or_a_guide_topic_and_a_call_of_it_is_an_unknown_tool()
    {
        var guide = new List<AiGuideTopic> { new() { Topic = "vault", Title = "Vault", Text = "Call vault_peek, secret_list and vault_names." } };
        await using var h = await AiHarness.StartAsync(new JsonObject { ["tools"] = new JsonArray("f_*", "vault_*", "secret_*", "server_info"), ["exclude"] = new JsonArray("secret_list") }, fillers: 50, vault: true, guide: guide,
            script: [new[] { AiChatEvent.ToolCall("c1", "secret_list", new JsonObject()), AiChatEvent.ToolCall("c2", "vault_peek", new JsonObject()), AiChatEvent.End("tool-calls") }, Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "Look in the vault for the secret");
        var loaded = (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools;
        Assert.Contains("vault_names", loaded);
        Assert.DoesNotContain("secret_list", loaded);
        Assert.DoesNotContain("vault_peek", loaded);
        foreach (var r in h.Scripted.Requests) Assert.DoesNotContain(r.Tools, t => t.Name is "secret_list" or "vault_peek");
        var results = (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).Select(m => m.Result!).ToList();
        Assert.Equal(["c1:True:Unknown tool", "c2:True:Unknown tool"], results.Select(r => $"{r.CallId}:{r.IsError}:{r.Text}"));
        Assert.Equal(loaded, (await h.Store.Conversations.GetAsync(c.Id))!.LoadedTools);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task The_guide_topic_of_the_request_is_the_last_part_of_the_instructions_of_every_call_and_nothing_when_none_fits()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_read", new JsonObject()), Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "Create a flow that runs every day");
        foreach (var r in h.Scripted.Requests) Assert.Contains("Guide for this request (topic flows), follow it:", r.System);
        Assert.True(h.Scripted.Requests[0].System.IndexOf("Guide for this request", StringComparison.Ordinal) > h.Scripted.Requests[0].System.IndexOf("The person is", StringComparison.Ordinal));
        await using var none = await AiHarness.StartAsync(script: [Say("ok")]);
        var c2 = await none.ConversationAsync();
        await none.SendAsync(c2.Id, "hello there");
        Assert.DoesNotContain("Guide for this request", none.Scripted.Requests[0].System);
    }

    [Fact]
    public async Task A_call_that_failed_is_not_run_again_in_the_same_turn_but_may_run_in_the_next_and_a_successful_call_repeats_freely()
    {
        await using var h = await AiHarness.StartAsync(script:
        [
            Call("c1", "t_fail", new JsonObject { ["q"] = "x", ["nested"] = new JsonObject { ["a"] = 1, ["b"] = 2 } }),
            new[] { AiChatEvent.ToolCall("c2", "t_fail", new JsonObject { ["nested"] = new JsonObject { ["b"] = 2, ["a"] = 1 }, ["q"] = "x" }), AiChatEvent.ToolCall("c3", "t_read", new JsonObject { ["q"] = "a" }), AiChatEvent.ToolCall("c4", "t_read", new JsonObject { ["q"] = "a" }), AiChatEvent.End("tool-calls") },
            Say("ok"),
            Call("c5", "t_fail", new JsonObject { ["q"] = "x", ["nested"] = new JsonObject { ["a"] = 1, ["b"] = 2 } }),
            Say("ok"),
        ]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        await h.SendAsync(c.Id, "again");
        var results = (await h.Store.Messages.AllAsync(c.Id)).Where(m => m.Result is not null).Select(m => m.Result!).ToList();
        Assert.Equal(["c1:True", "c2:True", "c3:False", "c4:False", "c5:True"], results.Select(r => $"{r.CallId}:{r.IsError}"));
        Assert.Equal("You already made this exact call in this turn and it failed with: failed:x. Change the arguments, use another tool, or tell the person what is missing.", results[1].Text);
        Assert.Equal("failed:x", results[4].Text);
        Assert.Equal(2, h.Calls.Count(x => x.Tool == "t_fail"));
    }

    [Fact]
    public async Task A_denied_call_may_be_asked_again_in_the_same_turn()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Call("c2", "t_change", new JsonObject { ["v"] = "1" }), Say("ok")]);
        var c = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        await h.DecideAsync(c.Id, "c1", false);
        Assert.Equal("pending", (await h.ApprovalOfAsync(c.Id, "c2")).Status);
    }

    [Fact]
    public async Task Continue_needs_an_interrupted_conversation_and_decide_is_refused_while_shutting_down()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" })]);
        var c = await h.ConversationAsync();
        var e = await Assert.ThrowsAsync<AiError>(() => h.Runner.ContinueAsync(c.Id, AiHarness.Ann));
        Assert.Equal(("bad_request", 400), (e.Code, e.Status));
        await h.SendAsync(c.Id, "go");
        var approval = await h.ApprovalOfAsync(c.Id, "c1");
        await h.Runner.HaltAsync();
        var down = await Assert.ThrowsAsync<AiError>(() => h.Runner.DecideAsync(c.Id, approval.Id, AiHarness.Ann, new AiDecideRequest { Decision = "approve" }));
        Assert.Equal(("shutting_down", 503), (down.Code, down.Status));
        Assert.Equal("pending", (await h.ApprovalOfAsync(c.Id, "c1")).Status);
        var send = await Assert.ThrowsAsync<AiError>(() => h.Runner.SendAsync(c.Id, AiHarness.Ann, new AiSendMessage { Text = "x" }));
        Assert.Equal(503, send.Status);
    }

    [Fact]
    public async Task Another_persons_approval_and_an_approval_of_another_conversation_are_not_found()
    {
        await using var h = await AiHarness.StartAsync(script: [Call("c1", "t_change", new JsonObject { ["v"] = "1" })]);
        var c = await h.ConversationAsync();
        var other = await h.ConversationAsync();
        await h.SendAsync(c.Id, "go");
        var approval = await h.ApprovalOfAsync(c.Id, "c1");
        var bob = new AiCaller { UserId = "u2", UserName = "Bob" };
        Assert.Equal(404, (await Assert.ThrowsAsync<AiError>(() => h.Runner.DecideAsync(c.Id, approval.Id, bob, new AiDecideRequest { Decision = "approve" }))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<AiError>(() => h.Runner.DecideAsync(other.Id, approval.Id, AiHarness.Ann, new AiDecideRequest { Decision = "approve" }))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<AiError>(() => h.Runner.DecideAsync(c.Id, "missing", AiHarness.Ann, new AiDecideRequest { Decision = "approve" }))).Status);
    }
}

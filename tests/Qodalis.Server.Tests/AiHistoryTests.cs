using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Ai;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>History fitting (spec 4.7) and the title of a conversation (4.3 step 6): the pure step, then the turn that uses it (port of Node's <c>ai-history.test.ts</c>).</summary>
public sealed class AiHistoryTests
{
    private static int _index;

    private static JsonObject Text(string t) => new() { ["kind"] = "text", ["text"] = t };

    private static AiStoredMessage User(string t) => new() { Id = $"m{_index}", ConversationId = "c", Index = _index++, Role = "user", Parts = [Text(t)], CreatedAt = "2026-01-01T00:00:00.000Z" };

    private static AiStoredMessage Assistant(string t, params (string CallId, string Name)[] calls) => new()
    {
        Id = $"m{_index}", ConversationId = "c", Index = _index++, Role = "assistant", CreatedAt = "2026-01-01T00:00:00.000Z",
        Parts = [Text(t), .. calls.Select(c => new JsonObject { ["kind"] = "tool-call", ["callId"] = c.CallId, ["name"] = c.Name, ["args"] = new JsonObject() })],
    };

    private static AiStoredMessage Result(string callId, string t) => new()
    {
        Id = $"m{_index}", ConversationId = "c", Index = _index++, Role = "tool", Parts = [], Result = new AiToolResult { CallId = callId, Text = t }, CreatedAt = "2026-01-01T00:00:00.000Z",
    };

    private static string Long(int n, string c = "x") => string.Concat(Enumerable.Repeat(c, n * 4));

    /// <summary>Four turns of about 300 tokens each; the second has a tool call and its result.</summary>
    private static List<AiStoredMessage> Conversation()
    {
        _index = 0;
        return
        [
            User(Long(100, "a")), Assistant(Long(200, "A")),
            User(Long(50, "b")), Assistant(Long(50, "B"), ("k1", "t_read")), Result("k1", Long(100, "R")), Assistant(Long(100, "C")),
            User(Long(100, "c")), Assistant(Long(200, "D")),
            User(Long(100, "d")), Assistant(Long(200, "E")),
        ];
    }

    private static string FirstText(AiMessage m) => m.Parts![0]["text"]!.GetValue<string>();

    [Fact]
    public async Task Under_70_percent_of_the_window_the_messages_pass_unchanged_and_nothing_is_summarised()
    {
        var called = 0;
        var fitted = await AiHistory.FitAsync(new AiFitInput { Messages = Conversation(), ContextWindow = 10_000, Summarise = _ => { called++; return Task.FromResult("S"); } });
        Assert.Equal(0, called);
        Assert.Null(fitted.Summary);
        Assert.Null(fitted.SummaryUpTo);
        Assert.Equal(["user", "assistant", "user", "assistant", "tool", "assistant", "user", "assistant", "user", "assistant"], fitted.Messages.Select(m => m.Role));
    }

    [Fact]
    public async Task Over_it_the_oldest_whole_turns_become_one_summary_message_and_summaryUpTo_advances_and_a_tool_call_is_never_parted_from_its_result()
    {
        var messages = Conversation();
        var seen = new List<string>();
        var fitted = await AiHistory.FitAsync(new AiFitInput { Messages = messages, ContextWindow = 1000, Summarise = t => { seen.Add(t); return Task.FromResult("THE SUMMARY"); } });
        Assert.Single(seen);
        Assert.Equal("THE SUMMARY", fitted.Summary);
        Assert.True(fitted.SummaryUpTo >= 1);
        Assert.Equal("user", messages[fitted.SummaryUpTo!.Value + 1].Role);
        Assert.Equal(messages.Count(m => m.Index > fitted.SummaryUpTo), fitted.Messages.Count);
        Assert.Equal("user", fitted.Messages[0].Role);
        Assert.Contains("THE SUMMARY", FirstText(fitted.Messages[0]));
        Assert.Contains("aaaa", seen[0]);
        Assert.DoesNotContain("dddd", seen[0]);
        var callIds = fitted.Messages.Where(m => m.Role == "assistant").SelectMany(m => m.Parts!.Where(p => p["kind"]!.GetValue<string>() == "tool-call").Select(p => p["callId"]!.GetValue<string>())).Order();
        var resultIds = fitted.Messages.Where(m => m.Role == "tool").Select(m => m.CallId!).Order();
        Assert.Equal(callIds, resultIds);
        Assert.Equal("assistant", fitted.Messages[^1].Role);
    }

    [Theory]
    [InlineData(700)]
    [InlineData(900)]
    [InlineData(1200)]
    [InlineData(1500)]
    public async Task A_tool_call_turn_is_summarised_whole_or_kept_whole_whichever_cut_is_chosen(int window)
    {
        var fitted = await AiHistory.FitAsync(new AiFitInput { Messages = Conversation(), ContextWindow = window, Summarise = _ => Task.FromResult("S") });
        var calls = fitted.Messages.Where(m => m.Role == "assistant").SelectMany(m => m.Parts!.Where(p => p["kind"]!.GetValue<string>() == "tool-call")).Count();
        Assert.Equal(calls, fitted.Messages.Count(m => m.Role == "tool"));
    }

    [Fact]
    public async Task An_earlier_summary_stays_in_front_when_under_the_limit_and_is_summarised_again_with_the_new_turns_when_over()
    {
        var messages = Conversation();
        var quiet = await AiHistory.FitAsync(new AiFitInput { Messages = messages, Summary = "EARLIER", SummaryUpTo = 5, ContextWindow = 100_000, Summarise = _ => Task.FromResult("never") });
        Assert.Equal("EARLIER", quiet.Summary);
        Assert.Equal(5, quiet.SummaryUpTo);
        Assert.Equal(4, quiet.Messages.Count);
        Assert.Contains("EARLIER", FirstText(quiet.Messages[0]));
        var transcript = "";
        var loud = await AiHistory.FitAsync(new AiFitInput { Messages = messages, Summary = "EARLIER", SummaryUpTo = 1, ContextWindow = 600, Summarise = t => { transcript = t; return Task.FromResult("LATER"); } });
        Assert.Contains("EARLIER", transcript);
        Assert.Equal("LATER", loud.Summary);
        Assert.True(loud.SummaryUpTo > 1);
    }

    [Fact]
    public async Task A_single_huge_turn_cannot_be_cut_and_nothing_is_summarised()
    {
        _index = 0;
        var one = new List<AiStoredMessage> { User(Long(2000)), Assistant(Long(10)) };
        var called = 0;
        var fitted = await AiHistory.FitAsync(new AiFitInput { Messages = one, ContextWindow = 1000, Summarise = _ => { called++; return Task.FromResult("S"); } });
        Assert.Equal(0, called);
        Assert.Equal(2, fitted.Messages.Count);
    }

    // ---- the turn ----------------------------------------------------------------------------------------------------------------------------------

    private static readonly AiChatEvent EndStop = AiChatEvent.End("stop");

    private static Qodalis.Server.Plugin.Ai.Testing.AiScriptStep S(params AiChatEvent[] events) => events;

    private static IReadOnlyList<AiModelInfo> SmallWindow() => [new() { Id = "test-model", Capabilities = AiTestHelpers.Caps(c => { c.ContextWindow = 1000; c.MaxOutput = 100; }), Listed = "manual" }];

    private static async Task SeedAsync(AiHarness h, string id)
    {
        foreach (var m in Conversation())
        {
            m.ConversationId = id;
            await h.Store.Messages.AppendAsync(m);
        }
    }

    private static async Task<AiConversation> TitledAsync(AiHarness h, string title = "Named already")
    {
        var c = AiTestHelpers.Conversation(x => { x.UserId = "u1"; x.Title = title; x.CreatedAt = AiBudget.Iso(h.Clock); x.UpdatedAt = AiBudget.Iso(h.Clock); });
        await h.Store.Conversations.CreateAsync(c);
        return c;
    }

    [Fact]
    public async Task Over_70_percent_of_the_window_a_summary_made_with_the_small_model_replaces_the_oldest_turns_for_the_request_and_is_stored_with_summaryUpTo()
    {
        await using var h = await AiHarness.StartAsync(completion: true, models: SmallWindow(), script: [S(AiChatEvent.Text("THE SUMMARY"), AiChatEvent.Usage(5, 5), EndStop), S(AiChatEvent.Text("answer"), EndStop)]);
        var c = await TitledAsync(h);
        await SeedAsync(h, c.Id);
        await h.SendAsync(c.Id, "next");
        var requests = h.Scripted.Requests;
        Assert.Equal(2, requests.Count);
        Assert.Contains("THE SUMMARY", FirstText(requests[1].Messages[0]));
        var stored = (await h.Store.Conversations.GetAsync(c.Id))!;
        Assert.Equal("THE SUMMARY", stored.Summary);
        Assert.True(stored.SummaryUpTo >= 1);
        // nothing is deleted: the person still sees every message
        Assert.Equal(10 + 2, (await h.Store.Messages.AllAsync(c.Id)).Count);
        Assert.Contains(((AiMemoryStore)h.Store).Rows, r => r.Purpose == "summary" && r.UserId == "u1");
    }

    [Fact]
    public async Task A_context_too_long_from_the_provider_triggers_the_same_step_once_and_the_call_is_made_again_and_a_second_one_ends_the_turn_with_that_code()
    {
        var tooLong = AiScriptStepOf(new AiProviderError("context_too_long", "too long"));
        await using var h = await AiHarness.StartAsync(completion: true, script: [tooLong, S(AiChatEvent.Text("A SUMMARY"), EndStop), S(AiChatEvent.Text("fine"), EndStop)]);
        var c = await TitledAsync(h);
        await SeedAsync(h, c.Id);
        await h.SendAsync(c.Id, "next");
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        Assert.Equal("A SUMMARY", (await h.Store.Conversations.GetAsync(c.Id))!.Summary);

        await using var twice = await AiHarness.StartAsync(completion: true, script: [tooLong, S(AiChatEvent.Text("S"), EndStop), tooLong]);
        var c2 = await TitledAsync(twice);
        await SeedAsync(twice, c2.Id);
        await twice.SendAsync(c2.Id, "next");
        var done = (await twice.LastDoneAsync(c2.Id)).Data!;
        Assert.Equal(("error", "context_too_long"), (done["status"]!.GetValue<string>(), done["code"]!.GetValue<string>()));
        Assert.Equal(3, twice.Scripted.Requests.Count);
    }

    private static Qodalis.Server.Plugin.Ai.Testing.AiScriptStep AiScriptStepOf(Exception e) => Qodalis.Server.Plugin.Ai.Testing.AiScriptStep.Failing(e);

    [Fact]
    public async Task The_first_completed_turn_makes_a_title_with_the_small_model_a_title_event_the_stored_title_and_a_usage_row_with_purpose_title_and_later_turns_make_none()
    {
        await using var h = await AiHarness.StartAsync(completion: true, smallModel: "test-model",
            script: [S(AiChatEvent.Text("Sure, here is how."), EndStop), S(AiChatEvent.Text("\"Cleaning old flows\""), AiChatEvent.Usage(3, 2), EndStop), S(AiChatEvent.Text("more"), EndStop)]);
        var c = await h.ConversationAsync();
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Title = "" });
        await h.SendAsync(c.Id, "how do I clean up old flows?");
        var events = await h.EventsAsync(c.Id);
        Assert.Equal("Cleaning old flows", events.Single(e => e.Type == "title").Data!["title"]!.GetValue<string>());
        Assert.Equal("Cleaning old flows", (await h.Store.Conversations.GetAsync(c.Id))!.Title);
        Assert.Contains(((AiMemoryStore)h.Store).Rows, r => r.Purpose == "title" && r.UserId == "u1");
        await h.SendAsync(c.Id, "and again");
        Assert.Single((await h.EventsAsync(c.Id)).Where(e => e.Type == "title"));
        Assert.Equal(3, h.Scripted.Requests.Count);
    }

    [Fact]
    public async Task A_title_that_cannot_be_made_leaves_the_turn_completed_and_the_conversation_untitled()
    {
        var down = AiScriptStepOf(new AiProviderError("unavailable", "down"));
        await using var h = await AiHarness.StartAsync(completion: true, script: [S(AiChatEvent.Text("ok"), EndStop), down, down, down]);
        var c = await h.ConversationAsync();
        await h.Store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Title = "" });
        await h.SendAsync(c.Id, "hi");
        Assert.Equal("completed", (await h.LastDoneAsync(c.Id)).Data!["status"]!.GetValue<string>());
        Assert.Equal("", (await h.Store.Conversations.GetAsync(c.Id))!.Title);
    }

    [Theory]
    [InlineData("\"Cleaning old flows\"", "Cleaning old flows")]
    [InlineData("  **Nightly run.**  \nmore lines", "Nightly run")]
    [InlineData("", "")]
    public void The_title_is_the_first_line_without_quotes_or_a_closing_full_stop(string raw, string expected) => Assert.Equal(expected, AiTitles.Clean(raw));

    [Fact]
    public void A_title_over_80_characters_is_cut_with_an_ellipsis() => Assert.Equal(80, AiTitles.Clean(new string('a', 200)).Length);
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Tools;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The pure rules of the AI assistant, run against the shared vectors (sections 4.3, 4.5, 5.1 and 5.2) and the cases of the Node tests that the vectors do not hold.</summary>
public class AiRulesTests
{
    private static JsonObject Section(string name) => AiVectors.Root[name]!.AsObject();

    private static string[] Strings(JsonNode? n) => n is JsonArray a ? [.. a.Select(x => x!.GetValue<string>())] : [];

    public static IEnumerable<object[]> DecisionCases() => Section("approvalDecisions")["cases"]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>() });

    [Theory]
    [MemberData(nameof(DecisionCases))]
    public void The_six_rules_decide_as_the_vectors_say(string name)
    {
        var c = Section("approvalDecisions")["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var d = AiApprovals.Decide(c["tool"]!.GetValue<string>(), c["class"]!.GetValue<string>(), Strings(c["alwaysAsk"]), Strings(c["grants"]));
        Assert.Equal(c["expected"]!["action"]!.GetValue<string>(), d.Action);
        Assert.Equal(c["expected"]!["canGrant"]!.GetValue<bool>(), d.CanGrant);
        // the one function the event and the readers use agrees with the decision
        Assert.Equal(AiApprovals.Decide(c["tool"]!.GetValue<string>(), c["class"]!.GetValue<string>(), Strings(c["alwaysAsk"]), []).CanGrant,
            AiApprovals.CanGrant(c["tool"]!.GetValue<string>(), c["class"]!.GetValue<string>(), Strings(c["alwaysAsk"])));
    }

    [Fact]
    public void The_approval_view_redacts_the_arguments_and_leaves_out_the_hash()
    {
        QdSecretRedaction.Register("sk-view-0123456789-secret");
        var approval = new AiApproval
        {
            Id = "a1", ConversationId = "c1", CallId = "k1", Tool = "t_change", Args = new JsonObject { ["v"] = "key sk-view-0123456789-secret" }, ArgsHash = "hash", Class = "change",
            Preview = new JsonArray(new JsonObject { ["type"] = "text", ["value"] = "Will set x" }), Status = "pending", DecidedBy = "u1",
        };
        var view = AiApprovals.View(approval, true);
        Assert.Equal(["id", "callId", "tool", "args", "class", "preview", "canGrant", "status"], view.Select(p => p.Key));
        Assert.DoesNotContain("sk-view-0123456789-secret", view.ToJsonString());
        Assert.True(view["canGrant"]!.GetValue<bool>());
        approval.Preview = null;
        Assert.False(AiApprovals.View(approval, false).ContainsKey("preview"));
    }

    [Fact]
    public void The_args_hash_matches_the_vectors_and_equal_arguments_hash_equal()
    {
        var h = Section("argsHash");
        foreach (var c in h["cases"]!.AsArray())
        {
            var args = JsonNode.Parse(c!["args"]!.GetValue<string>());
            Assert.Equal(c["canonical"]!.GetValue<string>(), AiApprovals.CanonicalJson(args));
            Assert.Equal(c["sha256"]!.GetValue<string>(), AiApprovals.ArgsHash(args));
        }
        foreach (var pair in h["same"]!.AsArray())
            Assert.Equal(AiApprovals.ArgsHash(JsonNode.Parse(pair![0]!.GetValue<string>())), AiApprovals.ArgsHash(JsonNode.Parse(pair[1]!.GetValue<string>())));
        foreach (var pair in h["different"]!.AsArray())
            Assert.NotEqual(AiApprovals.ArgsHash(JsonNode.Parse(pair![0]!.GetValue<string>())), AiApprovals.ArgsHash(JsonNode.Parse(pair[1]!.GetValue<string>())));
    }

    [Theory]
    [InlineData("1", "1")]
    [InlineData("1.0", "1")]
    [InlineData("-0", "0")]
    [InlineData("0.0", "0")]
    [InlineData("1e21", "1e+21")]
    [InlineData("1E-7", "1e-7")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("123456789012345678901", "123456789012345680000")]
    [InlineData("9007199254740993", "9007199254740992")]
    [InlineData("1.5", "1.5")]
    [InlineData("100", "100")]
    [InlineData("0.1", "0.1")]
    [InlineData("-2.5e-10", "-2.5e-10")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157e+308")]
    public void Numbers_are_printed_as_JavaScript_prints_them(string input, string expected) =>
        Assert.Equal(expected, AiApprovals.CanonicalJson(JsonNode.Parse(input)));

    [Fact]
    public void Keys_sort_by_code_unit_and_strings_escape_like_JSON_stringify()
    {
        var o = new JsonObject { ["b"] = 1, ["B"] = 2, ["é"] = 3, ["a"] = new JsonObject { ["z"] = "\u0001\u2028\"\\", ["y"] = "\ud800" } };
        Assert.Equal("{\"B\":2,\"a\":{\"y\":\"\\ud800\",\"z\":\"\\u0001\u2028\\\"\\\\\"},\"b\":1,\"é\":3}", AiApprovals.CanonicalJson(o));
        // an emoji (a valid pair) stays as it is
        Assert.Equal("\"😀\"", AiApprovals.CanonicalJson(JsonValue.Create("😀")));
    }

    public static IEnumerable<object[]> GuardCases() => Section("ownSettingsGuard")["cases"]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>() });

    [Theory]
    [MemberData(nameof(GuardCases))]
    public void The_own_settings_guard_follows_the_vectors(string name)
    {
        var g = Section("ownSettingsGuard");
        var c = g["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        Assert.Equal(c["expected"]!.GetValue<bool>(), AiGuard.TargetsOwnSettings(c["tool"]!.GetValue<string>(), c["args"]!.AsObject()));
        Assert.Equal(g["message"]!.GetValue<string>(), AiGuard.OwnSettingsMessage);
    }

    [Fact]
    public void An_id_is_ai_or_ai_dash_something_only()
    {
        Assert.False(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["section"] = "aim" }));
        Assert.False(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["section"] = "ai-" }));
        Assert.True(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["section"] = " AI-Foo " }));
        // a trailing newline does not make another id
        Assert.False(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["section"] = "ai\nx" }));
        // non-string arguments are ignored
        Assert.False(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["section"] = 5, ["value"] = JsonValue.Create(true) }));
        // the key part of a path never counts
        Assert.False(AiGuard.TargetsOwnSettings("config_set", new JsonObject { ["value"] = "other.settings.ai 1" }));
    }

    private static List<QdToolInfo> Visible(JsonNode? list) =>
        [.. list!.AsArray().Select(t => t is JsonValue
            ? new QdToolInfo(t.GetValue<string>(), "tool", new JsonObject(), [], null, "p", false)
            : new QdToolInfo(t!["name"]!.GetValue<string>(), $"tool {t["name"]}", new JsonObject(), [], null, t["provider"]?.GetValue<string>() ?? "p", false))];

    [Fact]
    public void The_tool_selection_follows_the_vectors()
    {
        var section = Section("toolList");
        foreach (var c in section["selection"]!.AsArray())
        {
            var loaded = Strings(c!["loaded"]);
            var selected = AiToolList.Select(Visible(c["visible"]), AiBuiltinTools.Tools, c["pagePlugin"]?.GetValue<string>(), loaded);
            Assert.True(Strings(c["expected"]).SequenceEqual(selected.Select(t => t.Name)), c["name"]!.GetValue<string>());
        }
        Assert.Equal(Strings(section["builtin"]), AiBuiltinTools.Names);
        foreach (var t in AiBuiltinTools.Tools)
        {
            Assert.Equal("ai", t.Provider);
            Assert.False(t.HasPreview);
            Assert.True(t.Annotations?.ReadOnlyHint);
        }
    }

    [Fact]
    public void The_list_matching_and_the_filter_follow_the_vectors()
    {
        var section = Section("toolList");
        foreach (var c in section["matches"]!.AsArray())
            Assert.Equal(c!["expected"]!.GetValue<bool>(), AiToolList.Matches(c["name"]!.GetValue<string>(), Strings(c["list"])));
        foreach (var c in section["filter"]!.AsArray())
        {
            var settings = new AiSettings { Tools = Strings(c!["tools"]), Exclude = Strings(c["exclude"]), Shell = c["shell"]!.GetValue<bool>() };
            Assert.True(Strings(c["expected"]).SequenceEqual(AiToolList.FilterVisible(Visible(c["visible"]), settings).Select(t => t.Name)), c["name"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Truncation_follows_the_vectors_for_every_case_and_never_returns_more_than_the_limit()
    {
        foreach (var c in Section("truncation")["cases"]!.AsArray())
        {
            var pattern = c!["input"]!["pattern"]!.GetValue<string>();
            var length = c["input"]!["length"]!.GetValue<int>();
            var text = string.Concat(Enumerable.Range(0, length).Select(i => pattern[i % pattern.Length]));
            var limit = c["limit"]!.GetValue<int>();
            var (cut, truncated) = AiTruncate.Middle(text, limit);
            var expected = c["expected"]!;
            Assert.Equal(expected["truncated"]!.GetValue<bool>(), truncated);
            if (!truncated) { Assert.Equal(text, cut); continue; }
            Assert.Equal(expected["length"]!.GetValue<int>(), cut.Length);
            var marker = $"\n[... {expected["cut"]} characters cut ...]\n";
            var head = expected["headLength"]!.GetValue<int>();
            Assert.Equal(text[..head] + marker + text[^expected["tailLength"]!.GetValue<int>()..], cut);
        }
        for (var length = 61; length < 200; length++)
            Assert.Equal(60, AiTruncate.Middle(new string('x', length), 60).Text.Length);
    }

    [Fact]
    public void Billable_tokens_and_the_day_and_month_ranges_follow_the_vectors()
    {
        var b = Section("budget");
        foreach (var c in b["billable"]!.AsArray())
        {
            var u = c!["usage"]!;
            Assert.Equal(c["expected"]!.GetValue<long>(), AiUsage.Billable(u["input"]!.GetValue<long>(), u["output"]!.GetValue<long>(), u["cacheRead"]!.GetValue<long>(), u["cacheWrite"]!.GetValue<long>()));
        }
        foreach (var c in b["dayRange"]!.AsArray())
        {
            var (from, to) = AiBudget.UtcDayRange(DateTimeOffset.Parse(c!["now"]!.GetValue<string>()));
            Assert.Equal(c["from"]!.GetValue<string>(), AiBudget.Iso(from));
            Assert.Equal(c["to"]!.GetValue<string>(), AiBudget.Iso(to));
        }
        foreach (var c in b["monthRange"]!.AsArray())
        {
            var (from, to) = AiBudget.UtcMonthRange(DateTimeOffset.Parse(c!["now"]!.GetValue<string>()));
            Assert.Equal(c["from"]!.GetValue<string>(), AiBudget.Iso(from));
            Assert.Equal(c["to"]!.GetValue<string>(), AiBudget.Iso(to));
        }
    }

    [Fact]
    public async Task The_budget_problem_checks_the_day_of_the_person_before_the_month_of_the_server()
    {
        using var rig = await AiTestHelpers.Rig.MakeAsync("memory");
        var now = DateTimeOffset.Parse("2026-12-30T10:00:00Z");
        await rig.Store.Usage.AddAsync(new AiUsageRow { UserId = "u1", Purpose = "assistant", ProviderType = "test", Model = "m", Input = 100, Output = 50, At = AiBudget.Iso(now.AddHours(-1)) });
        await rig.Store.Usage.AddAsync(new AiUsageRow { UserId = "u2", Purpose = "assistant", ProviderType = "test", Model = "m", Input = 1000, At = AiBudget.Iso(now.AddDays(-3)) });
        Assert.Null(await AiBudget.ProblemAsync(rig.Store, new AiSettings { DailyTokensPerUser = 151, MonthlyTokens = 0 }, now, "u1"));
        var user = await AiBudget.ProblemAsync(rig.Store, new AiSettings { DailyTokensPerUser = 150, MonthlyTokens = 1 }, now, "u1");
        Assert.Equal("budget_user", user!.Value.Code);
        var server = await AiBudget.ProblemAsync(rig.Store, new AiSettings { DailyTokensPerUser = 0, MonthlyTokens = 1150 }, now, "u3");
        Assert.Equal("budget_server", server!.Value.Code);
        Assert.Null(await AiBudget.ProblemAsync(rig.Store, new AiSettings { DailyTokensPerUser = 0, MonthlyTokens = 0 }, now, "u1"));
    }

    private static QdToolInfo Info(string name, string provider = "x", string? description = null) => new(name, description ?? $"tool {name}", new JsonObject(), [], null, provider, false);

    [Fact]
    public void The_tool_areas_follow_the_vectors()
    {
        foreach (var c in Section("toolList")["areas"]!["cases"]!.AsArray())
            Assert.Equal(c!["expected"]?.GetValue<string>(), AiToolList.ToolAreas([.. c["visible"]!.AsArray().Select(n => Info(n!.GetValue<string>()))]));
    }

    [Fact]
    public void Tools_search_follows_the_vectors()
    {
        var search = Section("toolList")["search"]!;
        var visible = search["tools"]!.AsArray().Select(t => Info(t!["name"]!.GetValue<string>(), t["provider"]!.GetValue<string>(), t["description"]!.GetValue<string>())).ToList();
        foreach (var c in search["cases"]!.AsArray())
        {
            var args = new JsonObject { ["query"] = c!["query"]!.GetValue<string>() };
            if (c["limit"] is { } limit) args["limit"] = limit.GetValue<int>();
            var result = AiBuiltinTools.Run("tools_search", args, visible, []);
            Assert.False(result.IsError);
            Assert.Equal(c["expected"]!["text"]!.GetValue<string>(), result.Text);
            Assert.Equal(c["expected"]!["loaded"]!.AsArray().Select(n => n!.GetValue<string>()), result.Loaded);
        }
    }

    [Fact]
    public void The_preload_follows_the_vectors()
    {
        var preload = Section("toolList")["preload"]!;
        var visible = preload["tools"]!.AsArray().Select(t => new QdToolInfo(t!["name"]!.GetValue<string>(), t["description"]!.GetValue<string>(), new JsonObject(), [],
            t["readOnly"]?.GetValue<bool>() == true ? McpToolAnnotations.ReadOnly : null, t["provider"]!.GetValue<string>(), false)).ToList();
        var guide = preload["guide"]!.AsArray().Select(g => new AiGuideTopic { Topic = g!["topic"]!.GetValue<string>(), Title = g["title"]!.GetValue<string>(), Text = g["text"]!.GetValue<string>() }).ToList();
        foreach (var c in preload["cases"]!.AsArray())
            Assert.True(Strings(c!["expected"]).SequenceEqual(AiBuiltinTools.PreloadNames(c["message"]!.GetValue<string>(), visible, guide)), c["name"]!.GetValue<string>());
    }

    [Fact]
    public void The_guide_topic_pick_follows_the_vectors()
    {
        var pick = Section("guidePick");
        var guide = pick["guide"]!.AsArray().Select(g => new AiGuideTopic { Topic = g!["topic"]!.GetValue<string>(), Title = g["title"]!.GetValue<string>(), Text = g["text"]!.GetValue<string>() }).ToList();
        foreach (var c in pick["cases"]!.AsArray())
            Assert.Equal(c!["expected"]?.GetValue<string>(), AiBuiltinTools.PickGuideTopic(c["message"]!.GetValue<string>(), guide)?.Topic);
    }

    [Fact]
    public void Tool_results_go_to_the_model_as_compact_JSON_and_what_is_stored_stays()
    {
        static AiToolResult R(string text, JsonNode? structured = null) => new() { CallId = "c1", Text = text, Structured = structured };
        var data = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "a" }), ["total"] = 1 };
        var stored = R(data.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), data);
        Assert.Equal("{\"items\":[{\"id\":1,\"name\":\"a\"}],\"total\":1}", AiResults.ModelText(stored));
        Assert.Contains('\n', stored.Text);
        Assert.Equal("[1,2]", AiResults.ModelText(R("[\n  1,\n  2\n]")));
        Assert.Equal("{\"a\":1}", AiResults.ModelText(R("{\n  \"a\": 1\n}")));
        Assert.Equal("plain text", AiResults.ModelText(R("plain text")));
        Assert.Equal("[1, 2]", AiResults.ModelText(R("[1, 2]")));
        Assert.Equal("Found 1 item", AiResults.ModelText(R("Found 1 item", new JsonObject { ["a"] = 1 })));
        Assert.Equal("{\n  broken", AiResults.ModelText(R("{\n  broken")));
        var message = AiHistory.ToModelMessages([new AiStoredMessage { Id = "m", ConversationId = "c", Role = "tool", CreatedAt = AiTestHelpers.At(0), Result = R("[\n  1\n]") }], null);
        Assert.Equal("[1]", message[0].Text);
    }

    [Fact]
    public void The_plugins_of_the_instructions_come_from_plugins_never_from_features()
    {
        Assert.Equal(["ai", "users"], AiInstructions.PluginsOf(new JsonObject { ["features"] = new JsonArray("mcp"), ["plugins"] = new JsonArray("ai", "users") }));
        Assert.Empty(AiInstructions.PluginsOf(new JsonObject { ["features"] = new JsonArray("mcp") }));
    }

    [Fact]
    public void The_built_in_tools_search_tools_and_the_guide()
    {
        var visible = new List<QdToolInfo>
        {
            new("flows_list", "Lists the flows", new JsonObject(), [], null, "flows", false),
            new("files_ls", "Lists the files of a folder", new JsonObject(), [], null, "files", false),
        };
        var found = AiBuiltinTools.Run("tools_search", new JsonObject { ["query"] = "flows" }, visible, AiBuiltinTools.BundledGuide);
        Assert.False(found.IsError);
        Assert.Equal(["flows_list"], found.Loaded);
        Assert.Contains("flows_list: Lists the flows", found.Text);
        var none = AiBuiltinTools.Run("tools_search", new JsonObject { ["query"] = "zzz" }, visible, AiBuiltinTools.BundledGuide);
        Assert.False(none.IsError);
        Assert.Empty(none.Loaded!);
        Assert.True(AiBuiltinTools.Run("tools_search", new JsonObject { ["query"] = " " }, visible, AiBuiltinTools.BundledGuide).IsError);
        Assert.True(AiBuiltinTools.Run("tools_search", new JsonObject { ["query"] = "x", ["limit"] = 0 }, visible, AiBuiltinTools.BundledGuide).IsError);
        Assert.True(AiBuiltinTools.Run("tools_search", new JsonObject { ["query"] = "x", ["limit"] = 1.5 }, visible, AiBuiltinTools.BundledGuide).IsError);
        Assert.True(AiBuiltinTools.BundledGuide.Count > 0);
        var topic = AiBuiltinTools.BundledGuide[0];
        var read = AiBuiltinTools.Run("guide_read", new JsonObject { ["topic"] = topic.Topic }, visible, AiBuiltinTools.BundledGuide);
        Assert.False(read.IsError);
        Assert.Contains(topic.Title, read.Text);
        Assert.True(AiBuiltinTools.Run("guide_read", new JsonObject { ["topic"] = "nope" }, visible, AiBuiltinTools.BundledGuide).IsError);
        Assert.Equal(AiBuiltinTools.MaxLoadedTools, AiBuiltinTools.MergeLoaded(Enumerable.Range(0, 45).Select(i => $"t{i}"), ["x"]).Count);
        Assert.Equal("x", AiBuiltinTools.MergeLoaded(["a", "x"], ["x"])[^1]);
    }

    [Fact]
    public void History_sends_reasoning_and_provider_data_only_to_the_provider_that_made_them_and_cuts_long_results()
    {
        var assistant = new AiStoredMessage
        {
            Id = "m1", ConversationId = "c", Role = "assistant", CreatedAt = AiTestHelpers.At(0),
            Parts = [new JsonObject { ["kind"] = "reasoning", ["text"] = "hm" }, new JsonObject { ["kind"] = "text", ["text"] = "ok" }],
            ProviderData = new AiProviderData { Type = "anthropic", Data = new JsonObject { ["sig"] = "x" } },
        };
        var tool = new AiStoredMessage { Id = "m2", ConversationId = "c", Role = "tool", CreatedAt = AiTestHelpers.At(0), Result = new AiToolResult { CallId = "k", Text = new string('a', 30_000) } };
        var same = AiHistory.ToModelMessages([assistant, tool], "anthropic");
        Assert.Equal(2, same[0].Parts!.Count);
        Assert.NotNull(same[0].ProviderData);
        Assert.Equal(AiResults.ModelResultLimit, same[1].Text!.Length);
        var other = AiHistory.ToModelMessages([assistant], "openai");
        Assert.Single(other[0].Parts!);
        Assert.Null(other[0].ProviderData);
    }
}

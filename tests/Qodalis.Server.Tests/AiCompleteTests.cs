using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Security;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The service <c>ai</c> for other plugins (spec 4.4): <c>CompleteAsync</c> and <c>Capabilities</c> (port of Node's <c>ai-complete.test.ts</c>).</summary>
public sealed class AiCompleteTests
{
    private static readonly AiChatEvent EndStop = AiChatEvent.End("stop");

    private static Qodalis.Server.Plugin.Ai.Testing.AiScriptStep S(params AiChatEvent[] events) => events;
    private static readonly QdPrincipal Ann = new("ann-id", "ann", ["ai:use"], null, null);
    private static readonly JsonObject Schema = new() { ["type"] = "object", ["properties"] = new JsonObject { ["n"] = new JsonObject { ["type"] = "number" } }, ["required"] = new JsonArray("n") };

    private static IReadOnlyList<AiModelInfo> Plain(Action<AiCapabilities>? change = null) =>
        [new() { Id = "test-model", Capabilities = AiTestHelpers.Caps(c => { c.Images = false; c.Files = false; c.StructuredOutput = false; c.ContextWindow = 100_000; c.MaxOutput = 4000; change?.Invoke(c); }), Listed = "manual" }];

    private static AiService ServiceOf(AiHarness h)
    {
        var service = new AiService(h.Runner.Deps.Providers, () => h.Settings);
        service.Bind(h.Completion!);
        return service;
    }

    private static Task<IReadOnlyList<AiUsageDayModel>> Rows(AiHarness h, string user = "ann-id") => h.Store.Usage.ByDayModelAsync(user, "2000-01-01", "2100-01-01");

    [Fact]
    public async Task Returns_the_text_and_the_usage_writes_a_usage_row_with_the_callers_purpose_and_the_callers_user()
    {
        await using var h = await AiHarness.StartAsync(completion: true, script: [S(AiChatEvent.Text("Hel"), AiChatEvent.Text("lo"), AiChatEvent.Usage(10, 4), EndStop)]);
        var service = ServiceOf(h);
        await service.RefreshAsync();
        var done = await service.CompleteAsync(new AiCompleteRequest { Purpose = "tasks.summary", System = "Be brief", Prompt = "Say hello" }, Ann);
        Assert.Equal("Hello", done.Text);
        Assert.Equal((10, 4, 0, 0), (done.Usage.Input, done.Usage.Output, done.Usage.CacheRead, done.Usage.CacheWrite));
        var request = h.Scripted.Requests[0];
        Assert.Equal("Be brief", request.System);
        Assert.Empty(request.Tools);
        Assert.Equal("Say hello", request.Messages.Single().Parts![0]["text"]!.GetValue<string>());
        var row = (await Rows(h)).Single();
        Assert.Equal((10, 4, "test-model"), (row.Input, row.Output, row.Model));
        var written = ((AiMemoryStore)h.Store).Rows.Where(r => r.Purpose == "tasks.summary" && r.UserId == "ann-id").ToList();
        Assert.Single(written);
    }

    [Fact]
    public async Task Counts_against_the_callers_budget_the_call_after_the_days_tokens_are_used_is_refused_429_budget_user_and_another_person_is_not_blocked()
    {
        await using var h = await AiHarness.StartAsync(settings: new JsonObject { ["dailyTokensPerUser"] = 100 }, completion: true,
            script: [S(AiChatEvent.Text("a"), AiChatEvent.Usage(80, 30), EndStop), S(AiChatEvent.Text("b"), EndStop)]);
        var service = ServiceOf(h);
        await service.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "one" }, Ann);
        var refused = await Assert.ThrowsAsync<AiError>(() => service.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "two" }, Ann));
        Assert.Equal(("budget_user", 429), (refused.Code, refused.Status));
        Assert.Single(h.Scripted.Requests);
        var dan = await service.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "three" }, new QdPrincipal("dan-id", "dan", ["ai:use"], null, null));
        Assert.Equal("b", dan.Text);
    }

    [Fact]
    public async Task With_a_schema_on_a_model_without_structuredOutput_an_invalid_first_answer_causes_exactly_one_repair_call()
    {
        await using var h = await AiHarness.StartAsync(completion: true, models: Plain(), script: [S(AiChatEvent.Text("here you go: nope"), EndStop), S(AiChatEvent.Text("{\"n\": 7}"), EndStop)]);
        var done = await ServiceOf(h).CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "give n", Schema = Schema }, Ann);
        Assert.Equal(7, done.Structured!["n"]!.GetValue<int>());
        Assert.Equal(2, h.Scripted.Requests.Count);
        Assert.Contains("\"required\"", h.Scripted.Requests[0].System);
        Assert.Null(h.Scripted.Requests[0].ResponseSchema);
        Assert.Contains("nope", AiJson.Serialize(h.Scripted.Requests[1].Messages));
    }

    [Fact]
    public async Task A_valid_first_answer_is_one_call_and_a_repair_that_is_still_invalid_is_an_error_not_a_third_call()
    {
        await using var good = await AiHarness.StartAsync(completion: true, models: Plain(), script: [S(AiChatEvent.Text("{\"n\": 1}"), EndStop)]);
        Assert.Equal(1, (await ServiceOf(good).CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x", Schema = Schema }, Ann)).Structured!["n"]!.GetValue<int>());
        Assert.Single(good.Scripted.Requests);
        await using var bad = await AiHarness.StartAsync(completion: true, models: Plain(), script: [S(AiChatEvent.Text("{\"n\": \"a\"}"), EndStop), S(AiChatEvent.Text("{\"n\": \"b\"}"), EndStop), S(AiChatEvent.Text("{\"n\": 3}"), EndStop)]);
        var failure = await Assert.ThrowsAsync<AiError>(() => ServiceOf(bad).CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x", Schema = Schema }, Ann));
        Assert.Equal("invalid_output", failure.Code);
        Assert.Equal(2, bad.Scripted.Requests.Count);
    }

    [Fact]
    public async Task With_structuredOutput_the_schema_goes_to_the_provider_and_there_is_no_repair()
    {
        await using var h = await AiHarness.StartAsync(completion: true, models: Plain(c => c.StructuredOutput = true), script: [S(AiChatEvent.Text("{\"n\": 2}"), EndStop)]);
        var done = await ServiceOf(h).CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x", Schema = Schema }, Ann);
        Assert.Equal(2, done.Structured!["n"]!.GetValue<int>());
        Assert.Equal(Schema.ToJsonString(), h.Scripted.Requests[0].ResponseSchema!.ToJsonString());
    }

    [Fact]
    public async Task A_request_that_needs_images_on_a_model_without_them_throws_AiCapabilityError_naming_images_before_any_call()
    {
        await using var h = await AiHarness.StartAsync(completion: true, models: Plain());
        var messages = new List<AiMessage> { new() { Role = "user", Parts = [new JsonObject { ["kind"] = "image", ["mediaType"] = "image/png", ["data"] = "AAAA" }] } };
        var failure = await Assert.ThrowsAsync<AiCapabilityError>(() => ServiceOf(h).CompleteAsync(new AiCompleteRequest { Purpose = "p", Messages = messages }, Ann));
        Assert.Equal("images", failure.Capability);
        Assert.Contains("images", failure.Message);
        Assert.Empty(h.Scripted.Requests);
    }

    [Fact]
    public async Task Model_small_uses_the_small_model_setting_else_the_assistant_model()
    {
        await using var h = await AiHarness.StartAsync(completion: true, smallModel: "tiny", script: [S(AiChatEvent.Text("a"), EndStop), S(AiChatEvent.Text("b"), EndStop)]);
        var service = ServiceOf(h);
        await service.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x", Model = "small" }, Ann);
        await service.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x", Model = "assistant" }, Ann);
        Assert.Equal(["tiny", "test-model"], h.Scripted.Requests.Select(r => r.Model));
    }

    [Fact]
    public async Task Capabilities_are_those_of_the_model_of_the_settings_once_configured_and_null_when_the_plugin_is_not_configured()
    {
        await using var h = await AiHarness.StartAsync(completion: true, models: Plain(c => c.Images = true));
        var service = ServiceOf(h);
        Assert.True(service.Capabilities()!.Images);
        Assert.True(service.Capabilities("assistant")!.Tools);
        h.Settings = AiHarness.DefaultSettings(new JsonObject(), []);
        // no model: not configured
        var none = new AiService(h.Runner.Deps.Providers, () => new AiSettings());
        var empty = new AiCompletion(() => h.Store, h.Runner.Deps.Providers, () => new AiSettings(), () => AiTestHelpers.Connection());
        none.Bind(empty);
        Assert.Null(none.Capabilities());
        var failure = await Assert.ThrowsAsync<AiError>(() => none.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x" }, Ann));
        Assert.Equal("not_configured", failure.Code);
        // a service nobody bound says the same
        var unbound = new AiService(h.Runner.Deps.Providers, () => new AiSettings());
        Assert.Null(unbound.Capabilities());
        Assert.Equal("not_configured", (await Assert.ThrowsAsync<AiError>(() => unbound.CompleteAsync(new AiCompleteRequest { Purpose = "p", Prompt = "x" }, Ann))).Code);
    }

    [Theory]
    [InlineData("""{"type":"object","required":["a"]}""", """{}""", "$: missing a")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"integer"}}}""", """{"a":1.5}""", "$.a: expected integer, got number")]
    [InlineData("""{"type":"array","items":{"type":"string"},"minItems":2}""", """["x"]""", "$: fewer than 2 items")]
    [InlineData("""{"enum":["a","b"]}""", "\"c\"", "$: not one of the allowed values")]
    [InlineData("""{"type":"object","additionalProperties":false,"properties":{"a":{}}}""", """{"b":1}""", "$: unexpected b")]
    [InlineData("""{"type":"number","maximum":5}""", "9", "$: above 5")]
    [InlineData("""{"type":"string","minLength":3}""", "\"ab\"", "$: shorter than 3")]
    [InlineData("""{"type":["string","null"]}""", "null", null)]
    public void The_schema_check_names_the_first_problem(string schema, string value, string? expected) =>
        Assert.Equal(expected, AiJsonSchema.Problem(JsonNode.Parse(schema), JsonNode.Parse(value)));
}

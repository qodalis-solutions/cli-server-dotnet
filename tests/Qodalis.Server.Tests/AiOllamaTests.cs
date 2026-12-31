using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Ollama;
using Qodalis.Server.Plugins;
using Xunit;
using static Qodalis.Server.Tests.AiProviderTestKit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The Ollama provider (port of Node's <c>ai-ollama.test.ts</c>): the shared vectors <c>providers.ollama</c> (no network), the HTTP side with a fake handler (show before chat, the context size, think), the
/// timeouts and the stop, what an error may say, the models, the tester and the entry point.
/// </summary>
[Collection(AiTimingCollection.Name)]
public class AiOllamaTests
{
    private const string Key = "ollama-TEST-SECRET-KEY-0123456789";
    private const string Base = "http://localhost:11434";

    private static QdResolvedConnection Conn(JsonObject? extra = null)
    {
        var settings = new JsonObject();
        if (extra is not null) foreach (var (k, v) in extra) settings[k] = v?.DeepClone();
        return AiProviderTestKit.Connection("ollama", settings);
    }

    private static AiChatRequest Req(Action<AiChatRequest>? change = null)
    {
        var r = new AiChatRequest
        {
            Model = "llama3.2", System = "sys", Tools = [], MaxOutputTokens = 100,
            Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = "hi" }] }],
        };
        change?.Invoke(r);
        return r;
    }

    private sealed class Timing
    {
        public int HeadersMs { get; set; } = 300_000;
        public int IdleMs { get; set; } = 300_000;
        public int ListingMs { get; set; } = 15_000;
    }

    private static OllamaProvider Provider(HttpMessageHandler handler, Action<Timing>? tune = null)
    {
        var t = new Timing();
        tune?.Invoke(t);
        return new OllamaProvider(new AiHttpOptions
        {
            Handler = handler, HeadersTimeout = TimeSpan.FromMilliseconds(t.HeadersMs), BodyIdleTimeout = TimeSpan.FromMilliseconds(t.IdleMs), ListingTimeout = TimeSpan.FromMilliseconds(t.ListingMs),
        });
    }

    private static async Task<(List<AiChatEvent> Events, Exception? Error)> Run(OllamaProvider provider, AiChatRequest request, QdResolvedConnection? connection = null, CancellationToken ct = default)
    {
        var events = new List<AiChatEvent>();
        try
        {
            await foreach (var e in provider.ChatAsync(request, connection ?? Conn(), ct)) events.Add(e);
        }
        catch (Exception error)
        {
            return (events, error);
        }
        return (events, null);
    }

    private static JsonNode Show => Case("ollama", "capabilityCases", 1)["show"]!; // llama3.1:8b: tools, context 131072 (32768 sent)

    private static List<string> TextLines() => Case("ollama", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();

    private static JsonNode? TextEvents() => Case("ollama", "streamCases", 0)["events"];

    private static HttpResponseMessage ShowAnswer(JsonNode? show = null) => Json(200, (show ?? Show).ToJsonString());

    private static HttpResponseMessage Ndjson(IEnumerable<string> lines) => Lines(lines, contentType: "application/x-ndjson");

    private static JsonObject CapsJson(AiCapabilities c) => new()
    {
        ["tools"] = c.Tools, ["parallelTools"] = c.ParallelTools, ["streaming"] = c.Streaming, ["images"] = c.Images, ["files"] = c.Files, ["reasoning"] = c.Reasoning,
        ["structuredOutput"] = c.StructuredOutput, ["promptCaching"] = c.PromptCaching, ["contextWindow"] = c.ContextWindow, ["maxOutput"] = c.MaxOutput,
    };

    private static OllamaBodyOptions OptionsOf(JsonNode? o) => new(o?["numCtx"] is JsonValue n ? n.GetValue<long>() : null, o?["think"]?.DeepClone());

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Vectors
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> RequestCases() => Index("ollama", "requestCases");
    public static IEnumerable<object[]> StreamCases() => Index("ollama", "streamCases");
    public static IEnumerable<object[]> CapabilityCases() => Index("ollama", "capabilityCases");
    public static IEnumerable<object[]> ErrorCases() => Index("ollama", "errorCases");

    [Theory]
    [MemberData(nameof(RequestCases))]
    public void Vectors_The_Request_Body(int i, string name)
    {
        var c = Case("ollama", "requestCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        AssertJson(c["body"], OllamaProvider.ToBody(Request(c["request"]), OptionsOf(c["options"])));
        Assert.NotNull(name);
    }

    [Fact]
    public void ToBody_Does_Not_Change_The_Request_It_Is_Given()
    {
        foreach (var c in Cases("ollama", "requestCases"))
        {
            var request = Request(c["request"]);
            var before = AiJson.Serialize(request);
            OllamaProvider.ToBody(request, OptionsOf(c["options"]));
            Assert.Equal(before, AiJson.Serialize(request));
        }
    }

    [Fact]
    public void No_Message_Of_Any_Request_Case_Is_Empty_And_Every_Tool_Message_Follows_The_Assistant_Message_That_Made_Its_Call_And_Names_The_Tool_Of_One_Of_Its_Calls()
    {
        foreach (var c in Cases("ollama", "requestCases"))
        {
            var open = new Queue<string>();
            foreach (var m in OllamaProvider.ToBody(Request(c["request"]), OptionsOf(c["options"]))["messages"]!.AsArray().Select(x => x!.AsObject()))
            {
                var role = m["role"]!.GetValue<string>();
                if (role == "tool")
                {
                    Assert.NotEmpty(open);
                    Assert.Equal(open.Dequeue(), m["tool_name"]!.GetValue<string>());
                    Assert.True(m["content"]!.GetValue<string>().Length > 0);
                }
                else
                {
                    Assert.Empty(open);
                    if (role == "assistant")
                    {
                        Assert.True(m["content"]!.GetValue<string>().Length > 0 || m["tool_calls"] is JsonArray { Count: > 0 });
                        foreach (var t in m["tool_calls"]?.AsArray() ?? []) open.Enqueue(t!["function"]!["name"]!.GetValue<string>());
                    }
                    else Assert.True(m["content"]!.GetValue<string>().Length > 0 || m["images"] is JsonArray { Count: > 0 });
                }
            }
            Assert.Empty(open);
        }
    }

    [Fact]
    public void A_File_Type_It_Cannot_Send_Is_A_Capability_Error_Naming_Files()
    {
        var bad = Req(r => r.Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "file", ["name"] = "a.pdf", ["mediaType"] = "application/pdf", ["data"] = "JVBERg==" }] }]);
        Assert.Equal("files", Assert.Throws<AiCapabilityError>(() => OllamaProvider.ToBody(bad, new OllamaBodyOptions(8192))).Capability);
    }

    [Theory]
    [MemberData(nameof(StreamCases))]
    public async Task Vectors_The_Stream(int i, string name)
    {
        var c = Case("ollama", "streamCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var events = new List<AiChatEvent>();
        Exception? error = null;
        try
        {
            await foreach (var e in OllamaProvider.FromStreamAsync(AsLines(c["lines"]!.AsArray().Select(l => l!.GetValue<string>())))) events.Add(e);
        }
        catch (Exception e)
        {
            error = e;
        }
        AssertJson(c["events"], EventsJson(events));
        if (c["error"] is { } expected) Assert.Equal(expected["code"]!.GetValue<string>(), Assert.IsType<AiProviderError>(error).Code);
        else Assert.Null(error);
        Assert.NotNull(name);
    }

    [Fact]
    public async Task The_Stream_Accepts_Carriage_Returns_At_The_Line_Ends()
    {
        var events = await Collect(OllamaProvider.FromStreamAsync(AsLines(TextLines().Select(l => l + "\r"))));
        AssertJson(TextEvents(), EventsJson(events));
    }

    [Fact]
    public async Task Two_Parallel_Calls_To_The_Same_Tool_Get_Different_Ids_Always_The_Same_Ones_For_The_Same_Response()
    {
        var c = Case("ollama", "streamCases", 3);
        for (var n = 0; n < 2; n++)
        {
            var events = await Collect(OllamaProvider.FromStreamAsync(AsLines(c["lines"]!.AsArray().Select(l => l!.GetValue<string>()))));
            Assert.Equal(["call_0", "call_1", "call_2"], events.Where(e => e.Type == "tool-call").Select(e => e.CallId));
        }
    }

    [Theory]
    [MemberData(nameof(CapabilityCases))]
    public void Vectors_Capabilities_From_Show(int i, string name)
    {
        var c = Case("ollama", "capabilityCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var tag = OllamaTag.From(c["tag"]!.AsObject());
        var model = OllamaProvider.ModelFromShow(tag, c["show"], c["settings"] as JsonObject);
        Assert.Equal(c["chat"]!.GetValue<bool>(), model.Chat);
        Assert.Equal(c["numCtx"]!.GetValue<long>(), model.NumCtx);
        Assert.Equal(c["sendNumCtx"]!.GetValue<bool>(), model.SendNumCtx);
        Assert.Equal((tag.Name, tag.Name, c["listed"]!.GetValue<string>()), (model.Info.Id, model.Info.Title, model.Info.Listed));
        AssertJson(c["capabilities"], CapsJson(model.Info.Capabilities));
        Assert.Null(model.Info.Capabilities.Prices);
        AssertJson(c["thinking"], model.Thinking is null ? null : model.Thinking.ToJson());
        foreach (var effort in new[] { "off", "low", "medium", "high" }) AssertJson(c["think"]![effort], OllamaProvider.ThinkFor(effort, model));
        Assert.Null(OllamaProvider.ThinkFor(null, model));
        Assert.NotNull(name);
    }

    [Fact]
    public void When_Show_Lists_Capabilities_Tools_Are_True_Only_When_It_Says_Tools_The_Table_Is_Not_Asked()
    {
        foreach (var c in Cases("ollama", "capabilityCases").Where(x => x["show"]?["capabilities"] is JsonArray))
        {
            var model = OllamaProvider.ModelFromShow(OllamaTag.From(c["tag"]!.AsObject()), c["show"], c["settings"] as JsonObject);
            Assert.Equal(c["show"]!["capabilities"]!.AsArray().Any(x => x!.GetValue<string>() == "tools"), model.Info.Capabilities.Tools);
            Assert.Equal("api", model.Info.Listed);
        }
    }

    [Fact]
    public void The_Table_A_Family_Of_The_Documentation_Whole_Name_Only_Namespace_And_Tag_Dropped_Nothing_For_Another_Model()
    {
        Assert.Equal((true, true, false), Of("qwen3:8b"));
        Assert.Equal((true, true, true), Of("qwen3.8:7b"));
        Assert.Null(OllamaModels.Table("qwen3-coder:30b"));
        Assert.Equal(true, Of("qwen3")!.Value.Tools);
        Assert.Equal((true, true, false), Of("hf.co/someone/gpt-oss:20b"));
        Assert.Equal((true, false, false), Of("llama3.1:8b"));
        Assert.Null(OllamaModels.Table("llama2:7b"));
        Assert.Equal((false, false, true), Of("molmo3:7b"));
        // tools, vision and thinking, as in Node and the vectors; qwen3.8-flash-next is matched whole, before qwen3.8
        Assert.Equal((true, true, true), Of("gemma4:e2b"));
        Assert.Equal((true, true, true), Of("qwen3.8-flash-next:1b"));

        static (bool Tools, bool Reasoning, bool Images)? Of(string name) => OllamaModels.Table(name) is { } t ? (t.Tools, t.Reasoning, t.Images) : null;
    }

    [Theory]
    [MemberData(nameof(ErrorCases))]
    public async Task Vectors_Errors(int i, string name)
    {
        var c = Case("ollama", "errorCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var handler = Queue(() => ShowAnswer(), () => FromCase(c));
        var (events, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = Key }));
        Assert.Empty(events);
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.Equal(c["retryAfterMs"]?.GetValue<long>(), failure.RetryAfterMs);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Vectors_Network_The_Connection_Is_Refused_Unavailable_And_The_Message_Names_The_Base_Url()
    {
        var c = Cases("ollama", "networkCases").Single();
        var baseUrl = c["baseUrl"]!.GetValue<string>();
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("fetch failed", new SocketException((int)SocketError.ConnectionRefused)));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl, ["apiKey"] = Key }));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.Contains(baseUrl, failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors and secrets
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Chat_Request_Failing_To_Connect_After_Show_Worked_Is_Unavailable_Too_And_Names_The_Base_Url()
    {
        var calls = 0;
        var handler = new FakeHandler(_ => ++calls == 1 ? ShowAnswer() : throw new HttpRequestException($"fetch failed ({Key})"));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = Key }));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", failure.Code);
        Assert.Contains(Base, failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_Base_Url_With_Credentials_A_Path_And_A_Query_Shows_Only_Its_Origin_In_A_Message()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("fetch failed"));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = "http://user:hunter2@gpu.local:11434/secret/prefix?token=abc#frag" }));
        var message = Assert.IsType<AiProviderError>(error).Message;
        Assert.StartsWith("could not reach Ollama at http://gpu.local:11434", message);
        foreach (var leak in new[] { "hunter2", "user", "secret", "prefix", "token", "abc", "frag" }) Assert.DoesNotContain(leak, message);
    }

    public static IEnumerable<object[]> FrameworkFailures() =>
    [
        [new HttpRequestException("An error occurred while sending the request to https://user:pw@gw.local/secret/path?key=" + Key, new SocketException((int)SocketError.HostNotFound)), "ENOTFOUND"],
        [new InvalidOperationException("An invalid request URI was provided: https://gw.local/secret/path?key=" + Key), "InvalidOperationException"],
        [new UriFormatException("Invalid URI: https://gw.local/secret/path?key=" + Key), "UriFormatException"],
        [new FormatException("The format of value '" + Key + "' is invalid."), "FormatException"],
    ];

    [Theory]
    [MemberData(nameof(FrameworkFailures))]
    public async Task A_Failure_Of_The_Framework_Is_An_Unavailable_Error_With_The_Origin_And_A_Code_Never_Its_Text(Exception failure, string code)
    {
        var (_, error) = await Run(Provider(new FakeHandler((_, _) => throw failure)), Req(), Conn(new JsonObject { ["baseUrl"] = "https://user:pw@gw.local:8443/secret/path?key=" + Key, ["apiKey"] = Key }));
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        Assert.Equal($"could not reach Ollama at https://gw.local:8443 ({code})", e.Message);
        foreach (var leak in new[] { Key, "secret", "user", "pw", "key=" }) Assert.DoesNotContain(leak, e.Message);
        Assert.Null(e.InnerException);
    }

    [Theory]
    [InlineData("not a url " + Key)]
    [InlineData("http://[::1/ " + Key)]
    [InlineData("ftp://gw.local/" + Key)]
    public async Task A_Base_Url_That_Is_Not_Usable_Is_An_Unavailable_Error_That_Shows_None_Of_It(string baseUrl)
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        foreach (var leak in new[] { Key, "not a url", "gw.local" }) Assert.DoesNotContain(leak, e.Message);
        Assert.Empty(handler.Requests);
        var listing = await Assert.ThrowsAsync<AiProviderError>(() => Provider(handler).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = baseUrl })));
        foreach (var leak in new[] { Key, "gw.local" }) Assert.DoesNotContain(leak, listing.Message);
    }

    [Fact]
    public async Task A_Model_That_Does_Not_Exist_Is_Refused_By_Show_With_A_Bad_Request_That_Names_It()
    {
        var handler = new FakeHandler(_ => Json(404, "{\"error\":\"model 'nope' not found\"}"));
        var (_, error) = await Run(Provider(handler), Req(r => r.Model = "nope"));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("bad_request", failure.Code);
        Assert.Contains("nope", failure.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task The_Key_Appears_In_No_Message_Even_When_The_Server_Echoes_It()
    {
        var body = "{\"error\":\"unauthorized: Bearer " + Key + " is not valid (" + Key + ")\"}";
        var (_, error) = await Run(Provider(Queue(() => ShowAnswer(), () => Json(401, body))), Req(), Conn(new JsonObject { ["apiKey"] = Key }));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("auth", failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.DoesNotContain("TEST-SECRET", failure.Message);
        Assert.DoesNotContain(Key, failure.ToString());
    }

    [Fact]
    public async Task A_Key_In_An_Error_Object_Of_The_Stream_Is_Scrubbed_Too()
    {
        var handler = Queue(() => ShowAnswer(), () => Ndjson(["{\"error\":\"trouble with " + Key + "\"}"]));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = Key }));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Timeouts and the stop
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Stop_Before_The_Call_Ends_Without_An_Error()
    {
        var handler = new FakeHandler(_ => ShowAnswer());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (events, error) = await Run(Provider(handler), Req(), ct: cts.Token);
        Assert.Empty(events);
        Assert.Null(error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_Show_Ends_At_Once_Without_An_Error()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return Json(200, "{}");
        });
        using var cts = new CancellationTokenSource();
        var run = Run(Provider(handler), Req(), ct: cts.Token);
        await Task.Delay(100);
        var clock = Stopwatch.StartNew();
        cts.Cancel();
        var (events, error) = await run;
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Empty(events);
        Assert.Null(error);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Headers_Ends_At_Once_Without_An_Error_And_The_Late_Response_Is_Disposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var stream = new StepStream();
        var calls = 0;
        var handler = new FakeHandler((_, _) => ++calls == 1 ? Task.FromResult(ShowAnswer()) : late.Task);
        using var cts = new CancellationTokenSource();
        var run = Run(Provider(handler), Req(), ct: cts.Token);
        await Task.Delay(200);
        var clock = Stopwatch.StartNew();
        cts.Cancel();
        var (events, error) = await run;
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Empty(events);
        Assert.Null(error);
        late.SetResult(Streamed(stream));
        await AiProviderHttpTests.Eventually(() => stream.Disposed);
    }

    [Fact]
    public async Task A_Stop_In_The_Middle_Of_The_Body_Ends_At_Once_Without_An_Error_And_The_Response_Is_Disposed()
    {
        var lines = TextLines();
        var stream = new StepStream(honourToken: false).Add(lines[0] + "\n" + lines[1] + "\n").Stall();
        using var cts = new CancellationTokenSource();
        var events = new List<AiChatEvent>();
        var clock = new Stopwatch();
        await foreach (var e in Provider(Queue(() => ShowAnswer(), () => Streamed(stream))).ChatAsync(Req(), Conn(), cts.Token))
        {
            events.Add(e);
            clock.Start();
            cts.Cancel();
        }
        AssertJson(JsonNode.Parse("[{\"type\":\"text\",\"delta\":\"The\"}]"), EventsJson(events));
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task The_Response_Is_Disposed_When_The_Consumer_Leaves_The_Stream_Early_At_The_End_And_After_An_Error_Answer()
    {
        var early = new StepStream().Add(string.Join("\n", TextLines()) + "\n");
        await foreach (var _ in Provider(Queue(() => ShowAnswer(), () => Streamed(early))).ChatAsync(Req(), Conn(), default)) break;
        Assert.True(early.Disposed);
        var whole = new StepStream().Add(string.Join("\n", TextLines()) + "\n");
        await Collect(Provider(Queue(() => ShowAnswer(), () => Streamed(whole))).ChatAsync(Req(), Conn(), default));
        Assert.True(whole.Disposed);
        var failing = new StepStream().Add("{\"error\":\"no\"}");
        var (_, error) = await Run(Provider(Queue(() => ShowAnswer(), () => Streamed(failing, 401))), Req());
        Assert.Equal("auth", Assert.IsType<AiProviderError>(error).Code);
        Assert.True(failing.Disposed);
    }

    [Fact]
    public async Task Waiting_For_The_Headers_Is_Bounded_And_Is_Unavailable_Not_A_Stop()
    {
        var calls = 0;
        var handler = new FakeHandler(async (_, ct) =>
        {
            if (++calls == 1) return ShowAnswer();
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var (events, error) = await Run(Provider(handler, t => t.HeadersMs = 100), Req());
        Assert.Empty(events);
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
    }

    [Fact]
    public async Task Show_Is_Bounded_As_A_Whole_And_A_Slow_One_Is_Unavailable()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var clock = Stopwatch.StartNew();
        var (_, error) = await Run(Provider(handler, t => t.ListingMs = 150), Req());
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
        Assert.True(clock.ElapsedMilliseconds < 3000);
    }

    [Fact]
    public async Task Silence_Between_Lines_Is_Bounded_While_A_Stream_Longer_Than_The_Limit_That_Keeps_Talking_Is_Not_Cut()
    {
        var talking = new StepStream();
        // 4 lines 400 ms apart (1600 ms in all) with a limit of 1500 ms: more than the limit in all, and 1100 ms of room on every gap, so a loaded machine does not trip it
        foreach (var line in TextLines()) talking.Add(line + "\n", 400);
        var (events, error) = await Run(Provider(Queue(() => ShowAnswer(), () => Streamed(talking)), t => t.IdleMs = 1500), Req());
        Assert.Null(error);
        AssertJson(TextEvents(), EventsJson(events));
        var silent = new StepStream().Add(TextLines()[0] + "\n").Stall();
        var (_, cut) = await Run(Provider(Queue(() => ShowAnswer(), () => Streamed(silent)), t => t.IdleMs = 1500), Req());
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(cut).Code);
    }

    [Fact]
    public async Task A_Model_Listing_Is_Bounded_As_A_Whole()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(handler, t => t.ListingMs = 150).ModelsAsync(Conn()));
        Assert.Equal("unavailable", e.Code);
        Assert.True(clock.ElapsedMilliseconds < 3000);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Chat over HTTP
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Chat_Reads_Show_Then_Posts_Api_Chat_With_The_Body_The_Context_Size_Of_The_Model_And_No_Authorization_Header_Without_A_Key()
    {
        var handler = Queue(() => ShowAnswer(), () => Ndjson(TextLines()));
        var request = Req(r => r.System = "be brief");
        var (events, error) = await Run(Provider(handler), request);
        Assert.Null(error);
        AssertJson(TextEvents(), EventsJson(events));
        var (show, chat) = (handler.Requests[0], handler.Requests[1]);
        Assert.Equal(($"{Base}/api/show", HttpMethod.Post), (show.Url, show.Method));
        AssertJson(JsonNode.Parse("{\"model\":\"llama3.2\"}"), show.Json);
        Assert.Equal(($"{Base}/api/chat", HttpMethod.Post), (chat.Url, chat.Method));
        Assert.StartsWith("application/json", chat.Headers["content-type"]);
        Assert.False(chat.Headers.ContainsKey("authorization"));
        Assert.False(show.Headers.ContainsKey("authorization"));
        AssertJson(OllamaProvider.ToBody(request, new OllamaBodyOptions(32768)), chat.Json);
        Assert.True(chat.Json!["stream"]!.GetValue<bool>());
        AssertJson(JsonNode.Parse("{\"num_ctx\":32768,\"num_predict\":100}"), chat.Json["options"]);
        Assert.Null(chat.Json["think"]);
    }

    [Fact]
    public async Task The_Key_Is_Sent_As_A_Bearer_Token_On_Every_Request_When_The_Connection_Has_One()
    {
        var handler = Queue(() => ShowAnswer(), () => Ndjson(TextLines()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = Key, ["baseUrl"] = "https://ollama.com" }));
        Assert.Equal(["https://ollama.com/api/show", "https://ollama.com/api/chat"], handler.Requests.Select(r => r.Url));
        foreach (var call in handler.Requests) Assert.Equal($"Bearer {Key}", call.Headers["authorization"]);
    }

    [Fact]
    public async Task An_Empty_Api_Key_Sends_No_Authorization_Header()
    {
        var handler = Queue(() => ShowAnswer(), () => Ndjson(TextLines()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = "  " }));
        foreach (var call in handler.Requests) Assert.False(call.Headers.ContainsKey("authorization"));
    }

    [Theory]
    [InlineData("http://gpu.local:11434/", "http://gpu.local:11434/api/chat")]
    [InlineData("http://gateway.local/ollama", "http://gateway.local/ollama/api/chat")]
    [InlineData("", $"{Base}/api/chat")]
    [InlineData("http://gpu.local:11434/?token=abc#frag", "http://gpu.local:11434/api/chat")]
    [InlineData("http://gateway.local/ollama/?x=1", "http://gateway.local/ollama/api/chat")]
    [InlineData("http://user:pw@gpu.local:11434", "http://gpu.local:11434/api/chat")]
    public async Task The_Base_Url_May_End_In_A_Slash_Empty_Is_The_Local_Address_A_Path_Is_Kept_And_A_Query_Fragment_And_User_Info_Are_Dropped_Before_Paths_Are_Appended(string baseUrl, string url)
    {
        var handler = Queue(() => ShowAnswer(), () => Ndjson(TextLines()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        Assert.Equal(url, handler.Requests[1].Url);
        Assert.Equal(url.Replace("/api/chat", "/api/show"), handler.Requests[0].Url);
    }

    [Fact]
    public async Task The_Model_With_A_Small_Context_Is_Asked_For_Its_Own_Context_Size_A_Model_That_Takes_More_For_32768_An_Unreadable_Show_For_8192()
    {
        var cases = new (JsonNode? Show, long NumCtx)[] { (Case("ollama", "capabilityCases", 0)["show"], 8192), (Show, 32768), (JsonNode.Parse("{\"not\":\"show\"}"), 8192), (Case("ollama", "capabilityCases", 9)["show"], 2048) };
        foreach (var (show, numCtx) in cases)
        {
            var handler = Queue(() => ShowAnswer(show), () => Ndjson(TextLines()));
            await Run(Provider(handler), Req());
            Assert.Equal(numCtx, handler.Requests[1].Json!["options"]!["num_ctx"]!.GetValue<long>());
        }
    }

    [Fact]
    public async Task A_Server_That_Says_The_Context_It_Applies_Is_Not_Given_Num_Ctx_The_Connection_Setting_Context_Length_Is_Sent_And_Wins()
    {
        var serving = Cases("ollama", "capabilityCases").First(c => c["sendNumCtx"]!.GetValue<bool>() == false)["show"];
        var a = Queue(() => ShowAnswer(serving), () => Ndjson(TextLines()));
        await Run(Provider(a), Req());
        AssertJson(JsonNode.Parse("{\"num_predict\":100}"), a.Requests[1].Json!["options"]);
        var b = Queue(() => ShowAnswer(serving), () => Ndjson(TextLines()));
        await Run(Provider(b), Req(), Conn(new JsonObject { ["contextLength"] = 16384 }));
        AssertJson(JsonNode.Parse("{\"num_ctx\":16384,\"num_predict\":100}"), b.Requests[1].Json!["options"]);
        var c = Queue(() => ShowAnswer(serving), () => Ndjson(TextLines()));
        await Run(Provider(c), Req(), Conn(new JsonObject { ["contextLength"] = "24000" }));
        Assert.Equal(24000, c.Requests[1].Json!["options"]!["num_ctx"]!.GetValue<long>());
    }

    [Fact]
    public async Task Show_Answering_Something_Odd_A_400_Of_A_Proxy_Does_Not_Stop_The_Chat_The_Conservative_Context_Is_Sent()
    {
        var handler = Queue(() => Json(400, "bad"), () => Ndjson(TextLines()));
        var (events, _) = await Run(Provider(handler), Req());
        AssertJson(TextEvents(), EventsJson(events));
        Assert.Equal(8192, handler.Requests[1].Json!["options"]!["num_ctx"]!.GetValue<long>());
    }

    [Fact]
    public async Task The_Effort_Becomes_Think_From_What_Show_Says_A_Level_True_Or_Nothing_A_Model_Without_Thinking_Never_Gets_Think()
    {
        var cases = new (JsonNode? Show, string? Think, bool? Flag)[]
        {
            (Case("ollama", "capabilityCases", 4)["show"], "high", null), (Case("ollama", "capabilityCases", 3)["show"], null, true), (Show, null, null),
        };
        foreach (var (show, think, flag) in cases)
        {
            var handler = Queue(() => ShowAnswer(show), () => Ndjson(TextLines()));
            await Run(Provider(handler), Req(r => r.Effort = "high"));
            var sent = handler.Requests[1].Json!["think"];
            if (think is not null) Assert.Equal(think, sent!.GetValue<string>());
            else if (flag is not null) Assert.True(sent!.GetValue<bool>());
            else Assert.Null(sent);
        }
        var none = Queue(() => ShowAnswer(Case("ollama", "capabilityCases", 4)["show"]), () => Ndjson(TextLines()));
        await Run(Provider(none), Req());
        Assert.Null(none.Requests[1].Json!["think"]);
    }

    [Fact]
    public async Task The_First_Events_Come_Before_The_Body_Is_Complete()
    {
        var gate = new StepStream().Add(TextLines()[0] + "\n").Stall();
        await using var e = Provider(Queue(() => ShowAnswer(), () => Streamed(gate))).ChatAsync(Req(), Conn(), default).GetAsyncEnumerator();
        Assert.True(await e.MoveNextAsync());
        Assert.Equal("The", e.Current.Delta);
    }

    [Fact]
    public async Task A_Body_In_Odd_Chunks_Gives_The_Same_Events_And_Keeps_A_Multi_Byte_Character_Cut_Between_Chunks()
    {
        var lines = new[]
        {
            "{\"message\":{\"role\":\"assistant\",\"content\":\"a×b\"},\"done\":false}",
            "{\"message\":{\"role\":\"assistant\",\"content\":\"\"},\"done\":true,\"done_reason\":\"stop\",\"prompt_eval_count\":3,\"eval_count\":2}",
        };
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        var stream = new StepStream();
        for (var i = 0; i < bytes.Length; i += 7) stream.AddBytes(bytes[i..Math.Min(bytes.Length, i + 7)]);
        var (events, _) = await Run(Provider(Queue(() => ShowAnswer(), () => Streamed(stream))), Req());
        AssertJson(JsonNode.Parse("[{\"type\":\"text\",\"delta\":\"a×b\"},{\"type\":\"usage\",\"input\":3,\"output\":2},{\"type\":\"end\",\"reason\":\"stop\"}]"), EventsJson(events));
    }

    [Fact]
    public async Task A_Body_That_Ends_Without_A_Done_Line_Throws_Unavailable_After_The_Events_It_Had()
    {
        var (events, error) = await Run(Provider(Queue(() => ShowAnswer(), () => Ndjson([TextLines()[0]]))), Req());
        AssertJson(JsonNode.Parse("[{\"type\":\"text\",\"delta\":\"The\"}]"), EventsJson(events));
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
    }

    [Fact]
    public async Task A_Response_Without_A_Body_Is_Unavailable()
    {
        var empty = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        var (_, error) = await Run(Provider(Queue(() => ShowAnswer(), () => empty)), Req());
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Models
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    private static JsonObject Tag(string name, Action<JsonObject>? change = null)
    {
        var o = new JsonObject { ["name"] = name, ["model"] = name, ["modified_at"] = "2025-05-10T08:06:48.639712648-07:00", ["size"] = 1, ["digest"] = "abc", ["details"] = new JsonObject { ["family"] = "llama" } };
        change?.Invoke(o);
        return o;
    }

    private static HttpResponseMessage Tags(params JsonObject[] models) => Json(200, new JsonObject { ["models"] = new JsonArray([.. models.Select(m => (JsonNode?)m)]) }.ToJsonString());

    [Fact]
    public async Task Models_List_The_Local_Models_With_The_Capabilities_Show_Reports_Tools_Only_When_Reported_Embedding_Models_Left_Out_Prices_Absent()
    {
        var shows = new Dictionary<string, JsonNode?>
        {
            ["llama3.1:8b"] = Case("ollama", "capabilityCases", 1)["show"], ["llava:latest"] = Case("ollama", "capabilityCases", 0)["show"],
            ["nomic-embed-text:latest"] = Case("ollama", "capabilityCases", 8)["show"], ["gpt-oss:20b"] = Case("ollama", "capabilityCases", 4)["show"],
        };
        var handler = new FakeHandler(seen => seen.Url.EndsWith("/api/tags", StringComparison.Ordinal)
            ? Tags(Tag("llama3.1:8b"), Tag("llava:latest"), Tag("nomic-embed-text:latest"), Tag("gpt-oss:20b"))
            : ShowAnswer(shows[seen.Json!["model"]!.GetValue<string>()]));
        var models = await Provider(handler).ModelsAsync(Conn(new JsonObject { ["apiKey"] = Key }));
        Assert.Equal(["llama3.1:8b", "llava:latest", "gpt-oss:20b"], models.Select(m => m.Id));
        Assert.Equal(("llama3.1:8b", "api"), (models[0].Title, models[0].Listed));
        Assert.Equal((true, true, true, 24_576L, 8192L), (models[0].Capabilities.Tools, models[0].Capabilities.ParallelTools, models[0].Capabilities.Streaming, models[0].Capabilities.ContextWindow, models[0].Capabilities.MaxOutput));
        Assert.Equal((false, true, 6144L, 2048L), (models[1].Capabilities.Tools, models[1].Capabilities.Images, models[1].Capabilities.ContextWindow, models[1].Capabilities.MaxOutput));
        Assert.Equal((true, true), (models[2].Capabilities.Tools, models[2].Capabilities.Reasoning));
        Assert.All(models, m => Assert.Null(m.Capabilities.Prices));
        var requests = handler.Requests;
        Assert.Equal(($"{Base}/api/tags", HttpMethod.Get), (requests[0].Url, requests[0].Method));
        Assert.Equal(["gpt-oss:20b", "llama3.1:8b", "llava:latest", "nomic-embed-text:latest"], requests.Skip(1).Select(r => r.Json!["model"]!.GetValue<string>()).Order());
        foreach (var r in requests) Assert.Equal($"Bearer {Key}", r.Headers["authorization"]);
    }

    [Fact]
    public async Task Show_Is_Read_For_Four_Models_At_A_Time()
    {
        var running = 0;
        var most = 0;
        var names = Enumerable.Range(0, 10).Select(i => $"m{i}:1b").ToArray();
        var handler = new FakeHandler(async (seen, _) =>
        {
            if (seen.Url.EndsWith("/api/tags", StringComparison.Ordinal)) return Tags([.. names.Select(n => Tag(n))]);
            var now = Interlocked.Increment(ref running);
            lock (names) most = Math.Max(most, now);
            await Task.Delay(40);
            Interlocked.Decrement(ref running);
            return ShowAnswer();
        });
        var models = await Provider(handler).ModelsAsync(Conn());
        Assert.Equal(names, models.Select(m => m.Id));
        Assert.True(most is > 1 and <= 4, $"{most} at a time");
    }

    [Fact]
    public async Task A_Model_Whose_Show_Fails_Is_Still_Listed_With_Tools_False_And_The_Conservative_Context()
    {
        var calls = 0;
        var handler = new FakeHandler(seen =>
        {
            if (seen.Url.EndsWith("/api/tags", StringComparison.Ordinal)) return Tags(Tag("mystery:1b"), Tag("other:2b"));
            return Interlocked.Increment(ref calls) == 1 ? Json(500, "boom") : throw new HttpRequestException("fetch failed");
        });
        var models = await Provider(handler).ModelsAsync(Conn());
        Assert.Equal(["mystery:1b", "other:2b"], models.Select(m => m.Id).Order());
        foreach (var m in models)
        {
            Assert.Equal("api", m.Listed);
            Assert.Equal((false, false, true, false, false, 6144L, 2048L), (m.Capabilities.Tools, m.Capabilities.ParallelTools, m.Capabilities.Streaming, m.Capabilities.Reasoning, m.Capabilities.Images, m.Capabilities.ContextWindow, m.Capabilities.MaxOutput));
        }
    }

    [Fact]
    public async Task A_Cloud_Model_Of_The_List_Has_No_Structured_Output()
    {
        var c = Cases("ollama", "capabilityCases").First(x => x["tag"]!["remote_host"] is not null);
        var handler = new FakeHandler(seen => seen.Url.EndsWith("/api/tags", StringComparison.Ordinal) ? Tags(Tag(c["tag"]!["name"]!.GetValue<string>(), o => o["remote_host"] = c["tag"]!["remote_host"]!.GetValue<string>())) : ShowAnswer(c["show"]));
        var models = await Provider(handler).ModelsAsync(Conn());
        Assert.False(models[0].Capabilities.StructuredOutput);
    }

    [Fact]
    public async Task An_Empty_List_Is_An_Empty_List()
    {
        Assert.Empty(await Provider(new FakeHandler(_ => Tags())).ModelsAsync(Conn()));
    }

    [Fact]
    public async Task A_Listing_Is_Refused_With_The_Code_Of_The_Status_Without_The_Key_And_A_Connection_That_Fails_Names_The_Base_Url()
    {
        var denied = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler(_ => Json(401, "{\"error\":\"unauthorized " + Key + "\"}"))).ModelsAsync(Conn(new JsonObject { ["apiKey"] = Key })));
        Assert.Equal("auth", denied.Code);
        Assert.DoesNotContain(Key, denied.Message);
        var down = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler((_, _) => throw new HttpRequestException("fetch failed"))).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = "http://gpu.local:11434" })));
        Assert.Equal("unavailable", down.Code);
        Assert.Contains("http://gpu.local:11434", down.Message);
    }

    [Fact]
    public async Task An_Answer_That_Is_Not_A_List_Is_Unavailable()
    {
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler(_ => Json(200, "{\"ok\":true}"))).ModelsAsync(Conn()));
        Assert.Equal("unavailable", e.Code);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // The tester and the entry point
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Tester_Lists_The_Tags_And_Scrubs_A_Failure_And_Names_The_Base_Url_When_It_Is_Down()
    {
        var ok = await Provider(new FakeHandler(_ => Tags(Tag("llama3.2:latest"), Tag("qwen3:8b")))).TestAsync(Conn());
        Assert.True(ok.Ok);
        Assert.Matches("2 models", ok.Message);
        var bad = await Provider(new FakeHandler(_ => Json(401, "{\"error\":\"unauthorized " + Key + "\"}"))).TestAsync(Conn(new JsonObject { ["apiKey"] = Key }));
        Assert.False(bad.Ok);
        Assert.DoesNotContain(Key, bad.Message);
        Assert.Matches("401", bad.Message);
        var down = await Provider(new FakeHandler((_, _) => throw new HttpRequestException("fetch failed"))).TestAsync(Conn(new JsonObject { ["baseUrl"] = "http://gpu.local:11434" }));
        Assert.False(down.Ok);
        Assert.Contains("http://gpu.local:11434", down.Message);
        var broken = await Provider(new FakeHandler((_, _) => throw new InvalidOperationException(Key))).TestAsync(Conn(new JsonObject { ["apiKey"] = Key }));
        Assert.False(broken.Ok);
        Assert.DoesNotContain(Key, broken.Message);
    }

    [Fact]
    public void The_Entry_Declares_Requires_Ai_Order_67_After_The_Ai_Plugin_And_The_Version_Of_The_Ai_Plugin()
    {
        var attribute = typeof(OllamaPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.Equal(("ai-ollama", 67), (attribute.Id, attribute.Order));
        var ai = typeof(AiPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.True(attribute.Order > ai.Order);
        var entry = (IQdPluginEntry)new OllamaPluginEntry();
        Assert.Equal(["ai"], entry.Requires!.Keys);
        Assert.Equal("*", entry.Requires["ai"]);
        Assert.Equal(typeof(AiPluginEntry).Assembly.GetName().Version, typeof(OllamaPluginEntry).Assembly.GetName().Version);
        Assert.Equal("Qodalis.Server.Plugin.Ai.Ollama", typeof(OllamaPluginEntry).Assembly.GetName().Name);
    }

    [Fact]
    public void The_Connection_Type_Has_The_Base_Url_With_Its_Default_An_Optional_Key_And_An_Advanced_Context_Length()
    {
        var list = OllamaPluginEntry.ConnectionFields();
        var fields = list.ToDictionary(f => f.Key);
        Assert.Equal(["baseUrl", "apiKey", "contextLength"], list.Select(f => f.Key));
        Assert.Equal(("url", true, "http://localhost:11434"), (fields["baseUrl"].Type, fields["baseUrl"].Endpoint, fields["baseUrl"].Default!.GetValue<string>()));
        Assert.Equal(("secret", false), (fields["apiKey"].Type, fields["apiKey"].Required));
        Assert.Equal(("number", true, 512d), (fields["contextLength"].Type, fields["contextLength"].Advanced, fields["contextLength"].Validation!.Min));
    }

    [Collection("ServerPlugins")]
    public sealed class EntryPoint : IAsyncLifetime
    {
        private readonly List<string> _dirs = [];
        private readonly List<IHost> _hosts = [];

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (var host in _hosts)
            {
                await host.StopAsync();
                host.Dispose();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var dir in _dirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        private async Task<(IHost Host, QdBuilder Builder)> StartAsync(Action<QdBuilder> configure)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"qd-ai-ollama-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            QdBuilder? builder = null;
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
                {
                    builder = qd;
                    qd.AllowAnonymousAdmin();
                    qd.ConfigureServerPlugins(o => o.DataDir = dir);
                    configure(qd);
                }));
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapControllers());
                    app.UseQd();
                });
            }).StartAsyncOrDispose();
            _hosts.Add(host);
            await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
            return (host, builder!);
        }

        private static void WithAi(QdBuilder qd)
        {
            qd.AddConnectionType(new QdConnectionTypeDescriptor { Id = "ai-test", Title = "Test model", Kind = "ai", Fields = [] });
            qd.AddConnection("main", "ai-test", "ai");
            qd.AddPlugin<AiPluginEntry>(new { connection = "main", model = "test-model" });
        }

        [Fact]
        public async Task It_Adds_The_Connection_Type_A_Tester_And_The_Provider_On_The_Ai_Service()
        {
            var (host, qd) = await StartAsync(q =>
            {
                WithAi(q);
                q.AddPlugin<OllamaPluginEntry>();
            });
            Assert.Equal(QdServerPluginStatuses.Loaded, host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai-ollama").Status);
            var type = qd.Connections!.Types().Single(t => t.Id == "ollama");
            Assert.Equal("ai", type.Kind);
            Assert.Equal(["baseUrl", "apiKey", "contextLength"], type.Fields.Select(f => f.Key));
            Assert.True(qd.Connections.Testable("ollama"));
            var service = host.Services.GetRequiredService<QdPluginServices>().Get<AiService>(AiConstants.Service)!;
            var provider = service.Providers.All().Single(p => p.Type == "ollama");
            Assert.Equal(("ollama", "Ollama"), (provider.ConnectionType, provider.Title));
            var closed = new TcpListener(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            var port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            var result = await qd.Connections.TestAsync("ollama", new JsonObject { ["apiKey"] = Key, ["baseUrl"] = $"http://127.0.0.1:{port}/secret/path" });
            Assert.False(result.Ok);
            Assert.Contains($"http://127.0.0.1:{port}", result.Message ?? "");
            Assert.DoesNotContain(Key, result.Message ?? "");
            Assert.DoesNotContain("secret", result.Message ?? "");
        }

        [Fact]
        public async Task Without_The_Ai_Plugin_It_Does_Not_Load()
        {
            var (host, _) = await StartAsync(q => q.AddPlugin<OllamaPluginEntry>());
            Assert.NotEqual(QdServerPluginStatuses.Loaded, host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai-ollama").Status);
        }
    }
}

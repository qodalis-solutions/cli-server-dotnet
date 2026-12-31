using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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
using Qodalis.Server.Plugin.Ai.OpenAi;
using Qodalis.Server.Plugins;
using Xunit;
using static Qodalis.Server.Tests.AiProviderTestKit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The OpenAI-compatible provider (port of Node's <c>ai-openai.test.ts</c>): the shared vectors <c>providers.openai</c> (no network), the HTTP side with a fake handler (Azure, organization, a model without
/// streaming), the timeouts and the stop, what an error may say, the models, the tester and the entry point.
/// </summary>
[Collection(AiTimingCollection.Name)]
public class AiOpenAiTests
{
    private const string Key = "sk-proj-TEST-SECRET-KEY-0123456789abcdef";

    private static QdResolvedConnection Conn(JsonObject? extra = null)
    {
        var settings = new JsonObject { ["apiKey"] = Key };
        if (extra is not null) foreach (var (k, v) in extra) settings[k] = v?.DeepClone();
        return AiProviderTestKit.Connection("openai", settings);
    }

    private static AiChatRequest Req(Action<AiChatRequest>? change = null)
    {
        var r = new AiChatRequest
        {
            Model = "gpt-6.2-sol", System = "sys", Tools = [], MaxOutputTokens = 100,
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

    private static OpenAiProvider Provider(HttpMessageHandler handler, Action<Timing>? tune = null, Func<string, AiCapabilities?>? capabilities = null)
    {
        var t = new Timing();
        tune?.Invoke(t);
        return new OpenAiProvider(new AiHttpOptions
        {
            Handler = handler, HeadersTimeout = TimeSpan.FromMilliseconds(t.HeadersMs), BodyIdleTimeout = TimeSpan.FromMilliseconds(t.IdleMs), ListingTimeout = TimeSpan.FromMilliseconds(t.ListingMs),
        }, capabilities);
    }

    private static async Task<(List<AiChatEvent> Events, Exception? Error)> Run(OpenAiProvider provider, AiChatRequest request, QdResolvedConnection? connection = null, CancellationToken ct = default)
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

    private static List<string> FirstStream() => Case("openai", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();

    private static JsonNode? FirstEvents() => Case("openai", "streamCases", 0)["events"];

    private static HttpResponseMessage Sse(IEnumerable<string> lines) => Lines(lines);

    private static AiCapabilities NoStream(string id) =>
        id == "fictional-no-stream" ? new AiCapabilities { Tools = true, Streaming = false, ContextWindow = 1000, MaxOutput = 100 } : OpenAiModels.Capabilities(id)!;

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Vectors
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> RequestCases() => Index("openai", "requestCases");
    public static IEnumerable<object[]> StreamCases() => Index("openai", "streamCases");
    public static IEnumerable<object[]> ResponseCases() => Index("openai", "responseCases");
    public static IEnumerable<object[]> ErrorCases() => Index("openai", "errorCases");

    [Theory]
    [MemberData(nameof(RequestCases))]
    public void Vectors_The_Request_Body(int i, string name)
    {
        var c = Case("openai", "requestCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        AssertJson(c["body"], OpenAiProvider.ToBody(Request(c["request"])));
        Assert.NotNull(name);
    }

    [Fact]
    public void ToBody_Does_Not_Change_The_Request_It_Is_Given()
    {
        foreach (var c in Cases("openai", "requestCases"))
        {
            var request = Request(c["request"]);
            var before = AiJson.Serialize(request);
            OpenAiProvider.ToBody(request);
            Assert.Equal(before, AiJson.Serialize(request));
        }
    }

    [Fact]
    public void No_Message_Of_Any_Request_Case_Is_Empty_And_Every_Tool_Message_Follows_The_Assistant_Message_That_Made_Its_Call()
    {
        foreach (var c in Cases("openai", "requestCases"))
        {
            var messages = OpenAiProvider.ToBody(Request(c["request"]))["messages"]!.AsArray().Select(m => m!.AsObject()).ToList();
            var open = new HashSet<string>();
            foreach (var m in messages)
            {
                var role = m["role"]!.GetValue<string>();
                if (role == "tool")
                {
                    Assert.True(open.Remove(m["tool_call_id"]!.GetValue<string>()));
                    Assert.True(m["content"]!.ToString().Length > 0);
                }
                else
                {
                    Assert.Empty(open);
                    if (role == "assistant")
                    {
                        Assert.True((m["content"] is not null && m["content"]!.ToString().Length > 0) || m["tool_calls"] is JsonArray { Count: > 0 });
                        foreach (var t in m["tool_calls"]?.AsArray() ?? []) open.Add(t!["id"]!.GetValue<string>());
                    }
                    else Assert.True(m["content"] is JsonArray a ? a.Count > 0 : m["content"]!.ToString().Length > 0);
                }
            }
        }
    }

    [Fact]
    public void A_File_Type_It_Cannot_Send_Is_A_Capability_Error_Naming_Files()
    {
        var bad = Req(r => r.Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "file", ["name"] = "a.zip", ["mediaType"] = "application/zip", ["data"] = "UEs=" }] }]);
        Assert.Equal("files", Assert.Throws<AiCapabilityError>(() => OpenAiProvider.ToBody(bad)).Capability);
    }

    [Fact]
    public void It_Sends_Max_Completion_Tokens_Never_Max_Tokens_And_No_Stream_Options_For_A_Whole_Answer()
    {
        var body = OpenAiProvider.ToBody(Req(), stream: false);
        Assert.Equal(100L, body["max_completion_tokens"]!.GetValue<long>());
        Assert.Null(body["max_tokens"]);
        Assert.Null(body["stream"]);
        Assert.Null(body["stream_options"]);
    }

    [Fact]
    public void Gpt_6_Sol_And_Luna_Need_No_Reasoning_For_Tools_Including_A_Dated_Id()
    {
        foreach (var model in new[] { "gpt-6-sol", "gpt-6-luna", "gpt-6-luna-2026-06-01" })
        {
            var request = Req(r =>
            {
                r.Model = model;
                r.Effort = "high";
                r.Tools = [new AiToolDefinition { Name = "t", Description = "d", InputSchema = new JsonObject { ["type"] = "object" } }];
            });
            Assert.Equal("none", OpenAiProvider.ToBody(request)["reasoning_effort"]!.GetValue<string>());
            request.Tools = [];
            Assert.Equal("high", OpenAiProvider.ToBody(request)["reasoning_effort"]!.GetValue<string>());
        }
    }

    [Theory]
    [MemberData(nameof(StreamCases))]
    public async Task Vectors_The_Stream(int i, string name)
    {
        var c = Case("openai", "streamCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var events = new List<AiChatEvent>();
        Exception? error = null;
        try
        {
            await foreach (var e in OpenAiProvider.FromStreamAsync(AsLines(c["lines"]!.AsArray().Select(l => l!.GetValue<string>())))) events.Add(e);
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
        var events = await Collect(OpenAiProvider.FromStreamAsync(AsLines(FirstStream().Select(l => l + "\r"))));
        AssertJson(FirstEvents(), EventsJson(events));
    }

    [Theory]
    [MemberData(nameof(ResponseCases))]
    public void Vectors_A_Whole_Answer(int i, string name)
    {
        var c = Case("openai", "responseCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        AssertJson(c["events"], EventsJson(OpenAiProvider.FromResponse(c["response"])));
        Assert.NotNull(name);
    }

    [Fact]
    public void An_Answer_Without_Choices_Is_Unavailable()
    {
        Assert.Equal("unavailable", Assert.Throws<AiProviderError>(() => OpenAiProvider.FromResponse(JsonNode.Parse("{\"id\":\"x\",\"choices\":[]}"))).Code);
        Assert.Equal("unavailable", Assert.Throws<AiProviderError>(() => OpenAiProvider.FromResponse(null)).Code);
    }

    [Theory]
    [MemberData(nameof(ErrorCases))]
    public async Task Vectors_Errors(int i, string name)
    {
        var c = Case("openai", "errorCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var (events, error) = await Run(Provider(new FakeHandler(_ => FromCase(c))), Req());
        Assert.Empty(events);
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.Equal(c["retryAfterMs"]?.GetValue<long>(), failure.RetryAfterMs);
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Vectors_Network_The_Connection_Itself_Fails()
    {
        var c = Cases("openai", "networkCases").Single();
        var handler = new FakeHandler((_, _) => throw new HttpRequestException($"fetch failed: could not reach https://api.openai.com with {Key}", new SocketException((int)SocketError.ConnectionRefused)));
        var (_, error) = await Run(Provider(handler), Req());
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.Equal("could not reach the API at https://api.openai.com (ECONNREFUSED)", failure.Message);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors and secrets
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("http://gateway.local/v1")]
    public async Task The_Key_Appears_In_No_Message_Even_When_The_Api_Or_A_Custom_Base_Url_Echoes_It(string baseUrl)
    {
        var body = "{\"error\":{\"message\":\"Incorrect API key provided: " + Key + "\",\"type\":\"invalid_request_error\",\"param\":null,\"code\":\"invalid_api_key\"}}";
        var (_, error) = await Run(Provider(new FakeHandler(_ => Json(401, body))), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.DoesNotContain("TEST-SECRET", failure.Message);
        Assert.DoesNotContain(Key, failure.ToString());
    }

    [Fact]
    public async Task A_Key_Shaped_Like_An_OpenAI_Key_Is_Scrubbed_Even_When_It_Is_Not_The_Connections_Own()
    {
        var body = "{\"error\":{\"message\":\"bad key sk-proj-OTHERKEY1234567890abcdef\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}";
        var (_, error) = await Run(Provider(new FakeHandler(_ => Json(401, body))), Req());
        Assert.DoesNotContain("OTHERKEY", Assert.IsType<AiProviderError>(error).Message);
    }

    [Fact]
    public async Task A_Key_In_An_Error_Object_Of_The_Stream_Is_Scrubbed_Too()
    {
        string[] lines = ["data: {\"error\":{\"message\":\"trouble with " + Key + "\",\"type\":\"server_error\",\"code\":null}}", ""];
        var (_, error) = await Run(Provider(new FakeHandler(_ => Sse(lines))), Req());
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_Connection_Without_A_Key_Sends_No_Authorization_Header_For_A_Local_Endpoint_But_A_Key_Is_Required_For_The_OpenAI_Address()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = "", ["baseUrl"] = "http://localhost:1234/v1" }));
        Assert.False(handler.Requests[0].Headers.ContainsKey("authorization"));
        Assert.False(handler.Requests[0].Headers.ContainsKey("api-key"));
        var none = new FakeHandler(_ => Json(200, "{}"));
        var (_, error) = await Run(Provider(none), Req(), Conn(new JsonObject { ["apiKey"] = "" }));
        Assert.Equal("auth", Assert.IsType<AiProviderError>(error).Code);
        Assert.Empty(none.Requests);
        // Azure needs the key too, wherever it is
        var (_, azure) = await Run(Provider(none), Req(), Conn(new JsonObject { ["apiKey"] = "", ["baseUrl"] = "http://localhost:1234/v1", ["apiVersion"] = "2024-10-21" }));
        Assert.Equal("auth", Assert.IsType<AiProviderError>(azure).Code);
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
        var (_, error) = await Run(Provider(new FakeHandler((_, _) => throw failure)), Req(), Conn(new JsonObject { ["baseUrl"] = "https://user:pw@gw.local:8443/secret/path?key=" + Key }));
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        Assert.Equal($"could not reach the API at https://gw.local:8443 ({code})", e.Message);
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

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Timeouts and the stop
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Stop_Before_The_Call_Ends_Without_An_Error()
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (events, error) = await Run(Provider(handler), Req(), ct: cts.Token);
        Assert.Empty(events);
        Assert.Null(error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Headers_Ends_At_Once_Without_An_Error_And_The_Late_Response_Is_Disposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var stream = new StepStream();
        using var cts = new CancellationTokenSource();
        var run = Run(Provider(new FakeHandler((_, _) => late.Task)), Req(), ct: cts.Token);
        await Task.Delay(100);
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
        var lines = FirstStream();
        var stream = new StepStream(honourToken: false).Add(lines[0] + "\n\n" + lines[2] + "\n\n").Stall();
        using var cts = new CancellationTokenSource();
        var events = new List<AiChatEvent>();
        var clock = new Stopwatch();
        await foreach (var e in Provider(new FakeHandler(_ => Streamed(stream))).ChatAsync(Req(), Conn(), cts.Token))
        {
            events.Add(e);
            clock.Start();
            cts.CancelAfter(50);
        }
        AssertJson(JsonNode.Parse("[{\"type\":\"text\",\"delta\":\"Hello\"}]"), EventsJson(events));
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task A_Stop_While_Reading_A_Whole_Answer_Ends_At_Once_And_The_Response_Is_Disposed()
    {
        var stream = new StepStream(honourToken: false).Add("{\"choices\":").Stall();
        using var cts = new CancellationTokenSource(150);
        var clock = Stopwatch.StartNew();
        var (events, error) = await Run(Provider(new FakeHandler(_ => Streamed(stream)), capabilities: NoStream), Req(r => r.Model = "fictional-no-stream"), ct: cts.Token);
        Assert.True(clock.ElapsedMilliseconds < 2000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Empty(events);
        Assert.Null(error);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task The_Response_Is_Disposed_When_The_Consumer_Leaves_The_Stream_Early_At_The_End_And_After_An_Error_Answer()
    {
        var early = new StepStream().Add(string.Join("\n", FirstStream()) + "\n");
        await foreach (var _ in Provider(new FakeHandler(_ => Streamed(early))).ChatAsync(Req(), Conn(), default)) break;
        Assert.True(early.Disposed);
        var whole = new StepStream().Add(string.Join("\n", FirstStream()) + "\n");
        await Collect(Provider(new FakeHandler(_ => Streamed(whole))).ChatAsync(Req(), Conn(), default));
        Assert.True(whole.Disposed);
        var failing = new StepStream().Add("{\"error\":{\"message\":\"no\",\"code\":\"invalid_api_key\"}}");
        var (_, error) = await Run(Provider(new FakeHandler(_ => Streamed(failing, 401))), Req());
        Assert.Equal("auth", Assert.IsType<AiProviderError>(error).Code);
        Assert.True(failing.Disposed);
    }

    [Fact]
    public async Task Waiting_For_The_Headers_Is_Bounded_And_Is_Unavailable_Not_A_Stop()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var (events, error) = await Run(Provider(handler, t => t.HeadersMs = 100), Req());
        Assert.Empty(events);
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
    }

    [Fact]
    public async Task Silence_Between_Chunks_Is_Bounded_While_A_Stream_Longer_Than_The_Limit_That_Keeps_Talking_Is_Not_Cut()
    {
        // 12 lines 110 ms apart (1320 ms in all) with a limit of 1000 ms: more than the limit in all, each gap a ninth of it, so a loaded machine does not trip it
        var talking = new StepStream();
        foreach (var line in FirstStream()) talking.Add(line + "\n", 110);
        var (events, error) = await Run(Provider(new FakeHandler(_ => Streamed(talking)), t => t.IdleMs = 1000), Req());
        Assert.Null(error);
        AssertJson(FirstEvents(), EventsJson(events));
        var silent = new StepStream().Add(string.Join("\n", FirstStream().Take(3)) + "\n").Stall();
        var (_, cut) = await Run(Provider(new FakeHandler(_ => Streamed(silent)), t => t.IdleMs = 1000), Req());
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
    public async Task Chat_Posts_To_The_Base_Url_With_A_Bearer_Key_And_The_Body_And_Streams_The_Events()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        var request = Req(r => r.System = "be brief");
        var (events, error) = await Run(Provider(handler), request);
        Assert.Null(error);
        AssertJson(FirstEvents(), EventsJson(events));
        var seen = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "https://api.openai.com/v1/chat/completions"), (seen.Method, seen.Url));
        Assert.Equal($"Bearer {Key}", seen.Headers["authorization"]);
        Assert.StartsWith("application/json", seen.Headers["content-type"]);
        Assert.Equal("text/event-stream", seen.Headers["accept"]);
        Assert.False(seen.Headers.ContainsKey("api-key"));
        Assert.False(seen.Headers.ContainsKey("openai-organization"));
        AssertJson(OpenAiProvider.ToBody(request), seen.Json);
        Assert.True(seen.Json!["stream"]!.GetValue<bool>());
        AssertJson(JsonNode.Parse("{\"include_usage\":true}"), seen.Json["stream_options"]);
    }

    [Theory]
    [InlineData("http://gateway.local:8080/v1/", "http://gateway.local:8080/v1/chat/completions")]
    [InlineData("http://gateway.local/proxy", "http://gateway.local/proxy/chat/completions")]
    [InlineData("", "https://api.openai.com/v1/chat/completions")]
    public async Task The_Base_Url_May_End_In_A_Slash_Empty_Is_The_OpenAI_Address_And_A_Path_Is_Kept(string baseUrl, string url)
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        Assert.Equal(url, handler.Requests[0].Url);
    }

    [Fact]
    public async Task The_Organization_Sets_The_OpenAI_Organization_Header()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["organization"] = " org-abc123 " }));
        Assert.Equal("org-abc123", handler.Requests[0].Headers["openai-organization"]);
        Assert.Equal($"Bearer {Key}", handler.Requests[0].Headers["authorization"]);
    }

    [Fact]
    public async Task Azure_The_Api_Version_Is_In_The_Query_And_The_Key_In_The_Api_Key_Header_Not_Authorization()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = "https://res.openai.azure.com/openai/deployments/my-gpt", ["apiVersion"] = "2024-10-21" }));
        var seen = handler.Requests[0];
        Assert.Equal("https://res.openai.azure.com/openai/deployments/my-gpt/chat/completions?api-version=2024-10-21", seen.Url);
        Assert.Equal(Key, seen.Headers["api-key"]);
        Assert.False(seen.Headers.ContainsKey("authorization"));
    }

    [Fact]
    public async Task A_Body_That_Arrives_In_Odd_Chunks_Gives_The_Same_Events()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", FirstStream()) + "\n");
        var stream = new StepStream();
        for (var i = 0; i < bytes.Length; i += 7) stream.AddBytes(bytes[i..Math.Min(bytes.Length, i + 7)]);
        var (events, error) = await Run(Provider(new FakeHandler(_ => Streamed(stream))), Req());
        Assert.Null(error);
        AssertJson(FirstEvents(), EventsJson(events));
    }

    [Fact]
    public async Task A_Multi_Byte_Character_Cut_Between_Two_Chunks_Survives()
    {
        var text = string.Join("\n",
        [
            "data: " + "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a×b\"},\"finish_reason\":null}]}", "",
            "data: " + "{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}", "", "data: [DONE]", "",
        ]);
        var bytes = Encoding.UTF8.GetBytes(text);
        var at = Encoding.UTF8.GetByteCount(text[..text.IndexOf('×')]) + 1;
        var stream = new StepStream().AddBytes(bytes[..at]).AddBytes(bytes[at..]);
        var (events, _) = await Run(Provider(new FakeHandler(_ => Streamed(stream))), Req());
        Assert.Equal("a×b", events[0].Delta);
    }

    [Fact]
    public async Task The_First_Events_Come_Before_The_Body_Is_Complete()
    {
        var lines = FirstStream();
        var gate = new StepStream().Add(lines[0] + "\n\n" + lines[2] + "\n\n").Stall();
        await using var e = Provider(new FakeHandler(_ => Streamed(gate))).ChatAsync(Req(), Conn(), default).GetAsyncEnumerator();
        Assert.True(await e.MoveNextAsync());
        Assert.Equal("Hello", e.Current.Delta);
    }

    [Fact]
    public async Task A_Model_Flagged_Without_Streaming_Is_Called_Without_Stream_And_Gives_One_Text_Event_Usage_And_End()
    {
        var c = Case("openai", "responseCases", 0);
        var handler = new FakeHandler(_ => Json(200, c["response"]!.ToJsonString()));
        var (events, error) = await Run(Provider(handler, capabilities: NoStream), Req(r => r.Model = "fictional-no-stream"));
        Assert.Null(error);
        AssertJson(c["events"], EventsJson(events));
        var seen = handler.Requests[0];
        Assert.Null(seen.Json!["stream"]);
        Assert.Null(seen.Json["stream_options"]);
        Assert.Equal("application/json", seen.Headers["accept"]);
    }

    [Fact]
    public async Task An_Unknown_Model_Id_Works_It_Is_Streamed_Like_Any_Other()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        var (events, _) = await Run(Provider(handler), Req(r => r.Model = "llama3.3:70b"), Conn(new JsonObject { ["baseUrl"] = "http://localhost:11434/v1" }));
        AssertJson(FirstEvents(), EventsJson(events));
        Assert.Equal("llama3.3:70b", handler.Requests[0].Json!["model"]!.GetValue<string>());
        Assert.True(handler.Requests[0].Json!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_Body_That_Is_Not_Json_For_A_Whole_Answer_Is_Unavailable()
    {
        var (_, error) = await Run(Provider(new FakeHandler(_ => Json(200, "<html>")), capabilities: NoStream), Req(r => r.Model = "fictional-no-stream"));
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(error).Code);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Models
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    private static JsonObject Entry(string id, string? shutdown = null) => new() { ["id"] = id, ["object"] = "model", ["created"] = 1686935002, ["owned_by"] = "openai", ["shutdown_date"] = shutdown };

    private static HttpResponseMessage List(params JsonObject[] data) => Json(200, new JsonObject { ["object"] = "list", ["data"] = new JsonArray([.. data.Select(d => (JsonNode?)d)]) }.ToJsonString());

    [Fact]
    public async Task Models_Merge_The_Api_List_With_The_Table_An_Unknown_Id_Gets_No_Tools_And_Non_Chat_Models_Are_Left_Out()
    {
        var handler = new FakeHandler(_ => List(Entry("gpt-6.2-sol"), Entry("gpt-5.4-2026-03-05"), Entry("mystery-model-1"), Entry("text-embedding-3-small"), Entry("gpt-image-2.6-flare"), Entry("whisper-1"), Entry("old-1", "2020-01-01")));
        var models = await Provider(handler).ModelsAsync(Conn());
        Assert.Equal(["gpt-6.2-sol", "gpt-5.4-2026-03-05", "mystery-model-1"], models.Select(m => m.Id));
        var known = models[0];
        Assert.Equal(("GPT-6.2 Sol", "api"), (known.Title, known.Listed));
        var k = known.Capabilities;
        Assert.Equal((true, true, true, true, true, true, 922_000L, 128_000L), (k.Tools, k.ParallelTools, k.Streaming, k.Images, k.Reasoning, k.StructuredOutput, k.ContextWindow, k.MaxOutput));
        Assert.Equal((2d, 10d, 0.1, 2.5, "USD"), (k.Prices!.Input, k.Prices.Output, k.Prices.CacheRead, k.Prices.CacheWrite, k.Prices.Currency));
        Assert.Equal(922_000, models[1].Capabilities.ContextWindow);
        var u = models[2];
        Assert.Equal("api", u.Listed);
        Assert.Equal((false, false, true, false, false, false), (u.Capabilities.Tools, u.Capabilities.ParallelTools, u.Capabilities.Streaming, u.Capabilities.Reasoning, u.Capabilities.Images, u.Capabilities.PromptCaching));
        var seen = Assert.Single(handler.Requests);
        Assert.Equal("https://api.openai.com/v1/models", seen.Url);
        Assert.Equal($"Bearer {Key}", seen.Headers["authorization"]);
    }

    [Fact]
    public async Task Models_On_Azure_Have_The_Api_Version_In_The_Query_And_The_Api_Key_Header()
    {
        var handler = new FakeHandler(_ => List(Entry("gpt-5.4")));
        await Provider(handler).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = "https://res.openai.azure.com/openai", ["apiVersion"] = "2024-10-21" }));
        Assert.Equal("https://res.openai.azure.com/openai/models?api-version=2024-10-21", handler.Requests[0].Url);
        Assert.Equal(Key, handler.Requests[0].Headers["api-key"]);
    }

    [Fact]
    public void A_Dated_Id_Matches_The_Table_By_Its_Prefix()
    {
        Assert.Equal(922_000, OpenAiModels.Capabilities("gpt-5.5-2026-04-23")?.ContextWindow);
        Assert.Equal(111_616, OpenAiModels.Capabilities("gpt-4o-2024-11-20")?.ContextWindow);
        Assert.Null(OpenAiModels.Capabilities("gpt-5.50"));
        Assert.Null(OpenAiModels.Capabilities("claude-opus-5-6"));
    }

    private static bool NeedsNoReasoning(AiCapabilities c) => c.Extra is { } e && e.TryGetValue("toolsNeedNoReasoning", out var v) && v.ValueKind == JsonValueKind.True;

    [Fact]
    public void The_Table_Prices_And_Limits_Are_Set_And_The_Models_That_Cannot_Call_Tools_Through_Chat_Completions_Say_So()
    {
        var all = OpenAiModels.All();
        Assert.True(all.Count > 15);
        foreach (var m in all)
        {
            Assert.Equal("table", m.Listed);
            Assert.True(m.Capabilities.ContextWindow > 0 && m.Capabilities.MaxOutput > 0, m.Id);
            Assert.Equal("USD", m.Capabilities.Prices!.Currency);
            Assert.True(m.Capabilities.Prices.Input > 0);
            if (m.Capabilities.Prices.CacheRead is { } read) Assert.True(read < m.Capabilities.Prices.Input);
        }
        Assert.False(OpenAiModels.Capabilities("gpt-6-astra")!.Tools);
        Assert.False(OpenAiModels.Capabilities("gpt-6.1-sol")!.Tools);
        Assert.True(OpenAiModels.Capabilities("gpt-6.2-sol")!.Tools);
        Assert.False(OpenAiModels.Capabilities("gpt-4.1")!.Reasoning);
        Assert.False(OpenAiModels.Capabilities("gpt-6.1-terra")!.Tools);
        Assert.True(OpenAiModels.Capabilities("gpt-6-sol") is { Tools: true } sol && NeedsNoReasoning(sol));
        Assert.True(OpenAiModels.Capabilities("gpt-6-luna-2026-06-01") is { Tools: true } luna && NeedsNoReasoning(luna));
        Assert.False(NeedsNoReasoning(OpenAiModels.Capabilities("gpt-6.2-sol")!));
    }

    [Fact]
    public void The_Table_Has_No_Model_Documented_As_Shut_Down_And_The_Context_Window_Is_The_Documented_Maximum_Input()
    {
        foreach (var id in new[] { "gpt-5", "gpt-5-mini", "gpt-5-nano", "o1", "o3", "o3-mini", "o4-mini", "gpt-4", "gpt-4-turbo", "gpt-3.5-turbo" }) Assert.Null(OpenAiModels.Capabilities(id));
        Assert.Equal(922_000, OpenAiModels.Capabilities("gpt-6.3-astra")!.ContextWindow);
        Assert.Equal(272_000, OpenAiModels.Capabilities("gpt-5.4-mini")!.ContextWindow);
        Assert.Equal(272_000, OpenAiModels.Capabilities("gpt-5.2")!.ContextWindow);
        Assert.Equal(1_047_576 - 32_768, OpenAiModels.Capabilities("gpt-4.1")!.ContextWindow);
    }

    [Fact]
    public void Cache_Write_Prices_Are_Those_Of_The_Pricing_Page_For_The_Models_That_Write_The_Cache_By_Default_None_Before()
    {
        Assert.Equal((8d, 10d), (OpenAiModels.Capabilities("gpt-6.3-astra")!.Prices!.Input, OpenAiModels.Capabilities("gpt-6.3-astra")!.Prices!.CacheWrite!.Value));
        Assert.Equal((0.1, 0.125), (OpenAiModels.Capabilities("gpt-6-luna")!.Prices!.Input, OpenAiModels.Capabilities("gpt-6-luna")!.Prices!.CacheWrite!.Value));
        Assert.Equal((5d, 6.25), (OpenAiModels.Capabilities("gpt-5.6-sol")!.Prices!.Input, OpenAiModels.Capabilities("gpt-5.6-sol")!.Prices!.CacheWrite!.Value));
        Assert.Null(OpenAiModels.Capabilities("gpt-5.5")!.Prices!.CacheWrite);
        foreach (var m in OpenAiModels.All())
        {
            if (m.Capabilities.Prices!.CacheWrite is { } w) Assert.Equal(m.Capabilities.Prices.Input * 1.25, w, 6);
        }
    }

    [Fact]
    public async Task With_No_Models_Endpoint_It_Falls_Back_To_The_Table_Listed_As_Table()
    {
        var handler = new FakeHandler(_ => Json(404, "{\"error\":{\"code\":\"404\",\"message\":\"Resource not found\"}}"));
        var models = await Provider(handler).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = "http://gateway.local" }));
        Assert.Equal(OpenAiModels.All().Count, models.Count);
        Assert.All(models, m => Assert.Equal("table", m.Listed));
    }

    [Fact]
    public async Task A_401_Listing_Is_Thrown_As_Auth_Without_The_Key()
    {
        var body = "{\"error\":{\"message\":\"Incorrect API key provided: " + Key + "\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}";
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler(_ => Json(401, body))).ModelsAsync(Conn()));
        Assert.Equal("auth", e.Code);
        Assert.DoesNotContain(Key, e.Message);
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
    public async Task The_Tester_Lists_The_Models_And_Scrubs_A_Failure()
    {
        var ok = await Provider(new FakeHandler(_ => List(Entry("gpt-6.2-sol")))).TestAsync(Conn());
        Assert.True(ok.Ok);
        Assert.Matches("1 model", ok.Message);
        var body = "{\"error\":{\"message\":\"Incorrect API key provided: " + Key + "\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}";
        var bad = await Provider(new FakeHandler(_ => Json(401, body))).TestAsync(Conn());
        Assert.False(bad.Ok);
        Assert.DoesNotContain(Key, bad.Message);
        Assert.Matches("401", bad.Message);
        var broken = await Provider(new FakeHandler((_, _) => throw new InvalidOperationException(Key))).TestAsync(Conn());
        Assert.False(broken.Ok);
        Assert.DoesNotContain(Key, broken.Message);
    }

    [Fact]
    public void The_Entry_Declares_Requires_Ai_Order_67_After_The_Ai_Plugin_And_The_Version_Of_The_Ai_Plugin()
    {
        var attribute = typeof(OpenAiPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.Equal(("ai-openai", 67), (attribute.Id, attribute.Order));
        var ai = typeof(AiPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.True(attribute.Order > ai.Order);
        var entry = (IQdPluginEntry)new OpenAiPluginEntry();
        Assert.Equal(["ai"], entry.Requires!.Keys);
        Assert.Equal("*", entry.Requires["ai"]);
        Assert.Equal(typeof(AiPluginEntry).Assembly.GetName().Version, typeof(OpenAiPluginEntry).Assembly.GetName().Version);
        Assert.Equal("Qodalis.Server.Plugin.Ai.OpenAi", typeof(OpenAiPluginEntry).Assembly.GetName().Name);
    }

    [Fact]
    public void The_Connection_Type_Has_The_Key_As_An_Optional_Secret_The_Base_Url_With_Its_Default_And_The_Organization_And_Api_Version_Advanced()
    {
        var list = OpenAiPluginEntry.ConnectionFields();
        var fields = list.ToDictionary(f => f.Key);
        Assert.Equal(["apiKey", "baseUrl", "organization", "apiVersion"], list.Select(f => f.Key));
        Assert.Equal(("secret", false), (fields["apiKey"].Type, fields["apiKey"].Required));
        Assert.Equal(("url", true, "https://api.openai.com/v1"), (fields["baseUrl"].Type, fields["baseUrl"].Endpoint, fields["baseUrl"].Default!.GetValue<string>()));
        Assert.True(fields["organization"].Advanced);
        Assert.True(fields["apiVersion"].Advanced);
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
            var dir = Path.Combine(Path.GetTempPath(), $"qd-ai-openai-{Guid.NewGuid():N}");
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
                q.AddPlugin<OpenAiPluginEntry>();
            });
            Assert.Equal(QdServerPluginStatuses.Loaded, host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai-openai").Status);
            var type = qd.Connections!.Types().Single(t => t.Id == "openai");
            Assert.Equal("ai", type.Kind);
            Assert.Equal(["apiKey", "baseUrl", "organization", "apiVersion"], type.Fields.Select(f => f.Key));
            Assert.True(qd.Connections.Testable("openai"));
            var service = host.Services.GetRequiredService<QdPluginServices>().Get<AiService>(AiConstants.Service)!;
            var provider = service.Providers.All().Single(p => p.Type == "openai");
            Assert.Equal(("openai", "OpenAI"), (provider.ConnectionType, provider.Title));
            var closed = new TcpListener(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            var port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            var result = await qd.Connections.TestAsync("openai", new JsonObject { ["apiKey"] = Key, ["baseUrl"] = $"http://127.0.0.1:{port}/secret/path" });
            Assert.False(result.Ok);
            Assert.DoesNotContain(Key, result.Message ?? "");
            Assert.DoesNotContain("secret", result.Message ?? "");
        }

        [Fact]
        public async Task Without_The_Ai_Plugin_It_Does_Not_Load()
        {
            var (host, _) = await StartAsync(q => q.AddPlugin<OpenAiPluginEntry>());
            Assert.NotEqual(QdServerPluginStatuses.Loaded, host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai-openai").Status);
        }
    }
}

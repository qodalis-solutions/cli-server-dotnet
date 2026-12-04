extern alias demo;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Services;
using DemoCommand = demo::Qodalis.Cli.Demo.Processors.CliDemoCommandProcessor;

namespace Qodalis.Cli.Tests;

/// <summary>Server output v2 on the endpoints: negotiation, collecting, streaming, prompts and answers.</summary>
public class OutputV2EndpointTests
{
    /// <summary>A command that asks without a default (needs an answer or <c>--yes</c>).</summary>
    private sealed class AskProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "ask";
        public override string Description { get; set; } = "Asks";

        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var ok = await output.ConfirmAsync("Delete 14 runs?");
            output.Text(ok ? "deleted" : "kept");
            var name = await output.InputAsync("Name?", @default: "x");
            output.Text($"name: {name ?? "(none)"}");
            return ok ? 0 : 2;
        }
    }

    /// <summary>A command that opens an interactive session (titled with the first positional, if any).</summary>
    private sealed class SessionProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "sess";
        public override string Description { get; set; } = "Opens a session";

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var title = string.IsNullOrEmpty(command.Value) ? null : command.Value;
            output.Text("connecting");
            output.Session("/ws/v1/qcli/docker/exec", new Dictionary<string, string> { ["host"] = "local", ["container"] = "web" }, title);
            return Task.FromResult(0);
        }
    }

    private static Task<McpPlainHost> StartAsync(int promptTimeoutSeconds = 300) =>
        McpPlainHost.StartAsync(cli =>
        {
            cli.ServerOptions.PromptTimeoutSeconds = promptTimeoutSeconds;
            cli.AddProcessor(new DemoCommand()).AddProcessor(new AskProcessor()).AddProcessor(new SessionProcessor());
        });

    private static object Body(string command, string[]? chain = null, object? args = null, int? version = null, bool? interactive = null, bool? sessions = null, string? value = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["command"] = command,
            ["chainCommands"] = chain ?? [],
            ["rawCommand"] = string.Join(' ', new[] { command }.Concat(chain ?? [])),
            ["args"] = args ?? new Dictionary<string, object>(),
        };
        if (version != null) body["outputVersion"] = version;
        if (interactive != null) body["interactive"] = interactive;
        if (sessions != null) body["sessions"] = sessions;
        if (value != null) body["value"] = value;
        return body;
    }

    private static async Task<JsonElement> ExecuteAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/v1/qcli/execute", body);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Reads SSE events from an open stream, answering prompts through <paramref name="onPrompt"/>.</summary>
    private static async Task<List<(string Event, JsonElement Data, string Raw)>> StreamAsync(HttpClient client, object body,
        Func<JsonElement, Task>? onPrompt = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qcli/execute/stream") { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var events = new List<(string, JsonElement, string)>();
        string? name = null;
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line["event: ".Length..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                var data = JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone();
                events.Add((name!, data, line["data: ".Length..]));
                if (name == "prompt" && onPrompt != null) await onPrompt(data);
                if (name is "done" or "error") break;
            }
        }
        return events;
    }

    private static string? Value(JsonElement block) =>
        block.TryGetProperty("value", out var value) ? value.ToString() : null;

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, object answer) =>
        client.PostAsJsonAsync("/api/v1/qcli/execute/stream/answer", answer);

    /// <summary>
    /// <c>demo output</c> writes the same blocks as the Node server's reference streams
    /// (cli-server-node <c>demo/output-v2.expected.jsonl</c> and <c>output-v1.expected.jsonl</c>, copied to
    /// <c>fixtures/output-v2/</c>), compared as parsed JSON.
    /// </summary>
    [Theory]
    [InlineData(2, "output-v2.expected.jsonl")]
    [InlineData(1, "output-v1.expected.jsonl")]
    public async Task DemoOutput_StreamsTheReferenceBlocks(int version, string file)
    {
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "output-v2", file))
            .Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)).ToList();
        await using var h = await StartAsync();

        var events = await StreamAsync(h.Client, Body("demo", ["output"], version: version));
        // The same bytes too: key order and the raw "·"
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "output-v2", file)).Where(l => l.Length > 0).ToList();
        Assert.Equal(lines, events.Where(e => e.Event == "output").Select(e => e.Raw));
        var outputs = events.Where(e => e.Event == "output").Select(e => JsonNode.Parse(e.Data.GetRawText())).ToList();

        Assert.Equal(expected.Count, outputs.Count);
        for (var i = 0; i < expected.Count; i++)
            Assert.True(JsonNode.DeepEquals(expected[i], outputs[i]), $"Block {i}:\nexpected {expected[i]!.ToJsonString()}\nactual   {outputs[i]!.ToJsonString()}");
        if (version == 1)
        {
            // /execute gives a v1 client the same blocks
            var collected = await ExecuteAsync(h.Client, Body("demo", ["output"]));
            var blocks = collected.GetProperty("outputs").EnumerateArray().Select(o => JsonNode.Parse(o.GetRawText())).ToList();
            Assert.True(expected.Zip(blocks).All(p => JsonNode.DeepEquals(p.First, p.Second)) && blocks.Count == expected.Count);
        }
    }

    [Fact]
    public async Task Capabilities_SayOutputVersion2_AndPrompts()
    {
        await using var h = await StartAsync();
        var caps = await h.Client.GetFromJsonAsync<JsonElement>("/api/v1/qcli/capabilities");
        Assert.Equal(2, caps.GetProperty("outputVersion").GetInt32());
        Assert.True(caps.GetProperty("prompts").GetBoolean());
    }

    [Fact]
    public async Task Capabilities_SaySessions()
    {
        await using var h = await StartAsync();
        var caps = await h.Client.GetFromJsonAsync<JsonElement>("/api/v1/qcli/capabilities");
        Assert.True(caps.GetProperty("sessions").GetBoolean());
    }

    [Theory]
    [InlineData("web", "This command opens an interactive session (web). Run it in a web CLI terminal, version 2.12 or newer")]
    [InlineData(null, "This command opens an interactive session. Run it in a web CLI terminal, version 2.12 or newer")]
    public async Task Session_WithoutSessions_IsAnError_OnExecute_AndOnTheStream(string? title, string message)
    {
        await using var h = await StartAsync();

        var result = await ExecuteAsync(h.Client, Body("sess", version: 2, value: title));
        Assert.Equal(1, result.GetProperty("exitCode").GetInt32());
        var outputs = result.GetProperty("outputs").EnumerateArray().ToList();
        Assert.Equal(2, outputs.Count);
        Assert.Equal("error", outputs[1].GetProperty("style").GetString());
        Assert.Equal(message, Value(outputs[1]));

        var events = await StreamAsync(h.Client, Body("sess", version: 2, value: title));
        var error = events.Where(e => e.Event == "output").Select(e => e.Data).Last();
        Assert.Equal(message, Value(error));
        Assert.Equal(1, events.Single(e => e.Event == "done").Data.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Session_WithSessions_IsTheLastBlock_OnExecute_AndOnTheStream()
    {
        await using var h = await StartAsync();
        var expected = JsonNode.Parse("""{ "type": "session", "path": "/ws/v1/qcli/docker/exec", "params": { "host": "local", "container": "web" }, "title": "web" }""");

        var result = await ExecuteAsync(h.Client, Body("sess", version: 2, sessions: true, value: "web"));
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        var blocks = result.GetProperty("outputs").EnumerateArray().ToList();
        Assert.Equal(2, blocks.Count);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(blocks[1].GetRawText())), blocks[1].GetRawText());

        var events = await StreamAsync(h.Client, Body("sess", version: 2, sessions: true, value: "web"));
        var streamed = events.Where(e => e.Event == "output").Select(e => e.Data).ToList();
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(streamed.Last().GetRawText())));
        Assert.Equal(0, events.Single(e => e.Event == "done").Data.GetProperty("exitCode").GetInt32());

        // Without a title, params and title are left out
        var bare = await ExecuteAsync(h.Client, Body("sess", version: 2, sessions: true));
        Assert.DoesNotContain("\"title\"", bare.GetProperty("outputs")[1].GetRawText());
    }

    [Fact]
    public async Task Session_ForAV1Client_IsAText()
    {
        await using var h = await StartAsync();

        var titled = await ExecuteAsync(h.Client, Body("sess", version: 1, sessions: true, value: "web"));
        Assert.Equal("Interactive session: web", Value(titled.GetProperty("outputs")[1]));
        var bare = await ExecuteAsync(h.Client, Body("sess", version: 1, sessions: true));
        Assert.Equal("Interactive session", Value(bare.GetProperty("outputs")[1]));
    }

    [Fact]
    public async Task Execute_V2_CollectsTheLastVersionOfEachId()
    {
        await using var h = await StartAsync();
        var result = await ExecuteAsync(h.Client, Body("demo", ["output"], version: 2));

        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        var outputs = result.GetProperty("outputs").EnumerateArray().ToList();
        Assert.Equal(
            ["heading", "text", "table", "key-value", "panel", "tree", "code", "diff", "chart", "chart", "callout", "link", "progress", "actions"],
            outputs.Select(o => o.GetProperty("type").GetString()));
        var progress = outputs.Single(o => o.GetProperty("type").GetString() == "progress");
        Assert.Equal("Finished", progress.GetProperty("label").GetString());
        Assert.True(progress.GetProperty("done").GetBoolean());
        var table = outputs[2];
        Assert.Equal(1048576, table.GetProperty("rows")[0][2].GetInt64());
        Assert.Equal("1048576", table.GetProperty("rows")[0][2].GetRawText());
        Assert.False(table.TryGetProperty("interactive", out _));
    }

    [Fact]
    public async Task Execute_WithoutAVersion_AnswersV1Only()
    {
        await using var h = await StartAsync();
        var result = await ExecuteAsync(h.Client, Body("demo", ["output"]));

        var outputs = result.GetProperty("outputs").EnumerateArray().ToList();
        Assert.All(outputs, o => Assert.Contains(o.GetProperty("type").GetString(), new[] { "text", "table", "list", "json", "key-value" }));
        Assert.All(outputs, o => Assert.False(o.TryGetProperty("id", out _)));
        Assert.Equal("Output v2", outputs[0].GetProperty("value").GetString());
        Assert.Contains(outputs, o => o.GetProperty("type").GetString() == "text" && o.GetProperty("value").GetString() == "Finished");
        Assert.DoesNotContain(outputs, o => o.GetProperty("type").GetString() == "text" && o.GetProperty("value").GetString() == "Working");
        var table = outputs.Single(o => o.GetProperty("type").GetString() == "table");
        Assert.Equal("1.0 MB", table.GetProperty("rows")[0][2].GetString());
        Assert.False(table.TryGetProperty("columns", out _));
    }

    [Fact]
    public async Task Stream_V2_SendsEveryVersion_ThenDone()
    {
        await using var h = await StartAsync();
        var events = await StreamAsync(h.Client, Body("demo", ["output"], version: 2));

        var progress = events.Where(e => e.Event == "output" && e.Data.GetProperty("type").GetString() == "progress").ToList();
        Assert.Equal(2, progress.Count);
        Assert.Equal("Working", progress[0].Data.GetProperty("label").GetString());
        Assert.Equal("done", events[^1].Event);
        Assert.Equal(0, events[^1].Data.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Stream_Prompt_IsAnswered_ThroughTheAnswerEndpoint()
    {
        await using var h = await StartAsync();
        JsonElement? prompt = null;
        var events = await StreamAsync(h.Client,
            Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true }, version: 2, interactive: true),
            async p =>
            {
                prompt = p;
                // Another prompt id and an unknown stream are refused
                Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(h.Client, new { streamId = p.GetProperty("streamId").GetString(), id = "p9", value = true })).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(h.Client, new { streamId = "nope", id = "p1", value = true })).StatusCode);
                var answered = await AnswerAsync(h.Client, new { streamId = p.GetProperty("streamId").GetString(), id = "p1", value = false });
                Assert.Equal(HttpStatusCode.NoContent, answered.StatusCode);
            });

        Assert.NotNull(prompt);
        Assert.Equal("p1", prompt!.Value.GetProperty("id").GetString());
        Assert.Equal("confirm", prompt.Value.GetProperty("kind").GetString());
        Assert.Equal("Continue?", prompt.Value.GetProperty("message").GetString());
        Assert.True(prompt.Value.GetProperty("default").GetBoolean());
        Assert.False(prompt.Value.TryGetProperty("options", out _));
        Assert.Equal(22, prompt.Value.GetProperty("streamId").GetString()!.Length); // 128 bits, base64url
        Assert.Contains(events, e => e.Event == "output" && Value(e.Data) == "Answer: no");
        Assert.Equal("done", events[^1].Event);

        // The stream is finished: a late answer is refused
        var late = await AnswerAsync(h.Client, new { streamId = prompt.Value.GetProperty("streamId").GetString(), id = "p1", value = true });
        Assert.Equal(HttpStatusCode.NotFound, late.StatusCode);
        Assert.Equal(0, h.Host.Services.GetRequiredService<CliPromptBroker>().OpenStreams);
    }

    [Fact]
    public async Task Stream_CancelledPrompt_IsFalse()
    {
        await using var h = await StartAsync();
        var events = await StreamAsync(h.Client,
            Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true }, version: 2, interactive: true),
            async p => await AnswerAsync(h.Client, new { streamId = p.GetProperty("streamId").GetString(), id = "p1", cancelled = true }));

        Assert.Contains(events, e => e.Event == "output" && Value(e.Data) == "Answer: no");
    }

    [Fact]
    public async Task Stream_PromptTimesOut_AsCancelled()
    {
        await using var h = await StartAsync(promptTimeoutSeconds: 1);
        var events = await StreamAsync(h.Client,
            Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true }, version: 2, interactive: true));

        Assert.Contains(events, e => e.Event == "prompt");
        Assert.Contains(events, e => e.Event == "output" && Value(e.Data) == "Answer: no");
    }

    [Fact]
    public async Task Stream_FlagAnswersWithoutAsking()
    {
        await using var h = await StartAsync();
        var events = await StreamAsync(h.Client,
            Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true, ["yes"] = true }, version: 2, interactive: true));

        Assert.DoesNotContain(events, e => e.Event == "prompt");
        Assert.Contains(events, e => e.Event == "output" && Value(e.Data) == "Answer: yes");
    }

    [Fact]
    public async Task NotInteractive_TakesTheDefault_OrEndsWithTheError()
    {
        await using var h = await StartAsync();

        var demoResult = await ExecuteAsync(h.Client, Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true }, version: 2));
        Assert.Contains(demoResult.GetProperty("outputs").EnumerateArray(), o => Value(o) == "Answer: yes");

        var ask = await ExecuteAsync(h.Client, Body("ask", version: 2));
        Assert.Equal(1, ask.GetProperty("exitCode").GetInt32());
        var error = Assert.Single(ask.GetProperty("outputs").EnumerateArray());
        Assert.Equal("This command needs an answer (Delete 14 runs?). Run it in an interactive terminal, or pass --yes", error.GetProperty("value").GetString());
        Assert.Equal("error", error.GetProperty("style").GetString());

        // A stream that is not interactive ends the same way, with done
        var events = await StreamAsync(h.Client, Body("ask", version: 2));
        Assert.Equal("error", events[0].Data.GetProperty("style").GetString());
        Assert.Equal(1, events[^1].Data.GetProperty("exitCode").GetInt32());

        var withYes = await ExecuteAsync(h.Client, Body("ask", args: new Dictionary<string, object> { ["yes"] = true }, version: 2));
        Assert.Equal(0, withYes.GetProperty("exitCode").GetInt32());
        Assert.Equal(["deleted", "name: x"], withYes.GetProperty("outputs").EnumerateArray().Select(o => o.GetProperty("value").GetString()));
    }

    [Fact]
    public async Task AbortedRequest_CancelsTheWaitingPrompt_AndClosesTheStream()
    {
        await using var h = await StartAsync();
        var broker = h.Host.Services.GetRequiredService<CliPromptBroker>();
        using var abort = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qcli/execute/stream")
        {
            Content = JsonContent.Create(Body("demo", ["output"], new Dictionary<string, object> { ["prompt"] = true }, version: 2, interactive: true)),
        };
        var response = await h.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, abort.Token);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(abort.Token));
        string? streamId = null;
        while (streamId == null && await reader.ReadLineAsync(abort.Token) is { } line)
        {
            if (line.StartsWith("data: {\"streamId\"", StringComparison.Ordinal))
                streamId = JsonDocument.Parse(line["data: ".Length..]).RootElement.GetProperty("streamId").GetString();
        }
        Assert.NotNull(streamId);
        Assert.Equal(1, broker.OpenStreams);

        // The client goes away
        abort.Cancel();
        reader.Dispose();
        response.Dispose();
        for (var i = 0; i < 100 && broker.OpenStreams > 0; i++) await Task.Delay(20);
        Assert.Equal(0, broker.OpenStreams);
        Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(h.Client, new { streamId, id = "p1", value = true })).StatusCode);
    }

    [Fact]
    public async Task Answer_WithoutAStream_Is404()
    {
        await using var h = await StartAsync();
        var response = await AnswerAsync(h.Client, new { streamId = "x", id = "p1", value = true });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Mcp_GetsTheTextOfTheDowngradedBlocks()
    {
        await using var h = await StartAsync();
        var executor = h.Host.Services.GetRequiredService<ICliCommandExecutorService>();
        var response = await executor.ExecuteAsync(new CliProcessCommand { Command = "demo", ChainCommands = ["output"] });
        var text = Qodalis.Cli.Mcp.CliMcpServer.RenderText(response.Outputs);

        Assert.Contains("Output v2", text);
        Assert.Contains("backup | running | 1.0 MB | 1.5 s | 2026-12-03T10:15:00Z | yes | db, nightly", text);
        Assert.Contains("Uptime: 2h 5m", text);
        Assert.Contains("Restart: admin restart", text);
    }

    [Fact]
    public async Task TextMethod_OfAnOutputProcessor_IsThePlainTextOfItsBlocks()
    {
        var text = await new demo::Qodalis.Cli.Demo.Processors.CliDemoOutputProcessor()
            .HandleAsync(new CliProcessCommand { Command = "demo", ChainCommands = ["output"] });

        Assert.StartsWith("Output v2\n2 jobs failed\nName | State | Size", text);
        Assert.Contains("Heads up: 2 jobs failed", text);
        Assert.EndsWith("Restart: admin restart\nLogs: server logs", text);
    }
}

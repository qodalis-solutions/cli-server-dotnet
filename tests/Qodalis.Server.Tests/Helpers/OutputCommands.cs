using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Models;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests.Helpers;

/// <summary>
/// Runs a command line through <c>POST /api/v1/qd/execute/stream</c> as an interactive v2 client (the web
/// terminal), answering its prompts. The text is the final blocks (a progress replaced by its last version)
/// downgraded the way a v1 client and MCP see them.
/// </summary>
internal static class OutputCommands
{
    /// <summary>The result of a streamed command.</summary>
    /// <param name="ExitCode">The exit code of the <c>done</c> event.</param>
    /// <param name="Text">The plain text of the final blocks.</param>
    /// <param name="Prompts">The prompts asked, in order.</param>
    /// <param name="Blocks">The final v2 blocks.</param>
    public sealed record Result(int ExitCode, string Text, List<JsonElement> Prompts, List<CliServerOutput> Blocks);

    /// <summary>
    /// Streams <paramref name="line"/> (chain through <paramref name="registry"/>); each prompt is answered with
    /// <paramref name="answer"/> (given the prompt; <c>null</c> cancels it).
    /// </summary>
    public static async Task<Result> StreamAsync(HttpClient client, ICliCommandRegistry registry, string line,
        Func<JsonElement, object?>? answer = null, string? token = null, bool interactive = true)
    {
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body(line, registry))!.AsObject();
        body["outputVersion"] = 2;
        body["interactive"] = interactive;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute/stream")
        {
            Content = JsonContent.Create(body),
        };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var blocks = new List<CliServerOutput>();
        var prompts = new List<JsonElement>();
        var exitCode = -1;
        string? name = null;
        while (await reader.ReadLineAsync() is { } raw)
        {
            if (raw.StartsWith("event: ", StringComparison.Ordinal)) name = raw["event: ".Length..];
            else if (raw.StartsWith("data: ", StringComparison.Ordinal))
            {
                var data = JsonDocument.Parse(raw["data: ".Length..]).RootElement.Clone();
                switch (name)
                {
                    case "output":
                        var block = data.Deserialize<CliServerOutput>(OutputV2VectorTests.Json)!;
                        var index = block.Id == null ? -1 : blocks.FindIndex(b => b.Id == block.Id);
                        if (index >= 0) blocks[index] = block;
                        else blocks.Add(block);
                        break;
                    case "prompt":
                    {
                        prompts.Add(data);
                        var value = answer?.Invoke(data);
                        object reply = value == null
                            ? new { streamId = data.GetProperty("streamId").GetString(), id = data.GetProperty("id").GetString(), cancelled = true }
                            : new { streamId = data.GetProperty("streamId").GetString(), id = data.GetProperty("id").GetString(), value };
                        using var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute/stream/answer") { Content = JsonContent.Create(reply) };
                        if (token != null) post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        using var answered = await client.SendAsync(post);
                        answered.EnsureSuccessStatusCode();
                        break;
                    }
                    case "done":
                        exitCode = data.GetProperty("exitCode").GetInt32();
                        break;
                }
                if (name is "done" or "error") break;
            }
        }
        return new Result(exitCode, CliOutputDowngrade.RenderText(blocks), prompts, blocks);
    }
}

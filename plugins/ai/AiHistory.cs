using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>What <see cref="AiHistory.FitAsync"/> is given.</summary>
public sealed class AiFitInput
{
    public required IReadOnlyList<AiStoredMessage> Messages { get; init; }
    public string? Summary { get; init; }

    /// <summary>The index of the last message the summary covers.</summary>
    public int? SummaryUpTo { get; init; }

    public required long ContextWindow { get; init; }
    public required Func<string, Task<string>> Summarise { get; init; }

    /// <summary>The provider the request goes to (reasoning and provider data go back only to it).</summary>
    public string? ProviderType { get; init; }

    /// <summary>Tokens the rest of the request takes (instructions, tool definitions).</summary>
    public long OverheadTokens { get; init; }

    /// <summary>Summarise whatever whole turns can be cut, however small the history is (the provider said the request was too long).</summary>
    public bool Force { get; init; }
}

/// <summary>What goes to the model: the history after the summary, and the summary and the index it covers (changed or not).</summary>
public sealed record AiFittedHistory(List<AiMessage> Messages, string? Summary, int? SummaryUpTo);

/// <summary>
/// The history a model call sends (spec section 4.7). The conversation's messages go as they are; when the estimated size of the request passes 70% of the model's context window, the oldest whole turns are replaced
/// by one summary made with the small model, kept on the conversation (<c>summary</c>, <c>summaryUpTo</c>). Messages are never deleted for this: the person still sees everything. A turn is a user message with
/// everything up to the next one, so a tool call never ends up in the summary while its result stays (or the other way round).
/// </summary>
public static class AiHistory
{
    /// <summary>The share of the context window that triggers a summary.</summary>
    public const double SummariseAt = 0.7;

    /// <summary>The share the history is cut down to, so that the next turn does not summarise again at once.</summary>
    public const double SummariseTo = 0.5;

    /// <summary>The tokens of a text, estimated (four characters a token).</summary>
    public static long EstimateTokens(long chars) => (chars + 3) / 4;

    private static long SizeOf(JsonObject part) => part["kind"]?.GetValue<string>() switch
    {
        "tool-call" => (part["name"]?.GetValue<string>().Length ?? 0) + (part["args"] is null ? 2 : AiJson.Text(part["args"]).Length),
        // An image or a file counts by what it is sent as; a flat figure keeps the estimate stable
        "image" or "file" => 4000,
        _ => part["text"]?.GetValue<string>().Length ?? 0,
    };

    private static long CharsOf(AiStoredMessage m) =>
        m.Role == "tool" ? Math.Min(m.Result is null ? 0 : AiResults.ModelText(m.Result).Length, AiResults.ModelResultLimit) + 16 : m.Parts.Sum(SizeOf) + 16;

    private static string Transcript(IEnumerable<AiStoredMessage> messages, string? summary)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(summary)) lines.Add($"Summary so far:\n{summary}");
        foreach (var m in messages)
        {
            if (m.Role == "tool")
            {
                lines.Add($"Tool result ({m.Result?.CallId ?? "?"}){(m.Result?.IsError == true ? " [error]" : "")}: {AiTruncate.Middle(m.Result?.Text ?? "", 2000).Text}");
                continue;
            }
            var who = m.Role == "user" ? "Person" : "Assistant";
            var body = string.Join(" ", m.Parts.Select(p => p["kind"]?.GetValue<string>() switch
            {
                "text" => p["text"]?.GetValue<string>() ?? "",
                "tool-call" => $"[called {p["name"]?.GetValue<string>()} {AiTruncate.Middle(p["args"] is null ? "{}" : AiJson.Text(p["args"]), 500).Text}]",
                "image" => $"[an image: {p["mediaType"]?.GetValue<string>()}]",
                "file" => $"[a file: {p["name"]?.GetValue<string>()}]",
                _ => "",
            }).Where(t => t.Length > 0));
            lines.Add($"{who}: {body}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>The first message of a request that carries a summary: the summary in front of what the person wrote (a user message, so roles keep alternating).</summary>
    private static List<AiMessage> WithSummary(List<AiMessage> messages, string summary)
    {
        var note = new JsonObject { ["kind"] = "text", ["text"] = $"[Summary of the earlier part of this conversation]\n{summary}\n[End of the summary]" };
        if (messages.Count > 0 && messages[0].Role == "user")
            return [new AiMessage { Role = "user", Parts = [note, .. messages[0].Parts ?? []] }, .. messages.Skip(1)];
        return [new AiMessage { Role = "user", Parts = [note] }, .. messages];
    }

    /// <summary>The messages for a model call, with the oldest turns summarised when the request is too big.</summary>
    public static async Task<AiFittedHistory> FitAsync(AiFitInput i)
    {
        var covered = i.Summary is not null && i.SummaryUpTo is not null ? i.SummaryUpTo.Value : -1;
        var live = i.Messages.Where(m => m.Index > covered).ToList();
        AiFittedHistory Keeps(string? summary, List<AiStoredMessage> rest)
        {
            var messages = ToModelMessages(rest, i.ProviderType);
            return new AiFittedHistory(summary is not null ? WithSummary(messages, summary) : messages, summary, summary is not null && covered >= 0 ? covered : null);
        }
        var summaryChars = i.Summary?.Length ?? 0;
        long Total(IEnumerable<AiStoredMessage> rest) => EstimateTokens(summaryChars + rest.Sum(CharsOf)) + i.OverheadTokens;
        var limit = i.ContextWindow * SummariseAt;
        if (!i.Force && Total(live) <= limit) return Keeps(i.Summary, live);
        // The turn boundaries: the positions in `live` where a user message starts (the first never counts)
        var starts = live.Select((m, at) => m.Role == "user" ? at : -1).Where(at => at > 0).ToList();
        // Cut the oldest turns until what is left is small enough; the newest turn always stays
        // A forced cut (the provider said the request is too long) goes to at most half of what there is, even where it is under the usual target
        var target = i.Force ? Math.Min(i.ContextWindow * SummariseTo, Total(live) / 2d) : i.ContextWindow * SummariseTo;
        var cut = -1;
        foreach (var at in starts)
        {
            cut = at;
            if (Total(live.Skip(at)) <= target) break;
        }
        if (cut <= 0) return Keeps(i.Summary, live);
        var gone = live.Take(cut).ToList();
        var kept = live.Skip(cut).ToList();
        var summary = (await i.Summarise(Transcript(gone, i.Summary))).Trim();
        if (summary.Length == 0) return Keeps(i.Summary, live);
        return new AiFittedHistory(WithSummary(ToModelMessages(kept, i.ProviderType), summary), summary, gone[^1].Index);
    }

    /// <summary>Reasoning and provider data only go back to the provider that made them; results are cut to 20000 characters.</summary>
    public static List<AiMessage> ToModelMessages(IEnumerable<AiStoredMessage> stored, string? providerType)
    {
        var output = new List<AiMessage>();
        foreach (var m in stored)
        {
            if (m.Role == "user") output.Add(new AiMessage { Role = "user", Parts = [.. m.Parts.Select(p => (JsonObject)p.DeepClone())] });
            else if (m.Role == "assistant")
            {
                var same = providerType is not null && m.ProviderData is not null && m.ProviderData.Type == providerType;
                output.Add(new AiMessage
                {
                    Role = "assistant",
                    Parts = [.. m.Parts.Where(p => same || p["kind"]?.GetValue<string>() != "reasoning").Select(p => (JsonObject)p.DeepClone())],
                    ProviderData = same ? m.ProviderData : null,
                });
            }
            else if (m.Result is { } r)
                output.Add(new AiMessage { Role = "tool", CallId = r.CallId, Text = AiTruncate.Middle(AiResults.ModelText(r), AiResults.ModelResultLimit).Text, IsError = r.IsError });
        }
        return output;
    }
}

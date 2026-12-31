using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>What a tool gave, before it is stored: its text, whether it failed, blocks and structured content.</summary>
public sealed class AiRawResult
{
    public required string Text { get; init; }
    public bool IsError { get; init; }
    public JsonNode? Blocks { get; init; }
    public JsonNode? Structured { get; init; }
}

/// <summary>Tool results and the closing of calls: what is stored for a call, what the person and the model get of it (spec 4.3).</summary>
public static class AiResults
{
    /// <summary>The characters of a tool result the model gets, the bytes kept in the stored message, and the characters in a <c>tool-result</c> event.</summary>
    public const int ModelResultLimit = 20_000;

    public const int StoredResultLimit = 1024 * 1024;
    public const int EventResultLimit = 4000;

    /// <summary>The most the blocks of a result may weigh (JSON text) in an event.</summary>
    public const int EventBlocksLimit = 16 * 1024;

    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The text of a stored result as the model gets it, before the cut: JSON the tools printed with indentation goes compact (the stored text and what the Console shows stay as they are). Structured data whose
    /// indented form is the text, or a text that parses as JSON and starts with <c>{</c> or <c>[</c> and a line break (when there is no structured data), is written with no spaces; any other text is unchanged.
    /// </summary>
    public static string ModelText(AiToolResult result)
    {
        var (text, structured) = (result.Text, result.Structured);
        if (structured is not null)
        {
            try
            {
                return structured.ToJsonString(PrettyJson) == text ? structured.ToJsonString(CompactJson) : text;
            }
            catch (Exception)
            {
                return text;
            }
        }
        if (text.Length > 1 && text[0] is '{' or '[' && (text[1] == '\n' || (text[1] == '\r' && text.Length > 2 && text[2] == '\n')))
        {
            try
            {
                return JsonNode.Parse(text)?.ToJsonString(CompactJson) ?? text;
            }
            catch (Exception)
            {
                return text;
            }
        }
        return text;
    }

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>The text cut in the middle to at most <paramref name="limit"/> bytes of UTF-8.</summary>
    public static (string Text, bool Truncated) CutToBytes(string text, int limit)
    {
        if (Bytes(text) <= limit) return (text, false);
        var chars = limit;
        var cut = AiTruncate.Middle(text, chars).Text;
        // Multi-byte characters weigh more than one unit: shrink the room until the bytes fit
        for (var i = 0; i < 20; i++)
        {
            var size = Bytes(cut);
            if (size <= limit) break;
            chars = Math.Max(1, (int)((long)chars * limit / size) - 8);
            cut = AiTruncate.Middle(text, chars).Text;
        }
        return (cut, true);
    }

    /// <summary>The value with every registered secret masked in its strings (deep). Never changes the value it is given.</summary>
    public static JsonNode? RedactDeep(JsonNode? value) => value switch
    {
        null => null,
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, RedactDeep(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(RedactDeep)]),
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(QdSecretRedaction.Redact(s)),
        _ => value.DeepClone(),
    };

    /// <summary>
    /// The arguments the person sent back, with every value that is exactly the redacted form of the original value at the same path put back to the original
    /// (the approval view showed the mask, and posting it back must not run the tool with the mask). What the person really changed stays.
    /// </summary>
    public static JsonNode? RestoreMasked(JsonNode? edited, JsonNode? original)
    {
        if (original is not null && edited is not null && AiApprovals.CanonicalJson(RedactDeep(original)) == AiApprovals.CanonicalJson(edited)) return original.DeepClone();
        if (edited is JsonArray ea && original is JsonArray oa)
            return new JsonArray([.. ea.Select((v, i) => i < oa.Count ? RestoreMasked(v, oa[i]) : v?.DeepClone())]);
        if (edited is JsonObject eo && original is JsonObject oo)
            return new JsonObject(eo.Select(p => KeyValuePair.Create(p.Key, oo.ContainsKey(p.Key) ? RestoreMasked(p.Value, oo[p.Key]) : p.Value?.DeepClone())));
        return edited?.DeepClone();
    }

    public static string RedactText(string text) => QdSecretRedaction.Redact(text) ?? "";

    public static JsonObject RedactDeep(JsonObject value) => (JsonObject)RedactDeep((JsonNode)value)!;

    /// <summary>A tool's output blocks as the JSON of the output model (camelCase, <c>type</c> as discriminator).</summary>
    public static JsonNode? BlocksToJson(IReadOnlyList<CliServerOutput>? blocks) =>
        blocks is null ? null : JsonSerializer.SerializeToNode(blocks, typeof(IReadOnlyList<CliServerOutput>), AiJson.Options);

    /// <summary>The compact JSON of a value; a number that is not finite is written as null and nothing here throws.</summary>
    public static string Compact(JsonNode? value) => value is null ? "null" : value.ToJsonString(AiJson.Options);

    /// <summary>Masks the secrets of a result, applies the limits, stores it as a <c>tool</c> message and announces it.</summary>
    public static async Task StoreAsync(AiTurnRunner runner, AiRun run, string callId, AiRawResult raw)
    {
        // Another copy owns the conversation now: a turn that lost it writes nothing
        if (await runner.NotOursAsync(run)) return;
        var truncated = false;
        var blocksText = raw.Blocks is not null ? Compact(RedactDeep(AiJson.Sanitize(raw.Blocks))) : null;
        var structuredText = raw.Structured is not null ? Compact(RedactDeep(AiJson.Sanitize(raw.Structured))) : null;
        var redacted = QdSecretRedaction.Redact(raw.Text);

        int Size() => Bytes(redacted) + Bytes(blocksText ?? "") + Bytes(structuredText ?? "");

        // The stored result as a whole (text, blocks, structured) is at most 1 MiB of UTF-8: structured and blocks go first, then the text is cut
        if (Size() > StoredResultLimit && structuredText is not null) (structuredText, truncated) = (null, true);
        if (Size() > StoredResultLimit && blocksText is not null) (blocksText, truncated) = (null, true);
        var (text, textCut) = CutToBytes(redacted, StoredResultLimit);
        truncated = truncated || textCut;
        var result = new AiToolResult
        {
            CallId = callId, Text = text, Blocks = blocksText is not null ? JsonNode.Parse(blocksText) : null, Structured = structuredText is not null ? JsonNode.Parse(structuredText) : null,
            IsError = raw.IsError, Truncated = truncated,
        };
        await runner.Deps.Store.Messages.AppendAsync(new AiStoredMessage
        {
            Id = Guid.NewGuid().ToString(), ConversationId = run.ConversationId, Role = "tool", Parts = [], Result = result, CreatedAt = runner.Stamp(),
        });
        var (shortText, shortCut) = AiTruncate.Middle(result.Text, EventResultLimit);
        var eventBlocks = blocksText is not null && blocksText.Length <= EventBlocksLimit;
        var data = new JsonObject { ["callId"] = callId, ["isError"] = raw.IsError, ["text"] = shortText };
        if (eventBlocks) data["blocks"] = result.Blocks?.DeepClone();
        data["truncated"] = truncated || shortCut || (blocksText is not null && !eventBlocks);
        await runner.EmitAsync(run.ConversationId, "tool-result", data);
    }

    /// <summary>
    /// Gives every call that has no result an error result (a turn that ends leaves none open: the next request would be invalid). <paramref name="text"/> may depend on the approval of
    /// the call; <paramref name="keep"/> leaves the calls it is true for open (pending approvals wait for the person); <paramref name="expireApproved"/> ends the approvals of the calls it
    /// closed that were approved (the call never ran, so the decision no longer stands).
    /// </summary>
    public static async Task CloseOpenCallsAsync(AiTurnRunner runner, string conversationId, Func<AiApproval?, string> text, Func<AiApproval?, bool>? keep = null, bool expireApproved = false)
    {
        var store = runner.Deps.Store;
        var stored = await store.Messages.AllAsync(conversationId);
        var answered = stored.Where(m => m is { Role: "tool", Result: not null }).Select(m => m.Result!.CallId).ToHashSet();
        var approvals = await store.Approvals.ListAsync(conversationId);
        var approved = new List<string>();
        foreach (var message in stored)
        {
            if (message.Role != "assistant") continue;
            foreach (var part in message.Parts)
            {
                if (part["kind"]?.GetValue<string>() != "tool-call") continue;
                var callId = part["callId"]!.GetValue<string>();
                if (answered.Contains(callId)) continue;
                var approval = approvals.FirstOrDefault(a => a.CallId == callId);
                if (keep is not null && keep(approval)) continue;
                answered.Add(callId);
                var said = text(approval);
                await store.Messages.AppendAsync(new AiStoredMessage
                {
                    Id = Guid.NewGuid().ToString(), ConversationId = conversationId, Role = "tool", Parts = [], Result = new AiToolResult { CallId = callId, Text = said, IsError = true }, CreatedAt = runner.Stamp(),
                });
                await runner.EmitAsync(conversationId, "tool-result", new JsonObject { ["callId"] = callId, ["isError"] = true, ["text"] = said, ["truncated"] = false });
                if (approval is { Status: "approved" }) approved.Add(callId);
            }
        }
        if (expireApproved && approved.Count > 0)
        {
            await store.Approvals.ExpireApprovedAsync(conversationId, approved);
            foreach (var a in approvals.Where(a => approved.Contains(a.CallId)))
                await runner.EmitAsync(conversationId, "approval-decided", new JsonObject { ["approvalId"] = a.Id, ["status"] = "expired" });
        }
    }

    public static Task CloseOpenCallsAsync(AiTurnRunner runner, string conversationId, string text, Func<AiApproval?, bool>? keep = null, bool expireApproved = false) =>
        CloseOpenCallsAsync(runner, conversationId, _ => text, keep, expireApproved);
}

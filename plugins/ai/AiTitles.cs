using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The title of a conversation (spec section 4.3 step 6): made with the small model after the first completed turn, shown to the person as a <c>title</c> event.</summary>
public static class AiTitles
{
    private const string System = "Write a title of at most six words for this conversation. Answer with the title only: no quotes, no full stop, in the language of the person.";
    private const int MaxTitle = 80;
    private const int MaxQuoted = 1500;

    /// <summary>The title as a person reads it: the first line without quotes or a closing full stop, cut to 80 characters.</summary>
    public static string Clean(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        var bare = line.TrimStart('"', '\'', '`', '\u201c', '\u201d', '\u00ab', '\u00bb', '*', '#', ' ', '\t').TrimEnd('"', '\'', '`', '\u201c', '\u201d', '\u00ab', '\u00bb', '*', '.', ' ', '\t').Trim();
        return bare.Length > MaxTitle ? bare[..(MaxTitle - 1)].TrimEnd() + "\u2026" : bare;
    }

    /// <summary>Gives an untitled conversation a title; a failure (a budget, a provider) leaves it untitled and the turn as it ended.</summary>
    public static async Task MakeAsync(AiTurnRunner runner, AiCompletion completion, string conversationId, string userId, Func<bool> lost, CancellationToken cancellationToken)
    {
        try
        {
            if (lost()) return;
            var store = runner.Deps.Store;
            var conversation = await store.Conversations.GetAsync(conversationId);
            if (conversation is null || conversation.Title.Length > 0) return;
            var stored = await store.Messages.AllAsync(conversationId);
            string Say(string role)
            {
                var m = stored.FirstOrDefault(x => x.Role == role);
                var text = string.Join(" ", m?.Parts.Select(p => p["kind"]?.GetValue<string>() == "text" ? p["text"]?.GetValue<string>() ?? "" : "") ?? []);
                return text.Length > MaxQuoted ? text[..MaxQuoted] : text;
            }
            var asked = Say("user");
            if (asked.Trim().Length == 0) return;
            var prompt = $"Person: {asked}\nAssistant: {Say("assistant")}";
            var made = await completion.GenerateAsync(new AiGenerateInput
            {
                Purpose = "title", UserId = userId, ConversationId = conversationId, Which = AiCompletion.Small, System = System, MaxOutputTokens = 40,
                Messages = [new AiMessage { Role = "user", Parts = [new System.Text.Json.Nodes.JsonObject { ["kind"] = "text", ["text"] = prompt }] }],
            }, cancellationToken);
            var title = Clean(made.Text);
            if (title.Length == 0) return;
            // Another turn may have named it meanwhile
            if ((await store.Conversations.GetAsync(conversationId))?.Title is { Length: > 0 }) return;
            await store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { Title = title });
            await runner.EmitAsync(conversationId, "title", new System.Text.Json.Nodes.JsonObject { ["title"] = title });
        }
        catch (Exception e)
        {
            runner.Deps.Logger?.LogDebug("ai: no title for conversation {Id}: {Message}", conversationId, AiResults.RedactText(e.Message));
        }
    }
}

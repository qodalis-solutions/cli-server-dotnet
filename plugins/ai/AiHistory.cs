using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The stored messages as a provider takes them (the summary of a long history comes with the completion service, a later task).</summary>
public static class AiHistory
{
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
                output.Add(new AiMessage { Role = "tool", CallId = r.CallId, Text = AiTruncate.Middle(r.Text, AiResults.ModelResultLimit).Text, IsError = r.IsError });
        }
        return output;
    }
}

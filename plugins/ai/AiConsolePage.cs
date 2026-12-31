using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The Qodalis Console's assistant (<c>@qodalis/console-module-ai</c>): a panel next to every page and an entry of the command palette.</summary>
public static class AiConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "ai",
        Title = "AI assistant",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Asistente de IA", ["fr"] = "Assistant IA", ["de"] = "KI-Assistent", ["pt"] = "Assistente de IA", ["it"] = "Assistente IA",
            ["ja"] = "AIアシスタント", ["ko"] = "AI 어시스턴트", ["zh"] = "AI 助手", ["ru"] = "ИИ-ассистент", ["ro"] = "Asistent AI",
        },
        Icon = "✨",
        Group = "operations",
        Order = 5,
        Permission = "ai:use",
        Widgets = ["panel", "palette"],
    };
}

using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The Qodalis Console's assistant (<c>@qodalis/console-module-ai</c>): a panel next to every page and an entry of the command palette.</summary>
public static class AiConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "ai",
        Title = "Assistant activity",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Actividad del asistente", ["fr"] = "Activité de l\u2019assistant", ["de"] = "Assistent-Aktivität", ["pt"] = "Atividade do assistente",
            ["it"] = "Attività dell\u2019assistente", ["ja"] = "アシスタントのアクティビティ", ["ko"] = "어시스턴트 활동", ["zh"] = "助手活动", ["ru"] = "Активность ассистента",
            ["ro"] = "Activitatea asistentului",
        },
        Icon = "✨",
        Group = "operations",
        Order = 5,
        Permission = "ai:use",
        Widgets = ["panel", "palette"],
    };
}

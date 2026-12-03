using Qodalis.Cli.Models;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The Qodalis Console's Weather page (<c>@qodalis/console-module-weather</c>), embedded in the package and served at
/// <c>/qcli/modules/weather</c> by <c>CliBuilder.AddConsoleModule</c>, with a card on the Overview. No permission: any
/// signed-in user, like the commands and the API.
/// </summary>
public static class WeatherConsolePage
{
    /// <summary>The module info.</summary>
    public static readonly CliConsoleModule Module = new()
    {
        Id = "weather",
        Title = "Weather",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Tiempo",
            ["fr"] = "Météo",
            ["de"] = "Wetter",
            ["pt"] = "Tempo",
            ["it"] = "Meteo",
            ["ja"] = "天気",
            ["ko"] = "날씨",
            ["zh"] = "天气",
            ["ru"] = "Погода",
            ["ro"] = "Vremea",
        },
        Icon = "🌤️",
        Group = "system",
        Order = 100,
        Widgets = ["overview"],
    };
}

using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Weather.WeatherPluginEntry), Id = "weather")]

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// The weather plugin installed from the Console (or <c>qd.AddPlugin&lt;WeatherPluginEntry&gt;(new { defaultLocation = "Paris" })</c>):
/// the <c>weather</c> commands, the weather API (<c>/api/v1/qd/weather</c>) and the Console's Weather page, with the
/// default place as a setting (<c>config set weather.settings.defaultLocation Paris</c>), read on every command and request.
/// </summary>
public sealed class WeatherPluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (the marketplace's <c>config</c>; code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "defaultLocation", Label = "Default location", Description = "The place when a command names none",
            Type = QdConfigEntryTypes.String, Default = "London", Validation = new QdConfigValidation { Required = true, Max = 100 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions
        {
            Title = "Weather", Description = "The weather commands (Open-Meteo)", Settings = [.. Settings],
        });
        context.Builder.AddWeather(o => o.DefaultLocation = () => settings.GetValue("settings", "defaultLocation")?.ToString());
    }
}

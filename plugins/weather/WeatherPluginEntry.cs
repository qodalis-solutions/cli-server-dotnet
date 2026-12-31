using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Weather.WeatherPluginEntry), Id = "weather", Order = 80)]

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// The weather plugin (order 80: after the site plugin, whose block builder it adds a block to) installed from the Console (or <c>qd.AddPlugin&lt;WeatherPluginEntry&gt;(new { defaultLocation = "Paris" })</c>):
/// the <c>weather</c> commands, the weather API (<c>/api/v1/qd/weather</c>) and the Console's Weather page, with the
/// default place as a setting (<c>config set weather.settings.defaultLocation Paris</c>), read on every command and request.
/// </summary>
public sealed class WeatherPluginEntry : IQdPluginEntry
{
    /// <summary>The site plugin is optional: with it the plugin adds the block <c>weather:forecast</c> to the site builder (it then loads after it).</summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["site"] = "*" };

    /// <summary>What it does beyond its server: it adds a block to the site builder, runs a script of its own for the visitors of the sites that use the block, answers anonymous requests and calls Open-Meteo.</summary>
    public IReadOnlyList<string>? Capabilities => ["site-blocks", "visitor-scripts", "public-routes", "outbound-http"];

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
        context.Builder.AddWeather(o =>
        {
            o.DefaultLocation = () => settings.GetValue("settings", "defaultLocation")?.ToString();
            // the site's block service as this plugin sees it: bound to its id, so it registers and removes its own pack and no other
            o.SiteBlocks = () => context.Service<Qodalis.Server.Abstractions.Site.ISiteBlocks>(Qodalis.Server.Abstractions.Site.SiteBlocksConstants.Service);
        });
    }
}

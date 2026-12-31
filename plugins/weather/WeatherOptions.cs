namespace Qodalis.Server.Plugin.Weather;

/// <summary>The weather plugin's options (<c>qd.AddWeather(o =&gt; …)</c>).</summary>
public sealed class WeatherOptions
{
    /// <summary>The place when a command or request names none, read every time (null or blank: London).</summary>
    public Func<string?>? DefaultLocation { get; set; }

    /// <summary>The client that calls Open-Meteo (default: one shared client; tests pass one with a fake handler).</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>The clock of the API's cache (default: the system clock).</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>How the plugin finds the site plugin's block service (<c>site.blocks</c>), looked up on every use. Default: the shared service named <c>site.blocks</c>; a plugin the loader started gets it bound to its own id.</summary>
    public Func<Qodalis.Server.Abstractions.Site.ISiteBlocks?>? SiteBlocks { get; set; }
}

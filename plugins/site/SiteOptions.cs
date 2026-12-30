namespace Qodalis.Server.Plugin.Site;

/// <summary>Options of the site plugin (<c>qd.AddSite(o =&gt; ...)</c>); the plugin's settings of the same names override them.</summary>
public sealed class SiteOptions
{
    /// <summary>The largest file an upload may be, in megabytes (default 10; setting <c>maxUploadMb</c>).</summary>
    public double MaxUploadMb { get; set; } = 10;

    /// <summary><c>Cache-Control: public, max-age=</c> of the served pages (default 60; setting <c>cacheSeconds</c>).</summary>
    public int CacheSeconds { get; set; } = 60;

    /// <summary>The most form posts per hour from one address to one form (default 10; setting <c>submissionsPerHour</c>).</summary>
    public int SubmissionsPerHour { get; set; } = 10;

    /// <summary>The versions kept per site, newest first; the live one is never deleted (default 20; setting <c>keepVersions</c>).</summary>
    public int KeepVersions { get; set; } = 20;

    /// <summary>The most rows fetched of a collection of dynamic data, 1 to 5000 (default 1000; setting <c>dataMaxRows</c>).</summary>
    public int DataMaxRows { get; set; } = 1000;

    /// <summary>How long rows of dynamic data are kept per process, in seconds; 0: not at all (default 30; setting <c>dataCacheSeconds</c>).</summary>
    public int DataCacheSeconds { get; set; } = 30;

    /// <summary>Where uploads are kept on disk, one file per upload. Null: <c>&lt;data folder&gt;/site/media</c>, except with the in-memory store, which keeps them in memory (setting <c>mediaDir</c>).</summary>
    public string? MediaDir { get; set; }

    /// <summary>Whether this process purges old form submissions (a job of the jobs plugin, else a timer). Default true.</summary>
    public bool Background { get; set; } = true;
}

namespace Qodalis.Server.Plugin.Site;

/// <summary>Options of the site plugin (<c>qd.AddSite(o =&gt; ...)</c>); the plugin's settings of the same names override them.</summary>
public sealed class SiteOptions
{
    /// <summary>Owners of block packs that are the host's own code, not plugins the server loads (<c>weather</c>, added in code, always is one): their packs need no declared capability. Any other owner that is not a loaded plugin is refused.</summary>
    public IList<string> HostBlockOwners { get; } = new List<string>();

    /// <summary>The largest file an upload may be, in megabytes (default 10; setting <c>maxUploadMb</c>).</summary>
    public double MaxUploadMb { get; set; } = 10;

    /// <summary><c>Cache-Control: public, max-age=</c> of the served pages (default 60; setting <c>cacheSeconds</c>).</summary>
    public int CacheSeconds { get; set; } = 60;

    /// <summary>The most form posts per hour from one address to one form (default 10; setting <c>submissionsPerHour</c>).</summary>
    public int SubmissionsPerHour { get; set; } = 10;

    /// <summary>The most valid form posts per hour to one form, from all addresses together (default 200; setting <c>submissionsPerFormPerHour</c>).</summary>
    public int SubmissionsPerFormPerHour { get; set; } = 200;

    /// <summary>The versions kept per site, newest first; the live one is never deleted (default 20; setting <c>keepVersions</c>).</summary>
    public int KeepVersions { get; set; } = 20;

    /// <summary>The most rows fetched of a collection of dynamic data, 1 to 5000 (default 1000; setting <c>dataMaxRows</c>).</summary>
    public int DataMaxRows { get; set; } = 1000;

    /// <summary>How long rows of dynamic data are kept per process, in seconds; 0: not at all (default 30; setting <c>dataCacheSeconds</c>).</summary>
    public int DataCacheSeconds { get; set; } = 30;

    /// <summary>Whether the scripts of installed themes run on the sites: <c>allow</c> (default), <c>official</c> (bundled and Plugin store themes only) or <c>deny</c> (setting <c>themeScripts</c>).</summary>
    public string ThemeScripts { get; set; } = "allow";

    /// <summary>The packed themes installed at start when missing or older (<c>&lt;id&gt;-&lt;version&gt;.zip</c>). Null (default): the ten themes embedded in this package; an empty list: none.</summary>
    public IReadOnlyList<SiteBundledPack>? BundledThemes { get; set; }

    /// <summary>The wait before a bundled theme whose install failed (the store or its migrations were not ready) is tried again, at most twice, in milliseconds (default 3000).</summary>
    public int BundledRetryMs { get; set; } = 3000;

    /// <summary>An EXTRA list of first path segments a theme page or link may not use, added to what the server really mounts (the plugin service <c>server.mounts</c>, read on every check) and to <c>api</c>, <c>ws</c>, <c>qd</c>, <c>assets</c>.</summary>
    public Func<IReadOnlyList<string>>? ServerSegments { get; set; }

    /// <summary>The ids of the block packs the administrator switched off, read on every use, and how to save a change (setting <c>disabledBlockPacks</c>); without them the list is kept in memory.</summary>
    public Func<IReadOnlyList<string>>? DisabledBlockPacks { get; set; }

    public Func<IReadOnlyList<string>, Task>? SaveDisabledBlockPacks { get; set; }

    /// <summary>Whether this process purges old form submissions (a job of the jobs plugin, else a timer). Default true.</summary>
    public bool Background { get; set; } = true;

    /// <summary>A clock that only goes forward (milliseconds) for how long the Plugin store's update answers are kept; tests move it (default: the system's monotonic timer).</summary>
    public Func<long>? Monotonic { get; set; }
}

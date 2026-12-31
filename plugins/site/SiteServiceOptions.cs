using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Notifications;

namespace Qodalis.Server.Plugin.Site;

/// <summary>What <see cref="SiteService"/> needs; the fields of the Node plugin's <c>SiteServiceOptions</c>.</summary>
public sealed class SiteServiceOptions
{
    public required ISiteStore Store { get; init; }
    /// <summary>The file service of the filesystem plugin (<c>filesystem.files</c>), looked up on every use; null: the plugin is not there (503 <c>files_unavailable</c>, the links read <c>missing</c>).</summary>
    public required Func<Qodalis.Server.FileSystem.FileService?> Files { get; init; }
    public string Version { get; init; } = "";
    /// <summary>The .NET server never renders a site (the Console builds it and uploads the files): <c>client</c>, whatever is set here.</summary>
    public string Render { get; init; } = "client";
    /// <summary>Setting <c>maxUploadMb</c> (default 10).</summary>
    public double MaxUploadMb { get; init; } = 10;
    /// <summary>Setting <c>cacheSeconds</c> (default 60).</summary>
    public int CacheSeconds { get; init; } = 60;
    /// <summary>Setting <c>submissionsPerHour</c> (default 10).</summary>
    public int SubmissionsPerHour { get; init; } = 10;
    /// <summary>Setting <c>submissionsPerFormPerHour</c> (default 200).</summary>
    public int SubmissionsPerFormPerHour { get; init; } = 200;
    /// <summary>Setting <c>keepVersions</c> (default 20).</summary>
    public int KeepVersions { get; init; } = 20;
    /// <summary>Setting <c>dataMaxRows</c> (default 1000, at most 5000): rows fetched of a collection.</summary>
    public int DataMaxRows { get; init; } = 1000;
    /// <summary>Setting <c>dataCacheSeconds</c> (default 30; 0: no cache).</summary>
    public int DataCacheSeconds { get; init; } = 30;
    /// <summary>Setting <c>themeScripts</c>: <c>allow</c> (default), <c>official</c> or <c>deny</c>.</summary>
    public string ThemeScripts { get; init; } = "allow";
    /// <summary>The packed themes installed at start; null: the embedded ones, empty: none.</summary>
    public IReadOnlyList<SiteBundledPack>? BundledThemes { get; init; }
    /// <summary>The wait before a failed install of a bundled theme is tried again (at most twice), in milliseconds.</summary>
    public int BundledRetryMs { get; init; } = 3000;
    /// <summary>The first path segments the server answers itself besides the fixed ones (the plugin service <c>server.mounts</c> plus the host's extra list); looked up on use.</summary>
    public Func<IReadOnlyList<string>>? ServerSegments { get; init; }
    /// <summary>The sources other plugins share (<c>site.sources:&lt;id&gt;</c>), looked up when needed.</summary>
    public Func<IReadOnlyList<Qodalis.Server.Abstractions.Site.ISiteDataSource>>? Sources { get; init; }
    /// <summary>The data explorer service, when the server has one.</summary>
    public Func<Qodalis.Server.Abstractions.DataExplorer.IQdDataExplorerService?>? Explorer { get; init; }
    /// <summary>Writes an audit entry (the service fills event, user, target, details and properties).</summary>
    public Func<AuditEntry, Task>? Audit { get; init; }
    /// <summary>Called after every change (an audited action): the plugin drops its routing table's copies and publishes <c>site:changed</c> from it.</summary>
    public Func<string, IReadOnlyDictionary<string, object?>?, Task>? Changed { get; init; }
    /// <summary>Publishes the site events (<c>site:published</c>, <c>site:form-submitted</c>, <c>site:page-saved</c>, ...).</summary>
    public Func<string, JsonObject, Task>? PublishEvent { get; init; }
    /// <summary>Publishes an event that a step of a flow caused, one hop deeper than the run with its correlation id; null: <see cref="PublishEvent"/> is used and the depth is lost.</summary>
    public Func<string, JsonObject, SiteEventChain, Task>? PublishChainedEvent { get; init; }
    /// <summary>The flows plugin's scopes service (<c>IFlowsScopes</c>), looked up on every use; null: the flows plugin is not there. Deleting a site disables the flows scoped to it.</summary>
    public Func<Qodalis.Server.Abstractions.Flows.IFlowsScopes?>? FlowScopes { get; init; }
    /// <summary>The flows plugin as a plugin that makes flows from recipes uses it (<c>IFlowsRecipes</c>), looked up on every use; null: the flows plugin is not there (buttons that start a flow are not offered).</summary>
    public Func<Qodalis.Server.Abstractions.Flows.IFlowsRecipes?>? Flows { get; init; }
    /// <summary>The members of tasks projects (<c>ITasksMembers</c>): a recipe that makes tasks adds its flow to the project; null: the tasks plugin is not there.</summary>
    public Func<Qodalis.Server.Abstractions.Tasks.ITasksMembers?>? TasksMembers { get; init; }
    /// <summary>The default presses per visitor and per site an hour for an action that names no limit of its own (10 and 1000).</summary>
    public int ActionsPerVisitorPerHour { get; init; } = 10;
    public int ActionsPerSitePerHour { get; init; } = 1000;
    /// <summary>The notifications of the server (null: none).</summary>
    public Func<IQdNotifications?>? Notifications { get; init; }
    /// <summary>The server's <c>server.hosts</c> service (looked up on every use; null: the server does not publish it, so a host name is never "not allowed").</summary>
    public Func<Qodalis.Server.Plugins.QdServerHosts?>? Hosts { get; init; }
    /// <summary>The server's <c>server.root</c> service (null: none, so the address check has no notes).</summary>
    public Func<Qodalis.Server.Plugins.QdServerRoot?>? Root { get; init; }
    /// <summary>The server's <c>server.errorPages</c> service: maintenance (503) and the server's pages (null: none, so a root site answers its 404 at once).</summary>
    public Func<Qodalis.Server.ErrorPages.QdErrorPages?>? ErrorPages { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public ILogger? Logger { get; init; }
    /// <summary>The block packs other plugins register (<c>site.blocks</c>), shared before the service exists; null: the service makes its own.</summary>
    internal SiteBlockPacks? Blocks { get; init; }
    /// <summary>The server's health list (<c>IQdServiceHealth</c>), looked up on use: a bundled theme that cannot be installed is a failing entry <c>site</c>.</summary>
    public Func<Qodalis.Server.Abstractions.Health.IQdServiceHealth?>? Health { get; init; }
    /// <summary>The capabilities a plugin the server loaded declared (null: no loader, or the plugin is not one it loaded): a pack of a loaded plugin needs <c>site-blocks</c>.</summary>
    public Func<string, IReadOnlyList<string>?>? CapabilitiesOf { get; init; }
    /// <summary>Where the block packs the administrator switched off are kept (the setting <c>disabledBlockPacks</c>); null: kept in memory.</summary>
    public Func<IReadOnlyList<string>>? DisabledBlockPacks { get; init; }
    public Func<IReadOnlyList<string>, Task>? SaveDisabledBlockPacks { get; init; }
    /// <summary>The Plugin store client the admin plugin shares (<c>plugin-store</c>), read when needed; null: none (the store routes answer 503 <c>store_unavailable</c>).</summary>
    public Func<Qodalis.Server.Plugins.IQdPluginStore?>? PluginStore { get; init; }
    /// <summary>A clock that only goes forward (milliseconds), for how long an update answer is kept; a wall clock set back must not stop the refreshes (default: the system's monotonic timer).</summary>
    public Func<long>? Monotonic { get; init; }
}

/// <summary>An upload of a file (multipart): the bytes and the name the client gave.</summary>
public sealed record SiteUpload(byte[] Bytes, string FileName);

/// <summary>A zip of a version and its name.</summary>
public sealed record SiteExport(string FileName, byte[] Bytes);

/// <summary>The outcome of a visitor's form post: where to send the visitor and whether it was stored (spam is kept as such).</summary>
public sealed record SiteFormResult(FormRecord Form, SiteRecord Site, string PagePath, string? BlockId, bool Spam);

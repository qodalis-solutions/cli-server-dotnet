using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(SitePluginEntry), Id = "site")]

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The site plugin from the Console (or <c>qd.AddPlugin&lt;SitePluginEntry&gt;(new { maxUploadMb = 20 })</c>): a site builder. Several sites, pages made of blocks, drafts and
/// publishing, revisions, site versions with rollback, redirects, menus, forms and uploads, with the Console's Site page, the <c>site</c> terminal commands, MCP tools,
/// the admin API (<c>/api/v1/qd/site</c>), the public routes (<c>/api/qd/site/public</c>) and the published sites themselves, served at the server's root by host name or path.
/// The settings are read while the server starts. Kept in memory unless <c>Qodalis.Server.Plugin.Site.EfCore</c> sets a store. This server does not render sites: the
/// Console (or <c>site-engine publish</c>) builds a site and uploads it as a version.
/// </summary>
public sealed class SitePluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "mediaDir", Label = "Uploads directory", Description = "Where uploaded files are kept; empty: <data folder>/site/media", Type = QdConfigEntryTypes.String, Default = "",
            RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "maxUploadMb", Unit = "MB", Label = "Largest upload", Description = "The largest file a site accepts as an upload", Type = QdConfigEntryTypes.Number, Default = 10,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 1024 },
        },
        new()
        {
            Key = "cacheSeconds", Unit = "seconds", Label = "Cache seconds", Description = "Cache-Control max-age of the served pages", Type = QdConfigEntryTypes.Number, Default = 60,
            Validation = new QdConfigValidation { Min = 0, Max = 86400 },
        },
        new()
        {
            Key = "submissionsPerHour", Unit = "per hour", Label = "Submissions per hour", Description = "The most form posts per hour from one address to one form", Type = QdConfigEntryTypes.Number, Default = 10,
            Validation = new QdConfigValidation { Min = 1, Max = 10000 },
        },
        new()
        {
            Key = "keepVersions", Label = "Versions kept", Description = "The versions kept per site, newest first (the live one is never deleted)", Type = QdConfigEntryTypes.Number, Default = 20,
            Validation = new QdConfigValidation { Min = 1, Max = 1000 },
        },
        new()
        {
            Key = "dataMaxRows", Unit = "rows", Label = "Data rows", Description = "The most rows a site reads of one collection of dynamic data", Type = QdConfigEntryTypes.Number, Default = 1000,
            Validation = new QdConfigValidation { Min = 1, Max = 5000 },
        },
        new()
        {
            Key = "dataCacheSeconds", Unit = "seconds", Label = "Data cache seconds", Description = "How long the rows of dynamic data are kept per process (0: not at all)", Type = QdConfigEntryTypes.Number, Default = 30,
            Validation = new QdConfigValidation { Min = 0, Max = 86400 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "Site", Description = "Sites, pages, publishing, forms and uploads", Settings = [.. Settings],
        });
        context.Builder.AddSite(o =>
        {
            if (settings.Text("mediaDir") is { Length: > 0 } dir) o.MediaDir = Path.IsPathRooted(dir) ? dir : Path.GetFullPath(Path.Combine(context.ServerDataDir, dir));
            o.MaxUploadMb = settings.Number("maxUploadMb", 10);
            o.CacheSeconds = (int)settings.Number("cacheSeconds", 60);
            o.SubmissionsPerHour = (int)settings.Number("submissionsPerHour", 10);
            o.KeepVersions = (int)settings.Number("keepVersions", 20);
            o.DataMaxRows = (int)settings.Number("dataMaxRows", 1000);
            o.DataCacheSeconds = (int)settings.Number("dataCacheSeconds", 30);
        });
    }
}

/// <summary>The Console's Site page (<c>@qodalis/console-module-site</c>).</summary>
public static class SiteConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "site",
        Title = "Site",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Sitio", ["fr"] = "Site", ["de"] = "Website", ["pt"] = "Site", ["it"] = "Sito", ["ja"] = "サイト", ["ko"] = "사이트", ["zh"] = "网站", ["ru"] = "Сайт", ["ro"] = "Site",
        },
        Icon = "🌐",
        Group = "content",
        Order = 20,
        Permission = SitePermissions.Read,
    };
}

/// <summary>Registers the site plugin.</summary>
public static class QdBuilderSiteExtensions
{
    /// <summary>
    /// Adds the site plugin: the admin API (<c>/api/v1/qd/site</c>), the public routes (<c>/api/qd/site/public</c>, anonymous), the serving of the published sites at the
    /// server's root, the <c>site</c> commands, the MCP tools, the permissions, the job <c>site-purge-submissions</c> and the Console's Site page when the package carries its build.
    /// The sites are kept in memory unless a store package (<c>AddSiteEfCore</c>) sets one, in either order. Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddSite(o =&gt; o.MaxUploadMb = 20);
    /// </code>
    /// </example>
    public static QdBuilder AddSite(this QdBuilder builder, Action<SiteOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(SiteService))) return builder;
        var options = new SiteOptions();
        configure?.Invoke(options);

        var assembly = typeof(SiteService).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddPermissionsOnce("site", p => p.Group("Site")
            .Add(SitePermissions.Read, "See sites, pages, menus, forms, media, versions and redirects (not submissions); open the Site page of the Console")
            .Add(SitePermissions.Edit, "Create, edit, move and delete pages, restore revisions; edit menus and form definitions; upload and delete media")
            .Add(SitePermissions.Publish, "Publish and unpublish pages, activate versions, manage redirects")
            .Add(SitePermissions.Design, "Change a site's name, texts, logo, favicon, header and footer menus and theme")
            .Add(SitePermissions.Forms, "Read, mark, delete and export form submissions")
            .Add(SitePermissions.Admin, "Create and delete sites, set their address, delete versions, export a version"));
        // every route needs site:read; the service checks the finer permission of each action
        builder.AddRoutePermission(SiteAdminController.Prefix, SitePermissions.Read, SitePermissions.Read);
        // the uploads of a site and the form posts of its visitors
        builder.AddPublicRoute(SitePublicController.Prefix);

        builder.AddEventsOnce(SiteEvents.Source, SiteEvents.Declare);
        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ISiteStore, InMemorySiteStore>();
        builder.Services.TryAddSingleton<ISiteMediaFiles>(sp => CreateMediaFiles(sp, options));
        builder.Services.AddSingleton(sp => CreateService(sp, options));
        builder.Services.AddHostedService<SiteBackground>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, SiteServing.StartupFilter>());
        builder.AddProcessor<SiteCommands>();
        builder.Services.AddMcpToolProvider<SiteMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        // The Console's Site page, when the package carries its build (the module may not be built yet)
        builder.AddConsoleModule(SiteConsolePage.Module, assembly);
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the site store, before or after <see cref="AddSite"/>.</summary>
    public static QdBuilder SetSiteStore<T>(this QdBuilder builder) where T : class, ISiteStore
    {
        builder.Services.RemoveAll<ISiteStore>();
        builder.Services.AddSingleton<ISiteStore, T>();
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) to keep the bytes of uploads, before or after <see cref="AddSite"/>.</summary>
    public static QdBuilder SetSiteMediaFiles<T>(this QdBuilder builder) where T : class, ISiteMediaFiles
    {
        builder.Services.RemoveAll<ISiteMediaFiles>();
        builder.Services.AddSingleton<ISiteMediaFiles, T>();
        return builder;
    }

    /// <summary>Uploads: in memory with the in-memory store (unless a directory is set), else files under the directory or <c>&lt;data folder&gt;/site/media</c>.</summary>
    private static ISiteMediaFiles CreateMediaFiles(IServiceProvider sp, SiteOptions options)
    {
        if (options.MediaDir == null && sp.GetRequiredService<ISiteStore>() is InMemorySiteStore) return new MemorySiteMediaFiles();
        var dataDir = sp.GetService<QdServerPlugins>()?.DataDir ?? QdServerPluginsOptions.ResolveDataDir();
        return new DiskSiteMediaFiles(options.MediaDir ?? Path.Combine(dataDir, "site", "media"));
    }

    private static SiteService CreateService(IServiceProvider sp, SiteOptions options)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Site");
        IQdEventBus? Bus() => sp.GetService<IQdEventBus>().ForSource(SiteEvents.Source);
        return new SiteService(new SiteServiceOptions
        {
            Store = sp.GetRequiredService<ISiteStore>(),
            Files = sp.GetRequiredService<ISiteMediaFiles>(),
            Version = (assemblyVersion ??= typeof(SiteService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "3.2.0"),
            MaxUploadMb = options.MaxUploadMb,
            CacheSeconds = options.CacheSeconds,
            SubmissionsPerHour = options.SubmissionsPerHour,
            KeepVersions = options.KeepVersions,
            DataMaxRows = options.DataMaxRows,
            DataCacheSeconds = options.DataCacheSeconds,
            Sources = () =>
            {
                var plugins = sp.GetService<QdPluginServices>();
                if (plugins == null) return [];
                var result = new List<ISiteDataSource>();
                foreach (var name in plugins.Names.Where(n => n.StartsWith(SiteDataConstants.SourcesPrefix, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
                    if (plugins.Get<ISiteDataSource>(name) is { } source) result.Add(source);
                return result;
            },
            // the service is always there; with no source registered the data explorer is as good as not loaded
            Explorer = () => sp.GetService<IQdDataExplorerService>() is { } explorer && explorer.Sources().Count > 0 ? explorer : null,
            TimeProvider = sp.GetService<TimeProvider>(),
            Logger = logger,
            Audit = async entry =>
            {
                if (sp.GetService<IAuditStore>() is { } store) await store.LogAsync(entry);
            },
            Notifications = () => sp.GetService<IQdNotifications>(),
            Hosts = () => sp.GetService<QdPluginServices>()?.Get<QdServerHosts>(QdServerHosts.Name),
            Root = () => sp.GetService<QdPluginServices>()?.Get<QdServerRoot>(QdServerRoot.Name),
            // The routing table of this copy is dropped by the service before the change is reported done; the event tells the other copies
            Changed = (evt, properties) =>
            {
                // site.page.update -> kind page, action update; site.publish -> kind site, action publish
                var (kind, action) = SiteChanges.ChangeOf(evt);
                var data = new Dictionary<string, object?> { ["kind"] = kind, ["action"] = action, ["siteId"] = properties?.GetValueOrDefault("siteId")?.ToString() ?? "" };
                _ = Bus()?.PublishAsync(SiteConstants.ChangedEvent, data, new QdEventAudience(Internal: true))?.ContinueWith(_ => { }, TaskScheduler.Default);
                return Task.CompletedTask;
            },
            PublishEvent = async (type, data) =>
            {
                if (Bus() is { } bus) await bus.PublishAsync(type, data.ToDictionary(p => p.Key, p => ValueOf(p.Value)));
            },
        });
    }

    private static string? assemblyVersion;

    private static object? ValueOf(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<int>(out var i) => i,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        null => null,
        _ => node.ToJsonString(),
    };
}

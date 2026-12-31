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

[assembly: QdPlugin(typeof(SitePluginEntry), Id = "site", Order = 60)]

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
    /// <summary>The media of a site are files of Files: the filesystem plugin must be there (and loaded before this one).</summary>
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["filesystem"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "maxUploadMb", Unit = "MB", Label = "Largest upload", Description = "The largest file a site accepts as an upload", Type = QdConfigEntryTypes.Number, Default = 10,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 1024 },
        },
        new()
        {
            Key = "cacheSeconds", Unit = "seconds", Label = "Cache seconds", Description = "Cache-Control max-age of the served pages", Type = QdConfigEntryTypes.Number, Default = 60,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 0, Max = 86400 },
        },
        new()
        {
            Key = "submissionsPerHour", Unit = "per hour", Label = "Submissions per hour", Description = "The most form posts per hour from one address to one form", Type = QdConfigEntryTypes.Number, Default = 10,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 10000 },
        },
        new()
        {
            Key = "submissionsPerFormPerHour", Unit = "per hour", Label = "Submissions per form per hour", Description = "The most valid form posts per hour to one form, from all addresses together", Type = QdConfigEntryTypes.Number, Default = 200,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 100000 },
        },
        new()
        {
            Key = "keepVersions", Label = "Versions kept", Description = "The versions kept per site, newest first (the live one is never deleted)", Type = QdConfigEntryTypes.Number, Default = 20,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 1000 },
        },
        new()
        {
            Key = "dataMaxRows", Unit = "rows", Label = "Data rows", Description = "The most rows a site reads of one collection of dynamic data", Type = QdConfigEntryTypes.Number, Default = 1000,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 5000 },
        },
        new()
        {
            Key = "dataCacheSeconds", Unit = "seconds", Label = "Data cache seconds", Description = "How long the rows of dynamic data are kept per process (0: not at all)", Type = QdConfigEntryTypes.Number, Default = 30,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 0, Max = 86400 },
        },
        new()
        {
            Key = "disabledBlockPacks", Label = "Block packs switched off", Description = "The ids of block packs (blocks that other plugins add to the builder) that are switched off: their blocks are placeholders and their scripts do not run (`site blocks disable <id>`)",
            Type = QdConfigEntryTypes.StringList, Default = new JsonArray(),
        },
        new()
        {
            Key = "themeScripts", Label = "Theme scripts", Description = "Whether the scripts of installed themes run on the sites: allow, official (bundled themes and themes whose scripts are trusted: by the Plugin store over https, or by an administrator) or deny", Type = QdConfigEntryTypes.Enum, Default = "allow", RequiresRestart = true,
            Validation = new QdConfigValidation { Options = ["allow", "official", "deny"] },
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
            o.MaxUploadMb = settings.Number("maxUploadMb", 10);
            o.CacheSeconds = (int)settings.Number("cacheSeconds", 60);
            o.SubmissionsPerHour = (int)settings.Number("submissionsPerHour", 10);
            o.SubmissionsPerFormPerHour = (int)settings.Number("submissionsPerFormPerHour", 200);
            o.KeepVersions = (int)settings.Number("keepVersions", 20);
            o.DataMaxRows = (int)settings.Number("dataMaxRows", 1000);
            o.DataCacheSeconds = (int)settings.Number("dataCacheSeconds", 30);
            var themeScripts = settings.Text("themeScripts");
            if (themeScripts is "allow" or "official" or "deny") o.ThemeScripts = themeScripts;
            // the packs the administrator switched off: read on every use, so a change applies at once
            o.DisabledBlockPacks = () => QdConfigValues.AsStringList(settings.GetValue("settings", "disabledBlockPacks")) ?? [];
            o.SaveDisabledBlockPacks = ids => settings.UpdateAsync("settings", new Dictionary<string, JsonNode?> { ["disabledBlockPacks"] = QdConfigValues.StringList(ids) }, null, QdConfigContext.For(null, "site"));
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
            .Add(SitePermissions.Admin, "Create and delete sites, set their address, delete versions, export a version")
            .Add(SitePermissions.Scripts, "Add, change and remove the scripts of a site (analytics, widgets, its own code) and the consent banner texts: they run in every visitor's browser")
            .Add(SitePermissions.Themes, "Install, upload, update, download and remove themes (a theme can run its own scripts on the pages of a site)"));
        // every route needs site:read; the service checks the finer permission of each action
        builder.AddRoutePermission(SiteAdminController.Prefix, SitePermissions.Read, SitePermissions.Read);
        // the uploads of a site and the form posts of its visitors
        builder.AddPublicRoute(SitePublicController.Prefix);

        builder.AddEventsOnce(SiteEvents.Source, SiteEvents.Declare);
        builder.Services.AddSingleton(options);
        // The blocks other plugins add (block packs): shared at once, so a plugin loaded before or after this one finds it (`site.blocks`)
        var blocks = new SiteBlockPacks();
        blocks.HostOwners.Add("weather");
        foreach (var owner in options.HostBlockOwners) blocks.HostOwners.Add(owner);
        foreach (var bundled in options.BundledThemes ?? SiteBundledThemes.EmbeddedNames())
            if (System.Text.RegularExpressions.Regex.Match(bundled.Name, @"^([a-z][a-z0-9-]{1,39})-[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\.zip\z") is { Success: true } m) blocks.ReservedThemeIds.Add(m.Groups[1].Value);
        // set now, not when the service is made: a plugin registers its pack while the server's services are still being registered
        blocks.CapabilitiesOf = plugin => builder.PluginServices.Get<QdServerPluginDirectory>(QdServerPluginDirectory.Name)?.CapabilitiesOf(plugin);
        if (options.DisabledBlockPacks != null) { blocks.Disabled = options.DisabledBlockPacks; blocks.SaveDisabled = options.SaveDisabledBlockPacks; }
        builder.Services.AddSingleton(blocks);
        // the registry itself stays here: what is shared and injected is its closed facade
        builder.Services.AddSingleton(blocks.Facade);
        builder.PluginServices.Set(SiteBlocksConstants.Service, blocks.Facade);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ISiteStore, InMemorySiteStore>();
        builder.Services.AddSingleton(sp => CreateService(sp, options));
        // The steps site.publish, site.page.unpublish, site.rebuild and site.submission.mark for the flows plugin (this plugin does not reference it; nothing reads them without it)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider>(sp => new SiteFlowSteps(() => sp.GetRequiredService<SiteService>()));
        builder.Services.AddHostedService<SiteBackground>();
        AddGate(builder.Services);
        builder.AddProcessor<SiteCommands>();
        builder.Services.AddMcpToolProvider<SiteMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        // The Console's Site page, when the package carries its build (the module may not be built yet)
        builder.AddConsoleModule(SiteConsolePage.Module, assembly);
        return builder;
    }

    /// <summary>
    /// Registers the gate and the serving middleware so that they come first in the pipeline whatever plugins registered before the site plugin: startup filters wrap in the order they are registered, so the filter goes
    /// right after the server's own two (its error pages and its host guard), before the Console's module files, the users middleware and every other plugin's filter.
    /// </summary>
    private static void AddGate(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(IStartupFilter) && d.ImplementationType == typeof(SiteServing.StartupFilter))) return;
        var at = 0;
        for (var i = 0; i < services.Count; i++)
            if (services[i].ServiceType == typeof(IStartupFilter) && services[i].ImplementationType?.Name is "QdErrorPagesStartupFilter" or "QdHostGuardStartupFilter") at = i + 1;
        services.Insert(at, ServiceDescriptor.Transient<IStartupFilter, SiteServing.StartupFilter>());
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the site store, before or after <see cref="AddSite"/>.</summary>
    public static QdBuilder SetSiteStore<T>(this QdBuilder builder) where T : class, ISiteStore
    {
        builder.Services.RemoveAll<ISiteStore>();
        builder.Services.AddSingleton<ISiteStore, T>();
        return builder;
    }

    private static SiteService CreateService(IServiceProvider sp, SiteOptions options)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Site");
        IQdEventBus? Bus() => sp.GetService<IQdEventBus>().ForSource(SiteEvents.Source);
        return new SiteService(new SiteServiceOptions
        {
            Store = sp.GetRequiredService<ISiteStore>(),
            Files = () => sp.GetService<QdPluginServices>()?.Get<Qodalis.Server.FileSystem.FileService>(Qodalis.Server.FileSystem.FileService.ServiceName),
            Version = (assemblyVersion ??= typeof(SiteService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "3.2.0"),
            MaxUploadMb = options.MaxUploadMb,
            CacheSeconds = options.CacheSeconds,
            SubmissionsPerHour = options.SubmissionsPerHour,
            SubmissionsPerFormPerHour = options.SubmissionsPerFormPerHour,
            KeepVersions = options.KeepVersions,
            DataMaxRows = options.DataMaxRows,
            DataCacheSeconds = options.DataCacheSeconds,
            ThemeScripts = options.ThemeScripts,
            Blocks = sp.GetRequiredService<SiteBlockPacks>(),
            Health = () => sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(),
            CapabilitiesOf = plugin => sp.GetService<QdPluginServices>()?.Get<QdServerPluginDirectory>(QdServerPluginDirectory.Name)?.CapabilitiesOf(plugin),
            DisabledBlockPacks = options.DisabledBlockPacks,
            SaveDisabledBlockPacks = options.SaveDisabledBlockPacks,
            BundledThemes = options.BundledThemes,
            BundledRetryMs = options.BundledRetryMs,
            Monotonic = options.Monotonic,
            // the Plugin store client the admin plugin shares; read when needed, so the order the plugins load in does not matter
            PluginStore = () => sp.GetService<QdPluginServices>()?.Get<Qodalis.Server.Plugins.IQdPluginStore>(Qodalis.Server.Plugins.IQdPluginStore.Name),
            ServerSegments = () => (sp.GetService<QdPluginServices>()?.Get<QdServerMounts>(QdServerMounts.Name)?.Segments() ?? []).Concat(options.ServerSegments?.Invoke() ?? []).ToList(),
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
            FlowScopes = () => sp.GetService<Qodalis.Server.Abstractions.Flows.IFlowsScopes>(),
            Flows = () => sp.GetService<Qodalis.Server.Abstractions.Flows.IFlowsRecipes>(),
            TasksMembers = () => sp.GetService<Qodalis.Server.Abstractions.Tasks.ITasksMembers>(),
            Hosts = () => sp.GetService<QdPluginServices>()?.Get<QdServerHosts>(QdServerHosts.Name),
            Root = () => sp.GetService<QdPluginServices>()?.Get<QdServerRoot>(QdServerRoot.Name),
            ErrorPages = () => sp.GetService<QdPluginServices>()?.Get<Qodalis.Server.ErrorPages.QdErrorPages>(Qodalis.Server.ErrorPages.QdErrorPages.Name),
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
            PublishChainedEvent = async (type, data, chain) =>
            {
                if (Bus() is { } bus) await bus.PublishAsync(type, data.ToDictionary(p => p.Key, p => ValueOf(p.Value)), null, new QdEventPublishOptions(CorrelationId: chain.CorrelationId, Hops: chain.Hops));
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
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        null => null,
        // an object or a list goes out as a structure (the data of a form post, the hosts of a site), not as its text
        JsonObject o => o.ToDictionary(p => p.Key, p => ValueOf(p.Value)),
        JsonArray a => a.Select(ValueOf).ToList(),
        _ => node.ToJsonString(),
    };
}

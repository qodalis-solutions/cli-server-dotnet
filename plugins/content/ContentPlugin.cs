using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Content.ContentPluginEntry), Id = "content")]

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// The content plugin from the Console (or <c>qd.AddPlugin&lt;ContentPluginEntry&gt;(new { publicBaseUrl = "https://example.com/blog" })</c>):
/// articles and news links, feed importers, comments and the public read API. The settings are read while the server starts.
/// Kept in memory unless <c>Qodalis.Server.Plugin.Content.EfCore</c> sets a store. Uses the jobs plugin (scheduled publishing,
/// importers), the audit plugin and the notifications when they are there.
/// </summary>
public sealed class ContentPluginEntry : IQdPluginEntry
{

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "publicBaseUrl", Placeholder = "https://example.com/blog", Label = "Public base URL", Description = "Where the site serves an article: feeds and the sitemap link to <URL>/<slug>; empty: the public API's own URL",
            Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "feedTitle", Label = "Feed title", Type = QdConfigEntryTypes.String, Default = "Articles", RequiresRestart = true,
            Validation = new QdConfigValidation { Required = true, Max = 200 },
        },
        new()
        {
            Key = "feedDescription", Label = "Feed description", Description = "The RSS channel description; empty: the feed title", Type = QdConfigEntryTypes.String, Default = "",
            RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "publicApiBaseUrl", Placeholder = "https://api.example.com", Label = "Public API URL", Description = "https://api.example.com: the feeds' self links start with it; empty: taken from the request",
            Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "cacheSeconds", Unit = "seconds", Label = "Cache (seconds)", Description = "max-age of the public API's answers", Type = QdConfigEntryTypes.Number, Default = 60,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 0, Max = 86400 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "Content", Description = "Articles, news links, feed importers and comments", Settings = [.. Settings],
        });
        context.Builder.AddContent(o =>
        {
            if (settings.Text("publicBaseUrl") is { Length: > 0 } url) o.PublicBaseUrlValue = url;
            if (settings.Text("feedTitle") is { Length: > 0 } title) o.FeedTitle = title;
            if (settings.Text("feedDescription") is { Length: > 0 } description) o.FeedDescription = description;
            if (settings.Text("publicApiBaseUrl") is { Length: > 0 } apiUrl) o.PublicApiBaseUrl = apiUrl;
            o.MaxAgeSeconds = (int)settings.Number("cacheSeconds", settings.Number("maxAgeSeconds", 60));
        });
    }
}

/// <summary>The Console's Content page (<c>@qodalis/console-module-content</c>).</summary>
public static class ContentConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "content",
        Title = "Content",
        Icon = "📰",
        Group = "content",
        Order = 10,
        Permission = ContentPermissions.Read,
        Widgets = ["overview"],
    };
}

/// <summary>Registers the content plugin.</summary>
public static class QdBuilderContentExtensions
{
    /// <summary>
    /// Adds the content plugin: the admin API (<c>/api/v1/qd/content</c>), the public read API
    /// (<c>/api/qd/content/public</c>, anonymous), the <c>content</c> commands, the MCP tools, the permissions, the jobs
    /// (<c>content-publish-scheduled</c>, <c>content-import:&lt;source&gt;</c>) and the Console's Content page when the package
    /// carries its build. The articles are kept in memory unless a store package (<c>AddContentEfCore</c>) sets one, in either order.
    /// Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddContent(c =&gt; c.PublicBaseUrl("https://ratebell.app/blog").AddSource("ecb", "ECB", "https://example.com/feed.xml", s =&gt; s.RequireApproval = true));
    /// </code>
    /// </example>
    public static QdBuilder AddContent(this QdBuilder builder, Action<ContentOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(ContentService))) return builder;
        var options = new ContentOptions();
        configure?.Invoke(options);

        var assembly = typeof(ContentService).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddPermissionsOnce("content", p => p.Group("Content")
            .Add(ContentPermissions.Read, "See every article and link, whatever its status, with revisions, sources and statistics")
            .Add(ContentPermissions.Write, "Create, edit and hide articles and links; manage categories")
            .Add(ContentPermissions.Publish, "Publish or schedule articles and restore revisions")
            .Add(ContentPermissions.Sources, "Create, change and fetch feed importer sources")
            .Add(ContentPermissions.ModerateComments, "See the comment queue, approve, mark as spam and delete comments, read reports")
            .Add(ContentPermissions.Admin, "Content settings; delete articles and sources"));
        builder.AddRoutePermission(ContentAdminController.Prefix, ContentPermissions.Read, ContentPermissions.Write);
        builder.AddRoutePermission($"{ContentAdminController.Prefix}/sources", ContentPermissions.Read, ContentPermissions.Sources);
        builder.AddRoutePermission($"{ContentAdminController.Prefix}/comments", ContentPermissions.ModerateComments);
        builder.AddRoutePermission($"{ContentAdminController.Prefix}/settings", ContentPermissions.Admin);
        // the site reads the published articles and comments without signing in
        builder.AddPublicRoute(ContentPublicController.Prefix);

        builder.AddEventsOnce(ContentEvents.Source, ContentEvents.Declare);
        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IContentStore, InMemoryContentStore>();
        builder.Services.AddSingleton<ContentService>();
        builder.Services.AddSingleton<ContentImporter>();
        builder.Services.AddHostedService<ContentBackground>();
        // The articles as a data source for the site plugin (service site.sources:content)
        var siteSource = new ContentSiteSource();
        builder.PluginServices.Set(Qodalis.Server.Abstractions.Site.SiteDataConstants.SourceService(ContentSiteSource.SourceId), siteSource);
        builder.Services.AddHostedService(sp => new ContentSiteSourceBinder(siteSource, sp));
        builder.AddProcessor<ContentCommands>();
        builder.Services.AddMcpToolProvider<ContentMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        // The Console's Content page, when the package carries its build (the module may not be built yet)
        builder.AddConsoleModule(ContentConsolePage.Module, assembly);
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the content store, before or after <see cref="AddContent"/>.</summary>
    public static QdBuilder SetContentStore<T>(this QdBuilder builder) where T : class, IContentStore
    {
        builder.Services.RemoveAll<IContentStore>();
        builder.Services.AddSingleton<IContentStore, T>();
        return builder;
    }
}

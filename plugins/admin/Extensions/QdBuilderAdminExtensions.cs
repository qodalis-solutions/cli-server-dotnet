using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Logs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Http;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Admin.Auth;
using Qodalis.Server.Plugin.Admin.Commands;
using Qodalis.Server.Plugin.Admin.Controllers;
using Qodalis.Server.Plugin.Admin.Services;

namespace Qodalis.Server.Plugin.Admin.Extensions;

public static class QdBuilderAdminExtensions
{
    /// <summary>Where the Console is served.</summary>
    public const string AdminConsolePrefix = "/qd/admin";
    /// <summary>Path of the Console's color scheme document.</summary>
    public const string AdminThemePath = "/qd/admin/theme.json";

    /// <summary>The Console marketplace's API: <c>/api/v1/qd/console/marketplace</c>.</summary>
    public static readonly IReadOnlyList<string> ConsoleMarketplacePaths = ["/api/v1/qd/console/marketplace"];

    /// <summary>
    /// Registers Qodalis Console services, controllers, and log buffer into the DI container.
    /// </summary>
    public static QdBuilder AddAdmin(this QdBuilder builder, Action<AdminConfig>? configure = null)
    {
        builder.AddInstalledPlugin(typeof(AdminConfig).Assembly);
        builder.AddEventsOnce(AdminEvents.Source, AdminEvents.Declare);
        // The Console plugins' settings go through config:changed, which the core declares
        builder.TrustEventSource(AdminEvents.Source, "config:changed");
        builder.Services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<AdminConfig>>();
            var config = new AdminConfig(logger);
            configure?.Invoke(config);
            config.Validate();
            config.ResolveFromEnvironment();
            return config;
        });
        builder.Services.AddSingleton<JwtService>();
        builder.Services.AddSingleton<AdminAuthMode>();

        // Register the log ring buffer and wire it into the ASP.NET logging pipeline; it is the Logs page's history
        // unless another store (e.g. Qodalis.Server.Plugin.Logs.Seq) was set.
        var logBuffer = new LogRingBuffer();
        builder.Services.AddSingleton(logBuffer);
        builder.Services.TryAddSingleton<ILogStore>(logBuffer);
        builder.Services.AddLogging(logging => logging.AddProvider(logBuffer));
        // Every entry is also a log:entry event (audience logs:read): the Console's Logs page follows them live
        builder.Services.AddHostedService(sp =>
        {
            // The other copies' warnings and errors land in the same buffer (contract 29.1); the copies' status comes from the same sampler as the status page
            builder.PluginServices.Set(Qodalis.Server.Events.QdRemoteLogs.Service, (Action<Qodalis.Server.Events.QdRemoteLogEntry>)(entry => logBuffer.Add(new LogEntry
            {
                Timestamp = entry.Timestamp, Level = entry.Level, Message = entry.Message, Source = entry.Source, Copy = entry.Copy, InstanceId = entry.InstanceId,
            })));
            var history = sp.GetRequiredService<StatusHistory>();
            builder.PluginServices.Set(Qodalis.Server.Events.QdCopiesStatus.Service, (Func<(double? Cpu, double? Memory)?>)(() => history.Latest is { } s ? (s.CpuPercent, s.MemoryMb) : null));
            return new LogEntryEvents(logBuffer, sp.GetRequiredService<IQdEventBus>().ForSource(AdminEvents.Source)!);
        });

        // Samples the server status every 15 seconds for the Console's charts (GET /api/v1/qd/status/history).
        builder.Services.TryAddSingleton<StatusHistory>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StatusHistory>());
        builder.Services.TryAddSingleton<ServerStatus>();

        // The admin command (status, plugins, clients, logs): admin:access, logs:read for logs; the module describes it
        builder.AddModule(new AdminModule());
        builder.AddProcessor<CliAdminCommandProcessor>();
        builder.AddProcessor<AttentionCommandProcessor>();

        // Module registry — will be resolved after all modules are registered
        builder.Services.AddSingleton<ModuleRegistry>(sp =>
        {
            // Read modules from the QdBuilder that was captured during configuration
            return new ModuleRegistry(builder.Modules, () => sp.GetServices<ICliCommandProcessor>());
        });
        builder.Services.AddSingleton<ICliProcessorFilter>(sp => sp.GetRequiredService<ModuleRegistry>());

        // Config: the auth (read-only), logs and console providers; the API at /api/v1/qd/config serves every provider
        builder.AddConfigProvider(sp => AdminConfigProviders.Auth(sp.GetRequiredService<AdminConfig>(), () =>
        {
            var external = sp.GetRequiredService<Qodalis.Server.Security.QdServerOptions>().ExternalAuthentication;
            return external ? "external" : sp.GetService<Qodalis.Server.Security.IQdAuthBridge>() != null ? "users" : "password";
        }));
        builder.AddConfigProvider(sp => AdminConfigProviders.Logs(logBuffer).SetStore(sp.GetRequiredService<AdminConfig>().LogsConfigStore));
        // The console provider (settings of the Console for every user): navigation.hiddenPages marks pages menu: false
        // The pages of the Console's menu, by id with their title: what hiddenPages picks from
        builder.AddChoiceProvider("console-pages", request => Task.FromResult<IReadOnlyList<QdConfigChoice>>([.. builder.ConsoleExtensions
            .Select(e => new QdConfigChoice { Value = e.Id, Label = e.Title, Group = e.Group })]), new QdChoiceProviderOptions { Replace = true });
        builder.Services.AddSingleton(sp =>
        {
            var admin = sp.GetRequiredService<AdminConfig>();
            var provider = (AdminConfigProviders.ConsoleConfigProvider)AdminConfigProviders.Console(admin.RedirectRootByDefault).SetStore(admin.LogsConfigStore);
            foreach (var (status, html) in admin.ErrorPageDefaults)
                provider.SetRuntimeDefault("errorPages", Qodalis.Server.ErrorPages.QdErrorPageText.SettingOf((Qodalis.Server.ErrorPages.QdErrorPageStatus)status), System.Text.Json.Nodes.JsonValue.Create(html)!);
            return provider;
        });
        builder.AddConfigProvider(sp => sp.GetRequiredService<AdminConfigProviders.ConsoleConfigProvider>());
        // The server's own pages (server.errorPages) take their settings, the branding name and the start address from this plugin once the server starts
        builder.Services.AddHostedService(sp => new AdminErrorPagesStartup(sp));
        builder.AddRoutePermission("/api/v1/qd/config", QdConfigPermissions.Read, QdConfigPermissions.Write);

        // Console plugins from the marketplace: pages added and removed at runtime, loaded from installed.json at
        // startup, their files served at /qd/modules/<id>/; changes need console:install. Their settings are the
        // console-plugins config provider, registered at startup.
        builder.Services.AddSingleton(sp => WithCache(sp, new ConsoleMarketplace(
            sp.GetRequiredService<AdminConfig>().Marketplace,
            sp.GetService<IHostEnvironment>()?.ContentRootPath ?? Directory.GetCurrentDirectory(),
            sp.GetRequiredService<Qodalis.Server.Models.QdConsoleExtensions>(),
            () => sp.GetService<Qodalis.Server.Models.QdInstalledPlugins>()?.All ?? [],
            () => sp.GetService<IAuditStore>(),
            () => sp.GetService<IQdEventBus>().ForSource(AdminEvents.Source),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin"),
            sp.GetService<TimeProvider>(),
            // Kept in the server's data directory unless the marketplace names its own folder
            sp.GetService<Qodalis.Server.Plugins.QdServerPlugins>()?.DataDir ?? Qodalis.Server.Plugins.QdServerPluginsOptions.ResolveDataDir())));
        builder.Services.AddHostedService(sp => new ConsoleMarketplaceStartup(sp.GetRequiredService<ConsoleMarketplace>(),
            sp.GetService<Qodalis.Server.Config.QdConfigRegistry>(),
            sp.GetService<ServerPluginMarketplace>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin"),
            sp.GetService<IQdEventBus>().ForSource(AdminEvents.Source),
            sp.GetService<Qodalis.Server.Config.QdConfigReloader>()));
        builder.Services.AddTransient<IStartupFilter, ConsoleMarketplaceAssets>();
        // The same entry for the old path: an alias path is never less protected
        foreach (var path in ConsoleMarketplacePaths)
            builder.AddRoutePermission(path, Qodalis.Server.Security.QdRoutePolicy.AdminAccess, Qodalis.Server.Security.QdRoutePolicy.ConsoleInstall);

        // The Plugin store client other plugins use (the site plugin's themes), shared as the plugin service `plugin-store` once the server starts: one client, the options of the marketplace above
        builder.Services.AddSingleton(sp => sp.GetRequiredService<AdminConfig>().Marketplace is { Enabled: true } options ? new PluginStoreClient(options) : null!);
        builder.Services.AddHostedService(sp => new PluginStoreShare(sp.GetService<PluginStoreClient>(), sp.GetService<Qodalis.Server.Plugins.QdPluginServices>(), sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin.PluginStore")));

        // Server plugins from the marketplace (the same marketplace options): NuGet packages installed into
        // <data dir>/server-plugins, loaded at the next start; changes need plugins:install
        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<AdminConfig>().Marketplace;
            var plugins = sp.GetService<Qodalis.Server.Plugins.QdServerPlugins>();
            if (!options.Enabled || plugins == null) return null!;
            return WithCache(sp, new ServerPluginMarketplace(options, plugins,
                () => sp.GetService<Qodalis.Server.Models.QdInstalledPlugins>()?.All ?? [],
                () => sp.GetService<Qodalis.Server.Abstractions.Restart.IQdServerRestart>(),
                () => sp.GetService<IAuditStore>(),
                () => sp.GetService<IQdEventBus>().ForSource(AdminEvents.Source),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin"),
                sp.GetService<TimeProvider>(),
                () => sp.GetService<Qodalis.Server.Abstractions.Secrets.IQdSecrets>()));
        });
        // The setup wizard of an installed plugin: its settings, vault, connections and the users plugin's groups, read when asked (they start after this plugin)
        builder.Services.AddSingleton(sp => sp.GetService<ServerPluginMarketplace>() is { } market
            ? new PluginSetupService(new PluginSetupDeps
            {
                Marketplace = market,
                Config = () => sp.GetService<Qodalis.Server.Abstractions.Config.IQdConfigService>(),
                Secrets = () => sp.GetService<Qodalis.Server.Abstractions.Secrets.IQdSecrets>(),
                Connections = () => builder.ConnectionHook,
                Directory = () => sp.GetService<Qodalis.Server.Abstractions.Security.IQdGroupDirectory>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin"),
            })
            : null!);
        builder.AddRoutePermission(ServerPluginMarketplace.ApiPath, Qodalis.Server.Security.QdRoutePolicy.AdminAccess,
            Qodalis.Server.Security.QdRoutePolicy.PluginsInstall);
        // The official plugins a 3.0.0 server installed at run time are installed again under their new package names (the first start after the upgrade)
        builder.Services.AddHostedService(sp => new OfficialPluginsUpgradeStartup(sp.GetRequiredService<Qodalis.Server.Plugins.QdServerPlugins>(),
            sp.GetService<ServerPluginMarketplace>() is { } market ? new MarketplaceOfficialPluginInstaller(market) : null,
            sp.GetService<Qodalis.Server.Abstractions.Notifications.IQdNotifications>(), sp.GetService<ILoggerFactory>()?.CreateLogger<OfficialPluginsUpgradeStartup>()));

        // Updates: the marketplace's newer versions and the server package's (NuGet), checked every 6 hours (a job of
        // the jobs plugin when it is mounted) and on demand; the last result in <data dir>/updates.json. Off with the marketplace.
        builder.Services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<AdminConfig>();
            var options = config.Marketplace;
            if (!options.Enabled) return null!;
            var Console = sp.GetRequiredService<ConsoleMarketplace>();
            var server = sp.GetService<ServerPluginMarketplace>();
            var dataDir = sp.GetService<Qodalis.Server.Plugins.QdServerPlugins>()?.DataDir ?? Qodalis.Server.Plugins.QdServerPluginsOptions.ResolveDataDir();
            return new UpdateChecker(new UpdateCheckerSources
            {
                ConsoleSearch = (page, pageSize, ct) => Console.SearchAsync(null, page, pageSize, ct),
                ConsoleInstalled = () => Console.Records().Select(r => (r.Name, r.Version)),
                ServerSearch = server == null ? null : (page, pageSize, ct) => server.SearchAsync(null, page, pageSize, "this", ct),
                ServerInstalled = server == null ? null : () => server.Plugins.Records().Select(r => (r.Name, r.Version)),
                ServerVersion = () => sp.GetService<Qodalis.Server.Models.QdInstalledPlugins>()?.All
                    .FirstOrDefault(p => p.Id == UpdateChecker.ServerPackage)?.Version,
                NuGetFeed = options.NuGetFeed ?? ServerPluginMarketplace.DefaultNuGetFeed,
                Health = () => sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(),
                StoreUrl = server?.Url ?? Console.Url,
                HttpHandler = options.HttpHandler,
                Timeout = options.Timeout,
                Notifications = () => sp.GetService<Qodalis.Server.Abstractions.Notifications.IQdNotifications>(),
                Jobs = () => sp.GetService<Qodalis.Server.Abstractions.Jobs.IQdJobRegistry>(),
                File = Path.Combine(dataDir, UpdateChecker.FileName),
                // The last result is kept in the namespace `admin` of the server's cache: one copy checks, the others read (contract 35.5)
                Cache = () => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace("admin"),
                Time = sp.GetService<TimeProvider>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Admin"),
            }, config.UpdateChecks);
        });
        builder.Services.AddHostedService(sp => new UpdateCheckerStartup(sp.GetService<UpdateChecker>(), sp.GetService<IQdEventBus>(),
            sp.GetService<IHostApplicationLifetime>()));
        builder.Services.AddMcpToolProvider<UpdatesMcpToolProvider>();
        builder.Services.AddMcpToolProvider<PluginsMcpToolProvider>();
        builder.AddRoutePermission(UpdateChecker.ApiPath, Qodalis.Server.Security.QdRoutePolicy.AdminAccess);

        // Register the admin plugin controller assembly
        builder.AddApplicationPart(typeof(StatusController).Assembly);

        return builder;
    }

    /// <summary>
    /// The <c>theme.json</c> document: the color scheme, plus <c>branding</c> (name, icon, terminal) when the host
    /// set any. Throws <see cref="ArgumentException"/> on an invalid value.
    /// </summary>
    internal static string AdminAppearance(AdminConfig config)
    {
        var document = (config.Theme ?? new AdminTheme()).ToDocument();
        if ((config.Branding ?? new AdminBranding()).ToDocument() is { } branding)
            document["branding"] = branding;
        return System.Text.Json.JsonSerializer.Serialize(document);
    }

    private static string AppendFrameAncestors(string existing, string frameAncestors) =>
        string.IsNullOrWhiteSpace(existing) ? frameAncestors
            : string.Join("; ", existing.Split(';').Select(d => d.Trim()).Where(d => d.Length > 0 && !d.StartsWith("frame-ancestors", StringComparison.OrdinalIgnoreCase)).Append(frameAncestors));

    /// <summary>
    /// Adds the admin auth middleware and serves the admin SPA at /qd/admin.
    /// Call this after UseWebSockets() and before MapControllers().
    /// </summary>
    public static IApplicationBuilder UseQodalisAdmin(this IApplicationBuilder app)
    {
        // Without CLI routes the Console's API is gone: serve nothing rather than a Console that cannot work.
        if (app.ApplicationServices.GetService<Qodalis.Server.Security.QdServerOptions>()?.QdRoutes == false)
        {
            app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Qodalis.Server.Plugin.Admin")
                .LogWarning("[qd] the CLI routes are turned off (WithoutQdRoutes); the Qodalis Console is not served");
            return app;
        }

        var jwtService = app.ApplicationServices.GetRequiredService<JwtService>();
        app.UseMiddleware<AdminAuthMiddleware>(jwtService);

        var config = app.ApplicationServices.GetRequiredService<AdminConfig>();

        // For a server that only serves the Console (setting address.redirectRoot of the console provider, read on every request so a change applies at once):
        // GET and HEAD of exactly "/" go to the Console, behind the path base; nothing else is touched, and when it is off the request falls through to the host
        var console = app.ApplicationServices.GetRequiredService<AdminConfigProviders.ConsoleConfigProvider>();
        // The plugin service server.root: this plugin says whether `/` goes to the Console, and a plugin that serves `/` (a live site at the root) says it owns the request
        var root = app.ApplicationServices.GetService<Qodalis.Server.Plugins.QdPluginServices>()?.Get<Qodalis.Server.Plugins.QdServerRoot>(Qodalis.Server.Plugins.QdServerRoot.Name);
        if (root != null) root.ConsoleRedirect = console.RedirectRoot;
        // The Console's prefix is a mount of the server (plugin service server.mounts)
        app.ApplicationServices.GetService<Qodalis.Server.Plugins.QdServerMounts>()?.Add(() => [AdminConsolePrefix]);
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && request.Path.Value == "/" && console.RedirectRoot()
                && !(root != null && await root.OwnedAsync(context)))
            {
                context.Response.Redirect($"{request.PathBase}/qd/admin/", permanent: false);
                return;
            }
            await next();
        });

        // R10: the Console's pages and assets are framed only by its own origin (and the AllowFraming origins)
        var framing = config.AllowFraming.Select(o => o?.Trim()).Where(o => !string.IsNullOrEmpty(o) && !o.Any(c => char.IsWhiteSpace(c) || c is ';' or ',' or '\'' or '"')).ToList();
        var frameAncestors = framing.Count == 0 ? "frame-ancestors 'self'" : "frame-ancestors 'self' " + string.Join(' ', framing);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/qd/admin", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.ContentSecurityPolicy = AppendFrameAncestors(context.Response.Headers.ContentSecurityPolicy.ToString(), frameAncestors);
                    if (framing.Count == 0) context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
                    else context.Response.Headers.Remove("X-Frame-Options");
                    return Task.CompletedTask;
                });
            }
            await next();
        });

        // Color scheme, read by the Console before its first render. Validated
        // here so a bad value fails at startup. Public, like the Console itself:
        // the login page uses it too.
        var themeJson = AdminAppearance(config);
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method)
                && string.Equals(context.Request.Path.Value, AdminThemePath, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.Headers.CacheControl = "no-cache";
                await context.Response.WriteAsync(themeJson);
                return;
            }
            await next();
        });

        // Resolve Console file provider: physical path first, then embedded resources
        var env = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
        var consoleDir = ConsoleResolver.Resolve(config.ConsolePath, env.ContentRootPath);

        IFileProvider? fileProvider = null;
        if (consoleDir != null)
        {
            fileProvider = new PhysicalFileProvider(consoleDir);
        }
        else
        {
            // Try embedded resources from this assembly
            try
            {
                var embeddedProvider = new ManifestEmbeddedFileProvider(
                    typeof(QdBuilderAdminExtensions).Assembly,
                    "wwwroot/admin");
                // Verify the embedded files exist
                if (embeddedProvider.GetFileInfo("index.html").Exists)
                {
                    fileProvider = embeddedProvider;
                }
            }
            catch (Exception e)
            {
                // No embedded manifest — Console not available
            }
        }

        if (fileProvider != null)
        {
            // SPA fallback: serve index.html directly for non-file routes under /qd/admin
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/qd/admin"))
                {
                    var filePath = context.Request.Path.Value?.Replace("/qd/admin", "").TrimStart('/') ?? "";
                    var fullPath = string.IsNullOrEmpty(filePath) ? null : fileProvider.GetFileInfo(filePath);

                    if (string.IsNullOrEmpty(filePath) || fullPath == null || !fullPath.Exists)
                    {
                        // SPA fallback: serve index.html for non-file routes
                        var indexFile = fileProvider.GetFileInfo("index.html");
                        if (indexFile.Exists)
                        {
                            context.Response.ContentType = "text/html";
                            context.Response.Headers.CacheControl = "no-cache";
                            if (await Qodalis.Server.Http.QdStaticCompression.TryServeAsync(context, indexFile, "console-admin", "text/html")) return;
                            await using var stream = indexFile.CreateReadStream();
                            await stream.CopyToAsync(context.Response.Body);
                            return;
                        }
                    }
                }

                await next();
            });

            // The Console's assets have hashed names: kept for a year; index.html is read again every time
            void Prepare(HttpContext http, IFileInfo file)
            {
                var path = http.Request.Path.Value ?? "";
                if (path.StartsWith("/qd/admin/assets/", StringComparison.Ordinal)) http.Response.Headers.CacheControl = Qodalis.Server.Abstractions.Http.QdCacheControl.Immutable;
                else if (path.EndsWith("index.html", StringComparison.Ordinal)) http.Response.Headers.CacheControl = "no-cache";
            }

            // Compressed (brotli, gzip) when the client accepts it, then the static files for everything else
            app.UseQdStaticCompression("/qd/admin", fileProvider, "console-admin", Prepare);
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                RequestPath = "/qd/admin",
                OnPrepareResponse = ctx => Prepare(ctx.Context, ctx.File),
            });
        }

        return app;
    }

    /// <summary>The Plugin store's lists and details are kept in the server's cache (the namespace <c>admin</c>, tag <c>marketplace</c>).</summary>
    private static ConsoleMarketplace WithCache(IServiceProvider sp, ConsoleMarketplace marketplace)
    {
        marketplace.InstanceId = () => sp.GetService<Qodalis.Server.Events.QdServerInstance>()?.InstanceId;
        marketplace.Lists.Cache = sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace("admin");
        return marketplace;
    }

    private static ServerPluginMarketplace WithCache(IServiceProvider sp, ServerPluginMarketplace marketplace)
    {
        marketplace.Lists.Cache = sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace("admin");
        return marketplace;
    }
}

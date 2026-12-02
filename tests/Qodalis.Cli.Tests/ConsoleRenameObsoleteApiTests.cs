// The compile-time check of the Qodalis Console rename: code written against the old "dashboard" API (every member kept
// as [Obsolete]) still compiles and behaves as before. The obsolete warning is suppressed here only; it is a warning,
// never an error, for hosts and plugins.
#pragma warning disable CS0618

using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.Admin.Services;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Every obsolete .NET member of the Console rename (spec section 2): <c>CliDashboardExtension(s)</c>,
/// <c>CliDashboardModule(s)</c>, <c>CliBuilder.AddDashboardExtension</c> / <c>DashboardExtensions</c> /
/// <c>AddDashboardModule</c> / <c>ConfigureDashboardModule</c> and the static helpers, <c>CliRoutePolicy.DashboardInstall</c>,
/// <c>AdminConfig.DashboardPath</c>, <c>DashboardMarketplaceOptions</c>, <c>UpdateCheckerSources.Dashboard*</c>,
/// <c>CliUpdatesResult.DashboardPlugins</c>: each derives from, wraps or forwards to the new one and keeps its runtime value.
/// </summary>
public sealed class ConsoleRenameObsoleteApiTests : IAsyncLifetime
{
    private const string V1 = "/api/v1/qcli";
    private readonly MarketplaceTestServers _servers = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _servers.DisposeAsync();

    private IFileProvider Build(string js = "/*! @qodalis/cli-dashboard-module-billing 1.0.0 */\nexport default {};")
    {
        var dir = _servers.TempDir();
        File.WriteAllText(Path.Combine(dir, "extension.js"), js);
        return new PhysicalFileProvider(dir);
    }

    private static async Task<List<string>> ExtensionIds(HttpClient client, string path, string? token = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var body = JsonNode.Parse(await (await client.SendAsync(req)).Content.ReadAsStringAsync())!;
        return body["extensions"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
    }

    [Fact]
    public void TheCoreTypes_DeriveFromTheNewOnes_AndKeepTheirValues()
    {
        Assert.Equal("dashboard:install", CliRoutePolicy.DashboardInstall);
        Assert.Equal("console:install", CliRoutePolicy.ConsoleInstall);

        CliConsoleExtension asNew = new CliDashboardExtension { Id = "billing", Title = "Billing", Entry = "/billing/extension.js" };
        CliDashboardExtension old = new() { Id = "billing", Title = "Billing", Entry = "/billing/extension.js", Group = "nowhere" };
        CliDashboardExtension validated = old.Validate();
        Assert.Equal(("billing", "system"), (validated.Id, validated.Group));
        Assert.Equal("billing", asNew.Validate().Id);
        Assert.Equal(CliConsoleExtension.Groups, CliDashboardExtension.Groups);
        var invalid = Assert.Throws<ArgumentException>(() => new CliDashboardExtension { Id = "Bad", Title = "x", Entry = "/x.js" }.Validate());
        Assert.StartsWith("invalid Console extension", invalid.Message);

        CliConsoleModule module = new CliDashboardModule { Id = "billing", Title = "Billing" };
        Assert.Equal("/qcli/modules/billing", module.ResolvedPrefix);
    }

    [Fact]
    public void ThePluginsModules_UnderTheOldNames_AreTheSameInstances()
    {
        Assert.Same(CliConsoleModules.Jobs, CliDashboardModules.Jobs);
        Assert.Same(CliConsoleModules.Audit, CliDashboardModules.Audit);
        Assert.Same(CliConsoleModules.FileSystem, CliDashboardModules.FileSystem);
        Assert.Same(CliConsoleModules.DataExplorer, CliDashboardModules.DataExplorer);
        Assert.Same(CliConsoleModules.Tokens, CliDashboardModules.Tokens);
        Assert.Same(CliConsoleModules.Users, CliDashboardModules.Users);
        Assert.Same(CliConsoleModules.Account, CliDashboardModules.Account);
    }

    [Fact]
    public void TheBuilders_TheOldMethodsDoWhatTheNewOnesDo()
    {
        var builder = new CliBuilder(new ServiceCollection());
        builder.AddDashboardExtension(new CliDashboardExtension { Id = "billing", Title = "Billing", Entry = "/billing/extension.js" });
        Assert.Equal(["billing"], builder.ConsoleExtensions.Select(e => e.Id));
        Assert.Same(builder.ConsoleExtensions, builder.DashboardExtensions);
        var taken = Assert.Throws<InvalidOperationException>(() => builder.AddDashboardExtension(new CliConsoleExtension { Id = "billing", Title = "B", Entry = "/b.js" }));
        Assert.Equal("Console extension already registered: billing", taken.Message);

        var files = Build();
        var reports = new CliDashboardModule { Id = "reports", Title = "Reports" };
        builder.AddDashboardModule(reports, files);
        Assert.Equal(["billing", "reports"], builder.ConsoleExtensions.Select(e => e.Id));
        Assert.Equal(("@qodalis/cli-dashboard-module-billing", "1.0.0"), CliBuilder.DashboardModuleIdentity(files));
        Assert.Equal(CliBuilder.ConsoleModuleExtension(reports, files).Entry, CliBuilder.DashboardModuleExtension(reports, files).Entry);
        builder.ConfigureDashboardModule("reports", null);
        Assert.Equal(["billing"], builder.ConsoleExtensions.Select(e => e.Id));
        // A plugin assembly without a build: nothing embedded, nothing added
        Assert.Null(CliBuilder.EmbeddedDashboardModule(typeof(ConsoleRenameObsoleteApiTests).Assembly, "reports"));
        builder.AddDashboardModule(CliDashboardModules.Jobs, typeof(ConsoleRenameObsoleteApiTests).Assembly);
        Assert.Equal(["billing"], builder.ConsoleExtensions.Select(e => e.Id));
    }

    [Fact]
    public void TheAdminTypes_ForwardToTheNewOnes_AndTheOldWireNamesKeepTheirValues()
    {
        var config = new AdminConfig(NullLogger<AdminConfig>.Instance) { DashboardPath = "/srv/console" };
        Assert.Equal("/srv/console", config.ConsolePath);
        config.ConsolePath = "/srv/other";
        Assert.Equal("/srv/other", config.DashboardPath);
        config.Marketplace = new DashboardMarketplaceOptions { Url = "https://market.test", Install = "listed" };
        ConsoleMarketplaceOptions options = config.Marketplace;
        Assert.Equal(("https://market.test", "listed"), (options.Url, options.Install));

        Assert.Equal("console:extensions-changed", ConsoleMarketplace.ExtensionsChangedEvent);
        Assert.Equal("dashboard:extensions-changed", ConsoleMarketplace.LegacyExtensionsChangedEvent);
        Assert.Equal("console-plugins", ConsolePluginConfigs.ProviderId);
        Assert.Equal("dashboard-plugins", ConsolePluginConfigs.LegacyProviderId);
        Assert.Equal("console-plugins", ConsoleMarketplace.ConsolePluginsDirName);
        Assert.Equal("dashboard-plugins", ConsoleMarketplace.LegacyConsolePluginsDirName);
        Assert.Equal(Path.Combine("qcli-data", "console-plugins"), ConsoleMarketplace.DefaultDir);

        Func<int, int, CancellationToken, Task<JsonObject>> search = (_, _, _) => Task.FromResult(new JsonObject());
        Func<IEnumerable<(string Name, string Version)>> installed = () => [];
        var sources = new UpdateCheckerSources { DashboardSearch = search, DashboardInstalled = installed, ServerVersion = () => null };
        Assert.Same(search, sources.ConsoleSearch);
        Assert.Same(installed, sources.ConsoleInstalled);

        var result = new CliUpdatesResult { DashboardPlugins = [new CliUpdateItem { Kind = "dashboard", Name = "x", Package = "x", Title = "X", Source = CliUpdateSources.Marketplace, UpdateAvailable = true }] };
        Assert.Same(result.ConsolePlugins, result.DashboardPlugins);
        Assert.Equal(1, result.CountUpdates());
    }

    [Fact]
    public async Task AHostWrittenAgainstTheOldApi_ItsPagesOnBothRoutes_TheOldExtensionsServiceTheSameList()
    {
        var files = Build();
        var net = new FakeMarketplaceNet();
        net.Publish("@acme/console-plugin-tickets", [new FakeVersion("1.0.0")]);
        var h = await _servers.StartAsync(net, configure: cli =>
        {
            cli.AddDashboardExtension(new CliDashboardExtension { Id = "billing", Title = "Billing", Entry = "/billing/extension.js" });
            cli.AddDashboardModule(new CliDashboardModule { Id = "reports", Title = "Reports" }, files);
        });
        foreach (var path in new[] { $"{V1}/console/extensions", $"{V1}/dashboard/extensions" })
            Assert.Equal(["billing", "reports"], (await ExtensionIds(h.Client, path, h.Token)).Where(id => id is "billing" or "reports"));
        Assert.Equal(200, (int)(await h.Get("/qcli/modules/reports/extension.js", auth: false)).StatusCode);

        // The old service is the host's extensions: a marketplace install shows through it, and changes made through it show
        var old = h.Service<CliDashboardExtensions>();
        Assert.Same(h.Service<CliConsoleExtensions>(), old.Console);
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/console-plugin-tickets" })).StatusCode);
        Assert.True(old.Contains("tickets"));
        Assert.Equal(h.Service<CliConsoleExtensions>().All.Select(e => e.Id), old.All.Select(e => e.Id));
        old.Add(new CliDashboardExtension { Id = "added", Title = "Added", Entry = "/added/extension.js" });
        Assert.Contains("added", await ExtensionIds(h.Client, $"{V1}/console/extensions", h.Token));
        Assert.True(old.Remove("added"));
        Assert.False(h.Service<CliConsoleExtensions>().Contains("added"));
        // Standalone, as before
        var own = new CliDashboardExtensions([new CliDashboardExtension { Id = "one", Title = "One", Entry = "/one.js" }]);
        Assert.Equal(["one"], own.All.Select(e => e.Id));
    }

    [Fact]
    public async Task AHostGrantingCliRoutePolicyDashboardInstall_InstallsAndRemovesConsolePlugins()
    {
        // As RateBell: the host signs users in and grants CliRoutePolicy.DashboardInstall
        var net = new FakeMarketplaceNet();
        net.Publish("@acme/console-plugin-tickets", [new FakeVersion("1.0.0")]);
        var dir = _servers.TempDir();
        await using var h = await UsersTestHost.StartAsync(o => o.UseExternalAuth(_ => new ExternalAuthResult
        {
            User = new User { Id = "ext-ops", Name = "ops", Email = "ops@external.com" },
            Permissions = [CliRoutePolicy.AdminAccess, CliRoutePolicy.DashboardInstall],
        }), configureCli: cli => cli
            .SetAllowedOrigins("http://app.test")
            .AddAdmin(o => o.Marketplace = new DashboardMarketplaceOptions { Url = FakeMarketplaceNet.Market, Dir = dir, HttpHandler = net }),
            configureApp: app => app.UseQodalisAdmin());
        Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null) => h.Client.SendAsync(new HttpRequestMessage(method, path)
        {
            Headers = { { "Origin", "http://app.test" } },
            Content = body == null ? null : System.Net.Http.Json.JsonContent.Create(body),
        });
        Assert.Equal(201, (int)(await Send(HttpMethod.Post, $"{V1}/console/marketplace/installed", new { name = "@acme/console-plugin-tickets" })).StatusCode);
        Assert.Equal(200, (int)(await Send(HttpMethod.Delete, $"{V1}/dashboard/marketplace/installed/@acme/console-plugin-tickets")).StatusCode);
    }

    [Fact]
    public void AProcessorRequiringTheOldConstant_IsGatedAsConsoleInstall()
    {
        var principal = new CliPrincipal("u", "u", [CliRoutePolicy.ConsoleInstall]);
        Assert.Empty(CliCommandPermissions.Missing(principal, [CliRoutePolicy.DashboardInstall]));
        Assert.Equal([CliRoutePolicy.DashboardInstall], CliCommandPermissions.RefusedAnonymously(new CliServerOptions(), [CliRoutePolicy.DashboardInstall]));
        Assert.Empty(CliCommandPermissions.RefusedAnonymously(new CliServerOptions { AllowAnonymousAdmin = true }, [CliRoutePolicy.DashboardInstall]));
    }
}

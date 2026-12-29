using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Users.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>
/// Console modules (<c>QdBuilder.AddConsoleModule</c>): the Console's plugin pages, embedded in the packages
/// that own their APIs, served outside the API and registered as extensions with their files' hash.
/// </summary>
public sealed class ConsoleModulesTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs) Directory.Delete(dir, true);
    }

    /// <summary>A module build in a temp folder (what the packages embed under <c>wwwroot/&lt;id&gt;</c>).</summary>
    private PhysicalFileProvider Build(string js = "export default {};", string? css = ".x{}")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-module-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "extension.js"), js);
        if (css != null) File.WriteAllText(Path.Combine(dir, "extension.css"), css);
        return new PhysicalFileProvider(dir);
    }

    private static readonly QdConsoleModule Billing = new()
    {
        Id = "billing",
        Title = "Billing",
        Icon = "💳",
        Group = "data",
        Order = 5,
        Permission = "billing:read",
        Widgets = ["overview"],
        Search = "/?q=",
    };

    [Fact]
    public void RegistersTheModuleWithHashedUrlsUnderItsPrefix()
    {
        var builder = new QdBuilder(new ServiceCollection()).AddConsoleModule(Billing, Build());
        var extension = Assert.Single(builder.ConsoleExtensions);
        Assert.Equal("billing", extension.Id);
        Assert.Matches(@"^/qd/modules/billing/extension\.js\?v=[0-9a-f]{12}$", extension.Entry);
        Assert.Matches(@"^/qd/modules/billing/extension\.css\?v=[0-9a-f]{12}$", Assert.Single(extension.Styles!));
        Assert.Equal(["overview"], extension.Widgets);
        Assert.Equal("/?q=", extension.Search);
        Assert.Equal("billing:read", extension.Permission);

        // Another build, another hash; no stylesheet, no styles
        var moved = new QdConsoleModule { Id = Billing.Id, Title = Billing.Title, Prefix = "/billing/admin/" };
        var other = new QdBuilder(new ServiceCollection()).AddConsoleModule(moved, Build("export default 1;", css: null));
        Assert.StartsWith("/billing/admin/extension.js?v=", other.ConsoleExtensions[0].Entry);
        Assert.NotEqual(extension.Entry[^12..], other.ConsoleExtensions[0].Entry[^12..]);
        Assert.Null(other.ConsoleExtensions[0].Styles);
    }

    [Fact]
    public void ThePackageAndVersionOfABuild_ComeFromItsBanner_OrItsPackageJson()
    {
        var builder = new QdBuilder(new ServiceCollection())
            .AddConsoleModule(Billing, Build("/*! @qodalis/console-module-billing 1.0.0-beta.29 */\nexport default {};"));
        var extension = Assert.Single(builder.ConsoleExtensions);
        Assert.Equal(("@qodalis/console-module-billing", "1.0.0-beta.29"), (extension.Package, extension.Version));
        Assert.Contains("\"package\":\"@qodalis/console-module-billing\"", JsonSerializer.Serialize(extension));

        var npm = Build();
        File.WriteAllText(Path.Combine(npm.Root, "package.json"), "{\"name\":\"@qodalis/console-module-audit\",\"version\":\"1.0.0-beta.28\"}");
        Assert.Equal(("@qodalis/console-module-audit", "1.0.0-beta.28"), QdBuilder.ConsoleModuleIdentity(npm));
        Assert.Null(QdBuilder.ConsoleModuleIdentity(Build()));
        var invalid = new QdConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Package = "Not A Package" };
        Assert.Contains("package must be an npm package name", Assert.Throws<ArgumentException>(() => invalid.Validate()).Message);
    }

    [Fact]
    public void LeavesThePageOutWithoutABuild_WithoutQdRoutes_AndRegistersItOnce()
    {
        Assert.Empty(new QdBuilder(new ServiceCollection()).AddConsoleModule(Billing, (IFileProvider?)null).ConsoleExtensions);
        Assert.Empty(new QdBuilder(new ServiceCollection()).AddConsoleModule(Billing, new NullFileProvider()).ConsoleExtensions);
        Assert.Empty(new QdBuilder(new ServiceCollection()).WithoutQdRoutes().AddConsoleModule(Billing, Build()).ConsoleExtensions);
        // An assembly without an embedded build
        Assert.Empty(new QdBuilder(new ServiceCollection()).AddConsoleModule(Billing, typeof(ConsoleModulesTests).Assembly).ConsoleExtensions);

        var builder = new QdBuilder(new ServiceCollection()).AddConsoleModule(Billing, Build()).AddConsoleModule(Billing, Build());
        Assert.Single(builder.ConsoleExtensions);
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IStartupFilter));
    }

    [Fact]
    public void ConfigureConsoleModule_ReplacesOrRemovesTheBuild_BeforeOrAfter()
    {
        var replacement = Build("export default 'other';");
        var before = new QdBuilder(new ServiceCollection())
            .ConfigureConsoleModule("billing", replacement)
            .AddConsoleModule(Billing, Build());
        var expected = QdBuilder.ConsoleModuleExtension(Billing, replacement).Entry;
        Assert.Equal(expected, Assert.Single(before.ConsoleExtensions).Entry);

        var after = new QdBuilder(new ServiceCollection())
            .AddConsoleExtension(new QdConsoleExtension { Id = "first", Title = "First", Entry = "/first.js" })
            .AddConsoleModule(Billing, Build())
            .AddConsoleExtension(new QdConsoleExtension { Id = "last", Title = "Last", Entry = "/last.js" })
            .ConfigureConsoleModule("billing", replacement);
        Assert.Equal(["first", "billing", "last"], after.ConsoleExtensions.Select(e => e.Id));
        Assert.Equal(expected, after.ConsoleExtensions[1].Entry);

        after.ConfigureConsoleModule("billing", null);
        Assert.Equal(["first", "last"], after.ConsoleExtensions.Select(e => e.Id));
        Assert.Empty(new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("billing", null).AddConsoleModule(Billing, Build()).ConsoleExtensions);
    }

    [Fact]
    public void ValidatesWidgetsAndSearch()
    {
        var builder = new QdBuilder(new ServiceCollection());
        Assert.Contains("widgets must be among overview, palette",
            Assert.Throws<ArgumentException>(() => builder.AddConsoleExtension(new QdConsoleExtension { Id = "a", Title = "A", Entry = "/a.js", Widgets = ["sidebar"] })).Message);
        Assert.Contains("search must be a path",
            Assert.Throws<ArgumentException>(() => builder.AddConsoleExtension(new QdConsoleExtension { Id = "a", Title = "A", Entry = "/a.js", Search = "?q=" })).Message);
        builder.AddConsoleExtension(new QdConsoleExtension { Id = "b", Title = "B", Entry = "/b.js", Widgets = [], Search = "/search?text=" });
        Assert.Null(builder.ConsoleExtensions[0].Widgets);
        Assert.Equal("/search?text=", builder.ConsoleExtensions[0].Search);
    }

    public static IEnumerable<object?[]> Contract() =>
    [
        [QdConsoleModules.Jobs, "jobs", "Jobs", "⏱", "operations", 10, "jobs:read", new[] { "overview", "palette" }, "/?q=", "Joburi"],
        [QdConsoleModules.Audit, "audit", "Audit", "🛡", "operations", 30, "audit:read", null, "/?q=", "Audit"],
        [QdConsoleModules.FileSystem, "filesystem", "Filesystem", "📁", "data", 10, "files:read", null, null, "Fișiere"],
        [QdConsoleModules.DataExplorer, "data-explorer", "Data explorer", "⛁", "data", 15, "data:query", null, null, "Explorator de date"],
        [QdConsoleModules.Tokens, "tokens", "API tokens", "🔑", "access", 10, null, null, null, "Tokenuri API"],
        [QdConsoleModules.Users, "users", "Users", "👥", "access", 5, "users:read", null, "/?q=", "Utilizatori"],
        [QdConsoleModules.Account, "account", "Account", "👤", "account", 0, null, null, null, "Cont"],
    ];

    [Theory]
    [MemberData(nameof(Contract))]
    public void TheBuiltInModulesMatchTheContract(QdConsoleModule module, string id, string title, string icon, string group, int order,
        string? permission, string[]? widgets, string? search, string romanian)
    {
        Assert.Equal(id, module.Id);
        Assert.Equal(title, module.Title);
        Assert.Equal(icon, module.Icon);
        Assert.Equal(group, module.Group);
        Assert.Equal(order, module.Order);
        Assert.Equal(permission, module.Permission);
        Assert.Equal(widgets, module.Widgets?.ToArray());
        Assert.Equal(search, module.Search);
        Assert.Equal($"/qd/modules/{id}", module.ResolvedPrefix);
        Assert.Equal(["de", "es", "fr", "it", "ja", "ko", "pt", "ro", "ru", "zh"], module.Titles!.Keys.Order());
        Assert.Equal(romanian, module.Titles!["ro"]);
        // A valid extension
        new QdBuilder(new ServiceCollection()).AddConsoleModule(module, Build());
    }

    [Fact]
    public void ThePluginsRegisterTheirPages_Once()
    {
        var builder = new QdBuilder(new ServiceCollection());
        foreach (var id in new[] { "jobs", "audit", "filesystem", "data-explorer", "users", "tokens" }) builder.ConfigureConsoleModule(id, Build());
        builder
            .AddJob(new NoopJob())
            .AddJob(new NoopJob(), o => o.Name = "second")
            .AddAudit()
            .AddFileSystem()
            .AddDataExplorerProvider(new FakeDataExplorerProvider(), o => o.Name = "one")
            .AddDataExplorerProvider(new FakeDataExplorerProvider(), o => o.Name = "two")
            .AddUsers();
        Assert.Equal(["jobs", "audit", "filesystem", "data-explorer", "users", "account", "tokens"], builder.ConsoleExtensions.Select(e => e.Id));
    }

    [Fact]
    public void TheAccountPageUsesTheUsersBuild_AndFollowsItsOverride()
    {
        Assert.Equal("users", QdConsoleModules.Account.BuildId);
        Assert.Equal("users", QdConsoleModules.Users.BuildId);
        Assert.Equal("account", QdBuilder.ConsoleModuleExtension(QdConsoleModules.Account, Build()).Validate().Group);

        // Before the plugin adds the pages: both from the users build, each at its own prefix
        var users = Build("export default 'users';");
        var before = new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("users", users).ConfigureConsoleModule("tokens", null).ConfigureConsoleModule("audit", null).AddUsers();
        Assert.Equal(["users", "account"], before.ConsoleExtensions.Select(e => e.Id));
        Assert.Matches(@"^/qd/modules/users/extension\.js\?v=[0-9a-f]{12}$", before.ConsoleExtensions[0].Entry);
        Assert.Matches(@"^/qd/modules/account/extension\.js\?v=[0-9a-f]{12}$", before.ConsoleExtensions[1].Entry);
        Assert.Equal(before.ConsoleExtensions[0].Entry[^12..], before.ConsoleExtensions[1].Entry[^12..]);
        Assert.Null(before.ConsoleExtensions[1].Permission);

        // After: replacing or removing the users build applies to the account page too
        var after = new QdBuilder(new ServiceCollection()).AddConsoleModule(QdConsoleModules.Users, Build()).AddConsoleModule(QdConsoleModules.Account, Build());
        after.ConfigureConsoleModule("users", users);
        Assert.Equal(QdBuilder.ConsoleModuleExtension(QdConsoleModules.Account, users).Entry, after.ConsoleExtensions[1].Entry);
        after.ConfigureConsoleModule("users", null);
        Assert.Empty(after.ConsoleExtensions);
        // Its own override wins
        var own = new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("account", null).ConfigureConsoleModule("users", users).ConfigureConsoleModule("tokens", null).ConfigureConsoleModule("audit", null).AddUsers();
        Assert.Equal(["users"], own.ConsoleExtensions.Select(e => e.Id));
        Assert.Empty(new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("users", null).ConfigureConsoleModule("tokens", null).ConfigureConsoleModule("audit", null).AddUsers().ConsoleExtensions);
        // The host application signs users in: the pages stay (the Account page hides the password change)
        Assert.Equal(["users", "account"], new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("users", users).ConfigureConsoleModule("tokens", null).ConfigureConsoleModule("audit", null)
            .AddUsers(o => o.UseExternalAuth(_ => null)).ConsoleExtensions.Select(e => e.Id));
        // Guard-only: no pages
        Assert.DoesNotContain(new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("users", users).AddUsers(o => o.GuardOnly = true).ConsoleExtensions,
            e => e.Id is "users" or "account" or "tokens");
    }

    private sealed class NoopJob : IQdJob
    {
        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void Jobs_JobsPageWithOverviewAndPaletteWidgetsAndSearch_OrNone()
    {
        var builder = new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("jobs", Build()).AddJob(new NoopJob());
        var page = Assert.Single(builder.ConsoleExtensions);
        Assert.Equal("jobs", page.Id);
        Assert.Equal("Jobs", page.Title);
        Assert.Equal("⏱", page.Icon);
        Assert.Equal("operations", page.Group);
        Assert.Equal(10, page.Order);
        Assert.Equal("jobs:read", page.Permission);
        Assert.Equal(["overview", "palette"], page.Widgets);
        Assert.Equal("/?q=", page.Search);
        Assert.Equal("Joburi", page.Titles!["ro"]);
        Assert.Equal(["de", "es", "fr", "it", "ja", "ko", "pt", "ro", "ru", "zh"], page.Titles.Keys.Order());
        Assert.Matches(@"^/qd/modules/jobs/extension\.js\?v=[0-9a-f]{12}$", page.Entry);
        // runtime jobs add no page of their own: the one Jobs page, whether or not the flows plugin is there
        Assert.Single(new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("jobs", Build()).AddJob(new NoopJob()).AddJob(new NoopJob()).ConsoleExtensions);
        Assert.Empty(new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("jobs", null).AddJob(new NoopJob()).ConsoleExtensions);
    }

    [Fact]
    public void TheFlowsPage_IsServedFromALocalBuild_AndLeftOutWithoutOne()
    {
        // The flows package carries no build yet: ConfigureConsoleModule (the demo's QD_DEMO_FLOWS_CONSOLE) serves one from a folder
        var served = new QdBuilder(new ServiceCollection()).ConfigureConsoleModule("flows", Build("export default 'flows';")).AddFlows();
        var page = Assert.Single(served.ConsoleExtensions, e => e.Id == "flows");
        Assert.Matches(@"^/qd/modules/flows/extension\.js\?v=[0-9a-f]{12}$", page.Entry);
        Assert.Equal("flows:read", page.Permission);
        // Without an override the page is the package's embedded build: served when the package was built with the module (npm or a Console checkout), else left out
        var embedded = typeof(Qodalis.Server.Plugin.Flows.FlowsConsolePage).Assembly.GetManifestResourceNames().Any(n => n.EndsWith("flows.extension.js", StringComparison.Ordinal));
        Assert.Equal(embedded, new QdBuilder(new ServiceCollection()).AddFlows().ConsoleExtensions.Any(e => e.Id == "flows"));
    }

    [Fact]
    public async Task ServesThePagesToAnyoneOnAProtectedServer_AndListsWidgetsAndSearch()
    {
        var jobs = Build("export default 'jobs';");
        using var host = await new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.ConfigureServices(services =>
                {
                    services.AddCors();
                    services.AddControllers()
                        .AddQd(qd =>
                        {
                            qd.ConfigureConsoleModule("jobs", jobs).ConfigureConsoleModule("tokens", Build("export default 'tokens';"))
                                .ConfigureConsoleModule("users", Build("export default 'users';"));
                            qd.AddUsers(o => { o.DefaultAdminPassword = "root-pass-123"; o.ProtectServer = true; });
                            qd.AddAdmin(o => o.JwtSecret = "dashboard-modules-test-secret-long-enough-for-hmac");
                            qd.AddJob(new NoopJob());
                        })
                        .AddJsonOptions(o => o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
                });
                webHost.Configure(app =>
                {
                    app.UseRouting();
                    app.UseCors();
                    app.UseQodalisUsers();
                    app.UseQodalisAdmin();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                    app.UseQd();
                });
            })
            .StartAsync();
        var client = host.GetTestClient();

        var js = await client.GetAsync("/qd/modules/jobs/extension.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Equal("no-cache", js.Headers.CacheControl?.ToString());
        Assert.Equal("export default 'jobs';", await js.Content.ReadAsStringAsync());
        // With its own content hash the file is immutable; with another (a rolling update: the URL of a build this copy does not have) it is not
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("export default 'jobs';")))[..12];
        Assert.Equal("public, max-age=31536000, immutable", (await client.GetAsync($"/qd/modules/jobs/extension.js?v={hash}")).Headers.CacheControl?.ToString());
        Assert.Equal("no-cache", (await client.GetAsync("/qd/modules/jobs/extension.js?v=000000000000")).Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/qd/modules/tokens/extension.css")).StatusCode);
        // One build, two prefixes
        Assert.Equal("export default 'users';", await client.GetStringAsync("/qd/modules/users/extension.js"));
        Assert.Equal("export default 'users';", await client.GetStringAsync("/qd/modules/account/extension.js"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/qd/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/qd/console/extensions")).StatusCode);

        var login = await client.PostAsJsonAsync("/api/v1/qd/sessions", new { username = "root", password = "root-pass-123" });
        var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var list = JsonDocument.Parse(await client.GetStringAsync("/api/v1/qd/console/extensions")).RootElement.GetProperty("extensions");
        var byId = list.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal(["overview", "palette"], byId["jobs"].GetProperty("widgets").EnumerateArray().Select(w => w.GetString()));
        Assert.Equal("/?q=", byId["jobs"].GetProperty("search").GetString());
        Assert.Equal("Joburi", byId["jobs"].GetProperty("titles").GetProperty("ro").GetString());
        Assert.False(byId["tokens"].TryGetProperty("widgets", out _));
        Assert.False(byId["tokens"].TryGetProperty("search", out _));
        Assert.False(byId["tokens"].TryGetProperty("permission", out _));
        Assert.Equal("users:read", byId["users"].GetProperty("permission").GetString());
        Assert.Equal("account", byId["account"].GetProperty("group").GetString());
        Assert.False(byId["account"].TryGetProperty("permission", out _));
    }
}

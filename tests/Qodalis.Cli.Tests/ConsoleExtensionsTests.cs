using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.Users.Extensions;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Console extensions (the Console repo's <c>docs/extensions.md</c>): <c>CliBuilder.AddConsoleExtension</c>
/// and <c>GET /api/v1/qcli/console/extensions</c> (admin plugin).
/// </summary>
public class ConsoleExtensionsTests
{
    private const string AdminUser = "dashadmin";
    private const string AdminPass = "dashpass";

    private static CliConsoleExtension Marketplace() => new()
    {
        Id = "marketplace",
        Title = "Marketplace",
        Titles = new Dictionary<string, string> { ["de"] = "Marktplatz", ["pt-BR"] = "Mercado" },
        Icon = "🧩",
        Group = "data",
        Order = 10,
        Permission = "marketplace:moderate",
        Entry = "/qcli/marketplace/admin/extension.js",
        Styles = ["/qcli/marketplace/admin/extension.css"],
        Version = "0.1.0",
    };

    private static CliBuilder Builder() => new(new ServiceCollection());

    [Fact]
    public void KeepsTheRegistrationOrder()
    {
        var builder = Builder()
            .AddConsoleExtension(Marketplace())
            .AddConsoleExtension(new CliConsoleExtension { Id = "billing", Title = "Billing", Entry = "https://cdn.example.com/billing.js" });
        Assert.Equal(["marketplace", "billing"], builder.ConsoleExtensions.Select(e => e.Id));
    }

    [Fact]
    public void RefusesAnIdRegisteredTwice()
    {
        var builder = Builder().AddConsoleExtension(Marketplace());
        var error = Assert.Throws<InvalidOperationException>(() => builder.AddConsoleExtension(Marketplace()));
        Assert.Equal("Console extension already registered: marketplace", error.Message);
    }

    [Fact]
    public void TheRuntimeRegistry_AddsAndRemovesExtensions_AndAnIdCanBeRegisteredAgain()
    {
        var extensions = new CliConsoleExtensions(Builder().AddConsoleExtension(Marketplace()).ConsoleExtensions);
        var before = extensions.All;
        var added = extensions.Add(new CliConsoleExtension { Id = "billing", Title = "Billing", Entry = "/b.js", Group = "elsewhere" });
        Assert.Equal("system", added.Group);
        Assert.Equal(["marketplace"], before.Select(e => e.Id));
        Assert.Equal(["marketplace", "billing"], extensions.All.Select(e => e.Id));
        Assert.True(extensions.Contains("billing"));
        Assert.Equal("Console extension already registered: billing",
            Assert.Throws<InvalidOperationException>(() => extensions.Add(new CliConsoleExtension { Id = "billing", Title = "B", Entry = "/b.js" })).Message);
        Assert.Throws<ArgumentException>(() => extensions.Add(new CliConsoleExtension { Id = "Bad Id", Title = "B", Entry = "/b.js" }));
        Assert.True(extensions.Remove("marketplace"));
        Assert.False(extensions.Remove("marketplace"));
        Assert.Equal(["billing"], extensions.All.Select(e => e.Id));
        extensions.Add(Marketplace());
        Assert.Equal(["billing", "marketplace"], extensions.All.Select(e => e.Id));
    }

    [Fact]
    public async Task TheListReadsTheRuntimeRegistryOnEveryRequest()
    {
        using var host = await StartAsync(false, cli => cli.AddConsoleExtension(Marketplace()));
        var client = host.GetTestClient();
        var token = await TokenAsync(client, "/api/v1/qcli/auth/login", new { username = AdminUser, password = AdminPass });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        async Task<List<string>> Ids() => JsonDocument.Parse(await client.GetStringAsync("/api/v1/qcli/console/extensions")).RootElement
            .GetProperty("extensions").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToList();
        var registry = host.Services.GetRequiredService<CliConsoleExtensions>();
        Assert.Equal(["marketplace"], (await Ids()).Where(id => id == "marketplace" || id == "added"));
        registry.Add(new CliConsoleExtension { Id = "added", Title = "Added", Entry = "/added.js" });
        Assert.Contains("added", await Ids());
        registry.Remove("marketplace");
        Assert.DoesNotContain("marketplace", await Ids());
    }

    [Fact]
    public void TurnsAnUnknownGroupIntoSystem()
    {
        var builder = Builder().AddConsoleExtension(new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Group = "elsewhere" });
        Assert.Equal("system", builder.ConsoleExtensions[0].Group);
    }

    public static IEnumerable<object[]> Invalid() =>
    [
        [new CliConsoleExtension { Id = "Bad Id", Title = "X", Entry = "/x.js" }, "id must match"],
        [new CliConsoleExtension { Id = "-x", Title = "X", Entry = "/x.js" }, "id must match"],
        [new CliConsoleExtension { Id = new string('x', 41), Title = "X", Entry = "/x.js" }, "id must match"],
        [new CliConsoleExtension { Id = "x", Title = "", Entry = "/x.js" }, "title must be 1-40 characters"],
        [new CliConsoleExtension { Id = "x", Title = new string('y', 41), Entry = "/x.js" }, "title must be 1-40 characters"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "//evil.example/x.js" }, "entry must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "javascript:alert(1)" }, "entry must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "x.js" }, "entry must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x\t.js" }, "entry must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Titles = new Dictionary<string, string> { ["not a code"] = "X" } }, "titles must map"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Icon = "<img>" }, "icon must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Icon = "ab" }, "icon must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Permission = "" }, "permission must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Styles = ["/a.css", "/b.css", "/c.css", "/d.css", "/e.css", "/f.css"] }, "styles must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Styles = ["//evil/a.css"] }, "styles must be"],
        [new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Version = "" }, "version must be"],
    ];

    [Theory]
    [MemberData(nameof(Invalid))]
    public void RefusesAnInvalidExtension(CliConsoleExtension extension, string reason)
    {
        var error = Assert.Throws<ArgumentException>(() => Builder().AddConsoleExtension(extension));
        Assert.StartsWith("invalid Console extension: ", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Theory]
    [InlineData("🧩")]
    [InlineData("🇷🇴")]
    [InlineData("👨‍👩‍👧")]
    [InlineData("/icons/billing.svg")]
    [InlineData("https://cdn.example.com/i.png")]
    public void AcceptsEmojiAndImageUrlsAsIcons(string icon)
    {
        var builder = Builder().AddConsoleExtension(new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Icon = icon });
        Assert.Equal(icon, builder.ConsoleExtensions[0].Icon);
    }

    private static async Task<IHost> StartAsync(bool users, Action<CliBuilder> configure)
    {
        var builder = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.ConfigureServices(services =>
                {
                    services.AddCors();
                    services
                        .AddControllers()
                        .AddCli(cli =>
                        {
                            if (users) cli.AddUsers(o => o.DefaultAdminPassword = "root-pass-123");
                            cli.AddAdmin(o =>
                            {
                                o.Username = AdminUser;
                                o.Password = AdminPass;
                                o.JwtSecret = "dashboard-extensions-test-secret-long-enough-for-hmac";
                            });
                            configure(cli);
                        })
                        .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
                });
                webHost.Configure(app =>
                {
                    app.UseRouting();
                    app.UseCors();
                    if (users) app.UseQodalisUsers();
                    app.UseQodalisAdmin();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                    app.UseCli();
                });
            });
        return await builder.StartAsyncOrDispose();
    }

    private static async Task<string> TokenAsync(HttpClient client, string path, object body)
    {
        var res = await client.PostAsJsonAsync(path, body);
        res.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task ListsTheExtensionsInRegistrationOrder()
    {
        using var host = await StartAsync(false, cli => cli
            .AddConsoleExtension(Marketplace())
            .AddConsoleExtension(new CliConsoleExtension { Id = "billing", Title = "Billing", Entry = "/billing/admin.js" }));
        var client = host.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/qcli/console/extensions")).StatusCode);

        var token = await TokenAsync(client, "/api/v1/qcli/auth/login", new { username = AdminUser, password = AdminPass });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await client.GetAsync("/api/v1/qcli/console/extensions");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-cache", res.Headers.CacheControl?.ToString());
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("extensions");
        Assert.Equal(2, json.GetArrayLength());
        var first = json[0];
        Assert.Equal("marketplace", first.GetProperty("id").GetString());
        Assert.Equal("Marktplatz", first.GetProperty("titles").GetProperty("de").GetString());
        Assert.Equal("data", first.GetProperty("group").GetString());
        Assert.Equal(10, first.GetProperty("order").GetInt32());
        Assert.Equal("marketplace:moderate", first.GetProperty("permission").GetString());
        Assert.Equal("/qcli/marketplace/admin/extension.css", first.GetProperty("styles")[0].GetString());
        // Optional fields that are not set are left out
        var billing = json[1];
        Assert.Equal(["id", "title", "entry"], billing.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task AnswersAnEmptyListWithoutExtensions()
    {
        using var host = await StartAsync(false, _ => { });
        var client = host.GetTestClient();
        var token = await TokenAsync(client, "/api/v1/qcli/auth/login", new { username = AdminUser, password = AdminPass });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var body = await client.GetStringAsync("/api/v1/qcli/console/extensions");
        Assert.Equal("{\"extensions\":[]}", body);
    }

    [Fact]
    public async Task NeedsASignInOnAProtectedServer()
    {
        // The users plugin's Users, Account, API tokens and Audit pages are left out, whether or not this build embeds them
        using var host = await StartAsync(true, cli => cli.AddConsoleExtension(Marketplace())
            .ConfigureConsoleModule("tokens", null).ConfigureConsoleModule("users", null).ConfigureConsoleModule("audit", null));
        var client = host.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/qcli/console/extensions")).StatusCode);

        var token = await TokenAsync(client, "/api/v1/qcli/sessions", new { username = "root", password = "root-pass-123" });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await client.GetAsync("/api/v1/qcli/console/extensions");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var ids = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("extensions")
            .EnumerateArray().Select(e => e.GetProperty("id").GetString());
        Assert.Equal(["marketplace"], ids);
    }
}

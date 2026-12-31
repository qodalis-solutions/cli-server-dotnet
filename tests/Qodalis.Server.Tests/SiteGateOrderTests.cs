using Microsoft.Extensions.FileProviders;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Users.Extensions;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The gate of a site-only host is first whatever other plugins registered before it: their startup filters (the Console's module files, the users middleware, the admin plugin's files) never answer on such a host.</summary>
public abstract class SiteGateOrderTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string AlphaHost = "a.example.com";

    [Fact]
    public async Task The_Console_module_files_and_the_users_middleware_do_not_answer_on_a_site_only_host_with_the_admin_and_users_plugins_present()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-gate-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "extension.js"), "export default {};");
        try
        {
            await Start(qd: c =>
            {
                // registered before the site plugin: their startup filters wrap it unless the gate is put first
                c.AddUsers(o => o.DefaultAdminPassword = "root");
                c.AddAdmin();
                c.AddConsoleModule(new QdConsoleModule { Id = "gateorder", Title = "Gate order" }, new PhysicalFileProvider(dir));
            }, afterRouting: app => app.UseQodalisUsers());
            var login = await A.SendAsync(HttpMethod.Post, "/api/v1/qd/sessions", new { username = "root", password = "root" });
            Assert.Equal(201, login.Status);
            var root = $"Bearer {login["token"].GetValue<string>()}";
            var created = await A.Post("/sites", new { name = "Alpha", pathPrefix = "", hosts = new[] { AlphaHost } }, root);
            Assert.Equal(201, created.Status);
            var alpha = created.Body!;
            await A.Publish(Id(alpha), [Id(alpha, "homePageId")], user: root);
            Assert.Equal(200, (await A.Fetch("/qd/modules/gateorder/extension.js")).Status);
            Assert.Equal(200, (await A.Put($"/sites/{Id(alpha)}", """{ "isolateHost": true }""", root)).Status);
            foreach (var path in new[] { "/qd/modules/gateorder/extension.js", "/api/v1/qd/auth/me", "/api/v1/qd/sessions", "/qd/admin" })
            {
                var res = await A.Fetch(path, AlphaHost);
                Assert.True(res.Status == 404 && res.Text.Contains("Alpha", StringComparison.Ordinal), $"{path}: {res.Status} {res.Text}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public sealed class SiteGateOrderMemoryTests() : SiteGateOrderTests(SiteStoreKind.Memory);

public sealed class SiteGateOrderSqliteTests() : SiteGateOrderTests(SiteStoreKind.Sqlite);

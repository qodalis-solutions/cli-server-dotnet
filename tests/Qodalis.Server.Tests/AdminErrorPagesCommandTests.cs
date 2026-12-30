using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Services;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary><c>admin maintenance</c> and <c>admin error-pages</c>: the settings console / errorPages from the terminal, through the config service (port of the Node <c>admin-error-pages-command.test.ts</c>).</summary>
public sealed class AdminErrorPagesCommandTests : IAsyncLifetime
{
    private readonly List<UsersTestHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
    }

    private sealed record Setup(UsersTestHost Host, string Root, Func<string, string?, Task<(int Status, string Text, JsonElement Body)>> Run)
    {
        public async Task<(int Status, string Text, JsonElement Body)> Exec(string line, string? token = null) => await Run(line, token ?? Root);
        public async Task<string> Plain(string line, string? token = null) => (await ConfigCommands.PlainAsync(Host.Client, Host.Service<ICliCommandRegistry>(), line, token ?? Root)).Text;
        public async Task<int> Exit(string line, string? token = null) => (await ConfigCommands.PlainAsync(Host.Client, Host.Service<ICliCommandRegistry>(), line, token ?? Root)).ExitCode;
        public async Task<(int Status, string Text)> Page(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept", "text/html");
            var res = await Host.Client.SendAsync(request);
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
        }
    }

    private async Task<Setup> StartAsync()
    {
        var h = await UsersTestHost.StartAsync(o => o.MinPasswordLength = 4, configureQd: qd =>
        {
            qd.SetAppInfo("Demo Server", "1.0.0");
            qd.AddFileSystem(_ => { });
            qd.AddAdmin();
        });
        _hosts.Add(h);
        var root = await h.RootTokenAsync();
        var registry = h.Service<ICliCommandRegistry>();
        return new Setup(h, root, (line, token) => ConfigCommands.RunAsync(h.Client, registry, line, token));
    }

    [Fact]
    public async Task Maintenance_Status_On_Off_AndJson()
    {
        var s = await StartAsync();
        Assert.Contains("Maintenance is off", await s.Plain("admin maintenance"));
        Assert.Contains("Maintenance is on", await s.Plain("admin maintenance on"));
        Assert.Contains("Maintenance is ON", await s.Plain("admin maintenance status"));
        Assert.True(JsonDocument.Parse((await s.Plain("admin maintenance status --json")).Trim()).RootElement.GetProperty("maintenance").GetBoolean());
        Assert.Equal(503, (await s.Page("/nowhere")).Status);
        Assert.Contains("Maintenance is off", await s.Plain("admin maintenance off"));
        Assert.Equal(404, (await s.Page("/nowhere")).Status);
    }

    [Fact]
    public async Task Maintenance_NeedsConfigWriteToSwitch()
    {
        var s = await StartAsync();
        var viewer = await s.Host.UserWithPermissionsAsync(s.Root, "viewer", "commands:execute", "admin:access", "config:read");
        var refused = await s.Exec("admin maintenance on", viewer);
        Assert.Equal(403, refused.Status);
        Assert.Contains("config:write", refused.Body.GetProperty("error").GetString());
        Assert.Equal(0, (await s.Exit("admin maintenance status", viewer)));
    }

    [Fact]
    public async Task ErrorPages_Show_Set_Reset_Validation_AndUnknownPage()
    {
        var s = await StartAsync();
        var list = await s.Plain("admin error-pages");
        Assert.Contains("notFound", list);
        Assert.Contains("built-in", list);
        Assert.Contains("Page not found", await s.Plain("admin error-pages show 404"));
        const string custom = "<html><body>Gone: {{path}} {{status}}</body></html>";
        Assert.Contains("The 404 page is set", await s.Plain($"admin error-pages set 404 --html '{custom}'"));
        Assert.Contains("Gone: {{path}}", await s.Plain("admin error-pages show notFound"));
        Assert.Contains("Page not found", await s.Plain("admin error-pages show 404 --default"));
        Assert.Contains("custom", await s.Plain("admin error-pages"));
        Assert.Contains("Gone: /nope 404", (await s.Page("/nope")).Text);
        Assert.Contains("built-in one again", await s.Plain("admin error-pages reset 404"));
        Assert.Contains("Page not found", await s.Plain("admin error-pages show 404"));
        var bad = await s.Plain("admin error-pages set 404 --html \"<script>x</script>\"");
        Assert.Equal(1, await s.Exit("admin error-pages set 404 --html \"<script>x</script>\""));
        Assert.Contains("Error:", bad);
        Assert.Contains("name the page", await s.Plain("admin error-pages set 418 --html x"));
        Assert.Contains("usage: admin error-pages set", await s.Plain("admin error-pages set 404"));
        Assert.Contains("not both", await s.Plain("admin error-pages set 404 --html x --file /a.html"));
    }

    [Fact]
    public async Task Set_File_ReadsAFileOfFiles_NeedsFilesRead_AMissingFile_AndThePermissions()
    {
        var s = await StartAsync();
        var writer = await s.Host.UserWithPermissionsAsync(s.Root, "writer", "commands:execute", "admin:access", "config:read", "config:write");
        var viewer = await s.Host.UserWithPermissionsAsync(s.Root, "viewer", "commands:execute", "admin:access", "config:read");
        var files = s.Host.Service<Qodalis.Server.FileSystem.FileService>();
        await files.Provider.MkdirAsync("/pages", true);
        await files.Provider.UploadFileAsync("/pages/503.html", System.Text.Encoding.UTF8.GetBytes("<html><body>Back soon {{serverName}}</body></html>"));
        Assert.Contains("The 503 page is set", await s.Plain("admin error-pages set 503 --file /pages/503.html"));
        Assert.Contains("Back soon", await s.Plain("admin error-pages show 503"));
        Assert.Equal(1, await s.Exit("admin error-pages set 503 --file /pages/none.html"));
        Assert.Contains("missing permission files:read", await s.Plain("admin error-pages set 503 --file /pages/503.html", writer));
        var refused = await s.Exec("admin error-pages reset 503", viewer);
        Assert.Equal(403, refused.Status);
        Assert.Contains("config:write", refused.Body.GetProperty("error").GetString());
        Assert.Equal(0, await s.Exit("admin error-pages reset 503", writer));
    }
}

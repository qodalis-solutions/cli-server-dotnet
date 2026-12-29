using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The Docker plugin on a protected server (the REST parts of Node's <c>docker-permissions.test.ts</c>): the permission
/// catalog and the permission each route needs (the longest declared path decides: the root <c>docker:read</c> /
/// <c>docker:manage</c>, <c>/exec</c> <c>docker:exec</c>, <c>/admin</c> <c>docker:admin</c>).
/// </summary>
public sealed class DockerPermissionsTests
{
    private static async Task<(DockerHarness H, DockerApi Api, Dictionary<string, string> Tokens)> ProtectedServer()
    {
        var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true });
        var root = await h.Users.RootTokenAsync();
        var tokens = new Dictionary<string, string>
        {
            ["none"] = await h.Users.UserWithPermissionsAsync(root, "none", "commands:execute"),
            ["reader"] = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read"),
            ["manager"] = await h.Users.UserWithPermissionsAsync(root, "manager", "commands:execute", "docker:read", "docker:manage"),
            ["manageOnly"] = await h.Users.UserWithPermissionsAsync(root, "manageonly", "commands:execute", "docker:manage"),
            ["exec"] = await h.Users.UserWithPermissionsAsync(root, "execer", "commands:execute", "docker:exec"),
            ["admin"] = await h.Users.UserWithPermissionsAsync(root, "admin2", "commands:execute", "docker:admin"),
        };
        return (h, new DockerApi(h), tokens);
    }

    [Fact]
    public async Task TheFourPermissions_AreInTheCatalog_GroupDocker_WithTheirTexts()
    {
        await using var h = await DockerHarness.StartAsync();
        var entries = h.Services.GetRequiredService<IQdPermissionCatalog>().All.Where(p => p.Group == "Docker").ToList();
        Assert.Equal(
            [
                "docker:read|See Docker containers, images, stacks, volumes, networks, logs and stats|cli",
                "docker:manage|Start, stop and restart containers and stacks, pull images|cli",
                "docker:exec|Run commands inside containers|cli",
                "docker:admin|Remove containers and images, prune, create and remove volumes and networks|cli",
            ],
            entries.Select(p => $"{p.Name}|{p.Description}|{p.Surface}").ToList());
    }

    [Fact]
    public async Task Reads_NeedDockerRead_401WithoutASession_403WithoutThePermission()
    {
        var (h, api, tokens) = await ProtectedServer();
        await using var _ = h;
        foreach (var path in new[] { "/hosts", "/info", "/df", "/events", "/containers", "/containers/web", "/containers/web/logs", "/stats", "/stats/history", "/events/summary", "/images", "/stacks", "/stacks/shop", "/stacks/shop/logs", "/volumes", "/networks", "/operations" })
        {
            Assert.Equal((path, 401), (path, (await api.Get(path)).Status));
            foreach (var role in new[] { "none", "exec", "admin" }) Assert.Equal((path, role, 403), (path, role, (await api.Get(path, tokens[role])).Status));
            Assert.Contains((await api.Get(path, tokens["reader"])).Status, new[] { 200, 409 });
        }
    }

    [Fact]
    public async Task ChangesAtTheRoot_NeedDockerManage_StartStop_Pull_StackActions()
    {
        var (h, api, tokens) = await ProtectedServer();
        await using var _ = h;
        foreach (var (path, body) in new (string, object?)[] { ("/containers/web/restart", null), ("/images/pull", new { image = "busybox:musl" }), ("/stacks/jobs/start", null), ("/stacks/jobs/pull", null) })
        {
            foreach (var role in new[] { "reader", "exec", "admin" }) Assert.Equal((path, role, 403), (path, role, (await api.Post(path, body, tokens[role])).Status));
            Assert.Contains((await api.Post(path, body, tokens["manager"])).Status, new[] { 200, 202 });
        }
        // the permission of a method is the only one it needs
        Assert.Equal(200, (await api.Post("/containers/web/restart", null, tokens["manageOnly"])).Status);
    }

    [Fact]
    public async Task RegistriesAndNetworkConnectAndDisconnect_NeedDockerAdmin_TheLoginIsStoredUnderTheNameOfTheSignedInUser()
    {
        var (h, api, tokens) = await ProtectedServer();
        await using var _ = h;
        var login = new { server = "registry.example.com", username = "ci", password = DockerRegistryFixtures.Logins["registry.example.com"].Password };
        var routes = new (string Method, string Path, object? Body, int Status)[]
        {
            ("GET", "/admin/registries", null, 200), ("POST", "/admin/registries", login, 201),
            ("PUT", "/admin/registries/registry.example.com", new { password = login.password }, 200),
            ("POST", "/admin/registries/registry.example.com/test", null, 200),
            ("POST", "/admin/networks/backnet/connect", new { container = "toolbox" }, 200),
            ("POST", "/admin/networks/backnet/disconnect", new { container = "toolbox" }, 200),
            ("DELETE", "/admin/registries/registry.example.com", null, 200),
        };
        Task<DockerRes> Send(string method, string path, object? body, string? token) => method switch
        {
            "GET" => api.Get(path, token), "DELETE" => api.Del(path, token), "PUT" => api.Put(path, body, token), _ => api.Post(path, body, token),
        };
        foreach (var (method, path, body, _) in routes)
        {
            Assert.Equal((method, path, 401), (method, path, (await Send(method, path, body, null)).Status));
            foreach (var role in new[] { "none", "reader", "manager", "manageOnly", "exec" }) Assert.Equal((method, path, role, 403), (method, path, role, (await Send(method, path, body, tokens[role])).Status));
        }
        foreach (var (method, path, body, status) in routes) Assert.Equal((method, path, status), (method, path, (await Send(method, path, body, tokens["admin"])).Status));
        var adds = (await h.AuditAsync()).Where(e => e.Event == "docker.registry.add").ToList();
        Assert.Equal([("admin2", "admin2")], adds.Select(e => (e.Username, e.Actor)).ToList());
        // the entry itself was removed by the last route: add again to see who is recorded
        Assert.Equal(201, (await api.Post("/admin/registries", login, tokens["admin"])).Status);
        var listed = (await api.Get("/admin/registries", tokens["admin"]))["registries"]![0]!;
        Assert.Equal(("registry.example.com", "admin2"), (listed["server"]!.ToString(), listed["addedBy"]!.ToString()));
    }

    [Fact]
    public async Task Exec_NeedsDockerExec()
    {
        var (h, api, tokens) = await ProtectedServer();
        await using var _ = h;
        var body = new { command = new[] { "id", "-un" } };
        foreach (var role in new[] { "none", "reader", "manager", "admin" }) Assert.Equal((role, 403), (role, (await api.Post("/exec/web", body, tokens[role])).Status));
        Assert.Equal(401, (await api.Post("/exec/web", body)).Status);
        var ok = await api.Post("/exec/web", body, tokens["exec"]);
        Assert.Equal((200, "root\n"), (ok.Status, ok["stdout"]!.ToString()));
    }

    [Fact]
    public async Task RemovalsPrunesVolumesNetworksAndStackDown_NeedDockerAdmin()
    {
        var (h, api, tokens) = await ProtectedServer();
        await using var _ = h;
        var routes = new (string Method, string Path, object? Body)[]
        {
            ("DELETE", "/admin/containers/worker", null), ("POST", "/admin/containers/prune", null), ("DELETE", "/admin/images/busybox:musl", null), ("POST", "/admin/images/prune", new { }),
            ("POST", "/admin/volumes", new { name = "qd-perm" }), ("DELETE", "/admin/volumes/old_data", null), ("POST", "/admin/volumes/prune", null),
            ("POST", "/admin/networks", new { name = "qd-perm" }), ("DELETE", "/admin/networks/backnet", null), ("POST", "/admin/networks/prune", null), ("POST", "/admin/stacks/jobs/down", null),
        };
        Task<DockerRes> Call(string method, string path, object? body, string token) => method == "DELETE" ? api.Del(path, token) : api.Post(path, body, token);
        foreach (var (method, path, body) in routes)
        {
            foreach (var role in new[] { "none", "reader", "manager", "exec" }) Assert.Equal((method, path, role, 403), (method, path, role, (await Call(method, path, body, tokens[role])).Status));
            Assert.Contains((await Call(method, path, body, tokens["admin"])).Status, new[] { 200, 201 });
        }
    }
}

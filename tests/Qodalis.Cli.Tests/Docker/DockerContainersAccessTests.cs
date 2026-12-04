using Qodalis.Cli.Plugin.Docker;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// Read-only mode, sign-in, permissions and the audit entries of creating and editing containers (the matching
/// <c>describe</c> blocks of Node's <c>docker-containers.test.ts</c>).
/// </summary>
public sealed class DockerContainersAccessTests
{
    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings) => new() { Settings = settings };

    // ---------------------------------------------------------------------------------------------------------------
    // read-only mode, sign-in and permissions

    [Fact]
    public async Task ReadOnly_CreateAndEditAre403_TheSpecReadStillWorks()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { ReadOnly = true }));
        J.Eq("""{"error":"the Docker plugin is read-only"}""", (await c.Post("/admin/containers", new { spec = new { image = "nginx:1.27" } })).Body);
        Assert.Equal(403, (await c.Put("/admin/containers/toolbox", new { spec = new { image = "alpine:3.20" } })).Status);
        Assert.Equal(200, (await c.Get("/admin/containers/toolbox/spec")).Status);
        Assert.Empty(c.Engine.Requests.Where(r => r.Method != "GET"));
    }

    [Fact]
    public async Task WithoutSignIn_AllowUnprotectedOff_EveryRouteOfThisSectionIs403()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowUnprotected = false }));
        const string text = "the Docker plugin needs a protected server (sign-in); see its allowUnprotected setting";
        var expected = new JsonObject { ["error"] = text };
        J.Eq(expected.ToJsonString(), (await c.Get("/admin/containers/toolbox/spec")).Body);
        J.Eq(expected.ToJsonString(), (await c.Post("/admin/containers", new { spec = new { image = "a" } })).Body);
        J.Eq(expected.ToJsonString(), (await c.Put("/admin/containers/toolbox", new { spec = new { image = "a" } })).Body);
    }

    [Fact]
    public async Task AllThreeRoutesNeedDockerAdmin_TheCommandsToo()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true, Settings = s => s with { AllowPrivileged = true } });
        var root = await h.Users.RootTokenAsync();
        var tokens = new Dictionary<string, string>
        {
            ["reader"] = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read"),
            ["manager"] = await h.Users.UserWithPermissionsAsync(root, "manager", "commands:execute", "docker:read", "docker:manage"),
            ["exec"] = await h.Users.UserWithPermissionsAsync(root, "execer", "commands:execute", "docker:exec"),
            ["admin"] = await h.Users.UserWithPermissionsAsync(root, "admin2", "commands:execute", "docker:admin"),
        };
        var api = new DockerApi(h);
        var routes = new (string Method, string Path, object? Body)[]
        {
            ("GET", "/admin/containers/toolbox/spec", null),
            ("POST", "/admin/containers", new { spec = new { image = "nginx:1.27", name = "perm" } }),
            ("PUT", "/admin/containers/toolbox", new { spec = new { image = "alpine:3.20" } }),
        };
        Task<DockerRes> Call(string method, string path, object? body, string? token) => method switch
        {
            "GET" => api.Get(path, token),
            "POST" => api.Post(path, body, token),
            _ => api.Put(path, body, token),
        };
        foreach (var (method, path, body) in routes)
        {
            Assert.Equal((method, path, 401), (method, path, (await Call(method, path, body, null)).Status));
            foreach (var role in new[] { "reader", "manager", "exec" }) Assert.Equal((method, path, role, 403), (method, path, role, (await Call(method, path, body, tokens[role])).Status));
            Assert.Contains((await Call(method, path, body, tokens["admin"])).Status, new[] { 200, 202 });
        }
        var docker = h.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor("docker")!;
        string? Perms(string name) => string.Join(",", docker.Processors!.First(p => p.Command == name).RequiredPermissions ?? []);
        Assert.Equal(["docker:admin", "docker:admin", "docker:admin"], [Perms("run"), Perms("create"), Perms("update")]);
        var denied = await DockerContainersCommandTests.Execute(h, "docker run nginx:1.27", tokens["manager"]);
        Assert.Equal(403, denied.Status);
    }

    [Fact]
    public async Task GetCompose_TellsTheFormWhatIsAllowed_BindMountsNormalizedAndAllowPrivileged()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/srv//a/", "/data", "relative", ""], AllowPrivileged = true }));
        CJ.AssertHas((await c.Get("/compose")).Body, """{"bindMounts":["/srv/a","/data"],"allowPrivileged":true,"available":true}""");
        c.Settings(s => s with { ComposeRoots = [] });
        J.Eq("""{"available":false,"roots":[],"error":"no composeRoots are set","bindMounts":["/srv/a","/data"],"allowPrivileged":true}""", (await c.Get("/compose")).Body);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // audit

    [Fact]
    public async Task Audit_ACreateIsRecordedAsDockerContainerCreate_TheSpecAndItsEnvAreNot()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(new { name = "demo", image = "nginx:1.27", env = new[] { "DB_PASSWORD=hunter2" } });
        var entries = await c.Audit();
        var entry = Assert.Single(entries);
        Assert.Equal(("docker.container.create", "docker:local/container/demo", "anonymous", "create container demo"), (entry.Event, entry.Target, entry.Username, entry.Details));
        Assert.Equal(("local", "nginx:1.27", "false"), (CJ.Prop(entry, "host"), CJ.Prop(entry, "image"), CJ.Prop(entry, "recreated")));
        Assert.DoesNotContain("hunter2", System.Text.Json.JsonSerializer.Serialize(entries));
        Assert.Equal(["host", "image", "recreated"], entry.Properties!.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task Audit_AnUnnamedContainerIsRecordedUnderTheNameTheEngineGave_AFailedCreateCarriesTheError()
    {
        await using var c = await ContainersCtx.Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { FailCreatedStart = true } });
        await c.Create(new { image = "nginx:1.27" });
        var entries = await c.Audit();
        var e = Assert.Single(CJ.Events(entries));
        Assert.Equal(("docker.container.create", "docker:local/container/fake_1", "false"), (e.Event, e.Target, e.Recreated));
        Assert.Contains("port is already allocated", e.Error);
        Assert.Matches(new Regex(@"^create container nginx:1\.27 \(failed: "), entries[0].Details);
    }

    [Fact]
    public async Task Audit_Edits_DockerContainerUpdateWithRecreatedTrueOrFalse_AFailedOneWithTheError()
    {
        await using var c = await ContainersCtx.Start();
        await c.Edit("toolbox", s =>
        {
            s["restartPolicy"] = "always";
            s.Remove("maxRetries");
        });
        await c.Edit("toolbox", s => s["workdir"] = "/srv");
        var entries = await c.Audit();
        Assert.Equal(
            [
                ("docker.container.update", "docker:local/container/toolbox", (string?)null, (string?)"false"),
                ("docker.container.update", "docker:local/container/toolbox", null, "true"),
            ],
            CJ.Events(entries));
        J.Eq("""{"host":"local","image":"alpine:3.20","recreated":true}""", JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(entries[1].Properties)));
        Assert.DoesNotContain("very-secret", System.Text.Json.JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task Audit_RefusalsAreRecordedWithTheError_ReadOnly_Protected_Stack_TheSettingsRules_HiddenOrProtectedNames()
    {
        await using var a = await ContainersCtx.Start(With(s => s with { ReadOnly = true, AllowPrivileged = false }));
        await a.Post("/admin/containers", new { spec = new { name = "x", image = "a" } });
        await a.Put("/admin/containers/toolbox", new { spec = new { image = "a" } });
        Assert.Equal(
            [
                ("docker.container.create", "docker:local/container/x", (string?)"the Docker plugin is read-only", (string?)null),
                ("docker.container.update", "docker:local/container/toolbox", "the Docker plugin is read-only", null),
            ],
            CJ.Events(await a.Audit()));
        await using var b = await ContainersCtx.Start(With(s => s with { Protect = ["postgres*"], AllowPrivileged = false }));
        await b.Put("/admin/containers/postgres-prod", new { spec = new { image = "postgres:17" } });
        await b.Put("/admin/containers/web", new { spec = new { image = "nginx:1.27" } });
        await b.Post("/admin/containers", new { spec = new { name = "a", image = "nginx:1.27", privileged = true } });
        await b.Post("/admin/containers", new { spec = new { name = "postgres-x", image = "postgres:17" } });
        Assert.Equal(
            [
                ("docker.container.update", "docker:local/container/postgres-prod", (string?)"container postgres-prod is protected"),
                ("docker.container.update", "docker:local/container/web", "container web belongs to stack shop; change the stack's compose file"),
                ("docker.container.create", "docker:local/container/a", "privileged needs the allowPrivileged setting"),
                ("docker.container.create", "docker:local/container/postgres-x", "container postgres-x would be hidden or protected"),
            ],
            CJ.Events(await b.Audit()).Select(e => (e.Event, e.Target, e.Error)).ToList());
    }

    [Fact]
    public async Task Audit_InvalidInputAndUnknownContainersAreNotRecorded()
    {
        await using var c = await ContainersCtx.Start();
        await c.Post("/admin/containers", new { spec = new { image = "a", colour = 1 } });
        await c.Put("/admin/containers/nope", new { spec = new { image = "a" } });
        Assert.Empty(await c.Audit());
    }
}

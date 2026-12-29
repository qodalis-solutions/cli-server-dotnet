using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;
using static Qodalis.Server.Tests.Docker.DockerRegistryFixtures;

namespace Qodalis.Server.Tests.Docker;

// The scenarios of section 14 (registries, stack containers, the Console's lists): server-node's registry-scenarios.ts, REST part.
public sealed partial class DockerExpectedRestTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value, Relaxed);

    private static string Add(string server, string username, string password) => Body(server, username, password).ToJsonString(Relaxed);

    private static string AddLogin(string server) => Body(server).ToJsonString(Relaxed);

    private static Scenario Connect(string name, string network, object body, Func<DockerSettings, DockerSettings>? settings = null, string? path = null) =>
        new(name, "POST", path ?? $"/admin/networks/{network}/connect", Json(body), settings);

    private static Scenario Disconnect(string name, string network, object body, Func<DockerSettings, DockerSettings>? settings = null) =>
        new(name, "POST", $"/admin/networks/{network}/disconnect", Json(body), settings);

    private static Func<DockerSettings, DockerSettings> NoPrivileged => s => s with { AllowPrivileged = false };
    private static Func<DockerSettings, DockerSettings> Privileged => s => s with { AllowPrivileged = true };
    private static Func<DockerSettings, DockerSettings> ReadOnlyMode => s => s with { ReadOnly = true };
    private static Func<DockerSettings, DockerSettings> Refused => s => s with { AllowUnprotected = false };

    private static Scenario[] RegistryScenarios() =>
    [
        // ---- 14.1 registries
        new("registries-empty", "GET", "/admin/registries"),
        new("registries-list", "GET", "/admin/registries", Setup: WithLogins("registry.example.com", "ghcr.io", "docker.io")),
        new("registry-add", "POST", "/admin/registries", AddLogin("registry.example.com")),
        new("registry-add-normalized", "POST", "/admin/registries", Add("HTTPS://Registry.Example.com/v2/path/", Logins["registry.example.com"].Username, Logins["registry.example.com"].Password)),
        new("registry-add-hub", "POST", "/admin/registries", Add("https://index.docker.io/v1/", Logins["docker.io"].Username, Logins["docker.io"].Password)),
        new("registry-add-wrong-password", "POST", "/admin/registries", Add("registry.example.com", Logins["registry.example.com"].Username, "not-the-password-1")),
        new("registry-add-unknown-registry", "POST", "/admin/registries", Add("other.example.org", "u", "p-unknown-2")),
        new("registry-add-duplicate", "POST", "/admin/registries", AddLogin("registry.example.com"), Setup: WithLogins("registry.example.com")),
        new("registry-add-duplicate-hub-alias", "POST", "/admin/registries", Add("registry-1.docker.io", Logins["docker.io"].Username, Logins["docker.io"].Password), Setup: WithLogins("docker.io")),
        new("registry-add-too-many", "POST", "/admin/registries", AddLogin("ghcr.io"), Setup: Fifty),
        new("registry-add-no-body", "POST", "/admin/registries", "{}"),
        new("registry-add-server-bad", "POST", "/admin/registries", Add("bad host!", "u", "p")),
        new("registry-add-server-long", "POST", "/admin/registries", Add(new string('a', 254), "u", "p")),
        new("registry-add-server-control", "POST", "/admin/registries", Add("reg\u0007istry.example.com", "u", "p")),
        new("registry-add-username-empty", "POST", "/admin/registries", Add("registry.example.com", "", "p")),
        new("registry-add-username-colon", "POST", "/admin/registries", Add("registry.example.com", "a:b", "p")),
        new("registry-add-username-long", "POST", "/admin/registries", Add("registry.example.com", new string('u', 256), "p")),
        new("registry-add-username-control", "POST", "/admin/registries", Add("registry.example.com", "u\nx", "p")),
        new("registry-add-password-empty", "POST", "/admin/registries", Add("registry.example.com", "ci", "")),
        new("registry-add-password-long", "POST", "/admin/registries", Add("registry.example.com", "ci", "long-password-4" + new string('x', 4082))),
        new("registry-add-password-control", "POST", "/admin/registries", Add("registry.example.com", "ci", "pw\u0000x")),
        new("registry-add-unknown-host", "POST", "/admin/registries?host=nope", AddLogin("registry.example.com")),
        new("registry-add-read-only", "POST", "/admin/registries", AddLogin("registry.example.com"), ReadOnlyMode),
        new("registry-add-unprotected-refused", "POST", "/admin/registries", AddLogin("registry.example.com"), Refused),
        new("registry-update-password", "PUT", "/admin/registries/registry.example.com", Json(new { password = Logins["registry.example.com"].Password }), Setup: WithLogins("registry.example.com")),
        new("registry-update-wrong-password", "PUT", "/admin/registries/registry.example.com", Json(new { password = "not-the-password-1" }), Setup: WithLogins("registry.example.com")),
        new("registry-update-username-refused", "PUT", "/admin/registries/registry.example.com", Json(new { username = "someone-else" }), Setup: WithLogins("registry.example.com")),
        new("registry-update-encoded-server", "PUT", "/admin/registries/https%3A%2F%2FRegistry.Example.com%2Fv2%2F", Json(new { username = "ci" }), Setup: WithLogins("registry.example.com")),
        new("registry-update-unknown", "PUT", "/admin/registries/nope.example.com", Json(new { password = "p-unknown-2" })),
        new("registry-update-empty", "PUT", "/admin/registries/registry.example.com", "{}", Setup: WithLogins("registry.example.com")),
        new("registry-update-invalid", "PUT", "/admin/registries/registry.example.com", Json(new { username = "" }), Setup: WithLogins("registry.example.com")),
        new("registry-update-read-only", "PUT", "/admin/registries/registry.example.com", Json(new { password = Logins["registry.example.com"].Password }), ReadOnlyMode, Setup: WithLogins("registry.example.com")),
        new("registry-delete", "DELETE", "/admin/registries/registry.example.com", Setup: WithLogins("registry.example.com", "ghcr.io")),
        new("registry-delete-hub-alias", "DELETE", "/admin/registries/https%3A%2F%2Findex.docker.io%2Fv1%2F", Setup: WithLogins("docker.io")),
        new("registry-delete-unknown", "DELETE", "/admin/registries/nope.example.com"),
        new("registry-delete-read-only", "DELETE", "/admin/registries/registry.example.com", Settings: ReadOnlyMode, Setup: WithLogins("registry.example.com")),
        new("registry-test-ok", "POST", "/admin/registries/registry.example.com/test", Setup: WithLogins("registry.example.com")),
        new("registry-test-refused", "POST", "/admin/registries/registry.example.com/test", Setup: StoredWrong("registry.example.com")),
        new("registry-test-unknown", "POST", "/admin/registries/nope.example.com/test"),
        new("registry-test-unknown-host", "POST", "/admin/registries/registry.example.com/test?host=nope", Setup: WithLogins("registry.example.com")),
        new("registry-test-unreachable", "POST", "/admin/registries/registry.example.com/test?host=remote", Settings: s => s with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:1" } } }, Setup: WithLogins("registry.example.com")),
        // every pull sends the login of the image's registry
        new("pull-private", "POST", "/images/pull", Json(new { image = "registry.example.com/team/app:1.0" }), Setup: WithLogins("registry.example.com"), WaitOperation: true),
        new("pull-private-no-login", "POST", "/images/pull", Json(new { image = "registry.example.com/team/app:1.0" }), WaitOperation: true),
        new("pull-private-wrong-login", "POST", "/images/pull", Json(new { image = "registry.example.com/team/app:1.0" }), Setup: StoredWrong("registry.example.com"), WaitOperation: true),
        new("pull-private-hub", "POST", "/images/pull", Json(new { image = "acme/private:2" }), Setup: WithLogins("docker.io"), WaitOperation: true),
        new("pull-private-hub-no-login", "POST", "/images/pull", Json(new { image = "acme/private:2" }), WaitOperation: true),
        // ---- 14.2 containers of stacks
        new("container-spec-stack-unmanaged", "GET", "/admin/containers/scheduler/spec"),
        new("container-spec-stack-no-roots", "GET", "/admin/containers/web/spec", Settings: s => s with { ComposeRoots = [] }),
        new("container-spec-stack-protected-member", "GET", "/admin/containers/web/spec", Settings: s => s with { Protect = ["db"] }),
        new("container-spec-stack-protected", "GET", "/admin/containers/db/spec", Settings: s => s with { Protect = ["db"] }),
        new("container-spec-stack-no-compose", "GET", "/admin/containers/web/spec", Settings: s => s with { ComposeCommand = "/nonexistent/docker compose" }),
        new("container-update-stack-unmanaged-in-place", "PUT", "/admin/containers/scheduler", null, Edit: new Edit("scheduler", S(s => s["memoryBytes"] = 67108864)), WaitOperation: true),
        new("container-update-stack-unmanaged-recreate", "PUT", "/admin/containers/scheduler", null, Edit: new Edit("scheduler", S(s => AddEnv(s, "EXTRA=1"))), Settings: Privileged, WaitOperation: true),
        new("container-update-stack-no-roots", "PUT", "/admin/containers/web", null, Edit: new Edit("web", S(s => s["workdir"] = "/srv")), Settings: s => s with { ComposeRoots = [], AllowPrivileged = true }, WaitOperation: true),
        new("container-update-stack-managed-protected-member", "PUT", "/admin/containers/web", """{"spec":{"image":"nginx:1.27"}}""", Settings: s => s with { Protect = ["db"] }),
        // ---- 14.3 stacks
        new("stacks-protected-member", "GET", "/stacks", Settings: s => s with { Protect = ["db"] }),
        new("stacks-hidden-member", "GET", "/stacks", Settings: s => s with { Hide = ["cache"] }),
        new("stacks-no-compose-cli", "GET", "/stacks", Settings: s => s with { ComposeCommand = "/nonexistent/docker compose" }),
        new("stacks-no-roots", "GET", "/stacks", Settings: s => s with { ComposeRoots = [] }),
        new("stacks-compose-host-off", "GET", "/stacks", Settings: s => s with { ComposeHosts = [] }),
        new("stack-shop-no-roots", "GET", "/stacks/shop", Settings: s => s with { ComposeRoots = [] }),
        new("stack-logs-shop", "GET", "/stacks/shop/logs"),
        new("stack-logs-shop-tail", "GET", "/stacks/shop/logs?tail=1"),
        new("stack-logs-shop-since", "GET", "/stacks/shop/logs?since=2026-12-04T08:00:06Z"),
        new("stack-logs-jobs", "GET", "/stacks/jobs/logs"),
        new("stack-logs-down", "GET", "/stacks/analytics/logs"),
        new("stack-logs-unknown", "GET", "/stacks/nope/logs"),
        new("stack-logs-bad-tail", "GET", "/stacks/shop/logs?tail=0"),
        new("stack-logs-bad-since", "GET", "/stacks/shop/logs?since=yesterday"),
        new("stack-logs-hidden-member", "GET", "/stacks/shop/logs", Settings: s => s with { Hide = ["cache"] }),
        new("stack-logs-unknown-host", "GET", "/stacks/shop/logs?host=nope"),
        // a label that points into the plugin's private folder
        new("stack-shop-private-label", "GET", "/stacks/shop", Engine: new FakeEngine.Options { ConfigFilesLabel = PrivateLabel }),
        new("stack-jobs-private-label", "GET", "/stacks/jobs", Engine: new FakeEngine.Options { ConfigFilesLabel = PrivateLabel }),
        new("container-web-private-label", "GET", "/containers/web", Engine: new FakeEngine.Options { ConfigFilesLabel = PrivateLabel }),
        new("containers-jobs-private-label", "GET", "/containers?stack=jobs", Engine: new FakeEngine.Options { ConfigFilesLabel = PrivateLabel }),
        // ---- 14.7 rules found in review
        new("stack-compose-write-protected-member", "PUT", "/admin/stacks/shop/compose", Json(new { content = NewFile }), Settings: s => s with { Protect = ["db"] }),
        new("stack-compose-write-hidden-member", "PUT", "/admin/stacks/shop/compose", Json(new { content = NewFile }), Settings: s => s with { Hide = ["cache"] }),
        new("stack-compose-delete-protected-member", "DELETE", "/admin/stacks/shop/compose", Settings: s => s with { Protect = ["db"] }),
        new("stack-compose-delete-hidden-member", "DELETE", "/admin/stacks/shop/compose", Settings: s => s with { Hide = ["cache"] }),
        new("stack-compose-delete-with-containers", "DELETE", "/admin/stacks/shop/compose"),
        new("stacks-data-folder-ignored", "GET", "/stacks", Setup: Holder),
        new("stack-data-folder-ignored", "GET", "/stacks/holder", Setup: Holder),
        new("stack-data-folder-up", "POST", "/admin/stacks/holder/up", "{}", Setup: Holder),
        new("stack-data-folder-write", "PUT", "/admin/stacks/holder/compose", Json(new { content = NewFile }), Setup: Holder),
        new("stack-data-folder-delete", "DELETE", "/admin/stacks/holder/compose", Setup: Holder),
        new("stack-up-login-redacted", "POST", "/admin/stacks/leak-demo/up", "{}", Setup: async h =>
        {
            await StackFolder("leak-demo")(h);
            await WithLogins("registry.example.com", "docker.io")(h);
        }, WaitOperation: true),
        // ---- 14.4 volumes and networks
        new("volume-pgdata", "GET", "/volumes/shop_pgdata"),
        new("volume-pgdata-hidden-user", "GET", "/volumes/shop_pgdata", Settings: s => s with { Hide = ["db"] }),
        new("volume-prod-protected", "GET", "/volumes/prod_pgdata", Settings: Protect),
        Connect("network-connect", "backnet", new { container = "toolbox" }),
        Connect("network-connect-aliases", "backnet", new { container = "toolbox", aliases = new[] { "tb", "box.internal" } }),
        Connect("network-connect-bridge", "bridge", new { container = "toolbox" }),
        Connect("network-connect-host", "host", new { container = "toolbox" }),
        Connect("network-connect-none", "none", new { container = "toolbox" }),
        Connect("network-connect-protected", "backnet", new { container = "postgres-prod" }, Protect),
        Connect("network-connect-hidden", "backnet", new { container = "internal-agent" }, Hide),
        Connect("network-connect-unknown-network", "nope", new { container = "toolbox" }),
        Connect("network-connect-unknown-container", "backnet", new { container = "nope" }),
        Connect("network-connect-ambiguous", "backnet", new { container = "aa11bb" }),
        Connect("network-connect-no-container", "backnet", new { }),
        Connect("network-connect-bad-aliases", "backnet", new { container = "toolbox", aliases = new[] { "bad alias" } }),
        Connect("network-connect-too-many-aliases", "backnet", new { container = "toolbox", aliases = Enumerable.Range(0, 21).Select(i => $"a{i}").ToArray() }),
        Connect("network-connect-driver", "lan", new { container = "toolbox" }, NoPrivileged),
        Connect("network-connect-driver-allowed", "lan", new { container = "toolbox" }, Privileged),
        Connect("network-connect-read-only", "backnet", new { container = "toolbox" }, ReadOnlyMode),
        Connect("network-connect-unprotected-refused", "backnet", new { container = "toolbox" }, Refused),
        Connect("network-connect-unknown-host", "backnet", new { container = "toolbox" }, path: "/admin/networks/backnet/connect?host=nope"),
        Disconnect("network-disconnect", "shop_default", new { container = "web" }),
        Disconnect("network-disconnect-force", "shop_default", new { container = "web", force = true }),
        Disconnect("network-disconnect-host", "host", new { container = "web" }),
        Disconnect("network-disconnect-protected", "shop_default", new { container = "postgres-prod" }, Protect),
        Disconnect("network-disconnect-bad-force", "shop_default", new { container = "web", force = "yes" }),
        Disconnect("network-disconnect-no-container", "shop_default", new { }),
        Disconnect("network-disconnect-read-only", "shop_default", new { container = "web" }, ReadOnlyMode),
    ];
}

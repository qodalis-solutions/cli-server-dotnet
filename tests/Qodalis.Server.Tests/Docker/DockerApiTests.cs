using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The Docker plugin's REST API against the fake engine of the fixtures (the port of Node's <c>docker-api.test.ts</c>):
/// every route, the shapes, every error status, hide / protect / read-only, container references, unknown and
/// unreachable hosts.
/// </summary>
public sealed class DockerApiTests
{
    private const string Web = "aa11bb2"; // an id prefix of `web`

    private static async Task<(DockerHarness H, DockerApi Api)> Start(DockerHarnessOptions? options = null)
    {
        var h = await DockerHarness.StartAsync(options);
        return (h, new DockerApi(h));
    }

    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings, FakeEngine.Options? engine = null, bool unix = false) =>
        new() { Settings = settings, Engine = engine, Unix = unix };

    // ---- reads ----

    [Fact]
    public async Task Hosts_ProbeEveryHost_VersionAndCountsOfAReachableOne_The502TextOfAnUnreachableOne()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        var res = await api.Get("/hosts");
        Assert.Equal(200, res.Status);
        Assert.False(res["readOnly"]!.GetValue<bool>());
        J.Eq($$"""{"name":"local","endpoint":"{{h.Engine.Endpoint}}","default":true,"reachable":true,"version":"27.4.1","containers":8,"running":6}""", res["hosts"]![0]);
        var remote = res["hosts"]![1]!;
        Assert.Equal(("remote", "tcp://127.0.0.1:1", false, false), (remote["name"]!.ToString(), remote["endpoint"]!.ToString(), remote["default"]!.GetValue<bool>(), remote["reachable"]!.GetValue<bool>()));
        Assert.Equal("cannot reach Docker at remote: connection refused", remote["error"]!.ToString());
    }

    [Fact]
    public async Task Hosts_LeaveOutInvalidEntries_AndShowNoCredentials()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Settings = h.Settings with
        {
            Hosts = new Dictionary<string, DockerHostConfig?>
            {
                ["Bad Name"] = new() { Endpoint = "tcp://a:2375" },
                ["local"] = new() { Endpoint = "tcp://b:2375" },
                ["ok"] = new() { Endpoint = "https://user:pw@127.0.0.1:1/", TlsKey = "/secret/key.pem" },
                ["noend"] = null,
            },
        };
        var res = await api.Get("/hosts");
        Assert.Equal(["local", "ok"], J.Strings(res["hosts"], "name"));
        Assert.Equal("https://127.0.0.1:1", res["hosts"]![1]!["endpoint"]!.ToString());
        var text = res.Body!.ToJsonString();
        Assert.DoesNotContain("key.pem", text);
        Assert.DoesNotContain("pw", text);
    }

    [Fact]
    public async Task InfoAndDf()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var info = await api.Get("/info");
        Assert.Equal(200, info.Status);
        J.Eq("""
            {"host":"local","version":"27.4.1","apiVersion":"1.47","os":"Ubuntu 24.04.1 LTS","kernel":"6.8.0-49-generic","arch":"x86_64","cpus":4,"memoryBytes":8348286976,"name":"docker-host",
             "storageDriver":"overlay2","rootDir":"/var/lib/docker","containers":{"total":8,"running":6,"paused":1,"stopped":1},"images":8}
            """, info.Body);
        var df = (await api.Get("/df")).Body!;
        Assert.Equal("local", df["host"]!.ToString());
        J.Eq("""{"count":8,"sizeBytes":1203500000,"reclaimableBytes":311500000}""", df["images"]);
        Assert.Equal(8, df["containers"]!["count"]!.GetValue<int>());
        J.Eq("""{"count":5,"sizeBytes":289406976,"reclaimableBytes":5242880}""", df["volumes"]);
        J.Eq("""{"count":3,"sizeBytes":36700160,"reclaimableBytes":26214400}""", df["buildCache"]);
    }

    [Fact]
    public async Task Events_NewestFirst_TheLastHourByDefault_SinceAndLimit_TheHiddenContainersEventsLeftOut()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["internal-*"] }));
        await using var _ = h;
        var res = await api.Get("/events");
        Assert.Equal(
            ["container:health_status: unhealthy:scheduler", "container:die:worker", "container:start:worker", "network:create:jobs_default", "image:pull:nginx"],
            (res["events"] as JsonArray)!.Select(e => $"{e!["type"]}:{e["action"]}:{e["name"]}").ToList());
        var first = res["events"]![0]!;
        Assert.Equal(("2026-12-04T10:14:00Z", "container", "health_status: unhealthy", "scheduler"), (first["time"]!.ToString(), first["type"]!.ToString(), first["action"]!.ToString(), first["name"]!.ToString()));
        Assert.Equal("shop/jobs:2.3", first["attributes"]!["image"]!.ToString());
        var now = FakeEngine.FixtureNow.ToUnixTimeSeconds();
        var query = h.Engine.Calls("GET", "/events")[0].Query;
        Assert.Equal((( now - 3600).ToString(), now.ToString()), (query["since"], query["until"]));
        Assert.Equal(6, (await api.Get("/events?since=86400"))["events"]!.AsArray().Count);
        Assert.Equal(2, (await api.Get("/events?limit=2"))["events"]!.AsArray().Count);
        foreach (var bad in new[] { "since=0", "since=86401", "since=x", "limit=0", "limit=1001" })
            Assert.Equal(400, (await api.Get($"/events?{bad}")).Status);
    }

    [Fact]
    public async Task Containers_SortedByName_RunningOnlyWithAllFalse_AStack_TheShape_HiddenAndProtected()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["internal-*"], Protect = ["postgres*"] }));
        await using var _ = h;
        var all = (await api.Get("/containers")).Body!;
        Assert.Equal("local", all["host"]!.ToString());
        Assert.Equal(["cache", "db", "postgres-prod", "scheduler", "toolbox", "web", "worker"], J.Strings(all["containers"], "name"));
        var web = J.Find(all["containers"], "name", "web")!;
        Assert.Equal(("aa11bb223eda", "nginx:1.27", "running", "Up 2 hours (healthy)", "healthy", "2026-12-04T08:00:00Z", "shop", "web", false),
            (web["shortId"]!.ToString(), web["image"]!.ToString(), web["state"]!.ToString(), web["status"]!.ToString(), web["health"]!.ToString(), web["createdAt"]!.ToString(), web["stack"]!.ToString(), web["service"]!.ToString(), web["protected"]!.GetValue<bool>()));
        J.Eq("""[{"ip":"0.0.0.0","private":80,"public":8080,"type":"tcp"},{"ip":"::","private":80,"public":8080,"type":"tcp"}]""", web["ports"]);
        Assert.Equal(64, web["id"]!.ToString().Length);
        Assert.StartsWith("sha256:", web["imageId"]!.ToString());
        Assert.True(J.Find(all["containers"], "name", "postgres-prod")!["protected"]!.GetValue<bool>());
        Assert.Equal("unhealthy", J.Find(all["containers"], "name", "scheduler")!["health"]!.ToString());
        J.Eq("""[{"private":5432,"type":"tcp"}]""", J.Find(all["containers"], "name", "db")!["ports"]);
        Assert.Null(J.Find(all["containers"], "name", "toolbox")!["stack"]);
        Assert.Equal(["cache", "db", "postgres-prod", "scheduler", "toolbox", "web"], J.Strings((await api.Get("/containers?all=false"))["containers"], "name"));
        Assert.Equal(["scheduler", "worker"], J.Strings((await api.Get("/containers?stack=jobs"))["containers"], "name"));
        Assert.Equal(400, (await api.Get("/containers?all=maybe")).Status);
    }

    [Fact]
    public async Task Container_ByNameFullIdIdPrefix_APrefixOfTwoIs400_AShortPrefixAndAnUnknownNameAre404()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var byName = await api.Get("/containers/web");
        var byId = await api.Get($"/containers/{byName["container"]!["id"]}");
        var byPrefix = await api.Get($"/containers/{Web}");
        Assert.Equal("web", byId["container"]!["name"]!.ToString());
        Assert.Equal("web", byPrefix["container"]!["name"]!.ToString());
        var ambiguous = await api.Get("/containers/aa11bb");
        Assert.Equal((400, "more than one container matches aa11bb"), (ambiguous.Status, ambiguous.Error));
        Assert.Equal("no such container: aa", (await api.Get("/containers/aa")).Error);
        Assert.Equal(404, (await api.Get("/containers/nope")).Status);
        Assert.Equal(404, (await api.Get("/containers/a1")).Status);
    }

    [Fact]
    public async Task ContainerDetail_CommandMaskedEnvironmentMountsNetworksRestartPolicyTimes()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var db = (await api.Get("/containers/db"))["container"]!;
        Assert.Equal(("db", "always", "2026-12-04T08:00:03Z", null, 0, 0, "linux"),
            (db["name"]!.ToString(), db["restartPolicy"]!.ToString(), db["startedAt"]!.ToString(), (string?)db["finishedAt"], db["exitCode"]!.GetValue<int>(), db["restartCount"]!.GetValue<int>(), db["platform"]!.ToString()));
        J.Eq("""["docker-entrypoint.sh","postgres"]""", db["command"]);
        J.Eq("""[{"type":"volume","source":"shop_pgdata","destination":"/var/lib/postgresql/data","rw":true}]""", db["mounts"]);
        J.Eq("""[{"name":"shop_default","ip":"172.20.0.3","gateway":"172.20.0.1","mac":"02:42:ac:11:00:02"}]""", db["networks"]);
        J.Eq("""["POSTGRES_USER=shop","POSTGRES_PASSWORD=••••••","PGDATA=/var/lib/postgresql/data"]""", db["env"]);
        var web = (await api.Get("/containers/web"))["container"]!;
        Assert.Contains("API_TOKEN=••••••", J.Strings(web["env"]));
        J.Eq("""{"type":"bind","source":"/srv/shop/nginx.conf","destination":"/etc/nginx/nginx.conf","rw":false}""", web["mounts"]![0]);
        var scheduler = (await api.Get("/containers/scheduler"))["container"]!;
        Assert.Equal("on-failure:3", scheduler["restartPolicy"]!.ToString());
        Assert.Equal(2, scheduler["restartCount"]!.GetValue<int>());
        J.Eq("""["JOBS_QUEUE=default","DB_PASSWORD=••••••","SECRET_KEY_BASE=••••••"]""", scheduler["env"]);
        var worker = (await api.Get("/containers/worker"))["container"]!;
        Assert.Equal(("exited", 1, "2026-12-04T10:12:00Z", "no"), (worker["state"]!.ToString(), worker["exitCode"]!.GetValue<int>(), worker["finishedAt"]!.ToString(), worker["restartPolicy"]!.ToString()));
        Assert.DoesNotContain("prodpass", (await api.Get("/containers/postgres-prod")).Body!.ToJsonString());
    }

    [Fact]
    public async Task Logs_OldestFirstWithTheEnginesTimeFraction_TailSinceTimestamps_ATtyContainerIsAllStdout()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Get("/containers/web/logs");
        Assert.Equal("local", res["host"]!.ToString());
        J.Eq("""
            [{"stream":"stdout","time":"2026-12-04T10:00:01.123456789Z","text":"/docker-entrypoint.sh: Configuration complete; ready for start up"},
             {"stream":"stdout","time":"2026-12-04T10:05:12.000000001Z","text":"172.20.0.1 - - \"GET / HTTP/1.1\" 200 615"},
             {"stream":"stderr","time":"2026-12-04T10:07:30.500000000Z","text":"2026/12/04 10:07:30 [warn] 29#29: upstream server temporarily disabled"},
             {"stream":"stdout","time":"2026-12-04T10:10:45.250000000Z","text":"172.20.0.1 - - \"GET /health HTTP/1.1\" 200 2"}]
            """, res["lines"]);
        Assert.Equal(2, (await api.Get("/containers/web/logs?tail=2"))["lines"]!.AsArray().Count);
        Assert.Equal(2, (await api.Get("/containers/web/logs?since=2026-12-04T10:06:00Z"))["lines"]!.AsArray().Count);
        J.Eq("""[{"stream":"stdout","text":"172.20.0.1 - - \"GET /health HTTP/1.1\" 200 2"}]""", (await api.Get("/containers/web/logs?timestamps=false&tail=1"))["lines"]);
        Assert.Equal(["stdout", "stdout"], J.Strings((await api.Get("/containers/toolbox/logs"))["lines"], "stream"));
        foreach (var bad in new[] { "tail=0", "tail=2001", "tail=x", "since=yesterday", "timestamps=maybe" })
            Assert.Equal(400, (await api.Get($"/containers/web/logs?{bad}")).Status);
        Assert.Equal(404, (await api.Get("/containers/nope/logs")).Status);
    }

    [Fact]
    public async Task Stats_TheRunningContainersByDefault_Ids_CpuOverTheTwoSamples_MemoryWithoutTheCache()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["internal-*"] }));
        await using var _ = h;
        var res = (await api.Get("/stats")).Body!;
        Assert.Equal("2026-12-04T10:15:00Z", res["at"]!.ToString());
        Assert.Equal(["db", "postgres-prod", "scheduler", "toolbox", "web"], J.Strings(res["stats"], "name"));
        var web = J.Find(res["stats"], "name", "web")!;
        Assert.Equal(64, web["id"]!.ToString().Length);
        web.AsObject().Remove("id");
        J.Eq("""{"name":"web","cpuPercent":50,"memoryBytes":50331648,"memoryLimitBytes":536870912,"memoryPercent":9.38,"netRxBytes":1500,"netTxBytes":2600,"blockReadBytes":4096,"blockWriteBytes":8192,"pids":5}""", web);
        Assert.Equal(0, J.Find(res["stats"], "name", "scheduler")!["cpuPercent"]!.GetValue<double>());
        Assert.Equal(["db", "web"], J.Strings((await api.Get("/stats?ids=web,db"))["stats"], "name"));
        Assert.Equal(404, (await api.Get("/stats?ids=internal-agent")).Status);
        Assert.Equal(409, (await api.Get("/stats?ids=cache")).Status);
    }

    [Fact]
    public async Task Images_NewestFirst_Tags_ContainersUsingThem_Dangling()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var images = (await api.Get("/images"))["images"]!;
        Assert.Equal(["shop/jobs:2.3", "postgres:17", "nginx:1.27", "qodalis/agent:1", "redis:7", "<dangling>", "alpine:3.20", "busybox:musl"],
            (images as JsonArray)!.Select(i => i!["tags"]!.AsArray().Count > 0 ? i["tags"]![0]!.ToString() : "<dangling>").ToList());
        var first = images[0]!;
        Assert.Equal((88000000, "2026-12-03T16:45:00Z", 2, false), (first["sizeBytes"]!.GetValue<int>(), first["createdAt"]!.ToString(), first["containers"]!.GetValue<int>(), first["dangling"]!.GetValue<bool>()));
        var dangling = (images as JsonArray)!.First(i => i!["dangling"]!.GetValue<bool>())!;
        Assert.Equal((0, 310000000), (dangling["containers"]!.GetValue<int>(), dangling["sizeBytes"]!.GetValue<int>()));
        Assert.Equal(2, (images as JsonArray)!.First(i => i!["tags"]!.AsArray().Count > 0 && i["tags"]![0]!.ToString() == "postgres:17")!["containers"]!.GetValue<int>());
        Assert.Equal(12, first["shortId"]!.ToString().Length);
    }

    [Fact]
    public async Task Stacks_AndAStack_OnATcpHostTheLabelIsNotRead_ButTheFileOfARootsSubFolderIsFoundByTheRule()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var stacks = (await api.Get("/stacks"))["stacks"]!;
        var root = h.ComposeRoot;
        J.Eq($$"""
            [{"name":"analytics","state":"down","containers":0,"running":0,"services":[],"workingDir":"{{root}}/analytics","configFiles":["{{root}}/analytics/compose.yaml"],"composeFile":"{{root}}/analytics/compose.yaml","editable":true},
             {"name":"jobs","state":"partial","containers":2,"running":1,"services":["scheduler","worker"],"workingDir":"/srv/jobs","configFiles":["{{root}}/jobs/compose.yaml","{{root}}/jobs/compose.override.yaml"],"composeFile":null,"editable":false,"reason":"the compose file of stack jobs is outside the compose folders (composeRoots): {{root}}/jobs/compose.yaml"},
             {"name":"shop","state":"partial","containers":3,"running":2,"services":["cache","db","web"],"workingDir":"/srv/shop","configFiles":["{{root}}/shop/docker-compose.yml"],"composeFile":"{{root}}/shop/docker-compose.yml","editable":true}]
            """, stacks);
        var shop = (await api.Get("/stacks/shop")).Body!;
        Assert.Equal("shop", shop["stack"]!["name"]!.ToString());
        Assert.Equal(["cache", "db", "web"], J.Strings(shop["containers"], "name"));
        // a TCP host: the label is not read, but the file of the root's sub-folder is found by the rule
        Assert.Equal(Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml"), shop["composeFile"]!["path"]!.ToString());
        Assert.Contains("image: nginx:1.27", shop["composeFile"]!["content"]!.ToString());
        var none = await api.Get("/stacks/none");
        Assert.Equal((404, "no such stack: none"), (none.Status, none.Error));
    }

    [Fact]
    public async Task Stack_OnAUnixSocketReadsTheComposeFile_WhenItIsUnderAComposeRoot_AnUnreadableOneIsNull()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Unix = true });
        await using var _ = h;
        var shop = (await api.Get("/stacks/shop")).Body!;
        Assert.Equal(Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml"), shop["composeFile"]!["path"]!.ToString());
        Assert.Contains("image: nginx:1.27", shop["composeFile"]!["content"]!.ToString());
        Assert.Null((await api.Get("/stacks/jobs"))["composeFile"]);
        // no composeRoots, no file; a root that does not exist is no root
        h.Settings = h.Settings with { ComposeRoots = [] };
        Assert.Null((await api.Get("/stacks/shop"))["composeFile"]);
        h.Settings = h.Settings with { ComposeRoots = [Path.Combine(h.ComposeRoot, "nope")] };
        Assert.Null((await api.Get("/stacks/shop"))["composeFile"]);
    }

    private sealed class Folders : IDisposable
    {
        private readonly List<string> _dirs = [];

        public string New()
        {
            var dir = Directory.CreateTempSubdirectory("qd-out-").FullName;
            _dirs.Add(dir);
            return dir;
        }

        public void Track(string dir) => _dirs.Add(dir);

        public void Dispose()
        {
            foreach (var d in _dirs) if (Directory.Exists(d)) Directory.Delete(d, true);
        }
    }

    private static async Task<JsonNode?> ComposeOf(string label, params string[] roots)
    {
        var (h, api) = await Start(With(s => s with { ComposeRoots = roots }, new FakeEngine.Options { ConfigFilesLabel = label }, unix: true));
        await using var _ = h;
        var res = await api.Get("/stacks/shop");
        Assert.Equal(200, res.Status);
        return res["composeFile"]?.DeepClone();
    }

    [Fact]
    public async Task TheComposeLabelIsNeverTrusted_ProcFilesRelativePathsOtherExtensionsAndAMissingFileAreNull()
    {
        using var folders = new Folders();
        var root = folders.New();
        foreach (var label in new[] { "/proc/self/environ", "../.env", "docker-compose.yml", $"{root}/.env", $"{root}/missing.yml", "/etc/passwd" })
            Assert.Null(await ComposeOf(label, root, "/proc", "/etc"));
    }

    [Fact]
    public async Task TheComposeLabelIsNeverTrusted_APathThatLeavesTheRootThroughDotDotOrASymlinkIsNull()
    {
        using var folders = new Folders();
        var root = folders.New();
        var other = folders.New();
        File.WriteAllText(Path.Combine(other, "secret.yml"), "password: hunter2\n");
        File.CreateSymbolicLink(Path.Combine(root, "link.yml"), Path.Combine(other, "secret.yml"));
        File.CreateSymbolicLink(Path.Combine(root, "dir"), other);
        foreach (var label in new[] { Path.Combine(other, "secret.yml"), $"{root}/../{Path.GetFileName(other)}/secret.yml", Path.Combine(root, "link.yml"), Path.Combine(root, "dir", "secret.yml") })
            Assert.Null(await ComposeOf(label, root));
    }

    [Fact]
    public async Task TheComposeLabelIsNeverTrusted_ARegularFileUnderARootIsRead_AFileOver256KbOrAFolderIsNot()
    {
        using var folders = new Folders();
        var root = folders.New();
        var app = Path.Combine(root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "ok.yml"), "services: {}\n");
        File.WriteAllText(Path.Combine(app, "big.yaml"), new string('x', 256 * 1024 + 1));
        Directory.CreateDirectory(Path.Combine(app, "dir.yml"));
        File.WriteAllText(Path.Combine(root, "top.yml"), "services: {}\n"); // the folder of the file is the root itself
        Directory.CreateDirectory(Path.Combine(app, "deeper"));
        File.WriteAllText(Path.Combine(app, "deeper", "deep.yml"), "services: {}\n");
        J.Eq($$"""{"path":"{{Path.Combine(app, "ok.yml")}}","content":"services: {}\n"}""", await ComposeOf(Path.Combine(app, "ok.yml"), root));
        Assert.Null(await ComposeOf(Path.Combine(app, "big.yaml"), root));
        Assert.Null(await ComposeOf(Path.Combine(app, "dir.yml"), root));
        Assert.Null(await ComposeOf(Path.Combine(root, "top.yml"), root));
        Assert.Null(await ComposeOf(Path.Combine(app, "deeper", "deep.yml"), root));
        // the sibling folder with the same prefix is not inside
        var sibling = $"{root}-x";
        Directory.CreateDirectory(sibling);
        folders.Track(sibling);
        File.WriteAllText(Path.Combine(sibling, "a.yml"), "a: 1\n");
        Assert.Null(await ComposeOf(Path.Combine(sibling, "a.yml"), root));
    }

    [Fact]
    public async Task Volumes_InUse_Stack_404()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var volumes = (await api.Get("/volumes"))["volumes"]!;
        Assert.Equal(["jobs_state:false", "old_data:false", "prod_pgdata:true", "shop_cache:true", "shop_pgdata:true"],
            (volumes as JsonArray)!.Select(v => $"{v!["name"]}:{v["inUse"]}").ToList());
        J.Eq("""
            {"name":"shop_pgdata","driver":"local","mountpoint":"/var/lib/docker/volumes/shop_pgdata/_data","createdAt":"2026-12-04T08:00:00Z",
             "labels":{"com.docker.compose.project":"shop","com.docker.compose.volume":"pgdata"},"stack":"shop","inUse":true}
            """, volumes[4]);
        var old = (await api.Get("/volumes/old_data"))["volume"]!;
        Assert.Equal(("old_data", false), (old["name"]!.ToString(), old["inUse"]!.GetValue<bool>()));
        Assert.Null(old["stack"]);
        var none = await api.Get("/volumes/none");
        Assert.Equal((404, "get none: no such volume"), (none.Status, none.Error));
    }

    [Fact]
    public async Task Networks_BuiltinSubnetsContainersStack_TheDetailListsAttachedContainersWithoutHiddenOnes()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["internal-*"] }));
        await using var _ = h;
        var networks = (await api.Get("/networks"))["networks"]!;
        Assert.Equal(["backnet:false:0:true", "bridge:true:2:false", "host:true:0:false", "jobs_default:false:2:false", "lan:false:1:false", "none:true:0:false", "shop_default:false:3:false"],
            (networks as JsonArray)!.Select(n => $"{n!["name"]}:{n["builtin"]}:{n["containers"]}:{n["internal"]}").ToList());
        var shop = J.Find(networks, "name", "shop_default")!;
        Assert.Equal(("bridge", "local", "shop", "2026-12-04T08:00:00Z"), (shop["driver"]!.ToString(), shop["scope"]!.ToString(), shop["stack"]!.ToString(), shop["createdAt"]!.ToString()));
        J.Eq("""["172.20.0.0/16"]""", shop["subnets"]);
        var bridge = (await api.Get("/networks/bridge")).Body!;
        Assert.Equal(["postgres-prod", "toolbox"], J.Strings(bridge["containers"], "name"));
        Assert.Equal(("postgres-prod", "172.17.0.4"), (bridge["containers"]![0]!["name"]!.ToString(), bridge["containers"]![0]!["ip"]!.ToString()));
        Assert.Equal(404, (await api.Get("/networks/none-such")).Status);
    }

    [Fact]
    public async Task Operations_EmptyAndUnknown()
    {
        var (h, api) = await Start();
        await using var _ = h;
        J.Eq("""{"operations":[]}""", (await api.Get("/operations")).Body);
        var res = await api.Get("/operations/op-9");
        Assert.Equal((404, "no such operation: op-9"), (res.Status, res.Error));
    }

    // ---- hosts and errors ----

    [Fact]
    public async Task AnUnknownHost_Is404OnEveryRouteFamily()
    {
        var (h, api) = await Start();
        await using var _ = h;
        foreach (var path in new[] { "/info", "/containers", "/images", "/volumes", "/networks", "/stacks", "/stats", "/df" })
            Assert.Equal("unknown Docker host: nope", (await api.Get($"{path}?host=nope")).Error);
        Assert.Equal(404, (await api.Post("/containers/web/stop?host=nope")).Status);
        Assert.Equal(404, (await api.Del("/admin/volumes/x?host=nope")).Status);
    }

    [Fact]
    public async Task ASecondHost_IsReachedWithHost()
    {
        var (h, api) = await Start();
        await using var _ = h;
        await using var other = await new FakeEngine().ListenAsync();
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["other"] = new() { Endpoint = other.Endpoint } } };
        Assert.Equal("other", (await api.Get("/containers?host=other"))["host"]!.ToString());
        Assert.Single(other.Calls("GET", "/containers/json"));
    }

    [Fact]
    public async Task AnUnreachableHost_Is502WithTheHostsName_AHangingEngineTimesOutAfterTimeoutSeconds()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["dead"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        var res = await api.Get("/containers?host=dead");
        Assert.Equal((502, "cannot reach Docker at dead: connection refused"), (res.Status, res.Error));
        var (slow, slowApi) = await Start(With(s => s with { TimeoutSeconds = 1 }, new FakeEngine.Options { Hang = new System.Text.RegularExpressions.Regex(@"^/images/json$") }));
        await using var __ = slow;
        var timed = await slowApi.Get("/images");
        Assert.Equal((502, "cannot reach Docker at local: timed out"), (timed.Status, timed.Error));
    }

    [Fact]
    public async Task AMissingSocketIs502Too_TheEnginesOwnErrorsPassThroughWithTheirStatus()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["gone"] = new() { Endpoint = "unix:///nonexistent/docker.sock" } } };
        Assert.Equal("cannot reach Docker at gone: the socket does not exist", (await api.Get("/containers?host=gone")).Error);
        var res = await api.Post("/containers/web/unpause");
        Assert.Equal(409, res.Status);
        Assert.Contains("is not paused", res.Error);
    }

    [Fact]
    public async Task InvalidJsonBodies_Are400()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.PostRaw("/images/pull", "{nope");
        Assert.Equal(400, res.Status);
        Assert.False(string.IsNullOrEmpty(res.Error));
    }

    // ---- hide, protect and read only ----

    [Fact]
    public async Task AHiddenContainerDoesNotExist_404OnEveryRoute_AbsentFromListsCountsStacksAndNetworks()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["label:qodalis.hidden=true"] }));
        await using var _ = h;
        foreach (var path in new[] { "/containers/internal-agent", "/containers/internal-agent/logs" }) Assert.Equal(404, (await api.Get(path)).Status);
        Assert.Equal(404, (await api.Post("/containers/internal-agent/stop")).Status);
        Assert.Equal(404, (await api.Post("/exec/internal-agent", new { command = new[] { "ls" } })).Status);
        Assert.Equal(404, (await api.Del("/admin/containers/internal-agent")).Status);
        Assert.DoesNotContain("internal-agent", J.Strings((await api.Get("/containers"))["containers"], "name"));
        Assert.Equal(7, (await api.Get("/info"))["containers"]!["total"]!.GetValue<int>());
        var host = (await api.Get("/hosts"))["hosts"]![0]!;
        Assert.Equal((7, 5), (host["containers"]!.GetValue<int>(), host["running"]!.GetValue<int>()));
        Assert.Equal(2, J.Find((await api.Get("/networks"))["networks"], "name", "bridge")!["containers"]!.GetValue<int>());
        Assert.Equal(0, ((await api.Get("/images"))["images"] as JsonArray)!.First(i => i!["tags"]![0]!.ToString() == "qodalis/agent:1")!["containers"]!.GetValue<int>());
    }

    [Fact]
    public async Task HideAndProtectPatterns_WildcardsAreCaseSensitiveAnchored_LabelKeyAndLabelKeyValue()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["Web", "db*"], Protect = ["label:com.docker.compose.project=jobs", "label:qodalis.hidden", "work"] }));
        await using var _ = h;
        var names = ((await api.Get("/containers"))["containers"] as JsonArray)!.Select(c => $"{c!["name"]}:{c["protected"]}").ToList();
        Assert.Equal(["cache:false", "internal-agent:true", "postgres-prod:false", "scheduler:true", "toolbox:false", "web:false", "worker:true"], names);
    }

    [Fact]
    public async Task AProtectedContainerCanBeRead_ButAnyChangeIs409()
    {
        var (h, api) = await Start(With(s => s with { Protect = ["postgres*"] }));
        await using var _ = h;
        Assert.True((await api.Get("/containers/postgres-prod"))["container"]!["protected"]!.GetValue<bool>());
        Assert.Single((await api.Get("/containers/postgres-prod/logs"))["lines"]!.AsArray());
        foreach (var action in new[] { "start", "stop", "restart", "kill", "pause", "unpause" })
        {
            var res = await api.Post($"/containers/postgres-prod/{action}");
            Assert.Equal((409, "container postgres-prod is protected"), (res.Status, res.Error));
        }
        Assert.Equal(409, (await api.Post("/exec/postgres-prod", new { command = new[] { "ls" } })).Status);
        Assert.Equal(409, (await api.Del("/admin/containers/postgres-prod?force=true")).Status);
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
        Assert.Empty(h.Engine.Calls("DELETE", "/containers/"));
    }

    [Fact]
    public async Task ReadOnly_EveryChangeIs403_ReadsWork()
    {
        var (h, api) = await Start(With(s => s with { ReadOnly = true }));
        await using var _ = h;
        Assert.Equal(8, (await api.Get("/containers"))["containers"]!.AsArray().Count);
        Assert.True((await api.Get("/hosts"))["readOnly"]!.GetValue<bool>());
        var changes = new List<Func<Task<DockerRes>>>
        {
            () => api.Post("/containers/web/stop"), () => api.Post("/images/pull", new { image = "busybox:musl" }), () => api.Post("/stacks/shop/stop"), () => api.Post("/stacks/shop/pull"),
            () => api.Post("/exec/web", new { command = new[] { "ls" } }), () => api.Del("/admin/containers/worker"), () => api.Post("/admin/containers/prune"), () => api.Del("/admin/images/busybox:musl"),
            () => api.Post("/admin/images/prune", new { }), () => api.Post("/admin/volumes", new { name = "v" }), () => api.Del("/admin/volumes/old_data"), () => api.Post("/admin/volumes/prune"),
            () => api.Post("/admin/networks", new { name = "n" }), () => api.Del("/admin/networks/backnet"), () => api.Post("/admin/networks/prune"), () => api.Post("/admin/stacks/jobs/down"),
        };
        foreach (var change in changes)
        {
            var res = await change();
            Assert.Equal((403, "the Docker plugin is read-only"), (res.Status, res.Error));
        }
        Assert.Empty(h.Engine.Requests.Where(r => r.Method != "GET"));
    }

    // ---- manage ----

    [Theory]
    [InlineData("start", "worker")]
    [InlineData("start", "web")]
    [InlineData("stop", "web")]
    [InlineData("stop", "worker")]
    [InlineData("restart", "db")]
    [InlineData("kill", "web")]
    [InlineData("pause", "web")]
    [InlineData("unpause", "cache")]
    public async Task ContainerAction_AnswersOkWithTheContainer_AnActionThatIsAlreadyTrueIsOkToo(string action, string name)
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Post($"/containers/{name}/{action}");
        Assert.Equal(200, res.Status);
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal(name, res["container"]!["name"]!.ToString());
        Assert.Equal([action], h.Engine.Calls("POST", "/containers/").Select(r => r.Path.Split('/').Last()).ToList());
    }

    [Fact]
    public async Task AnUnknownAction_Is404_EngineRefusalsKeepTheirStatus()
    {
        var (h, api) = await Start();
        await using var _ = h;
        Assert.Equal(404, (await api.Post("/containers/web/explode")).Status);
        Assert.True((await api.Post("/containers/web/pause"))["ok"]!.GetValue<bool>());
        Assert.Equal(409, (await api.Post("/containers/worker/pause")).Status);
        Assert.Contains("is not running", (await api.Post("/containers/worker/kill")).Error);
    }

    [Fact]
    public async Task Pull_202WithARunningOperation_DoneOnceThePullEnds_ProgressInBytes_EventsOnTheBus()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Engine.HoldPulls();
        var res = await api.Post("/images/pull", new { image = "busybox:musl" });
        Assert.Equal(202, res.Status);
        J.Eq("""{"id":"op-1","kind":"pull","title":"Pull busybox:musl","state":"running","startedAt":"2026-12-04T10:15:00Z","progress":null,"log":[],"host":"local"}""", res["operation"]);
        await DockerApi.UntilAsync(async () => ((await api.Get("/operations/op-1"))["operation"]!["progress"]?["total"]?.GetValue<double>() ?? 0) > 0);
        J.Eq("""{"current":500000,"total":1000000}""", (await api.Get("/operations/op-1"))["operation"]!["progress"]);
        h.Engine.ReleasePulls();
        await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-1"))["operation"]!["state"]!.ToString() == "done");
        var done = (await api.Get("/operations/op-1"))["operation"]!;
        Assert.Equal(("done", "2026-12-04T10:15:00Z", "Status: Downloaded newer image for busybox:musl"), (done["state"]!.ToString(), done["finishedAt"]!.ToString(), done["message"]!.ToString()));
        J.Eq("""{"current":1500000,"total":1500000}""", done["progress"]);
        Assert.Equal(["op-1"], J.Strings((await api.Get("/operations"))["operations"], "id"));
        var events = h.Events.Where(e => e.Type == "docker:operation").ToList();
        await DockerHarness.UntilAsync(() => h.Events.Where(e => e.Type == "docker:operation").Any(e => OperationState(e) == "done"));
        events = [.. h.Events.Where(e => e.Type == "docker:operation")];
        Assert.Equal("running", OperationState(events[0]));
        Assert.Equal("done", OperationState(events[^1]));
        Assert.Equal("docker:read", events[0].Audience.Permission);
        var query = h.Engine.Calls("POST", "/images/create")[0].Query;
        Assert.Equal(("busybox", "musl"), (query["fromImage"], query["tag"]));
    }

    private static string? OperationState(Qodalis.Server.Abstractions.Events.QdEvent e) =>
        e.Data.TryGetValue("state", out var s) ? s?.ToString() : (e.Data as object) is DockerOperation op ? op.State : null;

    [Fact]
    public async Task APullWithoutATagGetsLatest_AFailingPullIsAFailedOperationWithTheError_BadInputIs400()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var bare = await api.Post("/images/pull", new { image = "broken/image" });
        Assert.Equal(202, bare.Status);
        Assert.Equal("Pull broken/image:latest", bare["operation"]!["title"]!.ToString());
        await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-1"))["operation"]!["state"]!.ToString() != "running");
        var failed = (await api.Get("/operations/op-1"))["operation"]!;
        Assert.Equal(("failed", "unexpected EOF"), (failed["state"]!.ToString(), failed["error"]!.ToString()));
        Assert.Equal(202, (await api.Post("/images/pull", new { image = "nothing/here:1" })).Status);
        await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-2"))["operation"]!["state"]!.ToString() != "running");
        Assert.Contains("pull access denied", (await api.Get("/operations/op-2"))["operation"]!["error"]!.ToString());
        foreach (var body in new object[] { new { }, new { image = "" }, new { image = 5 }, new { image = "a b" }})
            Assert.Equal(400, (await api.Post("/images/pull", body)).Status);
        Assert.Equal(2, h.Engine.Calls("POST", "/images/create").Count);
    }

    [Fact]
    public async Task StackStartStopRestart_OneResultPerContainer_AProtectedOneIsReportedAndTheOthersStillRun()
    {
        var (h, api) = await Start(With(s => s with { Protect = ["label:com.docker.compose.service=db"] }));
        await using var _ = h;
        var res = await api.Post("/stacks/shop/restart");
        Assert.Equal(200, res.Status);
        J.Eq("""{"ok":false,"results":[{"container":"cache","ok":true},{"container":"db","ok":false,"error":"container db is protected"},{"container":"web","ok":true}]}""", res.Body);
        Assert.Equal(2, h.Engine.Calls("POST", "/containers/").Count);
        J.Eq("""{"ok":true,"results":[{"container":"scheduler","ok":true},{"container":"worker","ok":true}]}""", (await api.Post("/stacks/jobs/start")).Body);
        var paused = (await api.Post("/stacks/shop/start")).Body!;
        var cache = J.Find(paused["results"], "container", "cache")!;
        Assert.False(cache["ok"]!.GetValue<bool>());
        Assert.Contains("is paused", cache["error"]!.ToString());
        Assert.Equal(404, (await api.Post("/stacks/none/start")).Status);
        Assert.Equal(404, (await api.Post("/stacks/shop/explode")).Status);
    }

    [Fact]
    public async Task StackPull_202_PullsEachDistinctImageOnce_AndReportsImagesDoneOverTotal()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Post("/stacks/shop/pull");
        Assert.Equal(202, res.Status);
        Assert.Equal(("stack-pull", "Pull stack shop", "running"), (res["operation"]!["kind"]!.ToString(), res["operation"]!["title"]!.ToString(), res["operation"]!["state"]!.ToString()));
        await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-1"))["operation"]!["state"]!.ToString() != "running");
        var op = (await api.Get("/operations/op-1"))["operation"]!;
        Assert.Equal(("done", "pulled 3 image(s)"), (op["state"]!.ToString(), op["message"]!.ToString()));
        J.Eq("""{"current":3,"total":3}""", op["progress"]);
        Assert.Equal(["nginx:1.27", "postgres:17", "redis:7"], h.Engine.Calls("POST", "/images/create").Select(r => $"{r.Query["fromImage"]}:{r.Query["tag"]}").ToList());
        Assert.Equal(404, (await api.Post("/stacks/none/pull")).Status);
    }

    // ---- exec ----

    [Fact]
    public async Task Exec_RunsACommand_StdoutStderrExitCode_TheCommandAndOptionsReachTheEngine()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Post("/exec/web", new { command = new[] { "echo", "hi" }, user = "root", workdir = "/tmp" });
        Assert.Equal(200, res.Status);
        J.Eq("""{"exitCode":0,"stdout":"hello from the container\n","stderr":"warning: demo\n","truncated":false}""", res.Body);
        var body = h.Engine.Calls("POST", "/containers/")[0].Body!;
        J.Eq("""["echo","hi"]""", body["Cmd"]);
        Assert.Equal(("root", "/tmp", true, true, false), (body["User"]!.ToString(), body["WorkingDir"]!.ToString(), body["AttachStdout"]!.GetValue<bool>(), body["AttachStderr"]!.GetValue<bool>(), body["Tty"]!.GetValue<bool>()));
        J.Eq("""{"exitCode":3,"stdout":"","stderr":"failing on purpose\n","truncated":false}""", (await api.Post("/exec/web", new { command = new[] { "sh", "-c", "exit 3" } })).Body);
    }

    [Fact]
    public async Task Exec_CapsEachStreamAt1Mb_AndSaysSo()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = (await api.Post("/exec/web", new { command = new[] { "yes" } })).Body!;
        Assert.True(res["truncated"]!.GetValue<bool>());
        Assert.Equal(1024 * 1024, res["stdout"]!.ToString().Length);
        Assert.Equal("z\n", res["stderr"]!.ToString());
    }

    [Fact]
    public async Task Exec_TimesOutWith504()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Post("/exec/web", new { command = new[] { "sleep", "60" }, timeoutSeconds = 1 });
        Assert.Equal((504, "the command did not finish in 1 s"), (res.Status, res.Error));
    }

    [Fact]
    public async Task Exec_ValidatesTheBody_AndRefusesAStoppedOrPausedContainerWithTheEngines409()
    {
        var (h, api) = await Start();
        await using var _ = h;
        foreach (var body in new object[]
                 {
                     new { }, new { command = Array.Empty<string>() }, new { command = "ls" }, new { command = new[] { 1 } }, new { command = new[] { "ls" }, timeoutSeconds = 0 },
                     new { command = new[] { "ls" }, timeoutSeconds = 301 }, new { command = new[] { "ls" }, user = 5 },
                 })
            Assert.Equal(400, (await api.Post("/exec/web", body)).Status);
        Assert.Equal(409, (await api.Post("/exec/worker", new { command = new[] { "ls" } })).Status);
        Assert.Contains("paused", (await api.Post("/exec/cache", new { command = new[] { "ls" } })).Error);
        Assert.Equal(404, (await api.Post("/exec/nope", new { command = new[] { "ls" } })).Status);
    }

    // ---- admin ----

    [Fact]
    public async Task RemoveContainer_OkForAStoppedOne_TheEngines409ForARunningOneWithoutForce_ForceAndVolumesInTheQuery()
    {
        var (h, api) = await Start();
        await using var _ = h;
        J.Eq("""{"ok":true}""", (await api.Del("/admin/containers/worker")).Body);
        Assert.Equal(409, (await api.Del("/admin/containers/web")).Status);
        J.Eq("""{"ok":true}""", (await api.Del("/admin/containers/web?force=true&volumes=true")).Body);
        Assert.Equal(["0/0", "0/0", "1/1"], h.Engine.Calls("DELETE", "/containers/").Select(r => $"{r.Query["force"]}/{r.Query["v"]}").ToList());
        Assert.Equal(404, (await api.Del("/admin/containers/nope")).Status);
        Assert.Equal(400, (await api.Del("/admin/containers/worker?force=2")).Status);
    }

    [Fact]
    public async Task PruneContainers_RemovesTheStoppedOnesOneByOne_HiddenAndProtectedAreNeverPruned()
    {
        var (h, api) = await Start();
        await using var _ = h;
        J.Eq("""{"removed":["worker"],"reclaimedBytes":3145728}""", (await api.Post("/admin/containers/prune")).Body);
        Assert.Single(h.Engine.Calls("DELETE", "/containers/"));
        var (hiddenH, hidden) = await Start(With(s => s with { Hide = ["worker"] }));
        await using var __ = hiddenH;
        J.Eq("""{"removed":[],"reclaimedBytes":0}""", (await hidden.Post("/admin/containers/prune")).Body);
        var (protH, prot) = await Start(With(s => s with { Protect = ["wor*"] }));
        await using var ___ = protH;
        J.Eq("""{"removed":[],"reclaimedBytes":0}""", (await prot.Post("/admin/containers/prune")).Body);
        Assert.Empty(hiddenH.Engine.Calls("DELETE", "/containers/"));
        Assert.Empty(protH.Engine.Calls("DELETE", "/containers/"));
    }

    [Fact]
    public async Task Images_RemoveUntaggedAndDeleted_404_409WhileInUse_PruneDanglingOrAll()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var removed = (await api.Del("/admin/images/busybox:musl")).Body!;
        Assert.True(removed["ok"]!.GetValue<bool>());
        J.Eq("""["busybox:musl"]""", removed["untagged"]);
        Assert.StartsWith("sha256:", removed["deleted"]![0]!.ToString());
        Assert.Equal(404, (await api.Del("/admin/images/nothing:1")).Status);
        Assert.Equal(409, (await api.Del("/admin/images/nginx:1.27")).Status);
        Assert.Equal(200, (await api.Del("/admin/images/nginx:1.27?force=true")).Status);
        var pruned = (await api.Post("/admin/images/prune", new { })).Body!;
        Assert.Equal(310000000, pruned["reclaimedBytes"]!.GetValue<int>());
        Assert.StartsWith("sha256:", pruned["removed"]![0]!.ToString());
        Assert.Equal(200, (await api.Post("/admin/images/prune", new { all = true })).Status);
        Assert.Equal(["""{"dangling":["true"]}""", """{"dangling":["false"]}"""], h.Engine.Calls("POST", "/images/prune").Select(r => r.Query["filters"]).ToList());
        Assert.Equal(400, (await api.Post("/admin/images/prune", new { all = "yes" })).Status);
    }

    [Fact]
    public async Task Volumes_CreateInvalidRemovePrune()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var created = await api.Post("/admin/volumes", new { name = "qd-test", driver = "local", labels = new { a = "b" } });
        Assert.Equal(201, created.Status);
        var v = created["volume"]!;
        Assert.Equal(("qd-test", "local", false), (v["name"]!.ToString(), v["driver"]!.ToString(), v["inUse"]!.GetValue<bool>()));
        J.Eq("""{"a":"b"}""", v["labels"]);
        Assert.Null(v["stack"]);
        Assert.Equal("qd-test", (await api.Get("/volumes/qd-test"))["volume"]!["name"]!.ToString());
        foreach (var body in new object[] { new { }, new { name = "" }, new { name = "-x" }, new { name = "a b" }, new { name = "ok", driver = "" }, new { name = "ok", labels = new { a = 1 } }, new { name = "ok", labels = Array.Empty<string>() } })
            Assert.Equal(400, (await api.Post("/admin/volumes", body)).Status);
        Assert.Equal(409, (await api.Del("/admin/volumes/shop_pgdata")).Status);
        Assert.Equal(404, (await api.Del("/admin/volumes/none")).Status);
        J.Eq("""{"ok":true}""", (await api.Del("/admin/volumes/qd-test")).Body);
        Assert.Equal(404, (await api.Get("/volumes/qd-test")).Status);
        J.Eq("""{"removed":["jobs_state","old_data"],"reclaimedBytes":5242880}""", (await api.Post("/admin/volumes/prune")).Body);
        Assert.Equal("""{"all":["true"]}""", h.Engine.Calls("POST", "/volumes/prune")[0].Query["filters"]);
    }

    [Fact]
    public async Task VolumePrune_OnAnEngineThatDoesNotKnowTheAllFilter_RetriesWithoutIt()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { OldVolumePrune = true } });
        await using var _ = h;
        Assert.Equal(["jobs_state", "old_data"], J.Strings((await api.Post("/admin/volumes/prune"))["removed"]));
        Assert.Equal(["""{"all":["true"]}""", null], h.Engine.Calls("POST", "/volumes/prune").Select(r => r.Query.GetValueOrDefault("filters")).ToList());
    }

    [Fact]
    public async Task Networks_CreateWithASubnet_Validation_Remove_Prune()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var created = await api.Post("/admin/networks", new { name = "qd-net", driver = "bridge", @internal = true, subnet = "10.60.0.0/24" });
        Assert.Equal(201, created.Status);
        var n = created["network"]!;
        Assert.Equal(("qd-net", "bridge", true, false, 0), (n["name"]!.ToString(), n["driver"]!.ToString(), n["internal"]!.GetValue<bool>(), n["builtin"]!.GetValue<bool>(), n["containers"]!.GetValue<int>()));
        J.Eq("""["10.60.0.0/24"]""", n["subnets"]);
        foreach (var body in new object[] { new { }, new { name = "x y" }, new { name = "ok", driver = "" }, new { name = "ok", @internal = "yes" }, new { name = "ok", subnet = "10.0.0.0" } })
            Assert.Equal(400, (await api.Post("/admin/networks", body)).Status);
        Assert.Equal(409, (await api.Post("/admin/networks", new { name = "qd-net" })).Status);
        var builtin = await api.Del("/admin/networks/bridge");
        Assert.Equal((409, "bridge is a built-in network"), (builtin.Status, builtin.Error));
        Assert.Equal(403, (await api.Del("/admin/networks/shop_default")).Status);
        Assert.Equal(404, (await api.Del("/admin/networks/nope")).Status);
        J.Eq("""{"ok":true}""", (await api.Del("/admin/networks/qd-net")).Body);
        Assert.Equal(404, (await api.Get("/networks/qd-net")).Status);
        J.Eq("""{"removed":["backnet"]}""", (await api.Post("/admin/networks/prune")).Body);
    }

    [Fact]
    public async Task StackDown_RemovesTheContainersThenTheLabelledNetworks_AStackWithAProtectedContainerIsRefusedWhole()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var res = await api.Post("/admin/stacks/jobs/down");
        Assert.Equal(200, res.Status);
        J.Eq("""{"ok":true,"removedContainers":["scheduler","worker"],"removedNetworks":["jobs_default"],"errors":[]}""", res.Body);
        var calls = h.Engine.Requests.Where(r => r.Method != "GET").Select(r => $"{r.Method} {System.Text.RegularExpressions.Regex.Replace(r.Path, "[0-9a-f]{64}", "<id>")}").ToList();
        Assert.Equal(["POST /containers/<id>/stop", "DELETE /containers/<id>", "DELETE /containers/<id>", "DELETE /networks/<id>"], calls);
        var (protH, prot) = await Start(With(s => s with { Protect = ["label:com.docker.compose.service=db"] }));
        await using var __ = protH;
        var refused = await prot.Post("/admin/stacks/shop/down");
        Assert.Equal((409, "container db is protected"), (refused.Status, refused.Error));
        Assert.Empty(protH.Engine.Requests.Where(r => r.Method != "GET"));
        Assert.Equal(404, (await api.Post("/admin/stacks/none/down")).Status);
    }
}

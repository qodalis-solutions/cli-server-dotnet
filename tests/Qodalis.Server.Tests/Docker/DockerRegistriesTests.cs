using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Docker.DockerRegistryFixtures;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// Registries (section 14.1 of the contract; the port of Node's <c>docker-registries.test.ts</c>): the normalized servers and the limits,
/// the store file (0600, atomic), the login checks through the engine's <c>POST /auth</c>, <c>X-Registry-Auth</c> on every Engine API pull,
/// <c>DOCKER_CONFIG</c> for compose runs, the audit entries, the commands (<c>docker registries</c>, <c>login</c>, <c>logout</c>), and above all
/// that the password is nowhere an answer, a log, an audit entry, an event, a transcript or an error text can show it.
/// </summary>
public sealed class DockerRegistriesTests
{
    private static readonly (string Server, string Username, string Password) CI = ("registry.example.com", Logins["registry.example.com"].Username, Logins["registry.example.com"].Password);
    private static readonly (string Server, string Username, string Password) GH = ("ghcr.io", Logins["ghcr.io"].Username, Logins["ghcr.io"].Password);
    private static readonly (string Server, string Username, string Password) HUB = ("docker.io", Logins["docker.io"].Username, Logins["docker.io"].Password);

    private const string Refusal = "Get \"https://registry.example.com/v2/\": unauthorized: incorrect username or password";

    private sealed class Ctx(DockerHarness h) : IAsyncDisposable
    {
        public DockerHarness H { get; } = h;
        public DockerApi Api { get; } = new(h);

        public static async Task<Ctx> Start(DockerHarnessOptions? options = null) => new(await DockerHarness.StartAsync(options));

        public Task<DockerRes> Add((string Server, string Username, string Password) login) => Api.Post("/admin/registries", new { server = login.Server, username = login.Username, password = login.Password });

        /// <summary>Pulls and waits for the operation to end.</summary>
        public async Task<DockerOperation> Pull(string image)
        {
            var res = await Api.Post("/images/pull", new { image });
            Assert.True(res.Status == 202, res.Body?.ToJsonString());
            return await H.Service.WaitOperationAsync(res.Body!["operation"]!["id"]!.ToString());
        }

        public async Task<DockerOperation> Up(string stack)
        {
            var res = await Api.Post($"/admin/stacks/{stack}/up", new { });
            Assert.Equal(202, res.Status);
            return await H.Service.WaitOperationAsync(res.Body!["operation"]!["id"]!.ToString());
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    /// <summary>The pulls the fake engine received (<c>POST /images/create</c>), with the login of each.</summary>
    private static List<(string Image, JsonNode? Auth)> Pulls(DockerHarness h) =>
        h.Engine.Calls("POST", "/images/create").Select(r => ($"{r.Query["fromImage"]}:{r.Query.GetValueOrDefault("tag")}", r.RegistryAuth)).ToList();

    private static string Auth(JsonNode? auth) => auth == null ? "none" : $"{auth["username"]}/{auth["password"]}/{auth["serveraddress"]}";

    private static string ModeOf(string path) => Convert.ToString((int)File.GetUnixFileMode(path) & 0x1FF, 8);

    private static string Server(JsonNode? list, int index) => list!["registries"]![index]!["server"]!.ToString();

    private static RegistryEntry Entry(string server, string username, string password) => new(server, username, password, "x", "2026-12-04T10:15:00Z", "2026-12-04T10:15:00Z");

    // ---- server names and images ----

    [Theory]
    [InlineData("registry.example.com", "registry.example.com")]
    [InlineData("Registry.Example.COM", "registry.example.com")]
    [InlineData("https://registry.example.com", "registry.example.com")]
    [InlineData("HTTP://registry.example.com/", "registry.example.com")]
    [InlineData("https://registry.example.com/v2/team/", "registry.example.com")]
    [InlineData("registry.example.com:5000", "registry.example.com:5000")]
    [InlineData("http://localhost:5000/", "localhost:5000")]
    [InlineData("docker.io", "docker.io")]
    [InlineData("index.docker.io", "docker.io")]
    [InlineData("registry-1.docker.io", "docker.io")]
    [InlineData("https://index.docker.io/v1/", "docker.io")]
    [InlineData("ghcr.io", "ghcr.io")]
    public void Normalize_LowerCaseNoSchemeNoPathNoTrailingSlash_DockerHubIsDockerIo(string input, string expected) =>
        Assert.Equal(expected, DockerRegistries.NormalizeServer(input));

    [Fact]
    public void Normalize_RefusesWhatIsNotAHostName_400WithTheField()
    {
        void Bad(object? input, string text) => Assert.Equal((400, text), (Assert.Throws<DockerEngineException>(() => DockerRegistries.NormalizeServer(input)).Status, Assert.Throws<DockerEngineException>(() => DockerRegistries.NormalizeServer(input)).Message));
        Bad(null, "server must be 1 to 253 characters");
        Bad("", "server must be 1 to 253 characters");
        Bad(5, "server must be 1 to 253 characters");
        Bad(new string('a', 254), "server must be 1 to 253 characters");
        Bad("bad\u0007host", "server must not contain control characters");
        Bad("bad host", "server must be a registry host name, for example ghcr.io");
        Bad("-bad.example.com", "server must be a registry host name, for example ghcr.io");
        Bad("user@host.example.com", "server must be a registry host name, for example ghcr.io");
        Bad("https://", "server must be a registry host name, for example ghcr.io");
        Assert.Equal(new string('a', 253), DockerRegistries.NormalizeServer(new string('a', 253)));
    }

    [Theory]
    [InlineData("nginx", "docker.io")]
    [InlineData("library/nginx", "docker.io")]
    [InlineData("acme/private", "docker.io")]
    [InlineData("docker.io/library/nginx", "docker.io")]
    [InlineData("registry-1.docker.io/acme/x", "docker.io")]
    [InlineData("ghcr.io/octo/app", "ghcr.io")]
    [InlineData("registry.example.com/team/app", "registry.example.com")]
    [InlineData("registry.example.com:5000/app", "registry.example.com:5000")]
    [InlineData("localhost/app", "localhost")]
    [InlineData("localhost:5000/app", "localhost:5000")]
    [InlineData("GHCR.io/octo/app", "ghcr.io")]
    // Docker's splitDockerDomain: an upper-case first part is a registry host too (matched lower-cased)
    [InlineData("Foo/bar", "foo")]
    [InlineData("MyRegistry/team/app", "myregistry")]
    [InlineData("host:443/x", "host:443")]
    [InlineData("foo/Bar", "docker.io")]
    [InlineData("INDEX.DOCKER.IO/acme/x", "docker.io")]
    public void RegistryOfImage_FollowsDockersSplitDockerDomain(string image, string server) => Assert.Equal(server, DockerRegistries.RegistryOfImage(image));

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }

    [Fact]
    public void TheHeaderIsBase64UrlOfTheLogin_TheConfigJsonHasBase64UserPasswordPerServer_DockerHubUnderItsQdName()
    {
        var header = DockerRegistries.AuthHeader(Entry("ghcr.io", "octo", "pa/ss+word?"));
        Assert.Matches("^[A-Za-z0-9_-]+$", header);
        J.Eq("""{"username":"octo","password":"pa/ss+word?","serveraddress":"ghcr.io"}""", JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(header))));
        var json = DockerRegistries.ConfigJson([Entry("registry.example.com", "ci", "p1"), Entry("docker.io", "hub", "p2")]);
        var expectedConfig = new JsonObject
        {
            ["auths"] = new JsonObject
            {
                ["https://index.docker.io/v1/"] = new JsonObject { ["auth"] = Convert.ToBase64String("hub:p2"u8) },
                ["registry.example.com"] = new JsonObject { ["auth"] = Convert.ToBase64String("ci:p1"u8) },
            },
        };
        J.Eq(expectedConfig.ToJsonString(), JsonNode.Parse(json));
        Assert.DoesNotContain("credsStore", json);
        Assert.DoesNotContain("credHelpers", json);
    }

    [Fact]
    public void Scrub_ReplacesEveryOccurrenceOfASecret()
    {
        Assert.Equal("a *** and *** again", DockerRegistries.Scrub("a secret and secret again", "secret"));
        Assert.Equal("nothing", DockerRegistries.Scrub("nothing", null, ""));
    }

    // ---- the store ----

    [Fact]
    public async Task Store_KeepsTheLoginInThePluginDataFolder_0600_ThroughATemporaryFile_SortedByServer()
    {
        await using var c = await Ctx.Start();
        Assert.False(File.Exists(StorePath(c.H)));
        Assert.Equal(201, (await c.Add(GH)).Status);
        Assert.Equal(201, (await c.Add(CI)).Status);
        Assert.Equal("600", ModeOf(StorePath(c.H)));
        var saved = JsonNode.Parse(File.ReadAllText(StorePath(c.H)));
        Assert.Equal(["ghcr.io", "registry.example.com"], J.Strings(saved!["registries"], "server"));
        J.Eq($$"""{"server":"registry.example.com","username":"{{CI.Username}}","password":"{{CI.Password}}","addedBy":"anonymous","addedAt":"2026-12-04T10:15:00Z","updatedAt":"2026-12-04T10:15:00Z"}""", saved["registries"]![1]);
        Assert.Empty(Directory.GetFiles(PluginDataDir(c.H)).Where(f => f.Contains(".tmp")));
        // the folder is the plugin's own: never a compose root or a bind mount
        Assert.False(PluginDataDir(c.H).StartsWith(c.H.ComposeRoot, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Store_ARefusedLoginWritesNothing()
    {
        await using var c = await Ctx.Start();
        Assert.Equal(400, (await c.Add((CI.Server, CI.Username, "not-the-password-1"))).Status);
        Assert.False(File.Exists(StorePath(c.H)));
    }

    [Fact]
    public async Task Store_UpdateAndRemoveRewriteTheFile_AFileSomebodyMadeReadableIsTightened()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await c.Add(GH);
        Assert.Equal(200, (await c.Api.Put("/admin/registries/ghcr.io", new { password = GH.Password })).Status);
        File.SetUnixFileMode(StorePath(c.H), (UnixFileMode)Convert.ToInt32("644", 8));
        Assert.Equal(2, (await c.Api.Get("/admin/registries"))["registries"]!.AsArray().Count);
        Assert.Equal("600", ModeOf(StorePath(c.H)));
        Assert.Equal(200, (await c.Api.Del("/admin/registries/registry.example.com")).Status);
        Assert.Equal(["ghcr.io"], J.Strings(JsonNode.Parse(File.ReadAllText(StorePath(c.H)))!["registries"], "server"));
        Assert.Equal("600", ModeOf(StorePath(c.H)));
    }

    [Fact]
    public async Task Store_AnUpdateChangesTheStoredUsernameAndPasswordAndUpdatedAt_NotAddedByOrAddedAt()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        var before = JsonNode.Parse(File.ReadAllText(StorePath(c.H)))!["registries"]![0]!;
        var res = await c.Api.Put("/admin/registries/registry.example.com", new { username = "ci", password = CI.Password });
        Assert.Equal(200, res.Status);
        J.Eq($$"""{"server":"{{CI.Server}}","username":"ci","addedBy":"{{before["addedBy"]}}","addedAt":"{{before["addedAt"]}}","updatedAt":"2026-12-04T10:15:00Z"}""", res["registry"]);
        Assert.False(res["registry"]!.AsObject().ContainsKey("password"));
    }

    [Fact]
    public async Task Store_WithoutADataFolderTheLoginsAreKeptInMemory()
    {
        await using var c = await Ctx.Start(new DockerHarnessOptions { NoDataDir = true });
        Assert.Equal(201, (await c.Add(CI)).Status);
        Assert.Equal(["registry.example.com"], J.Strings((await c.Api.Get("/admin/registries"))["registries"], "server"));
        Assert.False(File.Exists(Path.Combine(c.H.DataDir, "registries.json")));
    }

    [Fact]
    public async Task Store_AtMost50Entries409_AndADuplicateAlsoUnderAnotherSpellingOfDockerHubIs409()
    {
        await using var c = await Ctx.Start();
        WriteStore(c.H, Enumerable.Range(0, DockerRegistries.MaxRegistries).Select(i => ($"r{i}.example.com", "u", $"pw-{i}")));
        var res = await c.Add(CI);
        Assert.Equal((409, "too many registries (50 at most)"), (res.Status, res.Error));
        WriteStore(c.H, [("docker.io", "u", "p")]);
        var dup = await c.Add(("index.docker.io", HUB.Username, HUB.Password));
        Assert.Equal((409, "registry docker.io already exists"), (dup.Status, dup.Error));
    }

    [Fact]
    public async Task Store_AFileThatCannotBeReadIsA500OnTheAdminRoutes_PullsGoOnWithoutIt()
    {
        await using var c = await Ctx.Start();
        Directory.CreateDirectory(PluginDataDir(c.H));
        File.WriteAllText(StorePath(c.H), "{ not json");
        foreach (var res in new[] { await c.Api.Get("/admin/registries"), await c.Add(CI) }) Assert.Equal((500, "cannot read the registries file"), (res.Status, res.Error));
        Assert.Equal("{ not json", File.ReadAllText(StorePath(c.H)));
        var op = await c.Pull("busybox:musl");
        Assert.Equal("done", op.State);
        Assert.Null(Pulls(c.H)[0].Auth);
        Assert.Single(c.H.Logs.Where(l => l.StartsWith("docker:", StringComparison.Ordinal) && l.Contains("registries")));
    }

    [Fact]
    public async Task Store_SimultaneousAddsAreWrittenOneAfterTheOther_NoneIsLost_ADuplicateIs409()
    {
        await using var c = await Ctx.Start();
        var results = await Task.WhenAll(c.Add(CI), c.Add(GH), c.Add(HUB), c.Add(CI));
        Assert.Equal([201, 201, 201, 409], results.Select(r => r.Status).Order().ToList());
        Assert.Equal(["docker.io", "ghcr.io", "registry.example.com"], J.Strings(JsonNode.Parse(File.ReadAllText(StorePath(c.H)))!["registries"], "server"));
    }

    [Fact]
    public void StaleTemporaryFiles_OlderThanAnHourAreRemovedWhenTheStoreStarts_NewerOnesAndOtherFilesStay()
    {
        var dir = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-store-").FullName)!;
        try
        {
            var old = Path.Combine(dir, "registries.json.abc123.tmp");
            var fresh = Path.Combine(dir, "registries.json.def456.tmp");
            var other = Path.Combine(dir, "registries.json.not-hex.tmp");
            foreach (var f in new[] { old, fresh, other, Path.Combine(dir, "registries.json") }) File.WriteAllText(f, "{}");
            var twoHours = DateTime.UtcNow.AddHours(-2);
            File.SetLastWriteTimeUtc(old, twoHours);
            File.SetLastWriteTimeUtc(other, twoHours);
            _ = new RegistryStore(dir);
            Assert.Equal(["registries.json", "registries.json.def456.tmp", "registries.json.not-hex.tmp"], Directory.GetFiles(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList());
            _ = new RegistryStore(Path.Combine(dir, "missing"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AFailedWriteLeavesNoTemporaryFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qd-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new RegistryStore(dir);
            // a folder in the place of registries.json: the write itself succeeds, the rename fails
            Directory.CreateDirectory(Path.Combine(dir, "registries.json", "keep"));
            var entry = new RegistryEntry("r.example.com", "u", "pw", "me", "t", "t");
            Assert.ThrowsAny<Exception>(() => store.Mutate<int>(_ => ([entry], 0)));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ToStringOfAnEntryNeverShowsThePassword()
    {
        var entry = new RegistryEntry("r.example.com", "u", "s3cr3t-pw", "me", "t", "t");
        Assert.DoesNotContain("s3cr3t-pw", entry.ToString());
        Assert.DoesNotContain("s3cr3t-pw", $"{entry}");
        Assert.Contains("r.example.com", entry.ToString());
    }

    // ---- the engine check ----

    [Fact]
    public async Task EngineCheck_PostAuthGetsTheLoginOfTheNormalizedServer_OnTheHostOfTheRequest()
    {
        await using var c = await Ctx.Start();
        c.H.Settings = c.H.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["second"] = new DockerHostConfig { Endpoint = c.H.Engine.Endpoint } } };
        Assert.Equal(201, (await c.Api.Post("/admin/registries?host=second", new { server = "https://index.docker.io/v1/", username = HUB.Username, password = HUB.Password })).Status);
        var calls = c.H.Engine.Calls("POST", "/auth").Select(r => r.Body).ToList();
        var only = Assert.Single(calls);
        J.Eq($$"""{"username":"{{HUB.Username}}","password":"{{HUB.Password}}","serveraddress":"docker.io"}""", only);
    }

    [Fact]
    public async Task EngineCheck_ARefusalIs400LoginFailed_AHostThatCannotBeReachedKeepsItsError()
    {
        await using var c = await Ctx.Start();
        var refused = await c.Add((CI.Server, CI.Username, "not-the-password-1"));
        Assert.Equal((400, $"login to registry.example.com failed: {Refusal}"), (refused.Status, refused.Error));
        c.H.Settings = c.H.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["dead"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:1" } } };
        var dead = await c.Api.Post("/admin/registries?host=dead", new { server = CI.Server, username = CI.Username, password = CI.Password });
        Assert.Equal((502, "cannot reach Docker at dead: connection refused"), (dead.Status, dead.Error));
    }

    [Fact]
    public async Task EngineCheck_AnEngineMessageThatEchoesThePasswordIsScrubbed()
    {
        var engine = new FakeEngine.Options
        {
            FailRequests = [new FakeEngine.FailRequest { Method = "POST", Path = new System.Text.RegularExpressions.Regex("^/auth$"), Status = 500, Message = $"bad credentials for ci:{CI.Password} (password {CI.Password})" }],
        };
        await using var c = await Ctx.Start(new DockerHarnessOptions { Engine = engine });
        var res = await c.Add(CI);
        Assert.Equal((400, "login to registry.example.com failed: bad credentials for ci:*** (password ***)"), (res.Status, res.Error));
    }

    [Fact]
    public async Task EngineCheck_Test_OkWithTheEngineStatus_OkFalseWithItsMessageForARefusedLogin_404ForAnUnknownRegistry()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        J.Eq("""{"ok":true,"message":"Login Succeeded"}""", (await c.Api.Post("/admin/registries/registry.example.com/test")).Body);
        WriteStore(c.H, [(CI.Server, CI.Username, "stored-wrong-3")]);
        var refused = await c.Api.Post("/admin/registries/registry.example.com/test");
        Assert.Equal(200, refused.Status);
        J.Eq($$"""{"ok":false,"message":{{JsonSerializer.Serialize(Refusal)}}}""", refused.Body);
        Assert.Equal(404, (await c.Api.Post("/admin/registries/nope.example.com/test")).Status);
    }

    [Fact]
    public async Task EngineCheck_UpdateChecksTheNewLoginWithTheEngine_AndKeepsTheOldOneWhenItIsRefused()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        var res = await c.Api.Put("/admin/registries/registry.example.com", new { password = "not-the-password-1" });
        Assert.Equal(400, res.Status);
        Assert.Equal(CI.Password, JsonNode.Parse(File.ReadAllText(StorePath(c.H)))!["registries"]![0]!["password"]!.ToString());
        // only the password changes: the engine is asked with the stored username
        Assert.Equal(200, (await c.Api.Put("/admin/registries/registry.example.com", new { password = CI.Password })).Status);
        Assert.Equal(CI.Username, c.H.Engine.Calls("POST", "/auth").Last().Body!["username"]!.ToString());
    }

    [Fact]
    public async Task EngineCheck_AChangeIsRefusedInReadOnlyMode_ATestIsNot_TheServerOfAPathIsNormalized()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        c.H.Settings = c.H.Settings with { ReadOnly = true };
        Assert.Equal(403, (await c.Add(GH)).Status);
        Assert.Equal(403, (await c.Api.Put("/admin/registries/registry.example.com", new { password = CI.Password })).Status);
        Assert.Equal(403, (await c.Api.Del("/admin/registries/registry.example.com")).Status);
        Assert.True((await c.Api.Post("/admin/registries/https%3A%2F%2FRegistry.Example.com%2Fv2%2F/test"))["ok"]!.GetValue<bool>());
        Assert.Equal(200, (await c.Api.Get("/admin/registries")).Status);
    }

    // ---- pulls send the login of the image's registry ----

    [Fact]
    public async Task Pulls_XRegistryAuthOfAPrivateRegistry_OfDockerHubForItsImages_NoneForARegistryWithoutALogin()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await c.Add(HUB);
        Assert.Equal("done", (await c.Pull("registry.example.com/team/app:1.0")).State);
        Assert.Equal("done", (await c.Pull("acme/private:2")).State);
        Assert.Equal("done", (await c.Pull("busybox:musl")).State);
        Assert.Equal("failed", (await c.Pull("ghcr.io/octo/none:1")).State);
        Assert.Equal(
            [
                ("registry.example.com/team/app:1.0", $"{CI.Username}/{CI.Password}/registry.example.com"),
                ("acme/private:2", $"{HUB.Username}/{HUB.Password}/docker.io"),
                ("busybox:musl", $"{HUB.Username}/{HUB.Password}/docker.io"),
                ("ghcr.io/octo/none:1", "none"),
            ],
            Pulls(c.H).Select(p => (p.Image, Auth(p.Auth))).ToList());
    }

    [Fact]
    public async Task Pulls_WithoutALoginForItsRegistrySaysWhatTheRegistrySaid_AndNothingAboutLogins()
    {
        await using var c = await Ctx.Start();
        await c.Add(HUB);
        var op = await c.Pull("registry.example.com/team/app:1.0");
        Assert.Equal(("failed", "Head \"https://registry.example.com/v2/team/app/manifests/1.0\": unauthorized: authentication required"), (op.State, op.Error));
    }

    [Fact]
    public async Task Pulls_StackPullsAndThePullsOfAContainerCreateOrEditUseTheLoginsToo()
    {
        await using var c = await Ctx.Start(new DockerHarnessOptions { Settings = s => s with { AllowPrivileged = true } });
        await c.Add(HUB);
        await c.Add(CI);
        var stackPull = await c.Api.Post("/stacks/jobs/pull");
        Assert.Equal(202, stackPull.Status);
        await c.H.Service.WaitOperationAsync(stackPull["operation"]!["id"]!.ToString());
        Assert.Equal(["docker.io"], Pulls(c.H).Select(p => p.Auth?["serveraddress"]?.ToString() ?? "").ToList());
        var created = await c.Api.Post("/admin/containers", new { spec = new { name = "private-app", image = "registry.example.com/team/app:1.0" }, pull = "always" });
        Assert.Equal(202, created.Status);
        Assert.Equal("done", (await c.H.Service.WaitOperationAsync(created["operation"]!["id"]!.ToString())).State);
        Assert.Equal(("registry.example.com/team/app:1.0", $"{CI.Username}/{CI.Password}/registry.example.com"), (Pulls(c.H).Last().Image, Auth(Pulls(c.H).Last().Auth)));
        var spec = (await c.Api.Get("/admin/containers/toolbox/spec"))["spec"]!.DeepClone();
        var edited = await c.Api.Put("/admin/containers/toolbox", new JsonObject { ["spec"] = spec, ["pull"] = "always" });
        Assert.Equal(202, edited.Status);
        await c.H.Service.WaitOperationAsync(edited["operation"]!["id"]!.ToString());
        Assert.Equal("docker.io", Pulls(c.H).Last().Auth?["serveraddress"]?.ToString());
    }

    [Fact]
    public async Task Pulls_ARemovedLoginIsNoLongerSent()
    {
        await using var c = await Ctx.Start();
        await c.Add(HUB);
        Assert.Equal(200, (await c.Api.Del("/admin/registries/docker.io")).Status);
        await c.Pull("busybox:musl");
        Assert.Null(Pulls(c.H)[0].Auth);
    }

    // ---- compose gets the logins as DOCKER_CONFIG ----

    private static ComposeCall UpCall(DockerHarness h) => h.ComposeCalls().First(c => c.Has("up"));

    [Fact]
    public async Task Compose_UpRunsWithDockerConfigHoldingConfigJson_0600In0700Folder_RemovedWithThePrivateFolder_NoOtherCallGetsIt()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await c.Add(HUB);
        Assert.Equal("done", (await c.Up("analytics")).State);
        var calls = c.H.ComposeCalls();
        var up = calls.First(x => x.Has("up"));
        var folder = up.Records["docker-config"];
        Assert.Matches("/tmp/c-[A-Za-z0-9]+/docker$", folder);
        Assert.StartsWith(Path.Combine(c.H.DataDir, "plugin-data", "docker", "tmp"), folder);
        Assert.Equal("-rw-------", up.Records["docker-config-mode"]);
        Assert.Equal("drwx------", up.Records["docker-config-folder-mode"]);
        // the fake decodes each auth and shows user:***; the real content has the base64 of user:password
        Assert.Equal("""{"auths":{"https://index.docker.io/v1/":{"auth":"hubuser:***"},"registry.example.com":{"auth":"ci:***"}}}""", up.Records["docker-config-content"]);
        Assert.False(Directory.Exists(folder));
        Assert.False(Directory.Exists(Path.GetDirectoryName(folder)));
        Assert.True(calls.Count > 2);
        foreach (var call in calls.Where(x => x != up)) Assert.False(call.Records.ContainsKey("docker-config"));
    }

    [Fact]
    public async Task Compose_TheServersOwnDockerConfigNeverReachesCompose_AndWithoutALoginThereIsNoneEither()
    {
        await using var c = await Ctx.Start();
        c.H.Env["DOCKER_CONFIG"] = "/server/own/docker";
        c.H.Settings = c.H.Settings with { ComposeEnv = ["FAKE_COMPOSE_LOG", "DOCKER_CONFIG"] };
        await c.Up("analytics");
        Assert.False(UpCall(c.H).Records.ContainsKey("docker-config"));
    }

    [Fact]
    public async Task Compose_TheConfigJsonIsMadeForEveryUpFromTheLoginsOfThatMoment()
    {
        await using var c = await Ctx.Start();
        await c.Add(GH);
        await c.Up("analytics");
        await c.Api.Del("/admin/registries/ghcr.io");
        await c.Add(CI);
        await c.Up("analytics");
        Assert.Equal(
            ["""{"auths":{"ghcr.io":{"auth":"octo:***"}}}""", """{"auths":{"registry.example.com":{"auth":"ci:***"}}}"""],
            c.H.ComposeCalls().Where(x => x.Has("up")).Select(x => x.Records["docker-config-content"]).ToList());
    }

    [Fact]
    public async Task Compose_TheServerUsersDockerPluginsStayFindable_QdPluginsInThePrivateFolderLinksToHomeDockerQdPlugins()
    {
        var home = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-home-").FullName)!;
        try
        {
            await using var c = await Ctx.Start();
            c.H.Env["HOME"] = home;
            await c.Add(CI);
            async Task<ComposeCall> Run()
            {
                await c.Up("analytics");
                return c.H.ComposeCalls().Last(x => x.Has("up"));
            }
            Assert.False((await Run()).Records.ContainsKey("docker-config-plugins"));
            Directory.CreateDirectory(Path.Combine(home, ".docker", "cli-plugins"));
            var linked = await Run();
            Assert.Equal(Path.Combine(home, ".docker", "cli-plugins"), linked.Records["docker-config-plugins"]);
            // the link lived in the private folder, which is gone, and the user's folder is untouched
            Assert.False(Directory.Exists(linked.Records["docker-config"]));
            Assert.True(Directory.Exists(Path.Combine(home, ".docker", "cli-plugins")));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public async Task Compose_TheOutputOfARunWithLoginsIsBlankedOfEveryStoredPassword_ClearBase64OfThePasswordAndOfUserPassword()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await c.Add(HUB);
        await StackFolder("leak-demo")(c.H);
        var op = await c.Up("leak-demo");
        Assert.Equal("done", op.State);
        var shown = JsonSerializer.Serialize(new { log = op.Log, message = op.Message });
        Assert.Contains("***", shown);
        foreach (var l in new[] { CI, HUB })
            foreach (var secret in new[] { l.Password, Convert.ToBase64String(Encoding.UTF8.GetBytes(l.Password)), Convert.ToBase64String(Encoding.UTF8.GetBytes($"{l.Username}:{l.Password}")) })
                Assert.False(shown.Contains(secret, StringComparison.Ordinal), secret);
        // the fake echoed them: without the plugin's redaction they would be there
        Assert.DoesNotContain(CI.Password, File.ReadAllText(Path.Combine(c.H.ComposeRoot, ".compose-calls.log")));
    }

    [Fact]
    public async Task Compose_AFailedUpLeavesNoPrivateFolderAndSoNoConfigJsonBehind()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await StackFolder("fail-demo")(c.H);
        var op = await c.Up("fail-demo");
        Assert.Equal(("failed", "compose exited with code 1"), (op.State, op.Error));
        Assert.Equal("""{"auths":{"registry.example.com":{"auth":"ci:***"}}}""", UpCall(c.H).Records["docker-config-content"]);
        var tmp = Path.Combine(PluginDataDir(c.H), "tmp");
        Assert.Empty(Directory.Exists(tmp) ? Directory.GetFileSystemEntries(tmp) : []);
    }

    // ---- audit ----

    private static async Task<List<(string Event, string Target, string User, Dictionary<string, string> Properties, string Details)>> Entries(DockerHarness h) =>
        (await h.AuditAsync()).Where(e => e.Event.StartsWith("docker.registry.", StringComparison.Ordinal))
            .Select(e => (e.Event, e.Target ?? "", e.Username ?? "", (e.Properties ?? []).ToDictionary(p => p.Key, p => p.Value?.ToString() ?? ""), e.Details ?? "")).ToList();

    [Fact]
    public async Task Audit_AddUpdateTestAndRemoveRecordServerAndUsername_AndOkOfATest_WithTheHost()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        await c.Api.Put("/admin/registries/registry.example.com", new { password = CI.Password });
        await c.Api.Post("/admin/registries/registry.example.com/test");
        await c.Api.Del("/admin/registries/registry.example.com");
        var entries = await Entries(c.H);
        Assert.Equal(
            [
                ("docker.registry.add", "docker:local/registry/registry.example.com", "anonymous", "local|registry.example.com|ci|", "add the login to registry registry.example.com"),
                ("docker.registry.update", "docker:local/registry/registry.example.com", "anonymous", "local|registry.example.com|ci|", "update the login to registry registry.example.com"),
                ("docker.registry.test", "docker:local/registry/registry.example.com", "anonymous", "local|registry.example.com|ci|True", "test the login to registry registry.example.com"),
                ("docker.registry.remove", "docker:local/registry/registry.example.com", "anonymous", "local|registry.example.com|ci|", "remove the login to registry registry.example.com"),
            ],
            entries.Select(e => (e.Event, e.Target, e.User, $"{e.Properties["host"]}|{e.Properties["server"]}|{e.Properties["username"]}|{e.Properties.GetValueOrDefault("ok", "")}", e.Details)).ToList());
        Assert.All(entries, e => Assert.Equal(e.Event == "docker.registry.test" ? 4 : 3, e.Properties.Count));
    }

    [Fact]
    public async Task Audit_ARefusedLoginADuplicateALimitAndReadOnlyModeAreRecordedWithTheError_ARefusedTestIsOkFalse()
    {
        await using var c = await Ctx.Start();
        await c.Add((CI.Server, CI.Username, "not-the-password-1"));
        await c.Add(CI);
        await c.Add(CI);
        await c.Api.Put("/admin/registries/registry.example.com", new { username = "someone-else" });
        WriteStore(c.H, [(CI.Server, CI.Username, "stored-wrong-3")]);
        await c.Api.Post("/admin/registries/registry.example.com/test");
        c.H.Settings = c.H.Settings with { ReadOnly = true };
        await c.Add(GH);
        var loginFailed = $"login to registry.example.com failed: {Refusal}";
        Assert.Equal(
            [
                ("docker.registry.add", loginFailed), ("docker.registry.add", ""), ("docker.registry.add", "registry registry.example.com already exists"),
                ("docker.registry.update", loginFailed), ("docker.registry.test", "False"), ("docker.registry.add", "the Docker plugin is read-only"),
            ],
            (await Entries(c.H)).Select(e => (e.Event, e.Properties.GetValueOrDefault("error", e.Properties.GetValueOrDefault("ok", "")))).ToList());
    }

    // ---- the commands ----

    private static Task<OutputCommands.Result> Run(DockerHarness h, string line, Dictionary<string, string>? answers = null) =>
        OutputCommands.StreamAsync(h.Client, h.Services.GetRequiredService<ICliCommandRegistry>(), line,
            p => answers != null && answers.TryGetValue(p.GetProperty("message").GetString()!, out var a) ? a : null);

    private static List<string> Kinds(OutputCommands.Result r, bool withMessage = false) =>
        r.Prompts.Select(p => withMessage ? $"{p.GetProperty("kind").GetString()}:{p.GetProperty("message").GetString()}" : p.GetProperty("kind").GetString()!).ToList();

    [Fact]
    public async Task Commands_LoginAsksTheUserNameAndThePassword_APasswordPrompt_ChecksTheLoginAndAddsIt()
    {
        await using var c = await Ctx.Start();
        var r = await Run(c.H, "docker login https://Registry.Example.com/v2/", new() { ["Username"] = "ci", ["Password"] = CI.Password });
        Assert.Equal(["input:Username", "password:Password"], Kinds(r, true));
        Assert.Equal(("Logged in to registry.example.com as ci", 0), (r.Text, r.ExitCode));
        var listed = (await c.Api.Get("/admin/registries"))["registries"]!;
        Assert.Equal([("registry.example.com", "ci")], listed.AsArray().Select(x => (x!["server"]!.ToString(), x["username"]!.ToString())).ToList());
    }

    [Fact]
    public async Task Commands_UsernameSkipsTheFirstPrompt_ASecondLoginUpdatesTheEntry()
    {
        await using var c = await Ctx.Start();
        await Run(c.H, "docker login registry.example.com --username ci", new() { ["Password"] = CI.Password });
        var again = await Run(c.H, "docker login registry.example.com --username ci", new() { ["Password"] = CI.Password });
        Assert.Equal(["password"], Kinds(again));
        Assert.Equal("Logged in to registry.example.com as ci", again.Text);
        Assert.Single((await c.Api.Get("/admin/registries"))["registries"]!.AsArray());
        Assert.Equal(["docker.registry.add", "docker.registry.update"], (await Entries(c.H)).Select(e => e.Event).ToList());
    }

    [Fact]
    public async Task Commands_ARefusedLoginIsErrorLoginFailedExit1AndNothingIsSaved_ACancelledPromptIsARequiredValue()
    {
        await using var c = await Ctx.Start();
        var refused = await Run(c.H, "docker login registry.example.com", new() { ["Username"] = "ci", ["Password"] = "not-the-password-1" });
        Assert.Equal((1, $"Error: login to registry.example.com failed: {Refusal}"), (refused.ExitCode, refused.Text));
        var noUser = await Run(c.H, "docker login registry.example.com");
        Assert.Equal((1, "Error: a username is required"), (noUser.ExitCode, noUser.Text));
        var noPassword = await Run(c.H, "docker login registry.example.com", new() { ["Username"] = "ci" });
        Assert.Equal((1, "Error: a password is required"), (noPassword.ExitCode, noPassword.Text));
        Assert.Empty((await c.Api.Get("/admin/registries"))["registries"]!.AsArray());
    }

    [Fact]
    public async Task Commands_LogoutConfirms_DeclinedIsNotRemoved()
    {
        await using var c = await Ctx.Start();
        await c.Add(CI);
        var declined = await Run(c.H, "docker logout registry.example.com");
        Assert.Equal((0, "Not removed."), (declined.ExitCode, declined.Text));
        Assert.Single((await c.Api.Get("/admin/registries"))["registries"]!.AsArray());
        var yes = await OutputCommands.StreamAsync(c.H.Client, c.H.Services.GetRequiredService<ICliCommandRegistry>(), "docker logout registry.example.com", _ => true);
        Assert.Equal((0, "Removed the login to registry.example.com"), (yes.ExitCode, yes.Text));
        Assert.Empty((await c.Api.Get("/admin/registries"))["registries"]!.AsArray());
    }

    // ---- the password is nowhere ----

    /// <summary>Every text a password could be found in: the encodings compose and the engine receive it in count as the password.</summary>
    private static List<string> Needles()
    {
        var output = new List<string>();
        foreach (var (server, login) in Logins)
        {
            output.Add(login.Password);
            output.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.Username}:{login.Password}")));
            output.Add(DockerRegistries.AuthHeader(Entry(server, login.Username, login.Password)));
        }
        foreach (var pw in AllPasswords)
        {
            output.Add(pw);
            output.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(pw)));
            output.Add(Uri.EscapeDataString(pw));
        }
        return output.Where(x => x.Length > 0).Distinct().ToList();
    }

    [Fact]
    public async Task ThePasswordIsNowhere_NotInAnAnswerAnErrorAnOperationAnEventALogAnAuditEntryOrACommandOutput_TheStoreIsTheOnlyPlace()
    {
        await using var c = await Ctx.Start(new DockerHarnessOptions { Settings = s => s with { ComposeEnv = ["FAKE_COMPOSE_LOG", "FAKE_COMPOSE_DOWN_MARKER"] } });
        var h = c.H;
        var seen = new List<string>();
        async Task<DockerRes> Call(string method, string path, object? body = null)
        {
            var res = method switch
            {
                "get" => await c.Api.Get(path), "post" => await c.Api.Post(path, body), "put" => await c.Api.Put(path, body), _ => await c.Api.Del(path),
            };
            seen.Add($"{method} {path} {res.Status} {res.Body?.ToJsonString()}");
            return res;
        }
        string[] wrong = WrongPasswords;
        // adds: good, refused (wrong, unknown registry), duplicates, invalid
        await Call("post", "/admin/registries", new { server = CI.Server, username = CI.Username, password = CI.Password });
        await Call("post", "/admin/registries", new { server = CI.Server, username = CI.Username, password = CI.Password });
        await Call("post", "/admin/registries", new { server = GH.Server, username = GH.Username, password = wrong[0] });
        await Call("post", "/admin/registries", new { server = "other.example.org", username = "u", password = wrong[1] });
        await Call("post", "/admin/registries", new { server = GH.Server, username = GH.Username, password = wrong[3] + new string('x', 4082) });
        await Call("post", "/admin/registries", new { server = GH.Server, username = GH.Username, password = wrong[0] + "\u0007" });
        await Call("post", "/admin/registries", new { server = GH.Server, username = GH.Username, password = GH.Password });
        await Call("post", "/admin/registries", new { server = HUB.Server, username = HUB.Username, password = HUB.Password });
        // updates, tests, lists
        await Call("put", "/admin/registries/ghcr.io", new { password = wrong[0] });
        await Call("put", "/admin/registries/ghcr.io", new { password = GH.Password });
        await Call("post", "/admin/registries/ghcr.io/test");
        WriteStore(h, [(CI.Server, CI.Username, wrong[2]), (GH.Server, GH.Username, GH.Password), (HUB.Server, HUB.Username, HUB.Password)]);
        await Call("post", "/admin/registries/registry.example.com/test");
        await Call("get", "/admin/registries");
        // pulls with and without the right login, a compose up, the lists that show operations
        foreach (var image in new[] { "registry.example.com/team/app:1.0", "acme/private:2", "busybox:musl" })
        {
            var res = await Call("post", "/images/pull", new { image });
            await h.Service.WaitOperationAsync(res.Body!["operation"]!["id"]!.ToString());
        }
        var up = await Call("post", "/admin/stacks/analytics/up", new { });
        await h.Service.WaitOperationAsync(up.Body!["operation"]!["id"]!.ToString());
        await Call("get", "/operations");
        foreach (var id in new[] { "op-1", "op-2", "op-3", "op-4" }) await Call("get", $"/operations/{id}");
        // the commands (prompts answered, wrong and right)
        var registry = h.Services.GetRequiredService<ICliCommandRegistry>();
        foreach (var (line, answers) in new (string, Dictionary<string, string>)[]
        {
            ("docker login registry.example.com", new() { ["Username"] = "ci", ["Password"] = wrong[0] }),
            ("docker login registry.example.com", new() { ["Username"] = "ci", ["Password"] = CI.Password }),
            ("docker registries", new()),
        })
        {
            var r = await OutputCommands.StreamAsync(h.Client, registry, line, p => answers.GetValueOrDefault(p.GetProperty("message").GetString()!, ""));
            seen.Add($"{line} {r.ExitCode} {JsonSerializer.Serialize(r.Blocks)} {r.Text}");
        }
        var cmd = await h.Client.PostAsJsonAsync("/api/v1/qd/execute", DockerCommandTranscriptTests.Body(registry, "docker registries --json", 2));
        seen.Add(await cmd.Content.ReadAsStringAsync());
        await Call("del", "/admin/registries/ghcr.io");
        await Call("del", "/admin/registries/ghcr.io");

        var everything = string.Join('\n', [.. seen, JsonSerializer.Serialize(await h.AuditAsync()), JsonSerializer.Serialize(h.Events), string.Join('\n', h.Logs), JsonSerializer.Serialize(h.ComposeCalls())]);
        // the engine saw the passwords (it is the one that checks them): that is the control of this test
        Assert.Contains(CI.Password, JsonSerializer.Serialize(h.Engine.Requests));
        Assert.Contains(HUB.Password, File.ReadAllText(StorePath(h)));
        foreach (var needle in Needles()) Assert.False(everything.Contains(needle, StringComparison.Ordinal), $"found {needle[..Math.Min(8, needle.Length)]}… in the output");
    }

    [Fact]
    public void ThePasswordIsNowhere_NotInTheExpectedFilesOfTheScenarios_APasswordOfARequestBodyIsWrittenStars()
    {
        var expected = Path.Combine(FakeEngine.FixturesDir, "expected");
        var files = Directory.GetFiles(Path.Combine(expected, "rest")).ToDictionary(Path.GetFileName, File.ReadAllText);
        var texts = files.Values.Concat([File.ReadAllText(Path.Combine(expected, "commands.v1.jsonl")), File.ReadAllText(Path.Combine(expected, "commands.v2.jsonl"))]).ToList();
        Assert.True(files.Keys.Count(k => k!.StartsWith("registry-", StringComparison.Ordinal)) > 30);
        foreach (var needle in Needles())
            foreach (var text in texts) Assert.False(text.Contains(needle, StringComparison.Ordinal), $"found {needle[..Math.Min(8, needle.Length)]}… in an expected file");
        Assert.Contains("\\\"password\\\":\\\"***\\\"", JsonSerializer.Serialize(JsonNode.Parse(files["registry-add.json"])!["request"]!.ToString()).Replace("\\u0022", "\\\""));
    }
}

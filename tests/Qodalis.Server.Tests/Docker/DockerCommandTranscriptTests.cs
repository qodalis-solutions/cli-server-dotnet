using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using static Qodalis.Server.Tests.Docker.DockerRegistryFixtures;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The <c>/execute</c> answers of every command scenario of Node's <c>transcripts.ts</c> (output version 2 and 1) equal the
/// committed <c>expected/commands.v2.jsonl</c> and <c>commands.v1.jsonl</c> byte for byte, after the same normalisation as
/// Node's generator (the fake's socket written as <c>unix:///var/run/docker.sock</c>, the temporary compose folder as <c>/srv/</c>).
/// Each scenario runs on a fresh server on a unix socket, as an anonymous caller with <c>allowUnprotected</c> on (the refusal
/// scenarios turn it off).
/// </summary>
public sealed class DockerCommandTranscriptTests
{
    /// <param name="Line">The command line.</param>
    /// <param name="Settings">Changes to the settings.</param>
    /// <param name="SettingsJson">How the settings are written in the transcript's command text.</param>
    /// <param name="DeadHost">An extra host <c>remote</c> at a closed port.</param>
    /// <param name="Sessions">The terminal can run interactive sessions.</param>
    /// <param name="Setup">Prepares the harness before the command runs (compose folders).</param>
    /// <param name="Engine">Options of the fake engine (a created container that fails to start).</param>
    /// <param name="EngineJson">How the engine options are written in the transcript's command text.</param>
    public sealed record Scenario(string Line, Func<DockerSettings, DockerSettings>? Settings, string? SettingsJson, bool DeadHost, bool Sessions, Func<DockerHarness, Task>? Setup = null, FakeEngine.Options? Engine = null, string? EngineJson = null)
    {
        public string Text => Line + (SettingsJson != null ? $" {SettingsJson}" : "") + (DeadHost ? " [+ host remote: tcp://127.0.0.1:1]" : "") + (Sessions ? " [sessions]" : "") + (EngineJson != null ? $" [engine {EngineJson}]" : "");
    }

    /// <summary>A stack folder with a compose file under the harness's <c>/srv</c> (the fake compose CLI fails <c>up</c> of a <c>fail-*</c> project).</summary>
    public static Func<DockerHarness, Task> WithStack(string name, string content = "services:\n  web:\n    image: busybox:musl\n") => h =>
    {
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, name));
        File.WriteAllText(Path.Combine(h.ComposeRoot, name, "compose.yaml"), content);
        return Task.CompletedTask;
    };

    /// <summary>Creates a container through the plugin before the scenario (one operation: <c>priorOps = 1</c>); <c>privileged</c> lets it have powers.</summary>
    public static Func<DockerHarness, Task> Made(string specJson, bool privileged = false) => async h =>
    {
        var before = h.Settings;
        if (privileged) h.Settings = h.Settings with { AllowPrivileged = true };
        var op = await h.Service.CreateContainerAsync(null, new System.Text.Json.Nodes.JsonObject { ["spec"] = System.Text.Json.Nodes.JsonNode.Parse(specJson) });
        await h.Service.WaitOperationAsync(op.Id);
        h.Settings = before;
    };

    /// <summary>A compose file whose <c>config --format json</c> the fake CLI answers with this object (<c>@CWD@</c> is the stack's folder).</summary>
    public static string ComposeWith(string configJson) => $"services: {{}}\n# fake-config: {configJson}\n";

    private static readonly Func<DockerSettings, DockerSettings> Hide = s => s with { Hide = ["internal-*"] };
    private static readonly Func<DockerSettings, DockerSettings> Protect = s => s with { Protect = ["postgres*"] };

    /// <summary>The commands, in the order of the files.</summary>
    public static readonly Scenario[] Scenarios =
    [
        new("docker", null, null, false, false),
        new("docker hosts", null, null, false, false),
        new("docker hosts --json", null, null, false, false),
        new("docker hosts", null, null, true, false),
        new("docker ps", null, null, false, false),
        new("docker ps --all", null, null, false, false),
        new("docker ps --all --stack shop", null, null, false, false),
        new("docker ps --all --stack nothing", null, null, false, false),
        new("docker ps --all --json", null, null, false, false),
        new("docker ps --all", s => Protect(Hide(s)), "{\"hide\":[\"internal-*\"],\"protect\":[\"postgres*\"]}", false, false),
        new("docker ps", s => s with { AllowUnprotected = false }, "{\"allowUnprotected\":false}", false, false),
        new("docker stop web", s => s with { AllowUnprotected = false }, "{\"allowUnprotected\":false}", false, false),
        new("docker ps --host nope", null, null, false, false),
        new("docker inspect web", null, null, false, false),
        new("docker inspect worker", null, null, false, false),
        new("docker inspect scheduler --json", null, null, false, false),
        new("docker inspect aa11bb", null, null, false, false),
        new("docker inspect nope", null, null, false, false),
        new("docker inspect", null, null, false, false),
        new("docker inspect internal-agent", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker logs web", null, null, false, false),
        new("docker logs web --tail 2 --timestamps", null, null, false, false),
        new("docker logs web --since 10m --timestamps", null, null, false, false),
        new("docker logs toolbox --json", null, null, false, false),
        new("docker logs web --tail 0", null, null, false, false),
        new("docker logs web --since yesterday", null, null, false, false),
        new("docker logs web --follow", null, null, false, false),
        new("docker stats", null, null, false, false),
        new("docker stats web --json", null, null, false, false),
        new("docker stats cache", null, null, false, false),
        new("docker start worker", null, null, false, false),
        new("docker stop web db", null, null, false, false),
        new("docker restart db", null, null, false, false),
        new("docker kill web", null, null, false, false),
        new("docker pause web", null, null, false, false),
        new("docker unpause cache", null, null, false, false),
        new("docker start cache", null, null, false, false),
        new("docker stop nope worker", null, null, false, false),
        new("docker stop postgres-prod web", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker stop web", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker rm worker", null, null, false, false),
        new("docker rm worker --yes", null, null, false, false),
        new("docker rm web worker --yes", null, null, false, false),
        new("docker rm web --yes --force --volumes", null, null, false, false),
        new("docker rm postgres-prod --yes", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker exec web echo hi", null, null, false, false),
        new("docker exec web \"id -un\"", null, null, false, false),
        new("docker exec web \"sh -c 'exit 3'\"", null, null, false, false),
        new("docker exec worker ls", null, null, false, false),
        new("docker exec postgres-prod ls", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker exec web ls", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker exec --timeout 1 web \"sleep 60\"", null, null, false, false),
        new("docker exec web", null, null, false, false),
        new("docker exec web", null, null, false, true),
        new("docker exec web uname -a", null, null, false, false),
        new("docker exec web sh -c \"echo a; exit 3\"", null, null, false, false),
        new("docker exec web ls -la /", null, null, false, false),
        new("docker exec web echo --host remote", null, null, false, false),
        new("docker exec -u root web id -un", null, null, false, false),
        new("docker exec -it web sh -c \"echo hi\"", null, null, false, true),
        new("docker exec -it -u root web uname -a", null, null, false, true),
        new("docker exec -it web sh", null, null, false, true),
        new("docker exec -it --user root web \"bash -l\"", null, null, false, true),
        new("docker exec -it web sh", null, null, false, false),
        new("docker exec worker", null, null, false, true),
        new("docker exec web", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, true),
        new("docker images", null, null, false, false),
        new("docker images --json", null, null, false, false),
        new("docker pull busybox:musl", null, null, false, false),
        new("docker pull broken/image", null, null, false, false),
        new("docker pull nothing/here:1", null, null, false, false),
        new("docker pull", null, null, false, false),
        new("docker rmi busybox:musl", null, null, false, false),
        new("docker rmi busybox:musl --yes", null, null, false, false),
        new("docker rmi nginx:1.27 nothing:1 --yes", null, null, false, false),
        new("docker images prune --yes", null, null, false, false),
        new("docker images prune --all --yes", null, null, false, false),
        new("docker images prune", null, null, false, false),
        new("docker stacks", null, null, false, false),
        new("docker stacks --json", null, null, false, false),
        new("docker stacks show shop", null, null, false, false),
        new("docker stacks show jobs", null, null, false, false),
        new("docker stacks show nope", null, null, false, false),
        new("docker stacks start jobs", null, null, false, false),
        new("docker stacks up jobs", null, null, false, false),
        new("docker stacks stop shop", s => s with { Protect = ["db"] }, "{\"protect\":[\"db\"]}", false, false),
        new("docker stacks restart shop", null, null, false, false),
        new("docker stacks pull jobs", null, null, false, false),
        new("docker stacks down jobs --yes", null, null, false, false),
        new("docker stacks down jobs", null, null, false, false),
        new("docker stacks down shop --yes", s => s with { Protect = ["db"] }, "{\"protect\":[\"db\"]}", false, false),
        new("docker stacks down jobs --yes", s => s with { Protect = ["worker"] }, "{\"protect\":[\"worker\"]}", false, false),
        new("docker stacks down jobs --yes", s => s with { Hide = ["worker"] }, "{\"hide\":[\"worker\"]}", false, false),
        new("docker stacks --json", null, null, false, false),
        new("docker stacks show analytics", null, null, false, false),
        new("docker stacks up analytics", null, null, false, false),
        new("docker stacks up analytics --pull", null, null, false, false),
        new("docker compose up analytics", null, null, false, false),
        new("docker stacks up nofile", null, null, false, false),
        new("docker stacks up fail-demo", null, null, false, false, WithStack("fail-demo")),
        new("docker stacks up shop", s => s with { Protect = ["db"] }, "{\"protect\":[\"db\"]}", false, false),
        new("docker stacks up analytics", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker stacks up analytics", s => s with { ComposeCommand = "/nonexistent/docker compose" }, "{\"composeCommand\":\"/nonexistent/docker compose\"}", false, false),
        new("docker stacks down analytics --yes", null, null, false, false),
        new("docker stacks down shop --yes", null, null, false, false),
        new("docker stacks down shop --volumes --yes", null, null, false, false),
        new("docker stacks down shop --volumes", null, null, false, false),
        new("docker stacks down shop --yes", s => s with { Hide = ["cache"] }, "{\"hide\":[\"cache\"]}", false, false),
        new("docker stacks rm analytics --yes", null, null, false, false),
        new("docker stacks rm analytics", null, null, false, false),
        new("docker stacks rm shop --yes", null, null, false, false),
        new("docker stacks rm nofile --yes", null, null, false, false),
        new("docker volumes", null, null, false, false),
        new("docker volumes inspect shop_pgdata", null, null, false, false),
        new("docker volumes inspect nope", null, null, false, false),
        new("docker volumes create qd-vol --driver local", null, null, false, false),
        new("docker volumes rm old_data --yes", null, null, false, false),
        new("docker volumes rm shop_pgdata old_data --yes", null, null, false, false),
        new("docker volumes prune --yes", null, null, false, false),
        new("docker networks", null, null, false, false),
        new("docker networks inspect shop_default", null, null, false, false),
        new("docker networks create qd-net --internal --subnet 10.60.0.0/24", null, null, false, false),
        new("docker networks rm backnet --yes", null, null, false, false),
        new("docker networks rm bridge shop_default --yes", null, null, false, false),
        new("docker networks prune --yes", null, null, false, false),
        new("docker system", null, null, false, false),
        new("docker system info", null, null, false, false),
        new("docker system info --json", null, null, false, false),
        new("docker system df", null, null, false, false),
        new("docker system events", null, null, false, false),
        new("docker system events --since 1d", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker system events --since 5m", null, null, false, false),
        new("docker system events --since 5m", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker system events --since soon", null, null, false, false),
        new("docker system events --follow", null, null, false, false),
        new("docker run --name demo -p 8081:80 -e MODE=test --restart unless-stopped nginx:1.27", null, null, false, false),
        new("docker run --name demo2 nginx:1.27 nginx -g \"daemon off;\"", null, null, false, false),
        new("docker run -d --rm --name tmp alpine:3.20 echo hi", null, null, false, false),
        new("docker run --name nets --network shop_default --network-alias app --network backnet nginx:1.27", null, null, false, false),
        new("docker run --name vols -v data:/data -v /srv/data:/host:ro --tmpfs /scratch:size=64m nginx:1.27", s => s with { BindMounts = ["/srv"] }, "{\"bindMounts\":[\"/srv\"]}", false, false),
        new("docker run --name big -m 512m --memory-swap 1g --cpus 1.5 --cpu-shares 512 --pids-limit 200 --ulimit nofile=1024:2048 --shm-size 128m nginx:1.27", null, null, false, false),
        new("docker run --name checked --health-cmd \"curl -f http://localhost/\" --health-interval 30s --health-retries 3 --stop-signal SIGQUIT --stop-timeout 20 nginx:1.27", null, null, false, false),
        new("docker run --name quoted -e \"GREETING=hello world\" -l team=web --entrypoint sh alpine:3.20 -c \"echo $GREETING\"", null, null, false, false),
        new("docker run --pull never nginx:1.26", null, null, false, false),
        new("docker run --pull always --name fresh alpine:3.20", null, null, false, false),
        new("docker run --privileged nginx:1.27", null, null, false, false),
        new("docker run --name priv --privileged --cap-add NET_ADMIN --network host nginx:1.27", s => s with { AllowPrivileged = true }, "{\"allowPrivileged\":true}", false, false),
        new("docker run -v /etc:/host nginx:1.27", null, null, false, false),
        new("docker run -v /etc:/host nginx:1.27", s => s with { BindMounts = ["/srv"] }, "{\"bindMounts\":[\"/srv\"]}", false, false),
        new("docker run --name web nginx:1.27", null, null, false, false),
        new("docker run --name internal-x nginx:1.27", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker run --name boom nginx:1.27", null, null, false, false, Engine: new FakeEngine.Options { FailCreatedStart = true }, EngineJson: "{\"failCreatedStart\":true}"),
        new("docker create --name later -p 8082:80 nginx:1.27", null, null, false, false),
        new("docker create --name later --restart on-failure:3 -m 256m nginx:1.27", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker run nothing/here:1", null, null, false, false),
        new("docker run", null, null, false, false),
        new("docker run --bogus nginx:1.27", null, null, false, false),
        new("docker run -z nginx:1.27", null, null, false, false),
        new("docker run --env-file app.env nginx:1.27", null, null, false, false),
        new("docker run -m 1000 nginx:1.27", null, null, false, false),
        new("docker run -m lots nginx:1.27", null, null, false, false),
        new("docker run -p 99999:80 nginx:1.27", null, null, false, false),
        new("docker run --restart sometimes nginx:1.27", null, null, false, false),
        new("docker run --network-alias app nginx:1.27", null, null, false, false),
        new("docker run --network host --network backnet nginx:1.27", s => s with { AllowPrivileged = true }, "{\"allowPrivileged\":true}", false, false),
        new("docker run --name Bad_Name! nginx:1.27", null, null, false, false),
        new("docker run nginx:1.27", s => s with { AllowUnprotected = false }, "{\"allowUnprotected\":false}", false, false),
        new("docker --host nope run nginx:1.27", null, null, false, false),
        new("docker update --memory 512m --restart always toolbox", null, null, false, false),
        new("docker update toolbox --cpus 2 --pids-limit 50 --restart on-failure:5", null, null, false, false),
        new("docker update toolbox", null, null, false, false),
        new("docker update --memory 0 toolbox", null, null, false, false),
        new("docker update --name other toolbox", null, null, false, false),
        new("docker update --memory 512m postgres-prod", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker update --memory 512m web", null, null, false, false),
        new("docker update --memory 512m nope", null, null, false, false),
        new("docker update --memory 512m internal-agent", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker update --memory 1000 toolbox", null, null, false, false),
        new("docker update --memory 512m toolbox", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker update --memory 512m", null, null, false, false),
        new("docker update --memory 512m toolbox web", null, null, false, false),
        new("docker run -e \"API_KEY=••••••\" nginx:1.27", null, null, false, false),
        new("docker run --network container:internal-agent nginx:1.27", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker run -v prod_pgdata:/d nginx:1.27", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker run --name reader -v prod_pgdata:/d:ro nginx:1.27", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker update --memory 64m tmp", null, null, false, false, Made("""{"name":"tmp","image":"alpine:3.20","command":["sleep","60"],"autoRemove":true}""")),
        new("docker stacks up priv-demo", null, null, false, false, WithStack("priv-demo", ComposeWith("""{"name":"priv-demo","services":{"web":{"privileged":true}}}"""))),
        new("docker stacks up ok-demo", null, null, false, false, WithStack("ok-demo", ComposeWith("""{"name":"ok-demo","services":{"web":{}}}"""))),

        new("docker registries", null, null, false, false),
        new("docker registries", null, null, false, false, Setup: WithLogins("registry.example.com", "ghcr.io")),
        new("docker registries --json", null, null, false, false, Setup: WithLogins("registry.example.com", "ghcr.io")),
        new("docker login registry.example.com", null, null, false, false),
        new("docker login registry.example.com --username ci", null, null, false, false),
        new("docker login", null, null, false, false),
        new("docker login registry.example.com --password secret-on-the-line", null, null, false, false),
        new("docker login bad!host", null, null, false, false),
        new("docker login registry.example.com", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker logout registry.example.com --yes", null, null, false, false, Setup: WithLogins("registry.example.com")),
        new("docker logout registry.example.com", null, null, false, false, Setup: WithLogins("registry.example.com")),
        new("docker logout https://registry.example.com/v2/ -y", null, null, false, false, Setup: WithLogins("registry.example.com")),
        new("docker logout nope.example.com --yes", null, null, false, false),
        new("docker logout", null, null, false, false),
        new("docker logout registry.example.com --yes", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false, Setup: WithLogins("registry.example.com")),
        new("docker networks connect backnet toolbox", null, null, false, false),
        new("docker networks connect backnet toolbox --alias tb", null, null, false, false),
        new("docker networks connect bridge toolbox", null, null, false, false),
        new("docker networks connect host toolbox", null, null, false, false),
        new("docker networks connect backnet", null, null, false, false),
        new("docker networks connect backnet internal-agent", Hide, "{\"hide\":[\"internal-*\"]}", false, false),
        new("docker networks connect backnet postgres-prod", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker networks connect nope toolbox", null, null, false, false),
        new("docker networks connect lan toolbox", s => s with { AllowPrivileged = false }, "{\"allowPrivileged\":false}", false, false),
        new("docker networks connect lan toolbox", s => s with { AllowPrivileged = true }, "{\"allowPrivileged\":true}", false, false),
        new("docker networks connect backnet toolbox", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker networks disconnect shop_default web", null, null, false, false),
        new("docker networks disconnect shop_default web --force", null, null, false, false),
        new("docker networks disconnect shop_default", null, null, false, false),
        new("docker networks disconnect none web", null, null, false, false),
        new("docker networks disconnect shop_default web", s => s with { ReadOnly = true }, "{\"readOnly\":true}", false, false),
        new("docker stacks", s => s with { Protect = ["db"] }, "{\"protect\":[\"db\"]}", false, false),
        new("docker volumes inspect prod_pgdata", Protect, "{\"protect\":[\"postgres*\"]}", false, false),
        new("docker volumes inspect shop_pgdata", s => s with { Hide = ["db"] }, "{\"hide\":[\"db\"]}", false, false),
    ];

    private static readonly string[] BooleanFlags = ["--json", "--all", "--yes", "--force", "--volumes", "--internal", "--timestamps", "--follow", "--rm", "--privileged", "--init", "--no-healthcheck", "-d", "-P", "-t", "-i", "-it", "--read-only"];

    /// <summary>The body of <c>/execute</c> as the web terminal sends it: the sub-commands the registry knows become <c>chainCommands</c>.</summary>
    public static Dictionary<string, object?> Body(ICliCommandRegistry registry, string line, int? outputVersion, bool sessions = false)
    {
        var words = QdValueHelpers.SplitShellWords(line);
        var command = words[0];
        var chain = new List<string>();
        var positionals = new List<string>();
        var args = new Dictionary<string, object>();
        var processor = registry.FindProcessor(command);
        for (var i = 1; i < words.Count; i++)
        {
            var w = words[i];
            var flag = Regex.Match(w, @"^--?([A-Za-z][\w-]*)$");
            if (flag.Success)
            {
                var next = i + 1 < words.Count ? words[i + 1] : null;
                if (next != null && !Regex.IsMatch(next, "^--?[A-Za-z]") && !BooleanFlags.Contains(w)) args[flag.Groups[1].Value] = words[++i];
                else args[flag.Groups[1].Value] = true;
                continue;
            }
            var sub = positionals.Count == 0 ? CliCommandNames.Find(processor?.Processors, w) : null;
            if (sub != null)
            {
                chain.Add(w);
                processor = sub;
            }
            else positionals.Add(w);
        }
        var body = new Dictionary<string, object?>
        {
            ["command"] = command, ["chainCommands"] = chain, ["rawCommand"] = line,
            ["value"] = positionals.Count > 0 ? string.Join(' ', positionals) : null,
            ["positionals"] = positionals, ["args"] = args,
        };
        if (outputVersion != null) body["outputVersion"] = outputVersion;
        if (sessions) body["sessions"] = true;
        return body;
    }

    /// <summary>One transcript line: <c>{ command, exitCode, outputs }</c>, the answer as the server wrote it.</summary>
    public static async Task<string> RunAsync(Scenario scenario, int version)
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Unix = true, Settings = scenario.Settings, Engine = scenario.Engine });
        if (scenario.Setup != null) await scenario.Setup(h);
        if (scenario.DeadHost) h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:1" } } };
        var res = await h.Client.PostAsJsonAsync("/api/v1/qd/execute", Body(h.Services.GetRequiredService<ICliCommandRegistry>(), scenario.Line, version, scenario.Sessions));
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var exitCode = doc.RootElement.TryGetProperty("exitCode", out var e) ? e.GetInt32() : 0;
        var outputs = doc.RootElement.GetProperty("outputs").GetRawText();
        var text = $"{{\"command\":{JsonSerializer.Serialize(scenario.Text, DockerJson.Options)},\"exitCode\":{exitCode},\"outputs\":{outputs}}}";
        return DockerHarness.NormalizeEndpoint(text, h.Engine.Endpoint, h.ComposeRoot);
    }

    private static readonly Lazy<string[]> V2 = new(() => File.ReadAllLines(Path.Combine(FakeEngine.FixturesDir, "expected", "commands.v2.jsonl")));
    private static readonly Lazy<string[]> V1 = new(() => File.ReadAllLines(Path.Combine(FakeEngine.FixturesDir, "expected", "commands.v1.jsonl")));

    public static IEnumerable<object[]> Cases() =>
        Scenarios.SelectMany((s, i) => new[] { 2, 1 }.Select(v => new object[] { i, v }));

    [Fact]
    public void EveryScenarioHasALineInBothFiles()
    {
        Assert.Equal(Scenarios.Length, V2.Value.Length);
        Assert.Equal(Scenarios.Length, V1.Value.Length);
        for (var i = 0; i < Scenarios.Length; i++)
            foreach (var file in new[] { V2.Value, V1.Value })
                Assert.Equal(Scenarios[i].Text, JsonDocument.Parse(file[i]).RootElement.GetProperty("command").GetString());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheAnswer_EqualsTheCommittedLine_ByteForByte(int index, int version)
    {
        var scenario = Scenarios[index];
        var expected = (version == 2 ? V2 : V1).Value[index];
        var actual = await RunAsync(scenario, version);
        Assert.True(expected == actual, $"{scenario.Text} (v{version})\nexpected {expected}\nactual   {actual}");
    }

    [Fact]
    public void TheTranscripts_ContainNoSecretAndNoTemporaryPath()
    {
        var all = string.Join('\n', V2.Value) + string.Concat(Directory.GetFiles(Path.Combine(FakeEngine.FixturesDir, "expected", "rest")).Select(File.ReadAllText));
        foreach (var secret in new[] { "hunter2", "tok_live_12345", "s3cret", "prodpass", "very-secret" }) Assert.DoesNotContain(secret, all);
        Assert.DoesNotMatch(@"/tmp/|/var/folders/", all);
        Assert.DoesNotMatch(@"127\.0\.0\.1:\d{4,5}", all);
    }
}

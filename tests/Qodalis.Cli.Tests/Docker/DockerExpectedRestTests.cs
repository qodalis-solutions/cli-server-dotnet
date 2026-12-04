using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Docker;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// The REST answers for the fixtures are the committed <c>expected/rest/*.json</c> of Node (compared as parsed JSON): the same
/// scenarios as <c>transcripts.ts</c>, each on a fresh server on a unix socket, the address of the fake written as
/// <c>unix:///var/run/docker.sock</c> and the temporary folder as <c>/srv/</c>.
/// </summary>
public sealed class DockerExpectedRestTests
{
    private sealed record Scenario(string Name, string Method, string Path, string? Body = null, Func<DockerSettings, DockerSettings>? Settings = null, bool WaitOperation = false);

    private static readonly Func<DockerSettings, DockerSettings> Hide = s => s with { Hide = ["internal-*"] };
    private static readonly Func<DockerSettings, DockerSettings> Protect = s => s with { Protect = ["postgres*"] };

    private static readonly Scenario[] Scenarios =
    [
        new("hosts", "GET", "/hosts"), new("info", "GET", "/info"), new("df", "GET", "/df"),
        new("events", "GET", "/events", Settings: Hide), new("events-day", "GET", "/events?since=86400&limit=3"),
        new("containers", "GET", "/containers", Settings: s => Protect(Hide(s))), new("containers-running", "GET", "/containers?all=false&stack=jobs"),
        new("container-web", "GET", "/containers/web"), new("container-worker", "GET", "/containers/worker"), new("container-ambiguous", "GET", "/containers/aa11bb"),
        new("container-hidden", "GET", "/containers/internal-agent", Settings: Hide),
        new("logs-web", "GET", "/containers/web/logs"), new("logs-web-tail", "GET", "/containers/web/logs?tail=1&timestamps=false"), new("logs-toolbox", "GET", "/containers/toolbox/logs"),
        new("stats", "GET", "/stats"), new("images", "GET", "/images"), new("stacks", "GET", "/stacks"), new("stack-shop", "GET", "/stacks/shop"), new("stack-none", "GET", "/stacks/none"),
        new("volumes", "GET", "/volumes"), new("volume-old", "GET", "/volumes/old_data"),
        new("networks", "GET", "/networks", Settings: Hide), new("network-bridge", "GET", "/networks/bridge", Settings: Hide), new("operations-empty", "GET", "/operations"),
        new("container-stop", "POST", "/containers/web/stop"), new("container-start-running", "POST", "/containers/web/start"),
        new("container-protected", "POST", "/containers/postgres-prod/restart", Settings: Protect),
        new("container-read-only", "POST", "/containers/web/restart", Settings: s => s with { ReadOnly = true }),
        new("container-unpause-running", "POST", "/containers/web/unpause"),
        new("pull", "POST", "/images/pull", """{"image":"busybox:musl"}""", WaitOperation: true),
        new("pull-broken", "POST", "/images/pull", """{"image":"broken/image"}""", WaitOperation: true),
        new("pull-invalid", "POST", "/images/pull", "{}"),
        new("stack-restart", "POST", "/stacks/shop/restart", Settings: s => s with { Protect = ["db"] }),
        new("stack-pull", "POST", "/stacks/jobs/pull", WaitOperation: true),
        new("exec", "POST", "/exec/web", """{"command":["echo","hi"]}"""),
        new("exec-exit-code", "POST", "/exec/web", """{"command":["sh","-c","exit 3"]}"""),
        new("exec-timeout", "POST", "/exec/web", """{"command":["sleep","60"],"timeoutSeconds":1}"""),
        new("exec-invalid", "POST", "/exec/web", """{"command":[]}"""),
        new("container-rm", "DELETE", "/admin/containers/worker"), new("container-rm-running", "DELETE", "/admin/containers/web"),
        new("containers-prune", "POST", "/admin/containers/prune"), new("image-rm", "DELETE", "/admin/images/busybox:musl"),
        new("images-prune", "POST", "/admin/images/prune", """{"all":true}"""),
        new("volume-create", "POST", "/admin/volumes", """{"name":"qd-vol","labels":{"a":"b"}}"""), new("volume-rm-in-use", "DELETE", "/admin/volumes/shop_pgdata"),
        new("volumes-prune", "POST", "/admin/volumes/prune"),
        new("network-create", "POST", "/admin/networks", """{"name":"qd-net","internal":true,"subnet":"10.60.0.0/24"}"""), new("network-rm-builtin", "DELETE", "/admin/networks/bridge"),
        new("networks-prune", "POST", "/admin/networks/prune"),
        new("stack-down", "POST", "/admin/stacks/jobs/down"),
        new("stack-down-protected-stopped", "POST", "/admin/stacks/jobs/down", Settings: s => s with { Protect = ["worker"] }),
        new("stack-down-hidden", "POST", "/admin/stacks/shop/down", Settings: s => s with { Hide = ["cache"] }),
        new("unprotected-refused", "GET", "/containers", Settings: s => s with { AllowUnprotected = false }),
        new("unprotected-refused-write", "POST", "/containers/web/restart", Settings: s => s with { AllowUnprotected = false }),
        new("stats-too-many", "GET", $"/stats?ids={string.Join(',', Enumerable.Range(0, 101).Select(i => $"c{i}"))}"),
        new("stats-duplicates", "GET", "/stats?ids=web,aa11bb2,web"),
        new("stack-down-protected", "POST", "/admin/stacks/shop/down", Settings: s => s with { Protect = ["db"] }),
        new("unknown-host", "GET", "/containers?host=nope"),
    ];

    private static readonly string ExpectedDir = Path.Combine(FakeEngine.FixturesDir, "expected", "rest");

    public static IEnumerable<object[]> Names() => Scenarios.Select(s => new object[] { s.Name });

    [Fact]
    public void NoFileIsLeftOver_AndEveryScenarioHasOne() =>
        Assert.Equal(Scenarios.Select(s => $"{s.Name}.json").Order(StringComparer.Ordinal).ToList(), Directory.GetFiles(ExpectedDir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList()!);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task TheRestAnswer_EqualsTheCommittedFile(string name)
    {
        var s = Scenarios.Single(x => x.Name == name);
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Unix = true, Settings = s.Settings });
        var api = new DockerApi(h);
        var res = s.Method switch
        {
            "GET" => await api.Get(s.Path),
            "DELETE" => await api.Del(s.Path),
            _ => await api.Post(s.Path, s.Body == null ? null : JsonNode.Parse(s.Body)),
        };
        var entry = new JsonObject { ["request"] = $"{s.Method} {s.Path}{(s.Body != null ? $" {s.Body}" : "")}", ["status"] = res.Status, ["body"] = res.Body?.DeepClone() };
        if (s.WaitOperation)
        {
            await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-1"))["operation"]!["state"]!.ToString() != "running");
            entry["operation"] = (await api.Get("/operations/op-1"))["operation"]!.DeepClone();
        }
        var text = DockerHarness.NormalizeEndpoint(entry.ToJsonString(), h.Engine.Endpoint, h.ComposeRoot);
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(ExpectedDir, $"{name}.json")));
        Assert.True(J.Same(expected, JsonNode.Parse(text)), $"{name}\nexpected {expected!.ToJsonString()}\nactual   {text}");
    }
}

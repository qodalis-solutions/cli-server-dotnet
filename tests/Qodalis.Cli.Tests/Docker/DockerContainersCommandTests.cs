using Qodalis.Cli.Services;
using Qodalis.Cli.Plugin.Docker;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>The <c>docker run</c>, <c>create</c> and <c>update</c> commands (the last <c>describe</c> blocks of Node's <c>docker-containers.test.ts</c>).</summary>
public sealed class DockerContainersCommandTests
{
    private const string ToolboxId = "bed3af926db9996933a56c0724f164c7e7328e1c6a3c43c4fd2b4008085a92b9";

    /// <summary>A command line through <c>/execute</c> (output version 2 unless told otherwise): status, exit code and the outputs.</summary>
    public static async Task<(int Status, int ExitCode, JsonArray Outputs)> Execute(DockerHarness h, string line, string? token = null, int? version = 2)
    {
        var registry = h.Services.GetRequiredService<ICliCommandRegistry>();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qcli/execute") { Content = JsonContent.Create(DockerCommandTranscriptTests.Body(registry, line, version)) };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await h.Client.SendAsync(request);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync()) as JsonObject;
        return ((int)res.StatusCode, body?["exitCode"]?.GetValue<int>() ?? 0, body?["outputs"] as JsonArray ?? []);
    }

    private static string Value(JsonNode? block) => block?["value"] is JsonValue v && v.TryGetValue<string>(out var text) ? text :  block?["label"]?.GetValue<string>() ?? "";

    [Fact]
    public async Task Run_AProgressBlock_ThenCreatedNameShortIdState_TheOptionsEndUpInTheCreateCall()
    {
        await using var h = await DockerHarness.StartAsync();
        var res = await Execute(h, "docker run --name demo -p 8081:80 -e MODE=test -v data:/data --restart unless-stopped -m 64m nginx:1.27 nginx -g \"daemon off;\"");
        Assert.Equal(0, res.ExitCode);
        Assert.Equal(["progress", "text"], res.Outputs.Select(o => o!["type"]!.ToString()).ToList());
        Assert.Equal("success", res.Outputs[1]!["style"]!.ToString());
        Assert.Matches(new Regex(@"^Created demo \([0-9a-f]{12}\), running$"), Value(res.Outputs[1]));
        var body = h.Engine.Calls("POST", "/containers/create")[0].Body;
        CJ.AssertHas(body, """{"Image":"nginx:1.27","Env":["MODE=test"],"Cmd":["nginx","-g","daemon off;"],"HostConfig":{"Memory":67108864,"RestartPolicy":{"Name":"unless-stopped"},"Mounts":[{"Type":"volume","Source":"data","Target":"/data"}]}}""");
        Assert.Equal(["docker.container.create"], (await h.AuditAsync()).Select(a => a.Event).Where(e => e.StartsWith("docker.", StringComparison.Ordinal)).ToList());
    }

    [Fact]
    public async Task Create_DoesNotStart_RunPullNeverFailsWhenTheImageIsMissing_WithExitCode1()
    {
        await using var h = await DockerHarness.StartAsync();
        var created = await Execute(h, "docker create --name later nginx:1.27");
        Assert.Matches(new Regex(@"^Created later \([0-9a-f]{12}\), created$"), Value(created.Outputs[1]));
        Assert.Empty(h.Engine.Calls("POST", "/containers/").Where(r => r.Path.EndsWith("/start", StringComparison.Ordinal)));
        var failed = await Execute(h, "docker run --pull never nginx:1.26");
        Assert.Equal(1, failed.ExitCode);
        var last = failed.Outputs.Last()!;
        Assert.Equal(("error", "Error: image nginx:1.26 is not on host local"), (last["style"]!.ToString(), Value(last)));
    }

    [Fact]
    public async Task Run_AFailedStartEndsWithError_AndSaysTheContainerExists()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Engine = new FakeEngine.Options { FailCreatedStart = true } });
        var res = await Execute(h, "docker run --name boom nginx:1.27");
        Assert.Equal(1, res.ExitCode);
        var lines = res.Outputs.Select(Value).ToList();
        Assert.Contains("Error: driver failed programming", lines[^2]);
        Assert.Matches(new Regex(@"^The container boom \([0-9a-f]{12}\) exists, created\.$"), lines[^1]);
    }

    [Fact]
    public async Task Run_Errors_NoImage_UnknownOption_EnvFile_BadSizesAndPorts_TheSettingsRules_ReadOnly_UnknownHost()
    {
        await using var h = await DockerHarness.StartAsync();
        async Task<(int, string)> Error(string line, Func<DockerSettings, DockerSettings>? settings = null)
        {
            h.Settings = h.Settings with { BindMounts = [], AllowPrivileged = false, ReadOnly = false };
            if (settings != null) h.Settings = settings(h.Settings);
            var res = await Execute(h, line);
            return (res.ExitCode, Value(res.Outputs.LastOrDefault()));
        }
        Assert.Equal((1, "Error: name an image: docker run [options] <image> [command...]"), await Error("docker run"));
        Assert.Equal((1, "Error: unknown option --bogus"), await Error("docker create --bogus nginx"));
        Assert.Equal((1, "Error: --env-file is not supported"), await Error("docker run --env-file x nginx"));
        Assert.Equal((1, "Error: memory must be at least 6 MB"), await Error("docker run -m 1000 nginx"));
        Assert.Equal((1, "Error: invalid size big (use b, k, m or g, for example 512m)"), await Error("docker run -m big nginx"));
        Assert.Equal((1, "Error: invalid publish x"), await Error("docker run -p x nginx"));
        Assert.Equal((1, "Error: bind mounts are not allowed (see the bindMounts setting)"), await Error("docker run -v /etc:/h nginx:1.27"));
        Assert.Equal((1, "Error: bind mount /etc is outside the allowed folders"), await Error("docker run -v /etc:/h nginx:1.27", s => s with { BindMounts = ["/srv"] }));
        Assert.Equal((1, "Error: privileged needs the allowPrivileged setting"), await Error("docker run --privileged nginx:1.27"));
        Assert.Equal((1, "Error: a container named web already exists"), await Error("docker run --name web nginx:1.27"));
        Assert.Equal((1, "Error: the Docker plugin is read-only"), await Error("docker run nginx:1.27", s => s with { ReadOnly = true }));
        Assert.Equal((1, "Error: unknown Docker host: nope"), await Error("docker --host nope run nginx:1.27"));
        Assert.Equal((1, "Error: networks cannot be set with network mode host"), await Error("docker run --network host --network backnet nginx:1.27", s => s with { AllowPrivileged = true }));
        Assert.Empty(h.Engine.Calls("POST", "/containers/create"));
    }

    [Fact]
    public async Task Update_AnInPlaceEditOfTheListedOptions_AnythingElseIsAnUnknownOption_RemovingALimitIsRefused()
    {
        await using var h = await DockerHarness.StartAsync();
        var res = await Execute(h, "docker update --memory 512m --restart on-failure:5 --cpus 2 --pids-limit 50 toolbox");
        Assert.Equal(0, res.ExitCode);
        Assert.Matches(new Regex(@"^Updated toolbox \(bed3af926db9\), running$"), Value(res.Outputs.Last()));
        J.Eq("""{"RestartPolicy":{"Name":"on-failure","MaximumRetryCount":5},"Memory":536870912,"NanoCpus":2000000000,"PidsLimit":50}""", h.Engine.Calls("POST", $"/containers/{ToolboxId}/update")[0].Body);
        async Task<string> Err(string line) => Value((await Execute(h, line)).Outputs.Last());
        Assert.Equal("Error: unknown option --name", await Err("docker update --name x toolbox"));
        Assert.Equal("Error: nothing to update: give at least one option (--restart, --memory, --cpus, ...)", await Err("docker update toolbox"));
        Assert.Equal("Error: name a container: docker update [options] <container>", await Err("docker update --memory 512m"));
        Assert.Equal("Error: docker update takes one container", await Err("docker update --memory 512m toolbox web"));
        Assert.Contains("cannot be applied in place", await Err("docker update --memory 0 toolbox"));
        Assert.Equal("Error: container web belongs to stack shop; change the stack's compose file", await Err("docker update --memory 512m web"));
        Assert.Equal("Error: no such container: nope", await Err("docker update --memory 512m nope"));
        Assert.Equal("Error: memory must be at least 6 MB", await Err("docker update --memory 1000 toolbox"));
        Assert.Empty(h.Engine.Calls("POST", "/containers/create"));
    }

    [Fact]
    public async Task V1ClientsSeeTheSameLinesAsText()
    {
        await using var h = await DockerHarness.StartAsync();
        var text = (await ConfigCommands.PlainAsync(h.Client, h.Services.GetRequiredService<ICliCommandRegistry>(), "docker run --name v1 nginx:1.27", null)).Text;
        Assert.Matches(new Regex(@"Created v1 \([0-9a-f]{12}\), running"), text);
    }

    [Fact]
    public async Task AContainerTheCommandCreatedCanBeRemovedAgain_AndItsOperationShowsInTheList()
    {
        await using var h = await DockerHarness.StartAsync();
        await Execute(h, "docker create --name gone nginx:1.27");
        Assert.Equal(0, (await Execute(h, "docker rm gone --yes")).ExitCode);
        Assert.Single(h.Engine.Calls("DELETE", "/containers/"));
        var kinds = (await new DockerApi(h).Get("/operations"))["operations"]!.AsArray().Select(o => o!["kind"]!.ToString()).ToList();
        Assert.Equal(["container-create"], kinds);
    }
}

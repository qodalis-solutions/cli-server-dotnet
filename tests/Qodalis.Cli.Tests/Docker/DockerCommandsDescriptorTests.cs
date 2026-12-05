using System.Net;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// <c>GET /api/v1/qcli/commands</c> with the Docker plugin mounted: the sub-command tree and the examples are those of the
/// Node plugin (<c>plugins/docker/commands.ts</c>), since the terminal's help is built from this answer.
/// </summary>
public sealed class DockerCommandsDescriptorTests
{
    private static readonly string[] Actions = ["start", "stop", "restart", "kill", "pause", "unpause"];

    private static string Tree(JsonNode command)
    {
        var subs = command["processors"]?.AsArray() ?? [];
        var name = command["command"]!.GetValue<string>();
        return subs.Count == 0 ? name : $"{name}({string.Join(",", subs.Select(s => Tree(s!)))})";
    }

    private static void Collect(JsonNode command, string path, Dictionary<string, string> found)
    {
        var here = $"{path} {command["command"]!.GetValue<string>()}".Trim();
        var examples = command["examples"]?.AsArray();
        if (examples is { Count: > 0 })
            found[here] = string.Join(" | ", examples.Select(e => e!["command"]!.GetValue<string>() + " => " + (e["description"]?.GetValue<string>() ?? "")));
        foreach (var sub in command["processors"]?.AsArray() ?? [])
            Collect(sub!, here, found);
    }

    private static async Task<JsonNode> DockerRoot(DockerHarness h)
    {
        var res = await h.Client.GetAsync("/api/v1/qcli/commands");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var all = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsArray();
        return all.First(c => c!["command"]!.GetValue<string>() == "docker")!;
    }

    [Fact]
    public async Task Commands_ListsDocker_WithTheSubCommandTreeOfNode()
    {
        await using var h = await DockerHarness.StartAsync();
        var root = await DockerRoot(h);
        Assert.Equal(
            "docker(hosts,ps,inspect,logs,stats,start,stop,restart,kill,pause,unpause,rm,exec,run,create,update,images(prune),pull,rmi," +
            "stacks(show,up,start,stop,restart,pull,down,rm),volumes(inspect,create,rm,prune),networks(inspect,create,connect,disconnect,rm,prune),registries,login,logout," +
            "system(info,df,events))",
            Tree(root));
    }

    [Fact]
    public async Task Commands_CarryTheExamplesOfNode()
    {
        await using var h = await DockerHarness.StartAsync();
        var found = new Dictionary<string, string>();
        Collect(await DockerRoot(h), "", found);

        var expected = new Dictionary<string, string>
        {
            ["docker ps"] = "docker ps --all --stack shop => Every container of the stack shop",
            ["docker logs"] = "docker logs web --tail 50 --since 10m => The last 50 lines of the last ten minutes",
            ["docker exec"] =
                "docker exec web nginx -t => Run a command" +
                " | docker exec db ls -la /var/lib => Everything after the container is the command, flags included" +
                " | docker exec -u root web sh -c \"echo a; exit 3\" => Options go before the container" +
                " | docker exec -it web => An interactive shell in the container",
            ["docker run"] =
                "docker run --name web -p 8080:80 nginx:1.27 => Start nginx on port 8080" +
                " | docker run --name db -e POSTGRES_PASSWORD=secret -v pgdata:/var/lib/postgresql/data --restart unless-stopped postgres:17 => " +
                " | docker run --rm alpine:3.20 echo hello => Everything after the image is the command",
            ["docker create"] = "docker create --name web -p 8080:80 nginx:1.27 => ",
            ["docker update"] = "docker update --memory 512m --cpus 1.5 web =>  | docker update --restart on-failure:3 worker => ",
            ["docker pull"] = "docker pull busybox:musl => ",
            ["docker stacks up"] = "docker stacks up shop --pull => ",
        };
        foreach (var a in Actions) expected[$"docker {a}"] = $"docker {a} web db => ";
        Assert.Equal(expected.OrderBy(k => k.Key), found.OrderBy(k => k.Key));
    }
}

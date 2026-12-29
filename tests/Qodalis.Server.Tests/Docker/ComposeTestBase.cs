using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The shared parts of the compose tests (the helpers at the top of Node's <c>docker-compose*.test.ts</c>): harnesses and folders that are cleaned up, stack folders, operations, a test compose CLI and commands.</summary>
public abstract class ComposeTestBase : IAsyncLifetime
{
    private readonly List<DockerHarness> _harnesses = [];
    private readonly List<Func<Task>> _cleanups = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        for (var i = _cleanups.Count - 1; i >= 0; i--) await _cleanups[i]();
        foreach (var h in _harnesses) await h.DisposeAsync();
    }

    protected void OnDispose(Action cleanup) => _cleanups.Add(() =>
    {
        cleanup();
        return Task.CompletedTask;
    });

    protected async Task<(DockerHarness H, DockerApi Api)> Start(DockerHarnessOptions? options = null)
    {
        var h = await DockerHarness.StartAsync(options);
        _harnesses.Add(h);
        return (h, new DockerApi(h));
    }

    protected static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings, bool unix = false, TimeSpan? composeTimeout = null, TimeSpan? composeDownTimeout = null) =>
        new() { Settings = settings, Unix = unix, ComposeTimeout = composeTimeout, ComposeDownTimeout = composeDownTimeout };

    /// <summary>A real (link-free) temporary folder.</summary>
    protected string Folder()
    {
        var dir = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-cmp-").FullName)!;
        OnDispose(() =>
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        });
        return dir;
    }

    protected static string StackFile(string root, string name, string file = "compose.yaml", string content = "services: {}\n")
    {
        Directory.CreateDirectory(Path.Combine(root, name));
        File.WriteAllText(Path.Combine(root, name, file), content);
        return Path.Combine(root, name, file);
    }

    protected static async Task<JsonNode> WaitOp(DockerApi api, string id)
    {
        await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{id}"))["operation"]!["state"]!.ToString() != "running", 30000);
        return (await api.Get($"/operations/{id}"))["operation"]!;
    }

    /// <summary><c>up</c> runs the checked configuration from a private temp file, with the stack's folder as project directory (the compose file's own folder) and no .env.</summary>
    protected static void AssertUp(IReadOnlyList<string> own, string project, string file, params string[] tail)
    {
        Assert.Equal(7 + tail.Length, own.Count);
        Assert.Equal($"--project-name={project}", own[0]);
        Assert.Matches(@"plugin-data/docker/tmp/c-[^/]+/compose\.json$", own[1]);
        Assert.StartsWith("--file=", own[1], StringComparison.Ordinal);
        Assert.Equal([$"--project-directory={Path.GetDirectoryName(file)}", "--env-file=/dev/null", "up", "-d", "--remove-orphans", .. tail], own.Skip(2).ToList());
    }

    protected static List<ComposeCall> UpCalls(DockerHarness h) => h.ComposeCalls().Where(c => c.Has("up")).ToList();

    protected static List<ComposeCall> NonVersionCalls(DockerHarness h) => h.ComposeCalls().Where(c => !c.Has("version")).ToList();

    /// <summary>A compose CLI of the tests: answers <c>version</c>, and runs <paramref name="body"/> for every other call.</summary>
    protected string Cli(string body, string name = "compose-cli")
    {
        var path = Path.Combine(Folder(), name);
        File.WriteAllText(path, $"#!/bin/sh\ncase \"$*\" in *version*) echo v5.7.1; exit 0;; esac\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }

    protected static void MakeExecutable(string path) =>
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

    /// <summary>A command line through <c>/execute</c> (output version 2): the exit code and the outputs.</summary>
    protected static async Task<(int ExitCode, JsonArray Outputs)> Command(DockerHarness h, string line)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute")
        {
            Content = JsonContent.Create(DockerCommandTranscriptTests.Body(h.Services.GetRequiredService<ICliCommandRegistry>(), line, 2)),
        };
        var res = await h.Client.SendAsync(request);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync()) as JsonObject;
        return (body?["exitCode"]?.GetValue<int>() ?? 0, body?["outputs"] as JsonArray ?? []);
    }

    protected static string Text(JsonArray outputs) => outputs.ToJsonString();

    protected static string Escape(string text) => System.Text.RegularExpressions.Regex.Escape(text);

    protected static IReadOnlyList<string> Strings(JsonNode? array) => J.Strings(array);
}

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Docker;
using Qodalis.Cli.Plugin.Users;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Docker;

public sealed class DockerHarnessOptions
{
    /// <summary>Changes the settings the harness starts with (endpoint of the fake, defaults of Node's harness).</summary>
    public Func<DockerSettings, DockerSettings>? Settings { get; init; }

    public FakeEngine.Options? Engine { get; init; }

    /// <summary>Serve the fake on a unix socket in a temporary folder.</summary>
    public bool Unix { get; init; }

    /// <summary>Protect the server (the users plugin: sign-in); default false, as Node's unprotected server.</summary>
    public bool Protect { get; init; }

    /// <summary>Turn the server's MCP endpoint on.</summary>
    public bool Mcp { get; init; }

    public Action<UsersModuleOptions>? Users { get; init; }

    /// <summary>A pull that receives nothing for this long fails (default 120 s).</summary>
    public TimeSpan? PullSilence { get; init; }
}

/// <summary>
/// A server with the Docker plugin on a fake Engine API (the port of Node's <c>docker-test-helpers.ts</c>): the settings
/// are those of <see cref="Settings"/> (changeable while the host runs, they are read on every call), the clock is
/// <see cref="FakeEngine.FixtureNow"/>, operation ids are <c>op-1</c>, <c>op-2</c>..., the stats gap is zero and the
/// compose file of the fixtures' stack <c>shop</c> is read through the plugin's hook whatever the path.
/// </summary>
public sealed class DockerHarness : IAsyncDisposable
{
    public const string Api = "/api/v1/qcli/docker";

    private readonly string? _dir;
    private readonly ConcurrentQueue<CliEvent> _events = new();

    private DockerHarness(UsersTestHost users, FakeEngine engine, string? dir, string composeRoot, DockerSettings settings)
    {
        Users = users;
        Engine = engine;
        _dir = dir;
        ComposeRoot = composeRoot;
        Settings = settings;
    }

    /// <summary>The folder that stands for the fixtures' <c>/srv</c> (the compose file of <c>shop</c> is under it; it is the default <c>composeRoots</c>).</summary>
    public string ComposeRoot { get; }

    public UsersTestHost Users { get; }
    public FakeEngine Engine { get; }
    public HttpClient Client => Users.Client;
    public IServiceProvider Services => Users.Host.Services;
    public DockerService Service => Services.GetRequiredService<DockerService>();

    /// <summary>The settings the plugin reads on every call: replace them to change the plugin's behaviour.</summary>
    public DockerSettings Settings { get; set; }

    /// <summary>The events published on the server's bus.</summary>
    public IReadOnlyCollection<CliEvent> Events => _events;

    public static async Task<DockerHarness> StartAsync(DockerHarnessOptions? options = null)
    {
        options ??= new DockerHarnessOptions();
        var dir = options.Unix ? Directory.CreateTempSubdirectory("qd-").FullName : null;
        // The fixtures' /srv is a real folder here, so the compose file can be read (it must be under a composeRoot)
        var composeRoot = Directory.CreateTempSubdirectory("qd-srv-").FullName;
        Directory.CreateDirectory(Path.Combine(composeRoot, "shop"));
        File.Copy(Path.Combine(FakeEngine.FixturesDir, "compose", "shop.yml"), Path.Combine(composeRoot, "shop", "docker-compose.yml"));
        var e = options.Engine;
        var engine = await new FakeEngine(new FakeEngine.Options
        {
            SocketPath = dir != null ? Path.Combine(dir, "e.sock") : e?.SocketPath,
            Hang = e?.Hang,
            OldVolumePrune = e?.OldVolumePrune ?? false,
            ComposeRoot = composeRoot,
            ConfigFilesLabel = e?.ConfigFilesLabel,
            ContainerOverrides = e?.ContainerOverrides,
            ExecRunningPolls = e?.ExecRunningPolls ?? 0,
            ExecStartDelayMs = e?.ExecStartDelayMs ?? 0,
            PullDrops = e?.PullDrops ?? false,
            PullSilent = e?.PullSilent ?? false,
            LongLogLine = e?.LongLogLine ?? 0,
            CloneRunning = e?.CloneRunning ?? 0,
            StatsDelayMs = e?.StatsDelayMs ?? 0,
        }).ListenAsync();
        // The tests run as an anonymous caller unless they say otherwise (allowUnprotected: false)
        var settings = new DockerSettings { Endpoint = engine.Endpoint, AllowUnprotected = true, ComposeRoots = [composeRoot] };
        if (options.Settings != null) settings = options.Settings(settings);
        var counter = 0;
        DockerHarness? harness = null;
        var users = await UsersTestHost.StartAsync(
            o =>
            {
                o.ProtectServer = options.Protect;
                options.Users?.Invoke(o);
            },
            configureCli: cli =>
            {
                if (options.Mcp) cli.AddMcp();
                cli.AddDocker(o =>
                {
                    o.Settings = () => harness!.Settings;
                    o.Now = () => FakeEngine.FixtureNow;
                    o.NewId = () => $"op-{Interlocked.Increment(ref counter)}";
                    o.StatsGap = TimeSpan.Zero;
                    if (options.PullSilence != null) o.PullSilence = options.PullSilence;
                });
            });
        harness = new DockerHarness(users, engine, dir, composeRoot, settings);
        users.Host.Services.GetRequiredService<ICliEventBus>().Subscribe("*", (e, _) =>
        {
            harness._events.Enqueue(e);
            return Task.CompletedTask;
        });
        return harness;
    }

    /// <summary>The audit entries recorded so far (oldest first).</summary>
    public async Task<List<AuditEntry>> AuditAsync()
    {
        var entries = await Services.GetRequiredService<IAuditStore>().GetEntriesAsync();
        entries.Reverse();
        return entries;
    }

    public async Task<(int Status, JsonElement Body)> GetJsonAsync(string path)
    {
        var res = await Client.GetAsync(path);
        return ((int)res.StatusCode, await UsersTestHost.ReadJsonAsync(res));
    }

    /// <summary>Waits until <paramref name="condition"/> holds (polling), or fails after <paramref name="timeout"/>.</summary>
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("timeout");
            await Task.Delay(10);
        }
    }

    /// <summary>The address of a unix-socket fake, as the expected files show it.</summary>
    public static string NormalizeEndpoint(string text, string endpoint, string? composeRoot = null)
    {
        var normalized = text.Replace(endpoint["unix://".Length..], "/var/run/docker.sock");
        return composeRoot == null ? normalized : normalized.Replace($"{composeRoot}/", "/srv/");
    }

    public async ValueTask DisposeAsync()
    {
        await Users.DisposeAsync();
        await Engine.DisposeAsync();
        if (_dir != null && Directory.Exists(_dir)) Directory.Delete(_dir, true);
        if (Directory.Exists(ComposeRoot)) Directory.Delete(ComposeRoot, true);
    }
}

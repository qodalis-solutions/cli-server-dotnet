using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Docker;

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

    /// <summary>Add the flows plugin (its step <c>docker.container</c> is collected from the Docker plugin).</summary>
    public bool Flows { get; init; }

    public Action<UsersModuleOptions>? Users { get; init; }

    /// <summary>Use the server's real events socket manager (default: a stand-in that sends nothing).</summary>
    public bool RealEventSockets { get; init; }

    /// <summary>A pull that receives nothing for this long fails (default 120 s).</summary>
    public TimeSpan? PullSilence { get; init; }

    /// <summary>The time limits of compose <c>up</c> and <c>down</c> (default: the setting, 120 s).</summary>
    public TimeSpan? ComposeTimeout { get; init; }

    public TimeSpan? ComposeDownTimeout { get; init; }

    /// <summary>Start the stats sampler with the host (default false: the tests call <c>SampleTickAsync</c> themselves).</summary>
    public bool Sampler { get; init; }

    /// <summary>The service's clock (default: <see cref="FakeEngine.FixtureNow"/>).</summary>
    public Func<DateTimeOffset>? Now { get; init; }

    /// <summary>Do not give the plugin a data folder (the private compose files then use a fresh folder under the system temporary folder; the logins are kept in memory).</summary>
    public bool NoDataDir { get; init; }
}

/// <summary>One call the fake compose CLI received: its working folder, arguments and the variables of its environment it logs.</summary>
public sealed class ComposeCall
{
    public string Cwd { get; set; } = "";
    public List<string> Args { get; } = [];
    public Dictionary<string, string> Env { get; } = [];

    /// <summary>The other <c>&lt;key&gt;=&lt;value&gt;</c> lines of the call (<c>up-file-mode</c>, <c>docker-config-content</c>, ...).</summary>
    public Dictionary<string, string> Records { get; } = [];

    public bool Has(string word) => Args.Contains(word);

    /// <summary>The arguments without the leading <c>--host &lt;engine&gt;</c> the tests' TCP (or temporary unix) host adds.</summary>
    public List<string> Own => Args.Count > 1 && Args[0] == "--host" ? Args.Skip(2).ToList() : Args;
}

/// <summary>
/// A server with the Docker plugin on a fake Engine API (the port of Node's <c>docker-test-helpers.ts</c>): the settings
/// are those of <see cref="Settings"/> (changeable while the host runs, they are read on every call), the clock is
/// <see cref="FakeEngine.FixtureNow"/>, operation ids are <c>op-1</c>, <c>op-2</c>..., the stats gap is zero and the
/// compose file of the fixtures' stack <c>shop</c> is read through the plugin's hook whatever the path.
/// </summary>
public sealed class DockerHarness : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/docker";

    private readonly string? _dir;
    private readonly ConcurrentQueue<QdEvent> _events = new();

    /// <summary>The fake compose CLI of the fixtures (a shell script that records its calls).</summary>
    public static readonly string FakeCompose = Path.Combine(FakeEngine.FixturesDir, "compose", "fake-compose.sh");

    private readonly string _composeLog;

    private DockerHarness(UsersTestHost users, FakeEngine engine, string? dir, string composeRoot, DockerSettings settings, string composeLog, string dataDir, CapturingLoggerProvider logs)
    {
        _logs = logs;
        DataDir = dataDir;
        _composeLog = composeLog;
        Users = users;
        Engine = engine;
        _dir = dir;
        ComposeRoot = composeRoot;
        Settings = settings;
    }

    /// <summary>The folder that stands for the fixtures' <c>/srv</c> (the compose file of <c>shop</c> is under it; it is the default <c>composeRoots</c>).</summary>
    public string ComposeRoot { get; }

    /// <summary>The server's data folder (the plugin's own is <c>&lt;DataDir&gt;/plugin-data/docker</c>, the private compose files are under its <c>tmp/</c>); outside the compose root.</summary>
    public string DataDir { get; }

    public UsersTestHost Users { get; }
    public FakeEngine Engine { get; }
    public HttpClient Client => Users.Client;
    public IServiceProvider Services => Users.Host.Services;
    public DockerService Service => Services.GetRequiredService<DockerService>();

    /// <summary>
    /// The server's environment as the compose CLI may be given it: these values, else the process's. Each harness has its
    /// own (the tests run in parallel, so they cannot share the process's); it starts with the log and marker of the fake compose CLI.
    /// </summary>
    public ConcurrentDictionary<string, string> Env { get; } = new();

    /// <summary>The calls the fake compose CLI received (<c>fixtures/compose/fake-compose.sh</c>), oldest first.</summary>
    public List<ComposeCall> ComposeCalls()
    {
        if (!File.Exists(_composeLog)) return [];
        var calls = new List<ComposeCall>();
        foreach (var block in File.ReadAllText(_composeLog).Split("--- call\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var call = new ComposeCall();
            foreach (var line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("cwd=", StringComparison.Ordinal)) call.Cwd = line[4..];
                else if (line.StartsWith("arg=", StringComparison.Ordinal)) call.Args.Add(line[4..]);
                else if (line.StartsWith("env.", StringComparison.Ordinal))
                {
                    var eq = line.IndexOf('=');
                    call.Env[line[4..eq]] = line[(eq + 1)..];
                }
                else if (line.Contains('='))
                {
                    var eq = line.IndexOf('=');
                    call.Records[line[..eq]] = line[(eq + 1)..];
                }
            }
            calls.Add(call);
        }
        return calls;
    }

    /// <summary>The settings the plugin reads on every call: replace them to change the plugin's behaviour.</summary>
    public DockerSettings Settings { get; set; }

    /// <summary>What the plugin logged (its warnings), oldest first.</summary>
    public IReadOnlyCollection<string> Logs => _logs.Messages;

    private readonly CapturingLoggerProvider _logs;

    /// <summary>The events published on the server's bus.</summary>
    public IReadOnlyCollection<QdEvent> Events => _events;

    public static async Task<DockerHarness> StartAsync(DockerHarnessOptions? options = null)
    {
        options ??= new DockerHarnessOptions();
        var dir = options.Unix ? Directory.CreateTempSubdirectory("qd-").FullName : null;
        // The fixtures' /srv is a real folder here, so the compose file can be read (it must be under a composeRoot)
        var composeRoot = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-srv-").FullName)!;
        Directory.CreateDirectory(Path.Combine(composeRoot, "shop"));
        File.Copy(Path.Combine(FakeEngine.FixturesDir, "compose", "shop.yml"), Path.Combine(composeRoot, "shop", "docker-compose.yml"));
        // a folder with a compose file and no containers: the stack `analytics`, listed as down
        Directory.CreateDirectory(Path.Combine(composeRoot, "analytics"));
        File.Copy(Path.Combine(FakeEngine.FixturesDir, "compose", "analytics.yml"), Path.Combine(composeRoot, "analytics", "compose.yaml"));
        var dataDir = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-data-").FullName)!;
        var pluginDataDir = Path.Combine(dataDir, "plugin-data", "docker");
        Directory.CreateDirectory(pluginDataDir);
        var composeLog = Path.Combine(composeRoot, ".compose-calls.log");
        var composeMarker = Path.Combine(composeRoot, ".compose-down");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FakeCompose, File.GetUnixFileMode(FakeCompose) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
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
            ExecStartGate = e?.ExecStartGate,
            PullDrops = e?.PullDrops ?? false,
            PullSilent = e?.PullSilent ?? false,
            LongLogLine = e?.LongLogLine ?? 0,
            CloneRunning = e?.CloneRunning ?? 0,
            StatsDelayMs = e?.StatsDelayMs ?? 0,
            ComposeDownMarker = composeMarker,
            FailCreatedStart = e?.FailCreatedStart ?? false,
            FailRequests = e?.FailRequests,
        }).ListenAsync();
        // The tests run as an anonymous caller unless they say otherwise (allowUnprotected: false)
        var settings = new DockerSettings
        {
            Endpoint = engine.Endpoint, AllowUnprotected = true, ComposeRoots = [composeRoot],
            ComposeCommand = FakeCompose, ComposeTimeoutSeconds = 900, ComposeHosts = ["local"], ComposeEnv = ["FAKE_COMPOSE_LOG", "FAKE_COMPOSE_DOWN_MARKER", "FAKE_COMPOSE_GATE"],
        };
        if (options.Settings != null) settings = options.Settings(settings);
        var suffixes = 0;
        DockerHarness? harness = null;
        var logs = new CapturingLoggerProvider();
        var users = await UsersTestHost.StartAsync(
            o =>
            {
                o.ProtectServer = options.Protect;
                options.Users?.Invoke(o);
            },
            configureServices: services => services.AddLogging(b => b.AddProvider(logs)),
            realEventSockets: options.RealEventSockets,
            configureQd: qd =>
            {
                if (options.Mcp) qd.AddMcp();
                if (options.Flows) qd.AddFlows(f => f.WorkerIntervalMs = 20);
                qd.AddDocker(o =>
                {
                    o.Settings = () => harness?.Settings ?? settings; // the host starts (and the sampler reads the settings) before the harness exists
                    o.DataDir = options.NoDataDir ? null : pluginDataDir;
                    o.ServerDataDir = options.NoDataDir ? null : dataDir;
                    o.Now = options.Now ?? (() => FakeEngine.FixtureNow);
                    o.Sampler = options.Sampler;
                    o.NewId = () => $"op-{harness!.NextOperationNumber()}";
                    o.ProgressTickMs = 0;
                    o.Suffix = () => Interlocked.Increment(ref suffixes).ToString("x").PadLeft(6, '0');
                    o.StatsGap = TimeSpan.Zero;
                    if (options.PullSilence != null) o.PullSilence = options.PullSilence;
                    o.ComposeTimeout = options.ComposeTimeout;
                    o.ComposeDownTimeout = options.ComposeDownTimeout;
                    o.Environment = name => harness!.Env.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name);
                });
            });
        harness = new DockerHarness(users, engine, dir, composeRoot, settings, composeLog, dataDir, logs);
        harness.Env["FAKE_COMPOSE_LOG"] = composeLog;
        harness.Env["FAKE_COMPOSE_DOWN_MARKER"] = composeMarker;
        users.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("*", (e, _) =>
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
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 30000)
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
        return composeRoot == null ? normalized : normalized.Replace($"{composeRoot}/", "/srv/").Replace($"{composeRoot}\"", "/srv\"");
    }

    private int _operations;

    private int NextOperationNumber() => Interlocked.Increment(ref _operations);

    private string GateFile => Path.Combine(ComposeRoot, ".operations-released");

    /// <summary>
    /// Holds every operation that starts from now on (the one after the first <paramref name="prior"/> operations, so the answer
    /// that starts it can be read before the operation moves: what it asks of the engine and the compose runs it starts wait).
    /// <see cref="ReleaseOperations"/> lets them go; so does disposing the harness.
    /// </summary>
    public void HoldOperations(int prior = 0)
    {
        Engine.HoldWhen(() => Volatile.Read(ref _operations) > prior);
        Env["FAKE_COMPOSE_GATE"] = GateFile;
    }

    public void ReleaseOperations()
    {
        Engine.ReleaseHeld();
        File.WriteAllText(GateFile, "");
    }

    public async ValueTask DisposeAsync()
    {
        if (Directory.Exists(ComposeRoot)) ReleaseOperations();
        Service.Dispose();
        await Users.DisposeAsync();
        await Engine.DisposeAsync();
        if (_dir != null && Directory.Exists(_dir)) Directory.Delete(_dir, true);
        if (Directory.Exists(ComposeRoot)) Directory.Delete(ComposeRoot, true);
        if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
    }
}

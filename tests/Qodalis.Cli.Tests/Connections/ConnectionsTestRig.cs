using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>A vault and a connections service over temporary files (the Node <c>rig()</c>).</summary>
public sealed class ConnectionsTestRig : IDisposable
{
    public SecretsTempDir Dir { get; } = new();
    public CliSecrets Secrets { get; private set; } = null!;
    public CliConnections Connections { get; private set; } = null!;
    public List<(string Name, string Change)> Published { get; } = [];
    private readonly List<IDisposable> _closers = [];

    public static async Task<ConnectionsTestRig> StartAsync(ICliConnectionStore? store = null, ICliSecretStore? secretStore = null, TimeSpan? testTimeout = null, TimeSpan? refresh = null, Microsoft.Extensions.Logging.ILogger? logger = null, TimeSpan? secretsRefresh = null)
    {
        var rig = new ConnectionsTestRig();
        rig.Secrets = new CliSecrets(new CliSecretsOptions { Store = secretStore ?? new JsonFileSecretStore(rig.Dir.File("secrets.json")), Keys = SecretsFixtures.KeysOf(1), Logger = logger ?? new SecretsTestLogger(), RefreshInterval = secretsRefresh ?? TimeSpan.FromSeconds(30) });
        await rig.Secrets.StartAsync();
        rig.Connections = new CliConnections(new CliConnectionsOptions
        {
            Store = store ?? new JsonFileConnectionStore(rig.Dir.File("connections.json")),
            Secrets = rig.Secrets,
            Logger = logger ?? new SecretsTestLogger(),
            DataDir = rig.Dir.Path,
            TestTimeout = testTimeout ?? TimeSpan.FromSeconds(10),
            RefreshInterval = refresh ?? TimeSpan.FromSeconds(30),
            Publish = (name, change) => rig.Published.Add((name, change)),
        });
        await rig.Connections.StartAsync();
        return rig;
    }

    public void Dispose()
    {
        Connections.Stop();
        Secrets.Stop();
        foreach (var c in _closers) c.Dispose();
        Dir.Dispose();
    }

    public static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    public static JsonObject Json(JsonElement element) => (JsonObject)JsonNode.Parse(element.GetRawText())!;

    /// <summary>The code of the connection error a call throws.</summary>
    public static async Task<CliConnectionException> ErrorOf(Func<Task> call)
    {
        try { await call(); }
        catch (CliConnectionException e) { return e; }
        throw new Xunit.Sdk.XunitException("expected a CliConnectionException");
    }
}

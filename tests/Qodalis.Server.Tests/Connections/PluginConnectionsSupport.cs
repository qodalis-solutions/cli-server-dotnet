using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>What the hosted tests of the Redis and RabbitMQ plugins share: seeded records and settings, a host over a data folder, the plugin's state.</summary>
internal static class PluginConnectionsSupport
{
    /// <summary>A stored record of the given type and kind, its fields as given (a secret field is a plain value, as the tests' vault is empty).</summary>
    public static JsonObject Item(string name, string type, string kind, JsonObject settings, JsonObject? secrets = null)
    {
        var now = DateTime.UtcNow.ToString("o");
        return new JsonObject
        {
            ["name"] = name, ["type"] = type, ["kind"] = kind, ["settings"] = settings, ["secrets"] = secrets ?? new JsonObject(),
            ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
    }

    public static JsonObject Redis(string name, string host, int port = 6379) => Item(name, "redis", "redis", new JsonObject { ["host"] = host, ["port"] = port });

    public static JsonObject Rabbit(string name, string host, int port = 5672) => Item(name, "rabbitmq", "rabbitmq", new JsonObject { ["host"] = host, ["port"] = port });

    public static JsonObject Sqlite(string name, string file) => Item(name, "sqlite", "sql", new JsonObject { ["file"] = file });

    public static void SeedConnections(string dir, Dictionary<string, string> defaults, params JsonObject[] items) =>
        File.WriteAllText(Path.Combine(dir, "connections.json"), new JsonObject
        {
            ["format"] = 1, ["items"] = new JsonArray(items.Select(i => (JsonNode)i.DeepClone()).ToArray()),
            ["defaults"] = JsonSerializer(defaults), ["upgraded"] = new JsonArray(),
        }.ToJsonString());

    private static JsonObject JsonSerializer(Dictionary<string, string> map)
    {
        var o = new JsonObject();
        foreach (var (k, v) in map) o[k] = v;
        return o;
    }

    public static void SeedSettings(string dir, string id, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { [id] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    public static JsonObject StoredValues(string dir, string id) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugin-settings.json")))?[id]?["settings"]?["values"] as JsonObject ?? [];

    /// <summary>A connections store that says it is shared: the plugins cannot read the records while they register, only once the server started.</summary>
    public sealed class SharedStore(IQdConnectionStore inner) : IQdConnectionStore
    {
        public bool Shared => true;
        public Task<QdConnectionDocument> LoadAsync() => inner.LoadAsync();
        public Task PutItemAsync(QdStoredConnection record, long? expectedVersion = null) => inner.PutItemAsync(record, expectedVersion);
        public Task<bool> DeleteItemAsync(string name) => inner.DeleteItemAsync(name);
        public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults) => inner.PutDefaultsAsync(defaults);
        public Task PutUpgradedAsync(IReadOnlyList<string> upgraded) => inner.PutUpgradedAsync(upgraded);
    }

    /// <summary>A running host over <paramref name="dir"/>; disposing stops the connections, the vault and the host.</summary>
    public sealed class Run(UsersTestHost host, QdBuilder builder, string pluginId) : IAsyncDisposable
    {
        public UsersTestHost Host => host;
        public QdBuilder Builder => builder;
        public IServiceProvider Services => host.Host.Services;

        public QdServerPluginState State => host.Service<QdServerPlugins>().States().Single(s => s.Name == pluginId);

        public async ValueTask DisposeAsync()
        {
            builder.Connections?.Stop();
            host.Service<QdSecrets>().Stop();
            await host.DisposeAsync();
        }
    }

    public static async Task<Run> StartAsync(string dir, string pluginId, Action<QdBuilder> add, Action<QdBuilder>? configure = null)
    {
        QdBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            builder = qd;
            qd.ConfigureServerPlugins(o => o.DataDir = dir);
            configure?.Invoke(qd);
            add(qd);
        });
        await host.Service<QdServerPlugins>().CheckSettingsAsync();
        return new Run(host, builder, pluginId);
    }

    /// <summary>Sets an environment variable for the length of the scope (tests of this kind run in the process-environment collection).</summary>
    public static IDisposable Env(string name, string? value)
    {
        var before = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return new Restore(() => Environment.SetEnvironmentVariable(name, before));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

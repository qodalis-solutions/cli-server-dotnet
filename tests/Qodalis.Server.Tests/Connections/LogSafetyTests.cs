using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Config;
using Qodalis.Server.Connections;
using Qodalis.Server.Events;
using Qodalis.Server.Plugin.Events.RabbitMq;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>One log call as a provider received it: level, formatted text, the exception's full text and every state key/value.</summary>
public sealed record CapturedLog(LogLevel Level, string Category, string Message, string? Exception, string State)
{
    public string All => $"{Message}\n{Exception}\n{State}";
}

/// <summary>A logger provider that keeps everything a log call carries, so a test can look for text that must never be there.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLog> _entries = new();

    public IReadOnlyList<CapturedLog> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public ILogger<T> Typed<T>() => new TypedLogger<T>((Logger)CreateLogger(typeof(T).Name));

    public void Dispose() { }

    /// <summary>Waits until a log call matching the predicate arrived (the hosted paths log from timers and event handlers).</summary>
    public async Task<CapturedLog> WaitForAsync(Func<CapturedLog, bool> match, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (Entries.FirstOrDefault(match) is { } found) return found;
            await Task.Delay(25);
        }
        throw new Xunit.Sdk.XunitException("no log call arrived: " + string.Join(" | ", Entries.Select(e => e.Message)));
    }

    /// <summary>Fails when any logged text holds a secret: raw, URL-decoded, URL-encoded or in its ADO.NET quoted form.</summary>
    public void AssertClean(params string[] secrets)
    {
        foreach (var entry in Entries)
            foreach (var secret in secrets)
                foreach (var form in new[] { secret, Uri.UnescapeDataString(secret), Uri.EscapeDataString(secret), secret.Replace("\"", "\"\"") }.Distinct())
                    Assert.False(entry.All.Contains(form, StringComparison.Ordinal), $"a log call carries a secret ({form}): {entry.Level} {entry.Message} / {entry.Exception} / {entry.State}");
    }

    private class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var pairs = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(";", kv.Select(p => $"{p.Key}={p.Value}")) : state?.ToString() ?? "";
            owner._entries.Enqueue(new CapturedLog(logLevel, category, formatter(state, exception), exception?.ToString(), pairs));
        }
    }

    private sealed class TypedLogger<T>(Logger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

/// <summary>The library never hands a secret value or a connection string to a log call: not in the text, not in a template argument, not in an exception object.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class LogSafetyTests
{
    private const string Password = "Sup3r,S3cret;pw\"1";
    private const string QuotedPassword = "\"Sup3r,S3cret;pw\"\"1\"";
    private static readonly string ConnString = $"Host=h;Username=u;Password={QuotedPassword};Database=d";
    private const string ApiKey = "qd_pat_Zk93LmQ7sT0pXv2R";
    private const string AmqpUrl = "amqp://u:Sup3r%40xyz@host:5672";
    private const string AmqpPassword = "Sup3r@xyz";
    private static readonly string[] All = [Password, "Sup3r,S3cret", ApiKey, "Sup3r%40xyz", AmqpPassword];

    /// <summary>What a driver quotes when it knows only the connection string, the key and the URL (no bare password: a log site that holds none cannot know it).</summary>
    private static string BoomQuoted => $"driver said: cannot open {ConnString} with the key apikey={ApiKey} and the url {AmqpUrl}";

    private static string Boom => $"driver said: cannot open {ConnString} with the key apikey={ApiKey} and the url {AmqpUrl}; the password is {Password}";

    private static async Task<(ConnectionsTestRig Rig, CapturingLoggerProvider Log)> RigAsync(IQdConnectionStore? store = null, IQdSecretStore? secretStore = null, TimeSpan? refresh = null, TimeSpan? secretsRefresh = null)
    {
        var log = new CapturingLoggerProvider();
        var rig = await ConnectionsTestRig.StartAsync(store, secretStore, refresh: refresh, logger: log.CreateLogger("test"), secretsRefresh: secretsRefresh);
        return (rig, log);
    }

    // ------------------------------------------------------------------ the scrubber

    [Fact]
    public void Scrub_RemovesTheValuesTheVaultHolds()
    {
        const string held = "vault-held-value-Qz81";
        QdSecretRedaction.Register(held);
        var text = QdLogSafe.Scrub($"the driver failed with {held} twice: {held}");
        Assert.DoesNotContain(held, text);
        Assert.Contains(QdSecretConstants.Mask, text);
    }

    [Theory]
    [InlineData("Password=hunter2hunter2;Host=h")]
    [InlineData("pwd=hunter2hunter2;Host=h")]
    [InlineData("Host=h;apikey=hunter2hunter2")]
    [InlineData("Host=h;api_key=hunter2hunter2")]
    [InlineData("token=hunter2hunter2 failed")]
    [InlineData("Host=h, secret=hunter2hunter2, x")]
    [InlineData("Host=h;Token=hunter2hunter2;Port=1")]
    public void Scrub_RemovesKeyValuePairs(string text)
    {
        var scrubbed = QdLogSafe.Scrub(text);
        Assert.DoesNotContain("hunter2hunter2", scrubbed);
        Assert.Contains(QdSecretConstants.Mask, scrubbed);
    }

    [Theory]
    [InlineData("amqp://u:hunter2hunter2@host:5672/vhost")]
    [InlineData("redis://:hunter2hunter2@host:6379")]
    [InlineData("postgres://user:Sup3r%40xyz@host/db failed")]
    public void Scrub_RemovesTheUrlPassword(string text)
    {
        var scrubbed = QdLogSafe.Scrub(text);
        Assert.DoesNotContain("hunter2hunter2", scrubbed);
        Assert.DoesNotContain("Sup3r", scrubbed);
        Assert.Contains("host", scrubbed);
    }

    [Fact]
    public void Scrub_RemovesTheConnectionStringsAndPasswordsTheCallerGives()
    {
        var text = $"cannot reach the server: {ConnString}. Details: login failed for the password {Password} (tried {AmqpUrl}); also {ApiKey}";
        var scrubbed = QdLogSafe.Scrub(text, [ConnString, Password, AmqpUrl, ApiKey]);
        foreach (var secret in All) Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("cannot reach the server", scrubbed);
    }

    [Theory]
    [InlineData("Sup3r,S3cret;pw\"1")]
    [InlineData("p@ss:w/rd,x;y\"z")]
    [InlineData("a/b@c:d,e;f\"g")]
    public void Scrub_HandlesAPasswordWithPunctuation_InEveryFormItCanTake(string password)
    {
        var forms = new[]
        {
            password,
            Uri.EscapeDataString(password),
            $"\"{password.Replace("\"", "\"\"")}\"",
            $"amqp://u:{Uri.EscapeDataString(password)}@host:5672",
            $"Host=h;Password=\"{password.Replace("\"", "\"\"")}\";Database=d",
        };
        foreach (var form in forms)
        {
            var scrubbed = QdLogSafe.Scrub($"failed: {form} (end)", [password]);
            Assert.DoesNotContain(password, scrubbed);
            Assert.DoesNotContain(Uri.EscapeDataString(password), scrubbed);
        }
    }

    [Fact]
    public void Scrub_ASecretInsideAConnectionStringGivenByTheCaller_IsMaskedEvenWhenTheTextCutsTheStringShort()
    {
        var scrubbed = QdLogSafe.Scrub("Npgsql: password authentication failed for user u: pass=Sup3rSecretpw1xyz", ["Host=h;Username=u;Password=Sup3rSecretpw1xyz;Database=d"]);
        Assert.DoesNotContain("Sup3rSecretpw1xyz", scrubbed);
    }

    [Fact]
    public void Message_IsTheBaseExceptionsMessage_Scrubbed()
    {
        var error = new InvalidOperationException("outer", new Exception($"inner {ConnString} {ApiKey}"));
        var text = QdLogSafe.Message(error, [Password, ApiKey]);
        Assert.DoesNotContain(Password, text);
        Assert.DoesNotContain(ApiKey, text);
        Assert.DoesNotContain("Sup3r,S3cret", text);
    }

    // ------------------------------------------------------------------ the vault

    private sealed class FailingSecretStore(IQdSecretStore inner, bool shared = true) : IQdSecretStore
    {
        public bool Fail { get; set; }
        public string Text { get; set; } = Boom;
        public bool Shared => shared;
        private void Check() { if (Fail) throw new InvalidOperationException(Text); }
        public Task<IReadOnlyList<QdSecretRecord>> ListAsync(CancellationToken ct = default) { Check(); return inner.ListAsync(ct); }
        public Task<QdSecretRecord?> GetAsync(string name, CancellationToken ct = default) { Check(); return inner.GetAsync(name, ct); }
        public Task PutAsync(QdSecretRecord record, long? expectedVersion = null, CancellationToken ct = default) { Check(); return inner.PutAsync(record, expectedVersion, ct); }
        public Task<bool> DeleteAsync(string name, CancellationToken ct = default) { Check(); return inner.DeleteAsync(name, ct); }
    }

    [Fact]
    public async Task ACorruptSecretsFile_IsReportedWithoutItsContent()
    {
        using var dir = new SecretsTempDir();
        var file = dir.File("secrets.json");
        await File.WriteAllTextAsync(file, $"Password={Password}; apikey={ApiKey} {AmqpUrl}");
        var log = new CapturingLoggerProvider();
        await new JsonFileSecretStore(file, log.CreateLogger("t")).ListAsync();
        Assert.NotEmpty(log.Entries);
        log.AssertClean(All);
    }

    [Fact]
    public async Task AVaultWhoseSharedStoreFailsOnRefresh_LogsNoSecret()
    {
        using var dir = new SecretsTempDir();
        var store = new FailingSecretStore(new JsonFileSecretStore(dir.File("secrets.json")));
        var log = new CapturingLoggerProvider();
        var vault = new QdSecrets(new QdSecretsOptions { Store = store, Keys = SecretsFixtures.KeysOf(1), Logger = log.CreateLogger("t"), RefreshInterval = TimeSpan.FromMilliseconds(50) });
        await vault.StartAsync();
        await vault.SetAsync("db:password", Password);
        store.Fail = true;
        await log.WaitForAsync(e => e.Message.Contains("refresh failed"));
        store.Fail = false;
        vault.Stop();
        log.AssertClean(All);
    }

    [Fact]
    public async Task AVaultWhoseChangeListenerThrowsTheSecret_LogsNoSecret()
    {
        using var dir = new SecretsTempDir();
        var log = new CapturingLoggerProvider();
        var vault = new QdSecrets(new QdSecretsOptions { Store = new JsonFileSecretStore(dir.File("secrets.json")), Keys = SecretsFixtures.KeysOf(1), Logger = log.CreateLogger("t") });
        await vault.StartAsync();
        using var _ = vault.OnChange((name, change) => throw new InvalidOperationException(Boom));
        await vault.SetAsync("db:password", Password);
        Assert.Contains(log.Entries, e => e.Message.Contains("change listener failed"));
        log.AssertClean(All);
    }

    [Fact]
    public async Task TheVaultHostedService_WhoseStoreFailsAtStartAndOnRefresh_LogsNoSecret()
    {
        using var dir = new SecretsTempDir();
        var log = new CapturingLoggerProvider();
        // At start the vault holds nothing yet, so a bare value cannot be known: the driver quotes the connection string, the key and the URL
        var store = new FailingSecretStore(new JsonFileSecretStore(dir.File("secrets.json")), shared: false) { Fail = true, Text = BoomQuoted };
        await using (await ConfigTestHost.StartAsync(qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            qd.ConfigureSecrets(o => { o.Store = store; o.Key = Convert.ToHexString(Enumerable.Repeat((byte)7, 32).ToArray()); });
            qd.Services.AddLogging(b => b.AddProvider(log));
        }))
        {
            await log.WaitForAsync(e => e.Message.Contains("could not start"));
        }
        log.AssertClean(All);

        // started, then the store breaks and another copy announces a change: the refresh fails
        var log2 = new CapturingLoggerProvider();
        store.Fail = false;
        store.Text = Boom;
        await using var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            qd.ConfigureSecrets(o => { o.Store = store; o.Key = Convert.ToHexString(Enumerable.Repeat((byte)7, 32).ToArray()); });
            qd.Services.AddLogging(b => b.AddProvider(log2));
        });
        await h.Service<QdSecrets>().SetAsync("db:password", Password);
        store.Fail = true;
        var bus = h.Service<QdEventBus>().SystemView("core")!;
        await bus.PublishAsync(QdSecretConstants.ChangedEvent, new Dictionary<string, object?> { ["name"] = "db:password", ["change"] = "set", ["origin"] = "another-copy" });
        await log2.WaitForAsync(e => e.Message.Contains("refresh failed"));
        store.Fail = false;
        log2.AssertClean(All);
    }

    // ------------------------------------------------------------------ the connections

    private sealed class FailingConnectionStore(IQdConnectionStore inner, bool shared = true) : IQdConnectionStore
    {
        public bool Fail { get; set; }
        public bool FailWrites { get; set; }
        public string Text { get; set; } = Boom;
        public bool Shared => shared;
        private void Check(bool write = false) { if (Fail || (write && FailWrites)) throw new InvalidOperationException(Text); }
        public Task<QdConnectionDocument> LoadAsync() { Check(); return inner.LoadAsync(); }
        public Task PutItemAsync(QdStoredConnection record, long? expectedVersion = null) { Check(true); return inner.PutItemAsync(record, expectedVersion); }
        public Task<bool> DeleteItemAsync(string name) { Check(true); return inner.DeleteItemAsync(name); }
        public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults) { Check(true); return inner.PutDefaultsAsync(defaults); }
        public Task PutUpgradedAsync(IReadOnlyList<string> upgraded) { Check(true); return inner.PutUpgradedAsync(upgraded); }
    }

    private static JsonObject PostgresWithPassword() => ConnectionsTestRig.Json("{\"host\":\"h\",\"database\":\"d\",\"username\":\"u\",\"password\":" + System.Text.Json.JsonSerializer.Serialize(Password) + "}");

    [Fact]
    public async Task ACorruptConnectionsFile_IsReportedWithoutItsContent()
    {
        using var dir = new SecretsTempDir();
        var file = dir.File("connections.json");
        await File.WriteAllTextAsync(file, $"{{\"items\": [ Password={Password}; {ConnString} {AmqpUrl} ]}}");
        var log = new CapturingLoggerProvider();
        await new JsonFileConnectionStore(file, log.CreateLogger("t")).LoadAsync();
        Assert.NotEmpty(log.Entries);
        log.AssertClean(All);
    }

    [Fact]
    public async Task AConnectionsServiceWhoseSharedStoreFailsOnRefresh_LogsNoSecret()
    {
        using var dir = new SecretsTempDir();
        var store = new FailingConnectionStore(new JsonFileConnectionStore(dir.File("connections.json")));
        var (rig, log) = await RigAsync(store, refresh: TimeSpan.FromMilliseconds(50));
        using (rig)
        {
            await rig.Connections.CreateAsync(new QdConnectionInput { Name = "main", Type = "postgres", Settings = PostgresWithPassword() });
            store.Fail = true;
            await log.WaitForAsync(e => e.Message.Contains("refresh failed"));
            store.Fail = false;
        }
        log.AssertClean(All);
    }

    [Fact]
    public async Task AConnectionsChangeListenerThatThrowsThePasswordAndTheConnectionString_LogsNoSecret()
    {
        var (rig, log) = await RigAsync();
        using (rig)
        {
            var created = await rig.Connections.CreateAsync(new QdConnectionInput { Name = "main", Type = "postgres", Settings = PostgresWithPassword() });
            var resolved = rig.Connections.Resolve("main")!;
            using var _ = rig.Connections.OnChange((name, change) => throw new InvalidOperationException($"listener broke on {resolved.ConnectionString} with {resolved.Settings["password"]}"));
            await rig.Connections.UpdateAsync("main", "again", new JsonObject(), created.Version);
            Assert.Contains(log.Entries, e => e.Message.Contains("change listener failed"));
        }
        log.AssertClean(All);
    }

    [Fact]
    public async Task ATestRunWhoseTesterThrowsTheConnectionString_ReturnsAndLogsNoSecret()
    {
        var (rig, log) = await RigAsync();
        using (rig)
        {
            await rig.Connections.CreateAsync(new QdConnectionInput { Name = "main", Type = "postgres", Settings = PostgresWithPassword() });
            rig.Connections.AddTester("postgres", c => throw new InvalidOperationException($"could not open {c.ConnectionString}; password {c.Settings["password"]}; {AmqpUrl}"));
            var result = await rig.Connections.TestAsync("main");
            Assert.False(result.Ok);
            var shown = result.Message ?? "";
            foreach (var secret in new[] { Password, "Sup3r,S3cret", "Sup3r%40xyz" }) Assert.DoesNotContain(secret, shown);
        }
        log.AssertClean(All);
    }

    [Fact]
    public async Task TheConnectionsHostedService_WhoseStoreFailsAtStartAndOnRefresh_LogsNoSecret()
    {
        QdSecretRedaction.Register(Password);
        using var dir = new SecretsTempDir();
        var key = Convert.ToHexString(Enumerable.Repeat((byte)7, 32).ToArray());
        var log = new CapturingLoggerProvider();
        var store = new FailingConnectionStore(new JsonFileConnectionStore(dir.File("connections.json")), shared: false) { Fail = true };
        await using (await ConfigTestHost.StartAsync(qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            qd.ConfigureSecrets(o => o.Key = key);
            qd.ConfigureConnections(o => o.Store = store);
            qd.Services.AddLogging(b => b.AddProvider(log));
        }))
        {
            await log.WaitForAsync(e => e.Message.Contains("could not start"));
        }
        log.AssertClean(All);

        var log2 = new CapturingLoggerProvider();
        store.Fail = false;
        store.Text = Boom;
        await using var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            qd.ConfigureSecrets(o => o.Key = key);
            qd.ConfigureConnections(o => o.Store = store);
            qd.Services.AddLogging(b => b.AddProvider(log2));
        });
        store.Fail = true;
        var bus = h.Service<QdEventBus>().SystemView("core")!;
        await bus.PublishAsync(QdConnectionConstants.ChangedEvent, new Dictionary<string, object?> { ["name"] = "main", ["change"] = "updated", ["origin"] = "another-copy" });
        await log2.WaitForAsync(e => e.Message.Contains("refresh failed"));
        store.Fail = false;
        log2.AssertClean(All);
    }

    [Fact]
    public async Task TheUpgradeStep_WhoseStoreThrowsThePassword_LogsNoSecret()
    {
        var sections = new List<QdConfigSectionDefinition>
        {
            new()
            {
                Id = "main",
                Settings =
                [
                    new QdConfigSettingDefinition
                    {
                        Key = "connection", Type = QdConfigEntryTypes.Connection,
                        Connection = new QdConfigConnectionDeclaration { Kind = "sql", Legacy = new QdConnectionLegacy { From = "connectionString", Type = "postgres" } },
                    },
                ],
            },
        };
        using var dir = new SecretsTempDir();
        var inner = new JsonFileConnectionStore(dir.File("connections.json"));
        var store = new FailingConnectionStore(inner, shared: false) { FailWrites = true };
        var (rig, log) = await RigAsync(store);
        using (rig)
        {
            var config = new InMemoryConfigStore();
            await config.WriteAsync("plug", "main", new Dictionary<string, JsonNode?> { ["connectionString"] = "Host=h;Username=u;Password=Sup3rSecretpw1xyz;Database=d" }, null);
            var provider = new QdStoredConfigProvider(new QdStoredConfigProviderOptions { Id = "plug", Title = "plug", Sections = sections });
            await provider.AttachStoreAsync(config);
            var bare = new FailingConnectionStore(inner, shared: false) { FailWrites = true, Text = "the server refused the write for the old value Sup3rSecretpw1xyz" };
            await QdConnectionUpgrade.RunAsync(new QdUpgradeArgs
            {
                PluginId = "plug", Provider = provider, Sections = sections, Connections = new QdConnections(new QdConnectionsOptions
                {
                    Store = bare, Secrets = rig.Secrets, Logger = log.CreateLogger("upgrade"), DataDir = rig.Dir.Path,
                }),
                Secrets = rig.Secrets, DataDir = rig.Dir.Path, Logger = log.CreateLogger("upgrade"),
            });
            Assert.Contains(log.Entries, e => e.Message.Contains("were not upgraded"));
        }
        log.AssertClean(All.Append("Sup3rSecretpw1xyz").ToArray());
    }

    // ------------------------------------------------------------------ the events bus and the broker transport

    private sealed class LoggingTransport(Action<IQdEventTransportHost> onStart) : IQdEventTransport
    {
        public string Name => "logging";
        public bool Durable => false;
        public Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default) { onStart(host); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ATransportThatReportsABrokerFailureWithTheUrl_LogsNoSecretThroughTheBus()
    {
        var log = new CapturingLoggerProvider();
        var bus = new QdEventBus(log.Typed<QdEventBus>());
        bus.UseTransport(new LoggingTransport(host =>
        {
            var error = new InvalidOperationException("outer " + AmqpUrl, new Exception(BoomQuoted));
            host.LogWarning($"the events broker is not reachable: {error.Message}", error);
            host.LogError($"dead letter: {BoomQuoted}", error);
        }));
        await bus.StartAsync();
        Assert.True(log.Entries.Count >= 2);
        log.AssertClean(Password, ApiKey, "Sup3r%40xyz", AmqpPassword);
    }

    private sealed class CapturingHost(CapturingLoggerProvider log) : IQdEventTransportHost
    {
        private readonly ILogger _logger = log.CreateLogger("rabbit");
        public string InstanceId => "i1";
        public Task DeliverBroadcastAsync(QdEvent e, CancellationToken ct = default) => Task.CompletedTask;
        public void LogWarning(string message, Exception? error = null) => _logger.LogWarning(error, "{Message}", message);
        public void LogError(string message, Exception? error = null) => _logger.LogError(error, "{Message}", message);
        public void HealthOk() { }
        public void HealthFailing(string message) => _logger.LogWarning("health {Message}", message);
    }

    [Fact]
    public async Task TheRabbitTransportWhoseBrokerUrlFactoryFails_LogsNoSecret()
    {
        var log = new CapturingLoggerProvider();
        var transport = new RabbitEventTransport(new RabbitEventTransportOptions
        {
            Url = AmqpUrl, Secret = new string('s', 40), UrlFactory = () => throw new InvalidOperationException(BoomQuoted), ReconnectMin = TimeSpan.FromMinutes(5), ReconnectMax = TimeSpan.FromMinutes(5),
        });
        await transport.StartAsync(new CapturingHost(log));
        await transport.StopAsync();
        Assert.NotEmpty(log.Entries);
        log.AssertClean(Password, ApiKey, "Sup3r%40xyz", AmqpPassword);
    }
}

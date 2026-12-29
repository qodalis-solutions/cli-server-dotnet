using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Events.RabbitMq;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;
using RabbitMQ.Client;
using static Qodalis.Cli.Tests.Connections.PluginConnectionsSupport;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The RabbitMQ events transport on connections (Task A9): counterpart of the events-rabbitmq part of cli-server-node <c>plugin-connections.test.ts</c>.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class EventsRabbitMqConnectionsTests
{
    private const string Secret = "a-secret-that-is-at-least-32-characters-long";

    /// <summary>A user name, password and virtual host with every character a URI treats specially.</summary>
    private const string NastyUser = "us@er:1";
    private const string NastyPassword = "p@ss:w/rd,?#%é\";";
    private const string NastyVhost = "my/vhost x";

    private static CliResolvedConnection Resolved(JsonObject settings, string? connectionString = null)
    {
        var d = CliConnectionTypes.Builtin.First(t => t.Id == "rabbitmq");
        var full = CliConnectionTypes.WithFieldDefaults(d.Fields, settings);
        return new CliResolvedConnection { Name = "mq", Type = "rabbitmq", Kind = "rabbitmq", Settings = full, ConnectionString = connectionString ?? CliConnectionTypes.Compose(d, full) };
    }

    private static ConnectionFactory FactoryOf(string uri) => new() { Uri = new Uri(uri) };

    // The URI

    [Fact]
    public void UriOf_APasswordUserAndVhostWithAtColonSlashAndComma_RoundTripThroughTheClientsOwnUriParsing()
    {
        var uri = RabbitMqConnections.UriOf(Resolved(new JsonObject { ["host"] = "mq.example.com", ["port"] = 5673, ["vhost"] = NastyVhost, ["username"] = NastyUser, ["password"] = NastyPassword, ["tls"] = true }));
        var factory = FactoryOf(uri);
        Assert.Equal(("mq.example.com", 5673, NastyUser, NastyPassword, NastyVhost, true), (factory.HostName, factory.Endpoint.Port, factory.UserName, factory.Password, factory.VirtualHost, factory.Ssl.Enabled));
        Assert.StartsWith("amqps://", uri);
    }

    [Fact]
    public void UriOf_TheDefaultVhost_IsTheSlash_AndAConnectionWithoutCredentialsHasNone()
    {
        var factory = FactoryOf(RabbitMqConnections.UriOf(Resolved(new JsonObject { ["host"] = "mq" })));
        Assert.Equal(("/", "mq", 5672, false), (factory.VirtualHost, factory.HostName, factory.Endpoint.Port, factory.Ssl.Enabled));
        Assert.Equal(ConnectionFactory.DefaultUser, factory.UserName);
    }

    [Fact]
    public void UriOf_AnOverrideString_IsHandedOverAsWritten_AndAConnectionWithoutHostIsRefusedWithoutASecret()
    {
        Assert.Equal("amqp://u:p@h:5672/%2F", RabbitMqConnections.UriOf(Resolved(new JsonObject { ["connectionString"] = "amqp://u:p@h:5672/%2F" })));
        var error = Assert.Throws<InvalidOperationException>(() => RabbitMqConnections.UriOf(new CliResolvedConnection { Name = "mq", Type = "rabbitmq", Kind = "rabbitmq", Settings = new JsonObject { ["password"] = NastyPassword } }));
        Assert.DoesNotContain(NastyPassword, error.Message);
        Assert.Throws<InvalidOperationException>(() => RabbitMqConnections.UriOf(new CliResolvedConnection { Name = "o", Type = "rabbitmq", Kind = "rabbitmq", Opaque = true }));
    }

    // The tester

    private static Mock<IConnection> BrokerConnection(string? product = "RabbitMQ", string? version = "3.13.2")
    {
        var connection = new Mock<IConnection>();
        var properties = new Dictionary<string, object?>();
        if (product != null) properties["product"] = Encoding.UTF8.GetBytes(product);
        if (version != null) properties["version"] = Encoding.UTF8.GetBytes(version);
        connection.SetupGet(c => c.ServerProperties).Returns(properties);
        return connection;
    }

    [Fact]
    public async Task TheTester_OpensTheConnectionWithTheUri_ReadsTheServerVersion_AndClosesIt()
    {
        var broker = BrokerConnection();
        Uri? seen = null;
        var tester = RabbitMqConnections.Tester((uri, _) =>
        {
            seen = uri;
            return Task.FromResult(broker.Object);
        });
        var outcome = await tester(Resolved(new JsonObject { ["host"] = "mq", ["username"] = NastyUser, ["password"] = NastyPassword, ["vhost"] = NastyVhost }));
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal("3.13.2", outcome.ServerVersion);
        var factory = FactoryOf(seen!.OriginalString);
        Assert.Equal((NastyUser, NastyPassword, NastyVhost), (factory.UserName, factory.Password, factory.VirtualHost));
        broker.Verify(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task TheTester_WithoutAVersion_FallsBackToTheProduct_AndWithoutBothSaysNothingOfIt()
    {
        var withProduct = await RabbitMqConnections.Tester((_, _) => Task.FromResult(BrokerConnection("RabbitMQ", null).Object))(Resolved(new JsonObject { ["host"] = "mq" }));
        Assert.Equal("RabbitMQ", withProduct.ServerVersion);
        var bare = await RabbitMqConnections.Tester((_, _) => Task.FromResult(BrokerConnection(null, null).Object))(Resolved(new JsonObject { ["host"] = "mq" }));
        Assert.True(bare.Ok);
        Assert.Null(bare.ServerVersion);
    }

    [Fact]
    public async Task TheTester_ADriverErrorThatEchoesTheUriAndPassword_IsScrubbed()
    {
        var resolved = Resolved(new JsonObject { ["host"] = "mq", ["username"] = "app", ["password"] = "hunter2-hunter2" });
        var tester = RabbitMqConnections.Tester((uri, _) => throw new InvalidOperationException($"it broke at {uri} using password=hunter2-hunter2 and {Uri.EscapeDataString("hunter2-hunter2")}"));
        var outcome = await tester(resolved);
        Assert.False(outcome.Ok);
        Assert.NotEmpty(outcome.Message!);
        Assert.DoesNotContain("hunter2-hunter2", outcome.Message);
        Assert.DoesNotContain(resolved.ConnectionString!, outcome.Message);
    }

    [Fact]
    public async Task TheTester_ARefusedPort_SaysConnectionRefused_WithoutThePassword()
    {
        var outcome = await RabbitMqConnections.Tester()(Resolved(new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["username"] = "app", ["password"] = "hunter2-hunter2" }));
        Assert.False(outcome.Ok);
        Assert.Contains("connection refused", outcome.Message);
        Assert.Contains("127.0.0.1:1", outcome.Message);
        Assert.DoesNotContain("hunter2-hunter2", outcome.Message);
    }

    [Fact]
    public async Task TheTester_ABrokerThatAnswersNothing_TimesOutInsteadOfHanging()
    {
        using var silent = new TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
        var started = DateTime.UtcNow;
        var outcome = await RabbitMqConnections.Tester()(Resolved(new JsonObject { ["host"] = "127.0.0.1", ["port"] = port, ["password"] = "hunter2-hunter2" }));
        Assert.False(outcome.Ok);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
        Assert.DoesNotContain("hunter2-hunter2", outcome.Message);
    }

    // The settings

    [Fact]
    public void TheSettings_ConnectionOfKindRabbitmq_ReplacesUrl_AndTheDelayedEventsDatabaseIsAnOptionalSqlConnection()
    {
        Assert.Equal(["connection", "secret", "exchange", "scheduleDatabase", "prefetch"], EventsRabbitMqPluginEntry.Settings.Select(s => s.Key));
        var connection = EventsRabbitMqPluginEntry.Settings[0];
        Assert.Equal((CliConfigEntryTypes.Connection, true, false), (connection.Type, connection.RequiresRestart, connection.Required));
        Assert.Equal("rabbitmq", connection.Connection!.Kind);
        Assert.Equal(("url", "rabbitmq"), (connection.Connection.Legacy!.From, connection.Connection.Legacy.Type));

        var schedule = EventsRabbitMqPluginEntry.Settings.Single(s => s.Key == "scheduleDatabase");
        Assert.Equal(CliConfigEntryTypes.Connection, schedule.Type);
        Assert.Equal(("sql", true, "none"), (schedule.Connection!.Kind, schedule.Connection.Optional, schedule.Connection.Legacy!.EmptyMeans));
        Assert.True(schedule.RequiresRestart);
    }

    // The plugin on a server

    private static RabbitEventTransport? TransportOf(Run run) => run.Services.GetServices<ICliEventTransport>().OfType<RabbitEventTransport>().FirstOrDefault();

    private static ConnectionFactory UrlOf(Run run) => FactoryOf(TransportOf(run)!.CurrentUrl);

    private static Task<Run> StartAsync(string dir, JsonObject? options = null, Action<CliBuilder>? configure = null, bool withDatabases = false) =>
        PluginConnectionsSupport.StartAsync(dir, "events-rabbitmq", cli =>
        {
            if (withDatabases) cli.AddPlugin<DatabasesPluginEntry>();
            var all = options?.DeepClone().AsObject() ?? [];
            if (!all.ContainsKey("secret")) all["secret"] = Secret;
            cli.AddPlugin(new EventsRabbitMqPluginEntry(), all, "events-rabbitmq");
        }, configure);

    private static IDisposable NoEnv() => new Both(Env("QCLI_RABBITMQ_URL", null), Env("QCLI_EVENTS_SECRET", null));

    private sealed class Both(IDisposable a, IDisposable b) : IDisposable
    {
        public void Dispose()
        {
            b.Dispose();
            a.Dispose();
        }
    }

    [Fact]
    public async Task AConnectionTheSettingNames_WinsOverTheEnvironmentVariable_WhichWinsOverTheDefaultConnection()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1), Rabbit("chosen", "127.0.0.1", 2));
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["connection"] = "chosen" });
        using (var env = Env("QCLI_RABBITMQ_URL", "amqp://127.0.0.1:3"))
        {
            await using var named = await StartAsync(dir.Path);
            Assert.Equal(CliServerPluginStatuses.Loaded, named.State.Status);
            Assert.Equal(2, UrlOf(named).Endpoint.Port);

            SeedSettings(dir.Path, "events-rabbitmq", new JsonObject());
            await using var viaEnv = await StartAsync(dir.Path);
            Assert.Equal(3, UrlOf(viaEnv).Endpoint.Port);
        }
    }

    [Fact]
    public async Task WithoutANameOrAVariable_TheDefaultRabbitmqConnectionIsUsed_AndThePluginStaysLoaded()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1));
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
        Assert.Null(run.State.Missing);
        Assert.Equal(1, UrlOf(run).Endpoint.Port);
    }

    [Fact]
    public async Task AConnectionWithACommaAndSlashPassword_ReachesTheTransportAsAUriThatDecodesToTheSame()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" },
            Item("mq", "rabbitmq", "rabbitmq", new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["vhost"] = NastyVhost, ["username"] = NastyUser, ["password"] = NastyPassword }));
        await using var run = await StartAsync(dir.Path);
        var factory = UrlOf(run);
        Assert.Equal((NastyUser, NastyPassword, NastyVhost), (factory.UserName, factory.Password, factory.VirtualHost));
    }

    [Fact]
    public async Task ConnectionNone_IgnoresTheDefaultConnection_ButNotTheEnvironmentVariable()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1));
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["connection"] = "none" });
        await using (var none = await StartAsync(dir.Path))
        {
            Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, none.State.Status);
            Assert.Null(TransportOf(none));
        }
        using var env = Env("QCLI_RABBITMQ_URL", "amqp://127.0.0.1:3");
        await using var viaEnv = await StartAsync(dir.Path);
        Assert.Equal(3, UrlOf(viaEnv).Endpoint.Port);
    }

    [Fact]
    public async Task WithoutAConnectionAVariableOrADefault_ThePluginNeedsConfiguration_NamingTheConnection()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["connection"], run.State.Missing);
        Assert.Null(TransportOf(run));
    }

    [Fact]
    public async Task AShortSigningSecret_StillNeedsConfiguration_NamingTheSecret()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1));
        await using var run = await StartAsync(dir.Path, new JsonObject { ["secret"] = "short" });
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["secret"], run.State.Missing);
    }

    [Fact]
    public async Task ANamedConnectionThatDoesNotExist_NeedsConfiguration_NamingIt()
    {
        using var env = Env("QCLI_RABBITMQ_URL", "amqp://127.0.0.1:3");
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["connection"] = "ghost" });
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Contains(run.State.Missing!, m => m.Contains("ghost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOldStoredUrl_RunsAsBefore_ThenBecomesTheConnectionEventsRabbitmq_AndASecondStartUsesIt()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["url"] = "amqp://old-user:old-pass@127.0.0.1:2/vh", ["exchange"] = "x" });
        await using (var run = await StartAsync(dir.Path))
        {
            Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
            var first = UrlOf(run);
            Assert.Equal(("old-user", "old-pass", "vh", 2), (first.UserName, first.Password, first.VirtualHost, first.Endpoint.Port));

            var record = run.Builder.Connections!.Get("events-rabbitmq")!;
            Assert.Equal(("rabbitmq", "rabbitmq", CliConnectionOrigins.Stored), (record.Type, record.Kind, record.Origin));
            Assert.True(record.Secrets["connectionString"].IsSet);
            Assert.True(run.Host.Service<CliSecrets>().DescribeSync(CliConnectionConstants.SecretName("events-rabbitmq", "connectionString"))?.Managed == true);
            var stored = StoredValues(dir.Path, "events-rabbitmq");
            Assert.Equal("events-rabbitmq", stored["connection"]!.GetValue<string>());
            Assert.Equal("x", stored["exchange"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("url"));
            Assert.Contains("events-rabbitmq", run.Builder.Connections.Upgraded());
        }

        await using var again = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.Loaded, again.State.Status);
        var second = UrlOf(again);
        Assert.Equal(("old-user", "old-pass", "vh", 2), (second.UserName, second.Password, second.VirtualHost, second.Endpoint.Port));
    }

    [Fact]
    public async Task TheOldUrlAsACodeOption_RunsAsBefore_AndIsRegisteredAsACodeConnection_NotUpgraded()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, new JsonObject { ["url"] = "amqp://code-user:code-pass@127.0.0.1:4" });
        var factory = UrlOf(run);
        Assert.Equal(("code-user", "code-pass", 4), (factory.UserName, factory.Password, factory.Endpoint.Port));
        Assert.Equal(CliConnectionOrigins.Code, run.Builder.Connections!.Get("events-rabbitmq")!.Origin);
        Assert.DoesNotContain("events-rabbitmq", run.Builder.Connections.Upgraded());
    }

    [Fact]
    public async Task AnOldStoredUrl_WinsOverTheEnvironmentVariableAndTheDefault_WhileTheSettingIsEmpty()
    {
        using var env = Env("QCLI_RABBITMQ_URL", "amqp://127.0.0.1:3");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1));
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["url"] = "amqp://127.0.0.1:5" });
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(5, UrlOf(run).Endpoint.Port);
    }

    [Fact]
    public async Task WithASharedConnectionsStore_TheBrokerIsResolvedWhenTheTransportConnects_NotWhileRegistering()
    {
        using var clean = NoEnv();
        foreach (var (named, expected) in new[] { ("chosen", 2), ("", 1) })
        {
            using var dir = new SecretsTempDir();
            SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1), Rabbit("chosen", "127.0.0.1", 2));
            if (named.Length > 0) SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["connection"] = named });
            await using var run = await StartAsync(dir.Path, null, cli => cli.ConfigureConnections(o => o.Store = new SharedStore(new JsonFileConnectionStore(Path.Combine(dir.Path, "connections.json")))));
            Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
            Assert.Equal(expected, UrlOf(run).Endpoint.Port);
        }
    }

    [Fact]
    public async Task OnAServer_TheConnectionTestOfARabbitmqConnection_RunsThePluginsTester_AndANamedRefusedPortIsScrubbed()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path);
        var created = await run.Builder.Connections!.CreateAsync(new CliConnectionInput
        {
            Name = "live", Type = "rabbitmq", Settings = new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["username"] = "app", ["password"] = NastyPassword },
        });
        var result = await run.Builder.Connections.TestAsync(created.Name);
        Assert.False(result.Ok);
        Assert.Null(result.Level);
        Assert.Contains("connection refused", result.Message);
        Assert.DoesNotContain(NastyPassword, result.Message);
    }

    // The database of the delayed events

    private static IEnumerable<string> Opened(Run run) => run.Host.Service<CliDatabases>().SqlConnections().Where(c => c.Opened).Select(c => c.Name).Order(StringComparer.Ordinal);

    private static void SeedBrokerAndDatabases(string dir) =>
        SeedConnections(dir, new() { ["rabbitmq"] = "mq", ["sql"] = "a" }, Rabbit("mq", "127.0.0.1", 1), Sqlite("a", Path.Combine(dir, "a.db")), Sqlite("b", Path.Combine(dir, "b.db")));

    [Fact]
    public async Task TheDelayedEventsDatabase_ANamePicksThatConnection_EmptyThe_DefaultSqlConnection_NoneRefusesDelayedEvents()
    {
        using var clean = NoEnv();
        foreach (var (named, expected) in new[] { ("b", new[] { "b" }), ("", new[] { "a" }), ("none", Array.Empty<string>()) })
        {
            using var dir = new SecretsTempDir();
            SeedBrokerAndDatabases(dir.Path);
            if (named.Length > 0) SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["scheduleDatabase"] = named });
            await using var run = await StartAsync(dir.Path, withDatabases: true);
            Assert.NotNull(TransportOf(run));
            Assert.Equal(expected, Opened(run));
            Assert.Equal(expected.Length > 0, TransportOf(run)!.ScheduledEvents != null);
        }
    }

    [Fact]
    public async Task AFreshInstallWithoutADefaultSqlConnection_KeepsDelayedEventsRefused_Quietly()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["rabbitmq"] = "mq" }, Rabbit("mq", "127.0.0.1", 1));
        await using var run = await StartAsync(dir.Path, withDatabases: true);
        Assert.Null(TransportOf(run)!.ScheduledEvents);
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
    }

    [Fact]
    public async Task AnInstallThatHadTheOldUrl_KeepsDelayedEventsRefused_WhenItsScheduleDatabaseWasEmpty_EvenWithADefaultSqlConnection()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedBrokerAndDatabases(dir.Path);
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["url"] = "amqp://127.0.0.1:2" });
        await using (var run = await StartAsync(dir.Path, withDatabases: true))
        {
            Assert.Null(TransportOf(run)!.ScheduledEvents);
            Assert.Empty(Opened(run));
            // The upgrade writes what the old empty value meant
            Assert.Equal("none", StoredValues(dir.Path, "events-rabbitmq")["scheduleDatabase"]!.GetValue<string>());
        }

        await using var again = await StartAsync(dir.Path, withDatabases: true);
        Assert.Null(TransportOf(again)!.ScheduledEvents);
    }

    [Fact]
    public async Task AnOldScheduleDatabaseName_StillNamesThatDatabase_BeforeAndAfterTheUpgrade()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedBrokerAndDatabases(dir.Path);
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["url"] = "amqp://127.0.0.1:2", ["scheduleDatabase"] = "b" });
        await using (var run = await StartAsync(dir.Path, withDatabases: true))
        {
            Assert.NotNull(TransportOf(run)!.ScheduledEvents);
            Assert.Equal(["b"], Opened(run));
        }

        await using var again = await StartAsync(dir.Path, withDatabases: true);
        Assert.Equal(["b"], Opened(again));
        Assert.Equal("b", StoredValues(dir.Path, "events-rabbitmq")["scheduleDatabase"]!.GetValue<string>());
    }

    [Fact]
    public async Task ADatabaseNameThatDoesNotExist_RefusesDelayedEvents_AndTheServerStillStarts()
    {
        using var clean = NoEnv();
        using var dir = new SecretsTempDir();
        SeedBrokerAndDatabases(dir.Path);
        SeedSettings(dir.Path, "events-rabbitmq", new JsonObject { ["scheduleDatabase"] = "ghost" });
        await using var run = await StartAsync(dir.Path, withDatabases: true);
        Assert.Null(TransportOf(run)!.ScheduledEvents);
        Assert.Empty(Opened(run));
    }
}

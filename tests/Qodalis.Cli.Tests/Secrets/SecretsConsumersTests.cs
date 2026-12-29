using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Connections;
using Qodalis.Cli.Tests.Helpers;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// The second round's parts as a server wires them (Node <c>secrets-server-wiring.test.ts</c> and <c>secrets-consumers.test.ts</c>): the settings
/// <c>secrets.keepVersions</c> and <c>secrets.dueSoonDays</c>, the expiry check at start, and use counted per consumer from settings, connections and flows.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsConsumersTests
{
    private const long Day = 86_400_000;

    private sealed class Entry(string id, Action<CliPluginContext> seen) : ICliPluginEntry
    {
        public string Id { get; } = id;

        public void Register(CliPluginContext context) => seen(context);
    }

    private static Task<ConfigTestHost> Start(SecretsTempDir dir, Action<CliBuilder>? configure = null) =>
        ConfigTestHost.StartAsync(cli =>
        {
            cli.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            configure?.Invoke(cli);
        });

    private static string Iso(long ms) => CliSecretExpiry.Iso(ms);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static CliSecretPut Dated(string? value, long expiresMs) => new() { Value = value, Dates = new CliSecretDates { ExpiresAt = Iso(expiresMs), ExpiresAtSet = true } };

    private static async Task Until(Func<bool> check)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!check() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(check());
    }

    // ---- the settings of the vault

    [Fact]
    public async Task TheSettingsKeepVersionsAndDueSoonDays_HaveFormHintsBounds_AndChangeTheVaultAtOnce()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        var view = await h.Config.GetAsync("secrets", ConfigTestHost.All);
        Assert.Equal(("Secrets", "The secrets vault: version history and the expiry warning", 35), (view.Title, view.Description, view.Order));
        var section = Assert.Single(view.Sections);
        Assert.Equal(("secrets", "Secrets vault"), (section.Id, section.Title));
        var keep = section.Entries.Single(e => e.Key == "keepVersions");
        var soon = section.Entries.Single(e => e.Key == "dueSoonDays");
        Assert.Equal(("number", "10", "versions", "History", 0.0, 50.0, "10", "Versions kept"), (keep.Type, keep.Value!.ToJsonString(), keep.Unit, keep.Group, keep.Validation!.Min, keep.Validation.Max, keep.Placeholder, keep.Label));
        Assert.Equal(("number", "14", "days", "Expiry", 0.0, 365.0, "14", "Warn before expiry"), (soon.Type, soon.Value!.ToJsonString(), soon.Unit, soon.Group, soon.Validation!.Min, soon.Validation.Max, soon.Placeholder, soon.Label));
        await Assert.ThrowsAnyAsync<Exception>(() => h.Config.UpdateAsync("secrets", "secrets", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"keepVersions":51}""") }, ConfigTestHost.All));
        await Assert.ThrowsAnyAsync<Exception>(() => h.Config.UpdateAsync("secrets", "secrets", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"keepVersions":-1}""") }, ConfigTestHost.All));
        await h.Config.UpdateAsync("secrets", "secrets", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"keepVersions":2}""") }, ConfigTestHost.All);
        var s = h.Service<CliSecrets>();
        foreach (var v in new[] { "value-one-111", "value-two-222", "value-three-3", "value-four-44" }) await s.SetAsync("h", v);
        Assert.Equal([4L, 3L, 2L], (await s.VersionsAsync("h", 1, 20)).Items.Select(v => v.Version));
        await s.PutAsync("d", Dated("dated-value-1", Now + 20 * Day));
        Assert.Equal("ok", (await s.DescribeAsync("d"))!.Status);
        await h.Config.UpdateAsync("secrets", "secrets", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"dueSoonDays":30}""") }, ConfigTestHost.All);
        Assert.Equal("due_soon", (await s.DescribeAsync("d"))!.Status);
    }

    // ---- the expiry check in a server

    [Fact]
    public async Task TheExpiryCheck_ANotificationForSecretsAdmin_AHealthEntryAndAnEventForEachChange_OkAgainRemovesThem()
    {
        using var dir = new SecretsTempDir();
        var events = new List<string>();
        await using var h = await Start(dir);
        h.Service<ICliEventBus>().Subscribe("secrets:expiring", (e, _) =>
        {
            lock (events) events.Add($"{e.Data["name"]}:{e.Data["status"]}");
            return Task.CompletedTask;
        });
        var s = h.Service<CliSecrets>();
        var notes = h.Service<ICliNotifications>();
        var health = h.Service<ICliServiceHealth>();
        await s.PutAsync("prod/db", Dated("expired-value-1", Now - Day));
        await s.PutAsync("prod/api", Dated("soon-value-1111", Now + 2 * Day));
        await Until(() => notes.Get("secret.expiry:prod/api") != null && notes.Get("secret.expiry:prod/db") != null);
        var note = notes.Get("secret.expiry:prod/db")!;
        Assert.Equal(("secret", "error", "secrets:admin"), (note.Kind, note.Severity, note.RequiredPermission));
        Assert.Equal("""{"name":"prod/db","status":"expired"}""", note.Data!.ToJsonString());
        Assert.Equal("due_soon", notes.Get("secret.expiry:prod/api")!.Data!["status"]!.GetValue<string>());
        var entry = health.GetAll().Single(x => x.Id == "secrets-expiry");
        Assert.Equal("1 secret expired, 1 due soon", entry.LastError);
        Assert.DoesNotContain("expired-value-1", System.Text.Json.JsonSerializer.Serialize(new object?[] { note, health.GetAll() }));
        await Until(() => { lock (events) return events.Count == 2; });
        Assert.Equal(["prod/api:due_soon", "prod/db:expired"], events.Order(StringComparer.Ordinal));
        // the next state of one: one more event
        await s.PutAsync("prod/api", Dated(null, Now - Day));
        await Until(() => { lock (events) return events.Count == 3; });
        Assert.Equal("prod/api:expired", events[^1]);
        await s.PutAsync("prod/db", new CliSecretPut { Dates = new CliSecretDates { ExpiresAtSet = true } });
        await s.PutAsync("prod/api", new CliSecretPut { Dates = new CliSecretDates { ExpiresAtSet = true } });
        await Until(() => health.GetAll().All(x => x.Id != "secrets-expiry"));
        Assert.Null(notes.Get("secret.expiry:prod/db"));
        Assert.Null(notes.Get("secret.expiry:prod/api"));
    }

    [Fact]
    public async Task TheEventIsDeclaredForSecretsAdmin_NeverATrigger()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        var e = h.Service<ICliEventCatalog>().All().Single(x => x.Type == "secrets:expiring");
        Assert.Equal("Secrets", e.Group);
        Assert.False(e.Triggers);
        Assert.Equal(CliEventAudienceKind.Rule, e.Audience.Kind);
        Assert.Equal("secrets:admin", e.Audience.Permission);
        Assert.Equal(["name", "status", "at"], e.Schema!["properties"]!.AsObject().Select(f => f.Key));
    }

    // ---- use per consumer

    [Fact]
    public async Task AFlowReadCountsAsFlowId_TheOldCallWithoutOneAsFlow_APluginViewAsPluginId_AndTheOldFlowServiceStillWorks()
    {
        using var dir = new SecretsTempDir();
        ICliSecrets? weather = null;
        await using var h = await Start(dir, cli => cli.AddPlugin(new Entry("weather", c => weather = c.Secrets), id: "weather"));
        var s = h.Service<CliSecrets>();
        await s.SetAsync("shared/token", "token-value-123");
        var flows = h.Service<IFlowSecretService>();
        Assert.Equal("token-value-123", flows.Get("shared/token"));
        Assert.Equal("token-value-123", flows.Get("shared/token", new FlowSecretReader("f-1", "nightly")));
        Assert.Null(flows.Get("nothing"));
        Assert.Equal(["flow", "flow:f-1"], s.UsageOf("shared/token").Select(u => u.Consumer).Order(StringComparer.Ordinal));
        weather!.Get("shared/token");
        Assert.Equal(["flow", "flow:f-1", "plugin:weather"], s.UsageOf("shared/token").Select(u => u.Consumer).Order(StringComparer.Ordinal));
    }

    private static CliSecrets MakeVault(SecretsTempDir dir) => new(new CliSecretsOptions { Store = new JsonFileSecretStore(dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Usage = new CliSecretUsageStore(null) });

    [Fact]
    public async Task ASettingsReadIsCountedAsSettingProviderSectionKey_AProbeCountsNothing_TheOldCallWithoutTheSettingKeepsWorkingAsSetting()
    {
        using var dir = new SecretsTempDir();
        var secrets = MakeVault(dir);
        await secrets.StartAsync();
        await secrets.SetAsync("shared-key", "shared-value-1");
        var resolver = new CliConfigSecretResolver(secrets);
        Assert.Equal("shared-value-1", resolver.Resolve("secret://shared-key", new CliConfigSecretContext("weather", "api", "apiKey")));
        Assert.Equal(["setting:weather/api/apiKey"], secrets.UsageOf("shared-key").Select(r => r.Consumer));
        Assert.Equal("shared-value-1", resolver.Resolve("secret://shared-key", new CliConfigSecretContext("weather", "api", "apiKey", Probe: true)));
        Assert.Equal(1, secrets.UsageOf("shared-key")[0].Count);
        Assert.Equal("shared-value-1", resolver.Resolve("secret://shared-key"));
        Assert.Equal(["setting", "setting:weather/api/apiKey"], secrets.UsageOf("shared-key").Select(r => r.Consumer).Order(StringComparer.Ordinal));
        secrets.Stop();
    }

    [Fact]
    public async Task AConnectionReadsItsSecretsAsConnectionName()
    {
        using var dir = new SecretsTempDir();
        var secrets = MakeVault(dir);
        await secrets.StartAsync();
        var connections = new CliConnections(new CliConnectionsOptions
        {
            Store = new JsonFileConnectionStore(dir.File("connections.json")), Secrets = secrets, Logger = new SecretsTestLogger(), DataDir = dir.Path,
        });
        await connections.StartAsync();
        await secrets.SetAsync("shared:pw", "shared-password-1");
        await connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = ConnectionsTestRig.Json("""{"host":"h","database":"d","password":{"secretRef":"shared:pw"}}""") });
        Assert.Contains("Password=shared-password-1", connections.Resolve("main")!.ConnectionString);
        Assert.Contains("connection:main", secrets.UsageOf("shared:pw").Select(u => u.Consumer));
        connections.Stop();
        secrets.Stop();
    }

    // ---- the notification link

    [Fact]
    public async Task TheExpiryNotificationLinksToTheSecretsTabOfTheSystemPage_FilteredByTheStatus()
    {
        using var dir = new SecretsTempDir();
        long clock = DateTimeOffset.Parse("2026-12-28T12:00:00.000Z").ToUnixTimeMilliseconds();
        var secrets = new CliSecrets(new CliSecretsOptions { Store = new JsonFileSecretStore(dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Clock = () => clock });
        await secrets.StartAsync();
        await secrets.PutAsync("old", new CliSecretPut { Value = "old-value-111", Dates = new CliSecretDates { ExpiresAt = "2026-12-01T00:00:00Z", ExpiresAtSet = true } });
        await secrets.PutAsync("soon", new CliSecretPut { Value = "soon-value-11", Dates = new CliSecretDates { ExpiresAt = "2026-12-30T00:00:00Z", ExpiresAtSet = true } });
        var links = new Dictionary<string, string?>();
        var notes = new RecordingNotes(links);
        new CliSecretExpiryMonitor(new CliSecretExpiryMonitorOptions { Secrets = secrets, Notifications = notes, Publish = _ => { }, Now = () => clock }).Check();
        Assert.Equal("/system/secrets?status=expired", links["old"]);
        Assert.Equal("/system/secrets?status=due_soon", links["soon"]);
        secrets.Stop();
    }

    private sealed class RecordingNotes(Dictionary<string, string?> links) : ICliNotifications
    {
        public CliNotification Notify(CliNotificationInput input)
        {
            links[input.Data!["name"]!.GetValue<string>()] = input.Link;
            return new CliNotification { Id = "n_1", Key = input.Key, Kind = input.Kind, Severity = input.Severity, Title = input.Title, Message = input.Message ?? "", CreatedAt = "t", UpdatedAt = "t" };
        }
        public bool Resolve(string key) => false;
        public int ResolveMissing(string prefix, IEnumerable<string> keep) => 0;
        public CliNotification? Get(string key) => null;
    }
}

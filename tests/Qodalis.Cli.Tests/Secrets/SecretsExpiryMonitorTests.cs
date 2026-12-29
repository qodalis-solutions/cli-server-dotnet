using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>The hourly check (Node <c>secrets-expiry.test.ts</c>, "the hourly check"): one notification, one event and a health line for each change of state.</summary>
public sealed class SecretsExpiryMonitorTests : IDisposable
{
    private const long Day = 86_400_000;
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];
    private long _clock = DateTimeOffset.Parse("2026-12-28T12:00:00.000Z").ToUnixTimeMilliseconds();

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private string Iso(long ms) => CliSecretExpiry.Iso(ms);

    private async Task<CliSecrets> Make()
    {
        var s = new CliSecrets(new CliSecretsOptions
        {
            Store = new JsonFileSecretStore(_dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Clock = () => _clock, DueSoonDays = () => 14,
        });
        _started.Add(s);
        await s.StartAsync();
        return s;
    }

    private static CliSecretPut Put(string? value, string? expires = null, bool clear = false) =>
        new() { Value = value, Dates = new CliSecretDates { ExpiresAt = expires, ExpiresAtSet = clear || expires != null } };

    private sealed class Notes(Dictionary<string, CliNotification>? start = null) : ICliNotifications
    {
        public Dictionary<string, CliNotification> Map { get; } = start ?? [];
        public CliNotification Notify(CliNotificationInput input)
        {
            var n = new CliNotification { Id = "n_" + Map.Count, Key = input.Key, Kind = input.Kind, Severity = input.Severity, Title = input.Title, Message = input.Message ?? "", Link = input.Link, RequiredPermission = input.RequiredPermission, Data = input.Data, CreatedAt = "t", UpdatedAt = "t" };
            Map[input.Key] = n;
            return n;
        }
        public bool Resolve(string key) => Map.Remove(key);
        public int ResolveMissing(string prefix, IEnumerable<string> keep)
        {
            var k = keep.ToHashSet();
            var gone = Map.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal) && !k.Contains(x)).ToList();
            foreach (var key in gone) Map.Remove(key);
            return gone.Count;
        }
        public CliNotification? Get(string key) => Map.GetValueOrDefault(key);
    }

    private (Notes Notes, List<CliSecretExpiringEvent> Events, List<string> Health, CliSecretExpiryMonitor Monitor) Rig(CliSecrets secrets, Dictionary<string, CliNotification>? start = null)
    {
        var notes = new Notes(start);
        var events = new List<CliSecretExpiringEvent>();
        var health = new List<string>();
        var monitor = new CliSecretExpiryMonitor(new CliSecretExpiryMonitorOptions
        {
            Secrets = secrets, Notifications = notes, Publish = events.Add, HealthOk = () => health.Add("ok"), HealthFailing = m => health.Add("failing: " + m), Now = () => _clock,
        });
        return (notes, events, health, monitor);
    }

    [Fact]
    public async Task OneNotificationOneEventAndAHealthLineForEachChange_NoneRepeated_ResolvedWhenOkAgain_NoValueInAny()
    {
        var s = await Make();
        await s.PutAsync("db/pw", Put("super-secret-value-1", Iso(_clock + 3 * Day)));
        await s.PutAsync("fine", Put("fine-value-111"));
        await s.PutAsync("old", Put("old-secret-111", Iso(_clock - Day)));
        var (notes, events, health, monitor) = Rig(s);
        monitor.Check();
        Assert.Equal(["secret.expiry:db/pw", "secret.expiry:old"], notes.Map.Keys.Order(StringComparer.Ordinal));
        var old = notes.Map["secret.expiry:old"];
        Assert.Equal(("secret", "error", "secrets:admin", "/system/secrets?status=expired"), (old.Kind, old.Severity, old.RequiredPermission, old.Link));
        Assert.Equal("""{"name":"old","status":"expired"}""", old.Data!.ToJsonString());
        Assert.Equal("The secret old has expired. Replace its value or move its date.", old.Message);
        Assert.Equal("warning", notes.Map["secret.expiry:db/pw"].Severity);
        Assert.Equal(["db/pw:due_soon", "old:expired"], events.Select(e => $"{e.Name}:{e.Status}").Order(StringComparer.Ordinal));
        Assert.Equal("failing: 1 secret expired, 1 due soon", health[^1]);
        monitor.Check();
        monitor.Check();
        Assert.Equal(2, events.Count);
        _clock += 4 * Day;
        monitor.Check();
        Assert.Contains("db/pw:expired", events.Select(e => $"{e.Name}:{e.Status}"));
        Assert.Equal(3, events.Count);
        await s.PutAsync("db/pw", Put(null, Iso(_clock + 200 * Day)));
        monitor.Check();
        Assert.False(notes.Map.ContainsKey("secret.expiry:db/pw"));
        await s.DeleteAsync("old");
        monitor.Check();
        Assert.Empty(notes.Map);
        Assert.Equal("ok", health[^1]);
        var everything = string.Join("|", notes.Map.Values.Select(n => n.Message)) + string.Join("|", events.Select(e => e.Name + e.Status)) + string.Join("|", health);
        Assert.DoesNotMatch("super-secret|old-secret|fine-value", everything);
    }

    [Fact]
    public async Task ARestartWithTheNotificationsKept_MakesNoEventForAnUnchangedState_AndOneForAChangedState()
    {
        var s = await Make();
        await s.PutAsync("x", Put("x-value-11111", Iso(_clock + Day)));
        var first = Rig(s);
        first.Monitor.Check();
        Assert.Single(first.Events);
        var second = Rig(s, first.Notes.Map);
        second.Monitor.Check();
        Assert.Empty(second.Events);
        _clock += 2 * Day;
        var third = Rig(s, first.Notes.Map);
        third.Monitor.Check();
        Assert.Equal(["expired"], third.Events.Select(e => e.Status));
    }

    [Fact]
    public async Task AManagedSecretIsSkipped_AnOverdueOneWarnsAndTheHealthLineSaysSo()
    {
        var s = await Make();
        await s.SetAsync("config:a:b:c", "managed-value-1", CliSecretSetOptions.OwnedBy(null, "managed", managed: true));
        await s.PutAsync("rot", new CliSecretPut { Value = "rot-value-1111", Dates = new CliSecretDates { RotateEveryDays = 1, RotateEveryDaysSet = true } });
        _clock += 2 * Day;
        var (notes, events, health, monitor) = Rig(s);
        monitor.Check();
        Assert.Equal(["secret.expiry:rot"], notes.Map.Keys);
        Assert.Equal("A secret is overdue for rotation", notes.Map["secret.expiry:rot"].Title);
        Assert.Equal("failing: 1 overdue for rotation", health[^1]);
        Assert.Single(events);
    }

    [Fact]
    public async Task Start_ChecksAtOnce_AndStopEndsTheTimer()
    {
        var s = await Make();
        await s.PutAsync("x", Put("x-value-11111", Iso(_clock + Day)));
        var (_, events, _, monitor) = Rig(s);
        monitor.Start();
        Assert.Single(events);
        monitor.Stop();
    }
}

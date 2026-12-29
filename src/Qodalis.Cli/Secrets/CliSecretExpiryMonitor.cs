using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>A change of a secret's state: published as <c>secrets:expiring</c> (the name and the state, never a value).</summary>
public sealed record CliSecretExpiringEvent(string Name, string Status, string At);

/// <summary>What <see cref="CliSecretExpiryMonitor"/> reads and writes.</summary>
public sealed class CliSecretExpiryMonitorOptions
{
    public required CliSecrets Secrets { get; init; }
    public required ICliNotifications Notifications { get; init; }

    /// <summary>Publishes <c>secrets:expiring</c>.</summary>
    public required Action<CliSecretExpiringEvent> Publish { get; init; }

    /// <summary>The entry of the server health list: failing with a line, or ok (the entry is registered only while a secret is expired or overdue).</summary>
    public Action? HealthOk { get; init; }
    public Action<string>? HealthFailing { get; init; }

    public Func<long>? Now { get; init; }
    public TimeSpan? Interval { get; init; }
}

/// <summary>
/// Checks the secrets at start and every hour (spec 1b.3): one notification for the holders of <c>secrets:admin</c> and one <c>secrets:expiring</c> event for each
/// change of a secret's state (the state is kept in the notification, so a restart repeats nothing), and a health entry counting the secrets that are expired or
/// overdue. No value is in any of them.
/// </summary>
public sealed class CliSecretExpiryMonitor(CliSecretExpiryMonitorOptions options)
{
    /// <summary>The notification key of a secret's state: <c>secret.expiry:&lt;name&gt;</c>.</summary>
    public const string NotificationPrefix = "secret.expiry:";

    /// <summary>The entry of the server health list.</summary>
    public const string HealthId = "secrets-expiry";

    public const string EventType = "secrets:expiring";

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly object _gate = new();
    private Timer? _timer;

    public void Start()
    {
        Check();
        lock (_gate) _timer ??= new Timer(_ => { try { Check(); } catch { /* the next hour tries again */ } }, null, options.Interval ?? Hour, options.Interval ?? Hour);
    }

    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private static (string Severity, string Title, Func<string, string> Message) TextOf(string status) => status switch
    {
        CliSecretStatuses.Expired => ("error", "A secret has expired", n => $"The secret {n} has expired. Replace its value or move its date."),
        CliSecretStatuses.Overdue => ("warning", "A secret is overdue for rotation", n => $"The secret {n} should have been rotated by now. Rotate it: the password of the service itself is not changed by rotating the secret."),
        _ => ("warning", "A secret expires or is due for rotation soon", n => $"The secret {n} expires or is due for rotation within the warning period."),
    };

    public void Check()
    {
        lock (_gate)
        {
            var at = CliSecretExpiry.Iso(options.Now?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var keep = new List<string>();
            int expired = 0, overdue = 0, dueSoon = 0;
            foreach (var info in options.Secrets.ListSync())
            {
                if (info.Managed || info.Status == CliSecretStatuses.Ok) continue;
                if (info.Status == CliSecretStatuses.Expired) expired++;
                else if (info.Status == CliSecretStatuses.Overdue) overdue++;
                else dueSoon++;
                var key = NotificationPrefix + info.Name;
                keep.Add(key);
                var known = options.Notifications.Get(key)?.Data?["status"]?.GetValue<string>();
                if (known == info.Status) continue;
                var (severity, title, message) = TextOf(info.Status);
                options.Notifications.Notify(new CliNotificationInput
                {
                    Key = key, Kind = "secret", Severity = severity, Title = title, Message = message(info.Name),
                    Link = $"/system/secrets?status={info.Status}", RequiredPermission = "secrets:admin",
                    Data = new JsonObject { ["name"] = info.Name, ["status"] = info.Status },
                });
                options.Publish(new CliSecretExpiringEvent(info.Name, info.Status, at));
            }
            options.Notifications.ResolveMissing(NotificationPrefix, keep);
            var parts = new List<string>();
            if (expired > 0) parts.Add($"{expired} {(expired == 1 ? "secret" : "secrets")} expired");
            if (overdue > 0) parts.Add($"{overdue} overdue for rotation");
            if (dueSoon > 0) parts.Add($"{dueSoon} due soon");
            if (expired > 0 || overdue > 0) options.HealthFailing?.Invoke(string.Join(", ", parts));
            else options.HealthOk?.Invoke();
        }
    }
}

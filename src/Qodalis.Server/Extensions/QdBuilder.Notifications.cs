using Qodalis.Server.Notifications;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    /// <summary>Where the system notifications are kept and how many (<see cref="ConfigureNotifications"/>).</summary>
    public QdNotificationsOptions NotificationsOptions { get; } = new();

    /// <summary>
    /// The server's system notifications (<c>GET /api/v1/qd/notifications</c>, the Console's bell, the
    /// <c>notifications</c> command): <c>Notify(new() { Key, Kind, Severity, Title, Message, Link?, RequiredPermission? })</c>
    /// adds or updates the notification of a key, <c>Resolve(key)</c> removes it once the condition ended. Usable from
    /// the host's code and plugins' registrations (events start once the server runs); the same service is
    /// <see cref="Qodalis.Server.Abstractions.Notifications.IQdNotifications"/> and <see cref="QdNotificationService"/> in the container.
    /// Kept in <c>&lt;data dir&gt;/notifications.json</c>.
    /// </summary>
    public QdNotificationService Notifications { get; } = new();

    /// <summary>
    /// Where the notifications are kept (<c>File</c>, default <c>&lt;data dir&gt;/notifications.json</c>; <c>Persist = false</c>
    /// keeps them in memory) and how many: <c>MaxItems</c> (500), <c>MaxAgeDays</c> after their last change (30).
    /// Throws <see cref="ArgumentException"/> for an invalid limit.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.ConfigureNotifications(o =&gt; o.MaxAgeDays = 7);
    /// </code>
    /// </example>
    public QdBuilder ConfigureNotifications(Action<QdNotificationsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(NotificationsOptions);
        NotificationsOptions.Validate();
        return this;
    }
}

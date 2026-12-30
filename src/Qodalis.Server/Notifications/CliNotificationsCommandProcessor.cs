using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Models;

namespace Qodalis.Server.Notifications;

/// <summary>
/// <c>notifications</c>: the caller's system notifications from the terminal. <c>list [--unread] [--severity s]</c>,
/// <c>read &lt;id&gt;|--all</c>, <c>clear &lt;id&gt; [--all]</c> (<c>--all</c> clears it for everyone and needs
/// <c>notifications:manage</c>). An id may be shortened to a unique prefix, or be the notification's key.
/// </summary>
public sealed class CliNotificationsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly NotificationsListProcessor _list;

    /// <param name="service">The server's notifications.</param>
    /// <param name="viewer">The command's caller as a reader (the signed-in user, or the one reader of an open server).</param>
    public CliNotificationsCommandProcessor(QdNotificationService service, Func<QdNotificationViewer> viewer)
    {
        _list = new NotificationsListProcessor(service, viewer);
        Processors = [_list, new NotificationsReadProcessor(service, viewer), new NotificationsClearProcessor(service, viewer)];
    }

    public override string Command { get; set; } = "notifications";
    public override string Description { get; set; } = "System notifications: updates, restarts, plugin problems, security warnings";
    public override string? Module { get; set; } = "notifications";
    public override string? Icon { get; set; } = "🔔";

    /// <summary><c>notifications</c> alone: the list.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        _list.HandleOutputAsync(command, output, cancellationToken);

    private static readonly Dictionary<string, string> SeverityMark = new()
    {
        [QdNotificationSeverities.Info] = "i",
        [QdNotificationSeverities.Warning] = "!",
        [QdNotificationSeverities.Error] = "x",
    };

    /// <summary>One notification as a line: <c>* ! 2026-11-26 10:00  Restart required  (n_ab12…)</c>.</summary>
    public static string FormatLine(QdNotification n) =>
        $"{(n.Read == true ? " " : "*")} {SeverityMark.GetValueOrDefault(n.Severity, " ")} {ShortTime(n.UpdatedAt)}  {n.Title}  ({n.Id})";

    private static string ShortTime(string iso) => iso.Replace('T', ' ')[..Math.Min(16, iso.Length)];

    private static readonly Dictionary<string, string> StateTones = new() { ["unread"] = CliTones.Accent, ["read"] = CliTones.Muted };

    private static readonly Dictionary<string, string> SeverityTones = new()
    {
        [QdNotificationSeverities.Info] = CliTones.Info,
        [QdNotificationSeverities.Warning] = CliTones.Warning,
        [QdNotificationSeverities.Error] = CliTones.Error,
    };

    /// <summary>An error text, exit code 1.</summary>
    private static Task<int> Fail(ICliOutput output, string text)
    {
        output.Error(text);
        return Task.FromResult(1);
    }

    internal static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is "True" or "true" or "";

    /// <summary>A notification by its id, a unique id prefix or its key; else the error line.</summary>
    internal static (QdNotification? Found, string? Error) Find(QdNotificationService service, QdNotificationViewer viewer, string reference)
    {
        if (service.Find(viewer, reference) is { } exact) return (exact, null);
        var matches = service.List(viewer).Items.Where(n => n.Id.StartsWith(reference, StringComparison.Ordinal) || n.Key == reference).ToList();
        return matches.Count switch
        {
            1 => (matches[0], null),
            0 => (null, $"Error: notification not found: {reference}"),
            _ => (null, $"Error: {reference} matches {matches.Count} notifications; use the full id"),
        };
    }

    private sealed class NotificationsListProcessor(QdNotificationService service, Func<QdNotificationViewer> viewer) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "list";
        public override string Description { get; set; } = "Lists your notifications, newest first (* unread)";

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "unread", Description = "Only the unread ones", Type = CommandParameterType.Boolean },
            new CliCommandParameterDescriptor
            {
                Name = "severity", Description = "Only info, warning or error", Type = CommandParameterType.String,
                AllowedValues = [.. QdNotificationSeverities.All],
            },
        ];

        /// <summary>
        /// Output v2: an info line (count, unread), a table State (status unread/read), Severity (status), Updated
        /// (datetime), Title, Message, ID (code); each row opens <c>notifications read &lt;id&gt;</c>; action Mark all read.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var unread = Flag(command, "unread");
            var severity = command.Args.TryGetValue("severity", out var raw) ? raw?.ToString() : null;
            var list = service.List(viewer(), unread, string.IsNullOrEmpty(severity) ? null : severity);
            if (list.Items.Count == 0)
            {
                output.Info(unread ? "No unread notifications." : "No notifications.");
                return Task.FromResult(0);
            }
            output.Info($"{list.Items.Count} notification(s), {list.UnreadCount} unread");
            output.Table(list.Items.Select(n => new object?[] { n.Read == true ? "read" : "unread", n.Severity, n.UpdatedAt, n.Title, n.Message, n.Id }),
            [
                Col.Status("State", StateTones),
                Col.Status("Severity", SeverityTones),
                Col.DateTime("Updated"),
                Col.Text("Title"),
                Col.Text("Message"),
                Col.Code("ID"),
            ], new CliTableOptions { RowCommand = row => $"notifications read {((object?[])row)[5]}" });
            if (list.UnreadCount > 0) output.Actions([new CliAction { Label = "Mark all read", Command = "notifications read --all" }]);
            return Task.FromResult(0);
        }
    }

    private sealed class NotificationsReadProcessor(QdNotificationService service, Func<QdNotificationViewer> viewer) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "read";
        public override string Description { get; set; } = "Marks a notification read (notifications read <id>), or all of them (--all)";
        public override bool? AcceptsRawInput { get; set; } = true;

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "all", Description = "Mark every notification read", Type = CommandParameterType.Boolean },
        ];

        /// <summary>Output v2: a success text.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var reader = viewer();
            if (Flag(command, "all"))
            {
                output.Success($"Marked {service.MarkAllRead(reader)} notification(s) read.");
                return Task.FromResult(0);
            }
            var reference = QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(reference)) return Fail(output, "Error: usage: notifications read <id> | notifications read --all");
            var (found, error) = Find(service, reader, reference);
            if (found == null) return Fail(output, error!);
            service.MarkRead(reader, found.Id);
            output.Success($"Read: {found.Title}");
            return Task.FromResult(0);
        }
    }

    private sealed class NotificationsClearProcessor(QdNotificationService service, Func<QdNotificationViewer> viewer) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override string Command { get; set; } = "clear";
        public override string Description { get; set; } =
            $"Dismisses a notification for you (notifications clear <id>); --all clears it for everyone ({QdNotificationConstants.ManagePermission})";
        public override bool? ValueRequired { get; set; } = true;

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "all", Description = $"Clear it for every user ({QdNotificationConstants.ManagePermission})", Type = CommandParameterType.Boolean,
            },
        ];

        /// <summary>Output v2: a success text.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var reader = viewer();
            var reference = QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(reference)) return Fail(output, "Error: usage: notifications clear <id> [--all]");
            var all = Flag(command, "all");
            if (all && !reader.Can(QdNotificationConstants.ManagePermission))
                return Fail(output, $"Error: forbidden: missing permission {QdNotificationConstants.ManagePermission}");
            var (found, error) = Find(service, reader, reference);
            if (found == null) return Fail(output, error!);
            if (all)
            {
                service.Clear(reader, found.Id);
                output.Success($"Cleared for everyone: {found.Title}");
                return Task.FromResult(0);
            }
            service.Dismiss(reader, found.Id);
            output.Success($"Dismissed: {found.Title}");
            return Task.FromResult(0);
        }
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;

namespace Qodalis.Server.Notifications;

/// <summary>
/// The server's own notifications (the same keys, texts and resolution as the Node and Python servers): restart
/// required, the anonymous-admin security warning, and plugins that failed to load or need configuration at this start.
/// They need <c>admin:access</c>.
/// </summary>
public static class QdSystemNotifications
{
    /// <summary>The permission the server's own notifications need (the Console's audience).</summary>
    public const string Permission = QdRoutePolicy.AdminAccess;

    /// <summary>"Restart required" while changes wait for a restart; resolved once none do (so after every start).</summary>
    public static void SyncRestart(IQdNotifications notifications, IReadOnlyList<QdRestartRequirement> pending)
    {
        if (pending.Count == 0)
        {
            notifications.Resolve(QdNotificationKeys.RestartRequired);
            return;
        }
        var message = string.Join('\n', pending.Select(p => string.IsNullOrEmpty(p.Description) ? p.Id : p.Description));
        notifications.Notify(new QdNotificationInput
        {
            Key = QdNotificationKeys.RestartRequired,
            Kind = "restart",
            Severity = QdNotificationSeverities.Warning,
            Title = pending.Count == 1 ? "Restart required: 1 change waits for a restart" : $"Restart required: {pending.Count} changes wait for a restart",
            Message = message.Length > 2000 ? message[..2000] : message,
            Link = "/",
            RequiredPermission = Permission,
            Data = new JsonObject { ["pending"] = new JsonArray(pending.Select(p => (JsonNode?)p.Id).ToArray()) },
        });
    }

    /// <summary>The security warning while <c>AllowAnonymousAdmin</c> is on (on a server without sign-in); resolved when it is off.</summary>
    public static void SyncAnonymousAdmin(IQdNotifications notifications, bool on)
    {
        if (!on)
        {
            notifications.Resolve(QdNotificationKeys.AnonymousAdmin);
            return;
        }
        notifications.Notify(new QdNotificationInput
        {
            Key = QdNotificationKeys.AnonymousAdmin,
            Kind = "security",
            Severity = QdNotificationSeverities.Warning,
            Title = "Anyone can administer this server",
            Message = "AllowAnonymousAdmin is on and no sign-in protects the server: anyone who can reach it can install plugins (code that runs in the server), change its configuration and restart it. Protect it with the users plugin, or turn AllowAnonymousAdmin off.",
            Link = "/config",
            RequiredPermission = Permission,
        });
    }

    /// <summary>
    /// "Plugin failed to load", "Plugin needs configuration" and "Plugin needs other plugins" from what this start
    /// loaded; the notifications of plugins that load now (or are gone) are resolved.
    /// </summary>
    public static void SyncPlugins(IQdNotifications notifications, IReadOnlyList<QdServerPluginState> states)
    {
        var failed = new List<string>();
        var needs = new List<string>();
        var dependencies = new List<string>();
        foreach (var s in states)
        {
            if (s.Status == QdServerPluginStatuses.Failed)
            {
                var key = QdNotificationKeys.PluginFailedPrefix + s.Name;
                if (!QdNotificationInput.IsValidKey(key)) continue;
                failed.Add(key);
                var message = $"{s.Package}@{s.Version}: {s.Error ?? "unknown error"}";
                notifications.Notify(new QdNotificationInput
                {
                    Key = key,
                    Kind = "plugin",
                    Severity = QdNotificationSeverities.Error,
                    Title = Title($"Plugin {s.Name} failed to load"),
                    Message = message.Length > 2000 ? message[..2000] : message,
                    Link = $"/plugins/{Uri.EscapeDataString(s.Package)}",
                    RequiredPermission = Permission,
                    Data = new JsonObject
                    {
                        ["plugin"] = s.Name, ["package"] = s.Package, ["version"] = s.Version, ["source"] = s.Source, ["error"] = s.Error,
                    },
                });
            }
            else if (s.Status == QdServerPluginStatuses.NeedsConfiguration)
            {
                var key = QdNotificationKeys.PluginNeedsConfigurationPrefix + s.Name;
                if (!QdNotificationInput.IsValidKey(key)) continue;
                needs.Add(key);
                var missing = s.Missing ?? [];
                notifications.Notify(new QdNotificationInput
                {
                    Key = key,
                    Kind = "plugin",
                    Severity = QdNotificationSeverities.Warning,
                    Title = Title($"Plugin {s.Name} needs configuration"),
                    Message = $"Set {(missing.Count > 0 ? string.Join(", ", missing) : "its required settings")}, then restart the server.",
                    Link = $"/config?provider={Uri.EscapeDataString(s.Settings ?? s.Name)}",
                    RequiredPermission = Permission,
                    Data = new JsonObject
                    {
                        ["plugin"] = s.Name, ["package"] = s.Package, ["version"] = s.Version, ["source"] = s.Source,
                        ["missing"] = new JsonArray(missing.Select(m => (JsonNode?)m).ToArray()),
                    },
                });
            }
            else if (s.Status == QdServerPluginStatuses.NeedsDependencies)
            {
                var key = QdNotificationKeys.PluginNeedsDependenciesPrefix + s.Name;
                if (!QdNotificationInput.IsValidKey(key)) continue;
                dependencies.Add(key);
                // Only what blocks it: an optional plugin that is absent is no problem
                var problems = QdPluginDependencyResolver.Blocking(s.Dependencies ?? []);
                var message = problems.Count > 0
                    ? string.Join('\n', problems.Select(d => d.Message ?? QdPluginDependencyResolver.Message(d)))
                    : "A plugin it requires did not load.";
                notifications.Notify(new QdNotificationInput
                {
                    Key = key,
                    Kind = "plugin",
                    Severity = QdNotificationSeverities.Warning,
                    Title = Title($"Plugin {s.Name} needs other plugins"),
                    Message = message.Length > 2000 ? message[..2000] : message,
                    Link = $"/plugins/{Uri.EscapeDataString(s.Package)}",
                    RequiredPermission = Permission,
                    Data = new JsonObject
                    {
                        ["plugin"] = s.Name, ["package"] = s.Package, ["version"] = s.Version, ["source"] = s.Source,
                        ["dependencies"] = System.Text.Json.JsonSerializer.SerializeToNode(problems.Take(20).ToList()),
                    },
                });
            }
        }
        notifications.ResolveMissing(QdNotificationKeys.PluginFailedPrefix, failed);
        notifications.ResolveMissing(QdNotificationKeys.PluginNeedsConfigurationPrefix, needs);
        notifications.ResolveMissing(QdNotificationKeys.PluginNeedsDependenciesPrefix, dependencies);
    }

    private static string Title(string title) => title.Length > 200 ? title[..200] : title;
}

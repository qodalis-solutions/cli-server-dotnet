using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.MessagingPluginEntry), Id = "messaging", Order = 55)]

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// The messaging plugin from the Console (or <c>qd.AddPlugin&lt;MessagingPluginEntry&gt;(new { devProvider = "capture" })</c>):
/// <c>IQdMessaging.SendAsync</c> with queued, retried delivery and failover, templates, the delivery log, suppressions and provider
/// webhooks. Kept in memory unless <c>Qodalis.Server.Plugin.Messaging.EfCore</c> sets a store. Provider packages (<c>smtp</c>, <c>resend</c>,
/// <c>fcm</c>, <c>telegram</c>) register their provider types on it.
/// </summary>
public sealed class MessagingPluginEntry : IQdPluginEntry
{
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "secret", Label = "Secret", Description = "Encrypts stored provider secrets and signs unsubscribe links; keep it the same across restarts",
            Type = QdConfigEntryTypes.Secret, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 200 },
        },
        new()
        {
            Key = "publicUrl", Placeholder = "https://api.example.com", Label = "Public URL", Description = "https://api.example.com: the unsubscribe links of marketing email start with it",
            Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "perRecipientPerHour", Unit = "messages", Label = "Messages per recipient per hour", Description = "Per channel and address; transactional high-priority messages are exempt; 0 turns the limit off",
            Type = QdConfigEntryTypes.Number, Default = 20, RequiresRestart = true, Validation = new QdConfigValidation { Min = 0, Max = 100000 },
        },
        new()
        {
            Key = "retentionDays", Unit = "days", Label = "Retention (days)", Description = "Delivered, sent and failed messages older than this are deleted daily",
            Type = QdConfigEntryTypes.Number, Default = 90, RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 3650 },
        },
        new()
        {
            Key = "maxAttachmentBytes", Unit = "bytes", Label = "Largest attachments (bytes)",
            Description = "The most decoded bytes of attachments one message takes (10485760 = 10 MB); a send over it is refused with attachments_too_large",
            Type = QdConfigEntryTypes.Number, Default = 10485760, RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 104857600 },
        },
        new()
        {
            Key = "devProvider", Label = "Development provider", Description = "console: log every message; capture: keep it in the capture inbox; empty: none (add providers in the Console or code)",
            Type = QdConfigEntryTypes.Enum, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Options = ["", "console", "capture"] },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions { Title = "Messaging", Description = "Email, SMS, push and chat through providers", Settings = [.. Settings] });
        context.Builder.AddMessaging(o =>
        {
            if (settings.Text("secret") is { Length: > 0 } secret) o.Secret = secret;
            if (settings.Text("publicUrl") is { Length: > 0 } url) o.PublicUrl = url;
            o.PerRecipientPerHour = (int)settings.Number("perRecipientPerHour", 20);
            o.RetentionDays = (int)settings.Number("retentionDays", 90);
            o.MaxAttachmentBytes = (int)settings.Number("maxAttachmentBytes", MessageAttachmentLimits.DefaultMaxAttachmentBytes);
            if (settings.Text("devProvider") is "console" or "capture") o.DevProvider = settings.Text("devProvider");
        });
    }
}

/// <summary>The Console's Messaging page (<c>@qodalis/console-module-messaging</c>).</summary>
public static class MessagingConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "messaging",
        Title = "Messaging",
        Icon = "✉️",
        Group = "system",
        Order = 40,
        Permission = MessagingPermissions.Read,
    };
}

/// <summary>Registers the messaging plugin.</summary>
public static class QdBuilderMessagingExtensions
{
    /// <summary>
    /// Adds the messaging plugin: <see cref="IQdMessaging"/> for other plugins and the host, the admin API (<c>/api/v1/qd/messaging</c>), the
    /// anonymous webhook and unsubscribe endpoints (<c>/api/qd/messaging</c>), the <c>messaging</c> commands, the MCP tools, the permissions,
    /// the delivery worker and the Console's Messaging page when the package carries its build. In memory unless a store package
    /// (<c>AddMessagingEfCore</c>) sets one, in either order. Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddMessaging(m =&gt; { m.PerRecipientPerHour = 50; m.ResolveRecipients((user, channel) =&gt; ...); }).AddMessagingResend();
    /// </code>
    /// </example>
    public static QdBuilder AddMessaging(this QdBuilder builder, Action<MessagingOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(MessagingService))) return builder;
        var options = new MessagingOptions();
        configure?.Invoke(options);

        var assembly = typeof(MessagingService).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddEventsOnce(MessagingEvents.Source, MessagingEvents.Declare);
        builder.AddPermissionsOnce("messaging", p => p.Group("Messaging")
            .Add(MessagingPermissions.Send, "Send messages (email, SMS, push, chat)")
            .Add(MessagingPermissions.Read, "See the delivery log (addresses masked), stats and the capture inbox")
            .Add(MessagingPermissions.Manage, "See addresses and bodies, edit templates, retry and cancel messages")
            .Add(MessagingPermissions.Admin, "Providers and the suppression list"));
        builder.AddRoutePermission(MessagingController.Prefix, MessagingPermissions.Read, MessagingPermissions.Manage);
        builder.AddRoutePermission($"{MessagingController.Prefix}/send", MessagingPermissions.Send, MessagingPermissions.Send);
        builder.AddRoutePermission($"{MessagingController.Prefix}/templates", MessagingPermissions.Manage, MessagingPermissions.Manage);
        builder.AddRoutePermission($"{MessagingController.Prefix}/providers", MessagingPermissions.Admin, MessagingPermissions.Admin);
        builder.AddRoutePermission($"{MessagingController.Prefix}/suppressions", MessagingPermissions.Admin, MessagingPermissions.Admin);
        // provider webhooks (signature-checked) and the unsubscribe link are anonymous
        builder.AddPublicRoute(MessagingPublicController.Prefix);

        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IMessagingStore, InMemoryMessagingStore>();
        builder.Services.AddSingleton<MessagingService>();
        // The lists forms and flow steps pick from: the template keys and the channels with their providers, for who may send or manage messages
        var senders = new[] { MessagingPermissions.Send, MessagingPermissions.Manage, MessagingPermissions.Admin };
        builder.AddChoiceProvider("messaging.templates", async request =>
        {
            if (builder.RuntimeServices?.GetService<MessagingService>() is not { } messaging) return [];
            return (await messaging.TemplateChoicesAsync()).Select(t => new Qodalis.Server.Abstractions.Config.QdConfigChoice { Value = t.Key, Description = string.Join(", ", t.Channels) }).ToList();
        }, new Qodalis.Server.Abstractions.Config.QdChoiceProviderOptions { Permission = senders, Replace = true });
        builder.AddChoiceProvider("messaging.channels", request =>
        {
            if (builder.RuntimeServices?.GetService<MessagingService>() is not { } messaging) return Task.FromResult<IReadOnlyList<Qodalis.Server.Abstractions.Config.QdConfigChoice>>([]);
            IReadOnlyList<Qodalis.Server.Abstractions.Config.QdConfigChoice> list = [.. messaging.ChannelChoices().Select(c => new Qodalis.Server.Abstractions.Config.QdConfigChoice
            {
                Value = c.Channel,
                Description = c.Providers.Count > 0 ? string.Join(", ", c.Providers) : null,
                Badge = c.Providers.Count > 0 ? null : "no provider",
            })];
            return Task.FromResult(list);
        }, new Qodalis.Server.Abstractions.Config.QdChoiceProviderOptions { Permission = senders, Replace = true });
        builder.Services.AddSingleton<IQdMessaging>(sp => sp.GetRequiredService<MessagingService>());
        builder.Services.AddHostedService<MessagingBackground>();
        // The flow step messaging.send, collected by the flows plugin when it is mounted (this plugin does not reference it)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider, MessagingFlowSteps>();
        builder.AddProcessor<MessagingCommands>();
        builder.Services.AddMcpToolProvider<MessagingMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        builder.AddConsoleModule(MessagingConsolePage.Module, assembly);
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the messaging store, before or after <see cref="AddMessaging"/>.</summary>
    public static QdBuilder SetMessagingStore<T>(this QdBuilder builder) where T : class, IMessagingStore
    {
        builder.Services.RemoveAll<IMessagingStore>();
        builder.Services.AddSingleton<IMessagingStore, T>();
        return builder;
    }

    /// <summary>Registers a provider type (what a provider package such as <c>AddMessagingResend</c> does); adds the plugin when it is not there yet.</summary>
    public static QdBuilder AddMessagingProviderType<T>(this QdBuilder builder) where T : MessageProviderType, new()
    {
        builder.Services.AddSingleton<MessageProviderType>(new T());
        return builder;
    }
}

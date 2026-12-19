# Qodalis.Cli.Plugin.Messaging.EfCore

EF Core store for the messaging plugin.

```csharp
cli.AddMessaging().AddMessagingEfCore(o => o.UseNpgsql(connectionString));   // the plugin's own context, tables created on first use
cli.AddMessaging().AddMessagingEfCore<MyDbContext>();                          // your context: modelBuilder.ApplyQcliMessaging() + your migrations
```

Tables: `QcliMessages`, `QcliMessageEvents`, `QcliMessageRecipients`, `QcliMessageTemplates`, `QcliMessageSuppressions`, `QcliMessageProviders`, `QcliMessageCapture`. The databases plugin offers them as the `qcli-messaging` schema source (`AddMessagingSchema`).

Attachments: the content is kept in `QcliMessageAttachments` (`OwnerId`, `Position`, `Name`, `ContentType`, `Size`, `Content`), and `QcliMessages` and `QcliMessageCapture` have an `Attachments` column (JSON: name, type, size). The store adds the table and the columns on first use to a database of an earlier release, and the `qcli-messaging` source has a migration `2` for them; a host that maps the tables into its own context (`ApplyQcliMessaging()`) adds them in its own EF migration.

# Qodalis.Server.Plugin.Messaging.EfCore

EF Core store for the messaging plugin.

```csharp
qd.AddMessaging().AddMessagingEfCore(o => o.UseNpgsql(connectionString));   // the plugin's own context, tables created on first use
qd.AddMessaging().AddMessagingEfCore<MyDbContext>();                          // your context: modelBuilder.ApplyQdMessaging() + your migrations
```

Tables: `QdMessages`, `QdMessageEvents`, `QdMessageRecipients`, `QdMessageTemplates`, `QdMessageSuppressions`, `QdMessageProviders`, `QdMessageCapture`. The databases plugin offers them as the `qd-messaging` schema source (`AddMessagingSchema`).

Attachments: the content is kept in `QdMessageAttachments` (`OwnerId`, `Position`, `Name`, `ContentType`, `Size`, `Content`), and `QdMessages` and `QdMessageCapture` have an `Attachments` column (JSON: name, type, size). The store adds the table and the columns on first use to a database of an earlier release, and the `qd-messaging` source has a migration `2` for them; a host that maps the tables into its own context (`ApplyQdMessaging()`) adds them in its own EF migration.

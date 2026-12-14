# Qodalis.Cli.Plugin.Messaging.EfCore

EF Core store for the messaging plugin.

```csharp
cli.AddMessaging().AddMessagingEfCore(o => o.UseNpgsql(connectionString));   // the plugin's own context, tables created on first use
cli.AddMessaging().AddMessagingEfCore<MyDbContext>();                          // your context: modelBuilder.ApplyQcliMessaging() + your migrations
```

Tables: `QcliMessages`, `QcliMessageEvents`, `QcliMessageRecipients`, `QcliMessageTemplates`, `QcliMessageSuppressions`, `QcliMessageProviders`, `QcliMessageCapture`. The databases plugin offers them as the `qcli-messaging` schema source (`AddMessagingSchema`).

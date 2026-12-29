# Qodalis.Cli.Plugin.Events.EfCore

The database events transport of the Qodalis CLI Server over Entity Framework Core. With it, every copy of a server sees every event and a group handler acts once across the copies. Failed deliveries are retried (5 s, 30 s, 3 min, 18 min) and kept as dead letters you can replay or discard.

```csharp
cli.AddEventsEfCore(o => o.UseNpgsql(connectionString));
// or from the Console: the plugin "events-efcore" (connection, tablePrefix; empty connection: its own SQLite file when it exists, else the default SQL connection)
```

Tables: `QcliEvents`, `QcliEventGroups`, `QcliEventDeliveries` (the prefix and schema are options). `QCLI_EVENTS_TRANSPORT=memory` ignores the plugin.

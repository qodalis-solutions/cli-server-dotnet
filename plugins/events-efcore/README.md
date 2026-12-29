# Qodalis.Server.Plugin.Events.EfCore

The database events transport of the Qodalis Server over Entity Framework Core. With it, every copy of a server sees every event and a group handler acts once across the copies. Failed deliveries are retried (5 s, 30 s, 3 min, 18 min) and kept as dead letters you can replay or discard.

```csharp
qd.AddEventsEfCore(o => o.UseNpgsql(connectionString));
// or from the Console: the plugin "events-efcore" (connection, tablePrefix; empty connection: its own SQLite file when it exists, else the default SQL connection)
```

Tables: `QdEvents`, `QdEventGroups`, `QdEventDeliveries` (the prefix and schema are options). `QD_EVENTS_TRANSPORT=memory` ignores the plugin.

# Qodalis.Server.Plugin.Flows.EfCore

EF Core store for [`Qodalis.Server.Plugin.Flows`](../flows): flows with their drafts, published versions, runs and step rows.

```csharp
qd.AddFlowsEfCore(o => o.UseSqlite("Data Source=flows.db"));
```

- Own context (`FlowsDbContext`, tables `QdFlows`, `QdFlowVersions`, `QdFlowRuns`, `QdFlowRunSteps`, `QdFlowActions`, `QdFlowTasks`, `QdFlowTaskActors`, `QdFlowHooks`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQdFlows()` and `cli.AddFlowsEfCore<AppDbContext>(...)` (your migrations create them).
- `AddFlowsSchema("db")` on the databases plugin adds the `qd-flows` schema source (migrations `1` to `7`, listed below) so the plugin's migrations create the tables.
- It replaces the in-memory `IFlowsStore` (in either order of `AddFlows` and `AddFlowsEfCore`). Everything the flows plugin keeps goes here: flows and versions, runs and step rows (with the signals kept for a step not yet parked), custom actions (`QdFlowActions`), tasks and their actors, webhook tokens, the change stamp instances sharing one database follow.
- Providers: SQLite, PostgreSQL, MySQL and SQL Server through EF Core; the multi-row insert size depends on `Database.ProviderName` (SQLite: 10 step rows and 50 run rows per statement, others 100 and 50) and on SQLite the store's writes are queued in process.
- Migrations `1` to `7` (the `qd-flows` source lists them in order): `1` the flow, version, run and step tables, `2` the status indexes, `3` the actions table, `4` the tasks tables, `5` `RunnersJson` on the flows, `6` the webhook tokens table (`QdFlowHooks`), `7` the `PendingJson` column of the runs table.
- Dates are ISO 8601 UTC text (`2026-12-24T10:00:00.000Z`), so text order is time order on every provider; documents (draft, definitions, state, input, output) are JSON text.
- A run is claimed with ONE `ExecuteUpdate` that repeats the due condition, so of two instances claiming one run exactly one wins. Candidates are read oldest first (at most ten times the limit) by one statement of three indexed `UNION ALL` branches (queued, waiting and due, running with an expired lease; none looks at `CancelRequested`, cancelling a waiting run makes its `WakeAt` the epoch), active runs are counted by one grouped query over `(Status, FlowId)`, and an idle tick is one query. Step rows and trigger starts are written with multi-row inserts (100 and 50 rows), a runs list by several statuses is a union of one `(Status, CreatedAt)` query per status.
- A draft is saved with an optimistic revision check (`UPDATE ... WHERE DraftRevision = @expected`); a checkpoint (run, step rows, last-run columns) is one transaction.
- Lists read no document column (`QdFlows.DraftJson`, the runs' state, trigger, input and output).

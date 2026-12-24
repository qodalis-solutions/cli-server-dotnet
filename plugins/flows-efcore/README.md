# Qodalis.Cli.Plugin.Flows.EfCore

EF Core store for [`Qodalis.Cli.Plugin.Flows`](../flows): flows with their drafts, published versions, runs and step rows.

```csharp
cli.AddFlowsEfCore(o => o.UseSqlite("Data Source=flows.db"));
```

- Own context (`FlowsDbContext`, tables `QcliFlows`, `QcliFlowVersions`, `QcliFlowRuns`, `QcliFlowRunSteps`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQcliFlows()` and `cli.AddFlowsEfCore<AppDbContext>(...)` (your migrations create them).
- `AddFlowsSchema("db")` on the databases plugin adds the `qcli-flows` schema source (migration `1`) so the plugin's migrations create the tables.
- It replaces the in-memory `IFlowsStore`.
- Dates are ISO 8601 UTC text (`2026-12-24T10:00:00.000Z`), so text order is time order on every provider; documents (draft, definitions, state, input, output) are JSON text.
- A run is claimed with ONE `ExecuteUpdate` that repeats the due condition, so of two instances claiming one run exactly one wins. Candidates are read oldest first (at most ten times the limit), active runs are counted by one grouped query, and an idle tick is one query.
- A draft is saved with an optimistic revision check (`UPDATE ... WHERE DraftRevision = @expected`); a checkpoint (run, step rows, last-run columns) is one transaction.
- Lists read no document column (`QcliFlows.DraftJson`, the runs' state, trigger, input and output).

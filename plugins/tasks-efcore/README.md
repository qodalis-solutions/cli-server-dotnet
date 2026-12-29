# Qodalis.Cli.Plugin.Tasks.EfCore

EF Core store for [`Qodalis.Cli.Plugin.Tasks`](../tasks): projects, members, statuses, labels, tasks with their assignees and labels, comments, activity, watchers, mentions and the reminder runs.

```csharp
cli.AddTasks();
cli.AddTasksEfCore(o => o.UseSqlite("Data Source=tasks.db"));
```

- Own context (`TasksDbContext`, tables `QcliTasksProjects`, `QcliTasksMembers`, `QcliTasksStatuses`, `QcliTasksLabels`, `QcliTasksTasks`, `QcliTasksAssignees`, `QcliTasksTaskLabels`, `QcliTasksComments`, `QcliTasksActivity`, `QcliTasksWatchers`, `QcliTasksMentions`, `QcliTasksReminderRuns`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQcliTasks()` and `cli.AddTasksEfCore<AppDbContext>(...)` (your migrations create them).
- `AddTasksSchema("db")` on the databases plugin adds the `qcli-tasks` schema source (migration `1` the tables, `2` the reminder runs table).
- It replaces the in-memory `ITasksStore` (in either order of `AddTasks` and `AddTasksEfCore`). As an entry: `TasksEfCorePluginEntry` (settings connection, table prefix; the old dialect and connection string are converted into a connection at the first start).
- Providers: SQLite, PostgreSQL and SQL Server through EF Core (a host with a MySQL provider maps the tables with `ApplyQcliTasks`). A rank's order is code-unit order, so the store sorts and compares the column `Rank` with the binary collation of the provider at query time (`C` on PostgreSQL, `Latin1_General_BIN2` on SQL Server, `utf8mb4_bin` on MySQL; SQLite compares by code unit already), whatever the column was created with: a host's own context is correct too. The plugin's own context also creates the column with that collation; in your own context call `modelBuilder.ApplyQcliTasks(Database)` (it passes the provider's collation) so the database can use the index `(StatusId, Rank)` for the order; plain `ApplyQcliTasks()` leaves the column on the database's default collation and the sort then runs without that index.
- Every write that touches several rows is one transaction that takes its row locks first, in an order that cannot deadlock: a status row (`FOR UPDATE`, `UPDLOCK, ROWLOCK` on SQL Server), then the task rows, then the project row; a deadlock with another writer is retried. A write into a status locks that status row before it reads anything, so on MySQL the transaction's snapshot starts at a locking read. SQLite has one writer, so the store queues its writes in process.
- A task gets its number from `UPDATE ... SET NextNumber = NextNumber + 1` on the project row inside the creating transaction (a failed insert takes none). A status delete locks the status rows and the tasks of the status, guards each task's update by the status id and reports only the tasks it really moved.
- Watchers are inserted by the unique key `(TaskId, UserId)`: two requests that add the same watcher at once are not an error (the second insert is refused by the database and ignored, under a savepoint inside a transaction).
- Dates are ISO 8601 UTC text, so text order is time order on every provider. Text searches lower-case both sides and use the provider's translation of `Contains`, which escapes `%`, `_` and `[`.

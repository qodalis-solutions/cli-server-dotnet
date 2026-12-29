using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Tasks.EfCore.TasksEfCorePluginEntry), Id = "tasks-efcore")]

namespace Qodalis.Server.Plugin.Tasks.EfCore;

/// <summary>
/// The tasks plugin's database storage from the Console (or <c>qd.AddPlugin&lt;TasksEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the server starts; without a connection it is
/// <c>needs-configuration</c> and the tasks stay in memory.
/// </summary>
public sealed class TasksEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Tasks storage", "The database the projects, tasks, comments and their people are kept in", "tasks.db");
        if (configure != null) context.Builder.AddTasksEfCore(configure, o => tables(o));
    }
}

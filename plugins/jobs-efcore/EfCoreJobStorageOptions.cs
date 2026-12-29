using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Jobs.EfCore;

/// <summary>
/// Options of the EF Core job storage: its tables' names (<c>QdJobExecutions</c>, <c>QdJobLogEntries</c>,
/// <c>QdJobStates</c> by default; <c>TablePrefix</c>, <c>Tables["JobStates"]</c>, <c>Schema</c>) and
/// <c>LegacyTableNames</c> to keep the old <c>job_*</c> names.
/// </summary>
public class EfCoreJobStorageOptions : QdTableNameOptions
{
}

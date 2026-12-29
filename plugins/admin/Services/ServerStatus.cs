using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Health;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>The host application (<c>app</c> of the status): <see cref="StartedAt"/> is the process start, as the status's own <c>startedAt</c>.</summary>
public sealed class AppSnapshot
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
    [JsonPropertyName("version")]
    public string? Version { get; init; }
    [JsonPropertyName("builtAt")]
    public string? BuiltAt { get; init; }
    [JsonPropertyName("startedAt")]
    public required string StartedAt { get; init; }
}

/// <summary>The server status (<c>GET /api/v1/qd/status</c> and <c>admin status</c>).</summary>
public sealed class StatusSnapshot
{
    [JsonPropertyName("uptimeSeconds")]
    public long UptimeSeconds { get; init; }
    /// <summary>The process working set in MB.</summary>
    [JsonPropertyName("memoryUsageMb")]
    public double MemoryUsageMb { get; init; }

    /// <summary>The RAM the server can use in MB (the container limit when one is set below the installed RAM); <c>null</c> when unknown.</summary>
    [JsonPropertyName("systemMemoryTotalMb")]
    public long? SystemMemoryTotalMb { get; init; }

    /// <summary>The memory in use in MB (the container's usage when limited, else the machine's); <c>null</c> when unknown.</summary>
    [JsonPropertyName("systemMemoryUsedMb")]
    public long? SystemMemoryUsedMb { get; init; }

    /// <summary><c>true</c> when <see cref="SystemMemoryTotalMb"/> is a container limit; <c>null</c> when unknown.</summary>
    [JsonPropertyName("memoryLimited")]
    public bool? MemoryLimited { get; init; }
    [JsonPropertyName("startedAt")]
    public required string StartedAt { get; init; }
    /// <summary>The host application: name, version and build time (<c>SetAppInfo</c>, <c>QD_APP_VERSION</c>, <c>QD_APP_BUILT_AT</c>), null when unset, and the process start.</summary>
    [JsonPropertyName("app")]
    public AppSnapshot App { get; init; } = new() { StartedAt = "" };
    [JsonPropertyName("platform")]
    public required string Platform { get; init; }
    [JsonPropertyName("platformVersion")]
    public required string PlatformVersion { get; init; }
    [JsonPropertyName("os")]
    public required string Os { get; init; }
    [JsonPropertyName("activeWsConnections")]
    public int ActiveWsConnections { get; init; }
    [JsonPropertyName("activeShellSessions")]
    public int ActiveShellSessions { get; init; }
    [JsonPropertyName("registeredCommands")]
    public int RegisteredCommands { get; init; }
    [JsonPropertyName("registeredJobs")]
    public int RegisteredJobs { get; init; }
    /// <summary>This copy's id among the copies of a server (also in the events hello and the transport).</summary>
    [JsonPropertyName("instanceId")]
    public string? InstanceId { get; init; }

    [JsonPropertyName("enabledFeatures")]
    public required List<string> EnabledFeatures { get; init; }

    /// <summary>Process CPU of the latest status sample (percent of one core); <c>null</c> before the second sample.</summary>
    [JsonPropertyName("cpuUsagePercent")]
    public double? CpuUsagePercent { get; init; }

    /// <summary>The cores the process may use: <c>cpuUsagePercent</c> is percent of ONE core and can exceed 100, so divide it by this for the machine's share.</summary>
    [JsonPropertyName("cpuCores")]
    public int CpuCores { get; init; }
}

/// <summary>
/// Reads the server status now: process metrics, the machine's (or container's) memory, the latest CPU sample and the
/// server's counts.
/// </summary>
public sealed class ServerStatus(IQdEventSocketManager eventSocketManager, ICliCommandRegistry commandRegistry, IServiceProvider services)
{
    /// <summary>The audit plugin's package id (the admin plugin does not reference it).</summary>
    private const string AuditPluginId = "Qodalis.Server.Plugin.Audit";

    /// <summary>The status now.</summary>
    public async Task<StatusSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        // A host may register its job manager as scoped (SetJobManager<T>()): this singleton holds the root provider,
        // so it reads the jobs in a scope of its own (resolving a scoped service from the root throws under scope validation)
        int registeredJobs;
        bool hasJobs;
        await using (var scope = services.CreateAsyncScope())
        {
            var jobs = scope.ServiceProvider.GetService<IQdJobManager>();
            hasJobs = jobs != null;
            registeredJobs = jobs == null ? 0 : (await jobs.GetJobsAsync(cancellationToken)).Count;
        }

        using var process = Process.GetCurrentProcess();
        var started = process.StartTime.ToUniversalTime();
        var system = SystemMemory.Read(services.GetService<SystemMemoryReaders>());
        var app = services.GetService<QdAppInfo>() ?? QdAppInfo.FromEnvironment();
        return new StatusSnapshot
        {
            App = new AppSnapshot { Name = app.Name, Version = app.Version, BuiltAt = app.BuiltAt, StartedAt = started.ToString("o") },
            UptimeSeconds = (long)(DateTime.UtcNow - started).TotalSeconds,
            MemoryUsageMb = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2),
            SystemMemoryTotalMb = system.TotalMb,
            SystemMemoryUsedMb = system.UsedMb,
            MemoryLimited = system.Limited,
            StartedAt = started.ToString("o"),
            Platform = "dotnet",
            PlatformVersion = RuntimeInformation.FrameworkDescription,
            Os = RuntimeInformation.OSDescription,
            ActiveWsConnections = eventSocketManager.GetClients().Count,
            ActiveShellSessions = services.GetService<IQdShellSessions>()?.Count ?? 0,
            RegisteredCommands = commandRegistry.Processors.Count,
            RegisteredJobs = registeredJobs,
            EnabledFeatures = EnabledFeatures(hasJobs),
            InstanceId = services.GetService<Qodalis.Server.Events.QdServerInstance>()?.InstanceId,
            CpuUsagePercent = services.GetService<StatusHistory>()?.Latest?.CpuPercent,
            CpuCores = Math.Max(1, Environment.ProcessorCount),
        };
    }

    private List<string> EnabledFeatures(bool hasJobs)
    {
        var features = new List<string>();

        // AddFileSystem() registers its options; IFileStorageProvider alone is always there (in-memory fallback).
        if (services.GetService<FileSystemOptions>() != null)
            features.Add("filesystem");

        if (hasJobs)
            features.Add("jobs");

        // The audit plugin serves the audit log (GET /api/v1/qd/audit); the users plugin adds it.
        if (services.GetService<QdInstalledPlugins>()?.All.Any(p => p.Id == AuditPluginId) == true)
            features.Add("audit");

        return features;
    }
}

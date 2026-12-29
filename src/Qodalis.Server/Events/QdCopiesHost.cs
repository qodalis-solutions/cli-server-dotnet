using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Extensions;
using Qodalis.Server.Health;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;

namespace Qodalis.Server.Events;

/// <summary>CPU (percent of one core, as <c>cpuUsagePercent</c> of <c>GET /status</c>) and memory (MB) of this process for a heartbeat: the status page's sampler when the admin plugin shares it, else the same calculation here.</summary>
public sealed class QdCopiesStatus(TimeProvider time, Func<(double? Cpu, double? Memory)?>? shared)
{
    /// <summary>The plugin service the admin plugin sets: its latest sample (the one <c>GET /status</c> reports).</summary>
    public const string Service = "status.latest";

    private readonly object _lock = new();
    private (DateTime At, TimeSpan Cpu)? _previous;

    public (double? Cpu, double? Memory) Read()
    {
        if (shared?.Invoke() is { } latest) return (latest.Cpu, latest.Memory is { } m ? Math.Round(m, 2) : null);
        var now = time.GetUtcNow().UtcDateTime;
        TimeSpan? cpu = null;
        double memory;
        try
        {
            using var process = Process.GetCurrentProcess();
            cpu = process.TotalProcessorTime;
            memory = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2);
        }
        catch
        {
            return (null, null);
        }
        double? percent = null;
        lock (_lock)
        {
            if (cpu is { } used && _previous is { } previous && now > previous.At)
                percent = Math.Round(Math.Max(0, (used - previous.Cpu).TotalMilliseconds / (now - previous.At).TotalMilliseconds * 100), 1);
            _previous = cpu is { } c ? (now, c) : null;
        }
        return (percent, memory);
    }
}

/// <summary>Whether the server is ready (<c>GET /status/ready</c>): the events bus attached to its transport, the host started, every plugin's ready probe done.</summary>
public sealed class QdReadiness(IServiceProvider services)
{
    private volatile bool _eventsStarted;

    internal void EventsStarted(bool started) => _eventsStarted = started;

    public bool IsReady()
    {
        if (!_eventsStarted) return false;
        if (services.GetService<IHostApplicationLifetime>() is { } lifetime && !lifetime.ApplicationStarted.IsCancellationRequested) return false;
        foreach (var probe in services.GetServices<IQdReadyProbe>())
            if (!probe.Ready.IsCompletedSuccessfully) return false;
        return true;
    }
}

/// <summary>The problems of the set of copies as items that need attention.</summary>
internal sealed class QdCopiesAttentionProvider(IServiceProvider services) : IQdAttentionProvider
{
    public string Source => "copies";

    public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken)
    {
        var copies = services.GetService<QdCopiesService>();
        IReadOnlyList<QdAttentionItem> items = copies == null ? [] :
        [
            .. copies.Problems().Select(p => new QdAttentionItem
            {
                Id = $"copies:{p.Key}", Level = p.Kind == "no_consumer" ? QdAttentionLevels.Error : QdAttentionLevels.Warning, Title = p.Title, Detail = p.Detail,
                Time = DateTimeOffset.FromUnixTimeMilliseconds(p.Since), Path = "/events", Source = "copies",
            }),
        ];
        return Task.FromResult(items);
    }
}

/// <summary>Builds the copies service of a host from what the host has (contract 29.1).</summary>
internal static class QdCopiesFactory
{
    public static string VersionOf(IServiceProvider sp)
    {
        if (sp.GetService<QdAppInfo>()?.Version is { Length: > 0 } app) return app;
        var informational = typeof(QdCopiesService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? typeof(QdCopiesService).Assembly.GetName().Version?.ToString() ?? "unknown";
        var plus = informational.IndexOf('+');
        return plus >= 0 ? informational[..plus] : informational;
    }

    public static QdCopiesService Create(IServiceProvider sp, QdPluginServices pluginServices)
    {
        var bus = sp.GetRequiredService<Services.QdEventBus>();
        var health = sp.GetService<IQdServiceHealth>();
        var status = new QdCopiesStatus(bus.Time, () => pluginServices.Get<Func<(double? Cpu, double? Memory)?>>(QdCopiesStatus.Service)?.Invoke());
        bool? Of(Func<IQdCopyRuns, bool?> pick)
        {
            var values = sp.GetServices<IQdCopyRuns>().Select(pick).Where(v => v != null).ToList();
            return values.Count > 0 ? values.Any(v => v == true) : null;
        }
        return new QdCopiesService(bus, new QdCopiesSource
        {
            Version = VersionOf(sp),
            Plugins = () => [.. (sp.GetService<QdInstalledPlugins>()?.All ?? []).Select(p => $"{p.Id}@{p.Version ?? "?"}")],
            Runs = () => (Of(r => r.Jobs), Of(r => r.Flows), Of(r => r.Outbox)),
            Failing = () => [.. (health?.GetAll() ?? []).Where(s => s.State == QdServiceStates.Failing && !s.Id.StartsWith("copies:", StringComparison.Ordinal))
                .Select(s => new QdHeartbeatHealth(s.Id, s.Name, string.IsNullOrEmpty(s.LastError) ? null : s.LastError))],
            Status = status.Read,
            EventsFailing = () => health?.GetAll().Any(s => s.Id == "events" && s.State == QdServiceStates.Failing) == true,
            Report = (key, title, failing, detail) =>
            {
                if (health == null) return;
                var id = $"copies:{key}";
                if (failing)
                {
                    health.Register(id, title, detail);
                    health.ReportFailure(id, detail ?? title);
                }
                else if (health.GetAll().Any(s => s.Id == id)) health.ReportOk(id);
            },
        });
    }
}

/// <summary>
/// <c>/api/v1/qd/status/live</c> and <c>/ready</c> (no sign-in, nothing revealed) and <c>/copies</c> (<c>admin:access</c>): the copies and their heartbeats (contract 29.1).
/// </summary>
[ApiController]
[Route("api/v1/qd/status")]
public class QdCopiesController(QdCopiesService copies, QdReadiness readiness, Services.QdEventBus bus, QdServerOptions options) : ControllerBase
{
    /// <summary>The server is up.</summary>
    [HttpGet("live")]
    [HttpHead("live")]
    public IActionResult Live()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new { status = "ok" });
    }

    /// <summary>The stores, the transport and the plugins are started; 503 with no body until then.</summary>
    [HttpGet("ready")]
    [HttpHead("ready")]
    public IActionResult Ready()
    {
        Response.Headers.CacheControl = "no-store";
        if (readiness.IsReady()) return Ok(new { status = "ok" });
        // No body: a probe only looks at the status
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return new EmptyResult();
    }

    /// <summary>The copies seen in the last 2 minutes and the problems found in the set.</summary>
    [HttpGet("copies")]
    public IActionResult GetCopies()
    {
        var principal = HttpContext.GetQdPrincipal();
        var allowed = principal != null ? principal.Can(QdRoutePolicy.AdminAccess) : !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, QdRoutePolicy.AdminAccess);
        if (!allowed) return StatusCode(403, new { error = $"forbidden: missing permission {QdRoutePolicy.AdminAccess}" });
        return Ok(new
        {
            instanceId = bus.InstanceId,
            transport = bus.TransportName,
            heartbeatSeconds = QdCopyLimits.HeartbeatMs / 1000,
            keptSeconds = QdCopyLimits.CopyTtlMs / 1000,
            droppedHeartbeats = copies.DroppedHeartbeats,
            items = copies.Copies().Select(c => new
            {
                instanceId = c.InstanceId, self = c.Self, role = c.Role, version = c.Version, startedAt = c.StartedAt, host = c.Host, heartbeatAge = c.HeartbeatAge, plugins = c.Plugins,
                // a JsonObject keeps the members that are null (the plugin is not mounted on that copy), as the other servers do
                runs = new System.Text.Json.Nodes.JsonObject { ["jobs"] = c.Runs.Jobs, ["flows"] = c.Runs.Flows, ["outbox"] = c.Runs.Outbox, ["groups"] = System.Text.Json.JsonSerializer.SerializeToNode(c.Runs.Groups) },
                health = c.Health.Select(h => h.Error == null ? (object)new { id = h.Id, name = h.Name } : new { id = h.Id, name = h.Name, error = h.Error }),
                status = c.Cores is { } cores ? (object)new { cpu = c.Cpu, cores, memory = c.Memory } : new { cpu = c.Cpu, memory = c.Memory },
            }),
            problems = copies.Problems().Select(p => new { kind = p.Kind, key = p.Key, title = p.Title, detail = p.Detail, since = QdCopyHeartbeats.Iso(DateTimeOffset.FromUnixTimeMilliseconds(p.Since)) }),
        });
    }
}

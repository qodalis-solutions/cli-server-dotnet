using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Health;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Events;

/// <summary>CPU (percent of one core, as <c>cpuUsagePercent</c> of <c>GET /status</c>) and memory (MB) of this process for a heartbeat: the status page's sampler when the admin plugin shares it, else the same calculation here.</summary>
public sealed class CliCopiesStatus(TimeProvider time, Func<(double? Cpu, double? Memory)?>? shared)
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
public sealed class CliReadiness(IServiceProvider services)
{
    private volatile bool _eventsStarted;

    internal void EventsStarted(bool started) => _eventsStarted = started;

    public bool IsReady()
    {
        if (!_eventsStarted) return false;
        if (services.GetService<IHostApplicationLifetime>() is { } lifetime && !lifetime.ApplicationStarted.IsCancellationRequested) return false;
        foreach (var probe in services.GetServices<ICliReadyProbe>())
            if (!probe.Ready.IsCompletedSuccessfully) return false;
        return true;
    }
}

/// <summary>The problems of the set of copies as items that need attention.</summary>
internal sealed class CliCopiesAttentionProvider(IServiceProvider services) : ICliAttentionProvider
{
    public string Source => "copies";

    public Task<IReadOnlyList<CliAttentionItem>> GetAsync(CancellationToken cancellationToken)
    {
        var copies = services.GetService<CliCopiesService>();
        IReadOnlyList<CliAttentionItem> items = copies == null ? [] :
        [
            .. copies.Problems().Select(p => new CliAttentionItem
            {
                Id = $"copies:{p.Key}", Level = p.Kind == "no_consumer" ? CliAttentionLevels.Error : CliAttentionLevels.Warning, Title = p.Title, Detail = p.Detail,
                Time = DateTimeOffset.FromUnixTimeMilliseconds(p.Since), Path = "/events", Source = "copies",
            }),
        ];
        return Task.FromResult(items);
    }
}

/// <summary>Builds the copies service of a host from what the host has (contract 29.1).</summary>
internal static class CliCopiesFactory
{
    public static string VersionOf(IServiceProvider sp)
    {
        if (sp.GetService<CliAppInfo>()?.Version is { Length: > 0 } app) return app;
        var informational = typeof(CliCopiesService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? typeof(CliCopiesService).Assembly.GetName().Version?.ToString() ?? "unknown";
        var plus = informational.IndexOf('+');
        return plus >= 0 ? informational[..plus] : informational;
    }

    public static CliCopiesService Create(IServiceProvider sp, CliPluginServices pluginServices)
    {
        var bus = sp.GetRequiredService<Services.CliEventBus>();
        var health = sp.GetService<ICliServiceHealth>();
        var status = new CliCopiesStatus(bus.Time, () => pluginServices.Get<Func<(double? Cpu, double? Memory)?>>(CliCopiesStatus.Service)?.Invoke());
        bool? Of(Func<ICliCopyRuns, bool?> pick)
        {
            var values = sp.GetServices<ICliCopyRuns>().Select(pick).Where(v => v != null).ToList();
            return values.Count > 0 ? values.Any(v => v == true) : null;
        }
        return new CliCopiesService(bus, new CliCopiesSource
        {
            Version = VersionOf(sp),
            Plugins = () => [.. (sp.GetService<CliInstalledPlugins>()?.All ?? []).Select(p => $"{p.Id}@{p.Version ?? "?"}")],
            Runs = () => (Of(r => r.Jobs), Of(r => r.Flows), Of(r => r.Outbox)),
            Failing = () => [.. (health?.GetAll() ?? []).Where(s => s.State == CliServiceStates.Failing && !s.Id.StartsWith("copies:", StringComparison.Ordinal))
                .Select(s => new CliHeartbeatHealth(s.Id, s.Name, string.IsNullOrEmpty(s.LastError) ? null : s.LastError))],
            Status = status.Read,
            EventsFailing = () => health?.GetAll().Any(s => s.Id == "events" && s.State == CliServiceStates.Failing) == true,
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
/// <c>/api/v1/qcli/status/live</c> and <c>/ready</c> (no sign-in, nothing revealed) and <c>/copies</c> (<c>admin:access</c>): the copies and their heartbeats (contract 29.1).
/// </summary>
[ApiController]
[Route("api/v1/qcli/status")]
public class CliCopiesController(CliCopiesService copies, CliReadiness readiness, Services.CliEventBus bus, CliServerOptions options) : ControllerBase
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
        var principal = HttpContext.GetCliPrincipal();
        var allowed = principal != null ? principal.Can(CliRoutePolicy.AdminAccess) : !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, CliRoutePolicy.AdminAccess);
        if (!allowed) return StatusCode(403, new { error = $"forbidden: missing permission {CliRoutePolicy.AdminAccess}" });
        return Ok(new
        {
            instanceId = bus.InstanceId,
            transport = bus.TransportName,
            heartbeatSeconds = CliCopyLimits.HeartbeatMs / 1000,
            keptSeconds = CliCopyLimits.CopyTtlMs / 1000,
            droppedHeartbeats = copies.DroppedHeartbeats,
            items = copies.Copies().Select(c => new
            {
                instanceId = c.InstanceId, self = c.Self, role = c.Role, version = c.Version, startedAt = c.StartedAt, host = c.Host, heartbeatAge = c.HeartbeatAge, plugins = c.Plugins,
                // a JsonObject keeps the members that are null (the plugin is not mounted on that copy), as the other servers do
                runs = new System.Text.Json.Nodes.JsonObject { ["jobs"] = c.Runs.Jobs, ["flows"] = c.Runs.Flows, ["outbox"] = c.Runs.Outbox, ["groups"] = System.Text.Json.JsonSerializer.SerializeToNode(c.Runs.Groups) },
                health = c.Health.Select(h => h.Error == null ? (object)new { id = h.Id, name = h.Name } : new { id = h.Id, name = h.Name, error = h.Error }),
                status = c.Cores is { } cores ? (object)new { cpu = c.Cpu, cores, memory = c.Memory } : new { cpu = c.Cpu, memory = c.Memory },
            }),
            problems = copies.Problems().Select(p => new { kind = p.Kind, key = p.Key, title = p.Title, detail = p.Detail, since = CliCopyHeartbeats.Iso(DateTimeOffset.FromUnixTimeMilliseconds(p.Since)) }),
        });
    }
}

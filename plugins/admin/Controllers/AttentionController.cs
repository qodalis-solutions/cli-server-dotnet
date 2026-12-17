using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Abstractions.Insights;
using Qodalis.Cli.Health;

namespace Qodalis.Cli.Plugin.Admin.Controllers;

/// <summary>"Needs attention" (<c>GET /api/v1/qcli/attention</c>, permission <c>admin:access</c>).</summary>
[ApiController]
public class AttentionController(CliAttentionService attention) : ControllerBase
{
    /// <summary>
    /// The items of every contributor: errors first, then newest first, cached for 30 seconds. A contributor that
    /// throws or takes over 5 seconds is listed as one warning.
    /// </summary>
    [HttpGet("api/v1/qcli/attention")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var result = await attention.GetAsync(cancellationToken);
        return Ok(new
        {
            items = result.Items.Select(Project),
            generatedAt = TimeBuckets.Format(result.GeneratedAt),
        });
    }

    /// <summary>An item as JSON: the unset optional fields (detail, count, time, path) are left out; source is always there.</summary>
    private static Dictionary<string, object?> Project(CliAttentionItem i)
    {
        var item = new Dictionary<string, object?> { ["id"] = i.Id, ["level"] = i.Level, ["title"] = i.Title };
        if (i.Detail != null) item["detail"] = i.Detail;
        if (i.Count != null) item["count"] = i.Count;
        if (i.Time is { } t) item["time"] = TimeBuckets.Format(t);
        if (i.Path != null) item["path"] = i.Path;
        item["source"] = i.Source ?? "";
        return item;
    }
}

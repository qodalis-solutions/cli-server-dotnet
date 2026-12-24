using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// <c>/api/v1/qcli/events</c> (the route policy requires <c>events:read</c>):
/// <c>GET /catalog?q=&amp;page=&amp;size=</c> answers <c>{ items: [{ type, description, group, source, permission?, schema?, sample? }], total }</c>,
/// sorted by type; <c>q</c> matches the type and the description. A bad <c>page</c> or <c>size</c> is a 400 <c>{ error, field }</c>.
/// </summary>
[ApiController]
[Route("api/v1/qcli/events")]
public class CliEventsController(ICliEventCatalog catalog) : ControllerBase
{
    /// <summary>The declared event types.</summary>
    [HttpGet("catalog")]
    public IActionResult GetCatalog([FromQuery] string? q = null)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        return Ok(CliListPage.Of(catalog.Search(q), page, size));
    }
}

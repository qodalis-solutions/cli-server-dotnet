using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Controllers;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Plugin.Admin.Controllers;

/// <summary>
/// Admin controller for listing active WebSocket client connections.
/// </summary>
[ApiController]
[Route("api/v1/qcli/ws/clients")]
public class WsClientsController : ControllerBase
{
    private readonly ICliEventSocketManager _eventSocketManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="WsClientsController"/> class.
    /// </summary>
    public WsClientsController(ICliEventSocketManager eventSocketManager)
    {
        _eventSocketManager = eventSocketManager;
    }

    /// <summary>
    /// Returns a list of all active WebSocket clients with connection metadata.
    /// </summary>
    [HttpGet]
    public IActionResult GetClients()
    {
        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var q = CliListPage.QueryOf(this)["q"].ToString();
        var clients = _eventSocketManager.GetClients().Where(c => CliListPage.Matches(q, c.Id, c.RemoteAddress, c.Type)).ToList();
        var views = clients.Select(c => new { id = c.Id, connectedAt = c.ConnectedAt, remoteAddress = c.RemoteAddress, type = c.Type }).ToList();
        // without a page the answer is what it always was
        if (!paged) return Ok(new { clients = views, total = views.Count });
        // newest connection first
        return Ok(CliListPage.Of([.. views.OrderByDescending(v => v.connectedAt)], page, size));
    }
}

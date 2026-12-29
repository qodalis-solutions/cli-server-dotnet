using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Controllers;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Admin.Controllers;

/// <summary>
/// Admin controller for listing active WebSocket client connections.
/// </summary>
[ApiController]
[Route("api/v1/qd/ws/clients")]
public class WsClientsController : ControllerBase
{
    private readonly IQdEventSocketManager _eventSocketManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="WsClientsController"/> class.
    /// </summary>
    public WsClientsController(IQdEventSocketManager eventSocketManager)
    {
        _eventSocketManager = eventSocketManager;
    }

    /// <summary>
    /// Returns a list of all active WebSocket clients with connection metadata.
    /// </summary>
    [HttpGet]
    public IActionResult GetClients()
    {
        var paged = QdListPage.TryRead(QdListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var q = QdListPage.QueryOf(this)["q"].ToString();
        var clients = _eventSocketManager.GetClients().Where(c => QdListPage.Matches(q, c.Id, c.RemoteAddress, c.Type)).ToList();
        // Deprecated: the same as GET /api/v1/qd/events/connections (events:admin), with the old field names kept
        var views = clients.Select(c => new
        {
            id = c.Id, connectedAt = c.ConnectedAt, remoteAddress = c.RemoteAddress, address = c.RemoteAddress, type = c.Type,
            protocol = c.Protocol, userId = c.UserId, userName = c.UserName, subscriptions = c.Subscriptions, sent = c.Sent, dropped = c.Dropped,
        }).ToList();
        // without a page the answer is what it always was
        if (!paged) return Ok(new { clients = views, total = views.Count });
        // newest connection first
        return Ok(QdListPage.Of([.. views.OrderByDescending(v => v.connectedAt)], page, size));
    }
}

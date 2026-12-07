using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Admin.Services;

namespace Qodalis.Cli.Plugin.Admin.Controllers;

/// <summary>
/// The pages plugins add to the Qodalis Console (the Console's <c>docs/extensions.md</c>), at
/// <c>/api/v1/qcli/console/extensions</c> and the old <c>/api/v1/qcli/dashboard/extensions</c> (the same answer; pages hidden by the <c>console</c> config provider carry <c>menu: false</c>). Every
/// page is listed; the Console hides those the user may not see and each plugin's own API enforces access. Read on every request, so
/// pages added and removed at runtime (the marketplace's plugins, marked <c>source: marketplace</c>) show at once.
/// </summary>
[ApiController]
[Route("api/v1/qcli/console")]
[Route("api/v1/qcli/dashboard")]
public class ConsoleExtensionsController(CliConsoleExtensions extensions, ConsoleMarketplace? marketplace = null,
    AdminConfigProviders.ConsoleConfigProvider? console = null) : ControllerBase
{
    /// <summary>The registered extensions, in registration order.</summary>
    [HttpGet("extensions")]
    public IActionResult List()
    {
        Response.Headers.CacheControl = "no-cache";
        var all = extensions.All;
        var hidden = console?.HiddenPages() ?? [];
        bool Marketplace(CliConsoleExtension e) => marketplace?.HasExtension(e.Id) == true;
        if (hidden.Count == 0 && !all.Any(Marketplace)) return Ok(new { extensions = all });
        return Ok(new
        {
            extensions = all.Select(e =>
            {
                var hide = hidden.Contains(e.Id);
                if (!Marketplace(e) && !hide) return (object)e;
                var node = JsonSerializer.SerializeToNode(e)!.AsObject();
                if (Marketplace(e)) node["source"] = "marketplace";
                // No menu field unless the page is hidden, so the answer is unchanged when nothing is
                if (hide) node["menu"] = false;
                return node;
            }).ToList(),
        });
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;

namespace Qodalis.Server.Plugin.Admin.Controllers;

/// <summary>
/// The pages plugins add to the Qodalis Console (the Console's <c>docs/extensions.md</c>), at
/// <c>/api/v1/qd/console/extensions</c> (pages hidden by the <c>console</c> config provider carry <c>menu: false</c>). Every
/// page is listed; the Console hides those the user may not see and each plugin's own API enforces access. Read on every request, so
/// pages added and removed at runtime (the marketplace's plugins, marked <c>source: marketplace</c>) show at once.
/// </summary>
[ApiController]
[Route("api/v1/qd/console")]
public class ConsoleExtensionsController(QdConsoleExtensions extensions, ConsoleMarketplace? marketplace = null,
    AdminConfigProviders.ConsoleConfigProvider? console = null, Qodalis.Server.ErrorPages.QdErrorPages? errorPages = null) : ControllerBase
{
    /// <summary>
    /// The built-in error pages (404, 403, 500, 503) with their tokens, in the language of <c>language</c> (else <c>Accept-Language</c>): what the editor of the
    /// <c>errorPages</c> settings starts from and previews "Reset to default" with.
    /// </summary>
    [HttpGet("error-pages/defaults")]
    public IActionResult ErrorPageDefaults([FromQuery] string? language = null)
    {
        Response.Headers.CacheControl = "no-cache";
        var wanted = language ?? Request.Headers.AcceptLanguage.ToString();
        var items = Qodalis.Server.ErrorPages.QdErrorPageText.Statuses.Select(status => new
        {
            status = (int)status,
            setting = Qodalis.Server.ErrorPages.QdErrorPageText.SettingOf(status),
            html = errorPages?.DefaultPage(status, wanted) ?? "",
        }).ToList();
        return Ok(new { items, total = items.Count });
    }

    /// <summary>The registered extensions, in registration order.</summary>
    [HttpGet("extensions")]
    public IActionResult List()
    {
        Response.Headers.CacheControl = "no-cache";
        var all = extensions.All;
        var hidden = console?.HiddenPages() ?? [];
        bool Marketplace(QdConsoleExtension e) => marketplace?.HasExtension(e.Id) == true;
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

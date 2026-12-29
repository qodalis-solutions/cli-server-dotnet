using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Controllers;

/// <summary>
/// <c>GET /api/v1/qd/choices/{provider}?q=&amp;&lt;params&gt;</c> → <c>{ items, total }</c> (at most 50 items): the options of a choice provider for the caller. Any signed-in caller (and an
/// unprotected server) may ask; a provider that needs a permission answers an empty list without it. 404 <c>unknown_choice_provider</c>.
/// <c>/api/v1/qd/config/choices/{provider}</c> (the admin plugin, <c>config:read</c>) answers through the same registry.
/// </summary>
[ApiController]
[Route("api/v1/qd/choices")]
public sealed class QdChoicesController(QdConfigChoices choices, QdServerOptions serverOptions) : ControllerBase
{
    [HttpGet("{provider}")]
    public async Task<IActionResult> Get(string provider)
    {
        Response.Headers.CacheControl = "no-store";
        if (!choices.Has(provider)) return NotFound(new { error = $"unknown choice provider: {provider}", code = "unknown_choice_provider" });
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        string? q = null;
        foreach (var (key, values) in Request.Query)
        {
            if (key == "q") q = values.FirstOrDefault();
            else parameters[key] = values.FirstOrDefault() ?? "";
        }
        return Ok(await choices.ListAsync(provider, new QdConfigChoiceRequest
        {
            Q = string.IsNullOrEmpty(q) ? null : q,
            Params = parameters,
            Caller = QdConfigContexts.Of(HttpContext, serverOptions, "api"),
        }));
    }
}

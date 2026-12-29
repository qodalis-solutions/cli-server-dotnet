using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Admin.Controllers;

/// <summary>
/// The config API over the server's config providers (<see cref="ICliConfigService"/>):
/// <list type="bullet">
/// <item><c>GET /</c>: <c>{ defaultStore, providers: [...] }</c>: the store providers use unless they have their own, and the providers the caller may see (<c>config:read</c>), each stored one with its <c>store</c></item>
/// <item><c>GET /choices/{provider}?q=&amp;&lt;params&gt;</c>: <c>{ items, total }</c>, the options a choice provider offers the caller (at most 50 in <c>items</c>, <c>total</c> the matches); 404 <c>unknown_choice_provider</c></item>
/// <item><c>GET /{provider}</c>: one provider</item>
/// <item><c>PATCH /{provider}/{section}</c>: <c>{ changes, version? }</c> (<c>config:write</c>): 200 with the section, 400
/// <c>{ error, errors }</c> per key, 403, 404, 409 <c>{ error, version }</c> when the version is stale</item>
/// </list>
/// </summary>
[ApiController]
[Route("api/v1/qcli/config")]
public class ConfigController : ControllerBase
{
    private readonly ICliConfigService _service;
    private readonly CliServerOptions _serverOptions;
    private readonly ILogger<ConfigController> _logger;

    public ConfigController(ICliConfigService service, CliServerOptions serverOptions, ILogger<ConfigController> logger)
    {
        _service = service;
        _serverOptions = serverOptions;
        _logger = logger;
    }

    /// <summary>
    /// Who is asking: the server's caller on a protected server, else the Console session (the static admin of
    /// password mode may do everything).
    /// </summary>
    public static CliConfigContext ContextOf(HttpContext http, CliServerOptions serverOptions)
    {
        if (serverOptions.RequireAuthentication && http.GetCliPrincipal() != null)
            return CliConfigContexts.Of(http, serverOptions, "api");
        var principal = http.GetCliPrincipal();
        if (principal != null)
            return new CliConfigContext(new CliConfigCaller(principal.UserId, principal.UserName, principal.Permissions, principal.Groups, principal.TokenId), principal.Can, "api");
        var user = http.Items["AdminUser"] as ClaimsPrincipal;
        return CliConfigContext.For(new CliConfigCaller(null, user?.Identity?.Name ?? "admin", ["*"]), "api");
    }

    private IActionResult Error(Exception ex)
    {
        if (ex is CliConfigException config)
            return new ContentResult { StatusCode = config.Status, Content = config.ToJson().ToJsonString(), ContentType = "application/json" };
        _logger.LogError("[qcli-admin] config request failed: {Failure}", CliLogSafe.Failure(ex));
        return StatusCode(500, new { error = "internal server error" });
    }

    /// <summary>The providers the caller may see.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        try
        {
            Response.Headers.CacheControl = "no-store";
            var providers = await _service.ListAsync(ContextOf(HttpContext, _serverOptions), cancellationToken);
            return Ok(new CliConfigListView { DefaultStore = _service.DescribeDefaultStore(), Providers = providers.ToList() });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(ex);
        }
    }

    /// <summary>The options of a choice provider for the caller: <c>?q=</c> filters, every other query parameter is a parameter of the provider.</summary>
    [HttpGet("choices/{provider}")]
    public async Task<IActionResult> Choices(string provider, CancellationToken cancellationToken)
    {
        try
        {
            Response.Headers.CacheControl = "no-store";
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            string? q = null;
            foreach (var (key, values) in Request.Query)
            {
                if (key == "q") q = values.FirstOrDefault();
                else parameters[key] = values.FirstOrDefault() ?? "";
            }
            return Ok(await _service.ChoicesAsync(provider, new CliConfigChoiceRequest { Q = q, Params = parameters }, ContextOf(HttpContext, _serverOptions), cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(ex);
        }
    }

    /// <summary>One provider.</summary>
    [HttpGet("{provider}")]
    public async Task<IActionResult> Get(string provider, CancellationToken cancellationToken)
    {
        try
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(await _service.GetAsync(provider, ContextOf(HttpContext, _serverOptions), cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(ex);
        }
    }

    /// <summary>Changes settings of a section: <c>{ changes, version? }</c>.</summary>
    [HttpPatch("{provider}/{section}")]
    public async Task<IActionResult> Update(string provider, string section, [FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonNode.Parse(body.GetRawText()) as JsonObject;
            var changes = json?["changes"] is JsonObject c ? c.ToDictionary(p => p.Key, p => p.Value?.DeepClone()) : null;
            string? version = null;
            if (json?["version"] is { } v)
            {
                version = CliConfigValues.AsString(v) ?? throw new CliConfigException(400, "version must be a string");
            }
            var context = ContextOf(HttpContext, _serverOptions);
            return Ok(await _service.UpdateAsync(provider, section, new CliConfigUpdateRequest { Changes = changes, Version = version },
                context, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(ex);
        }
    }
}

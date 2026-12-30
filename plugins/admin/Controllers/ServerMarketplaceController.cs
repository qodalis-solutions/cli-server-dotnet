using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Admin.Controllers;

/// <summary>
/// Server plugins from the marketplace (<c>/api/v1/qd/server/marketplace</c>): reading needs <c>admin:access</c>,
/// installing, updating and removing <c>plugins:install</c>. Every change takes effect after a restart: 202 with
/// <c>restartRequired</c>. 404 when the marketplace is off.
/// <list type="bullet">
/// <item><c>GET /</c>: <c>{ marketplaceUrl, install, platform: 'dotnet', serverVersion, enabled }</c></item>
/// <item><c>GET /plugins?query=&amp;page=&amp;pageSize=&amp;platform=</c>: the marketplace's server plugins, annotated (<c>platform</c>, <c>otherPlatforms</c>, <c>autoInstall</c>, <c>updateAvailable</c>, <c>allowed</c>, <c>blockedReason</c>); <c>platform</c>: <c>this</c> (default: the ones with a .NET package), <c>all</c>, <c>node</c>, <c>python</c> or <c>dotnet</c> (400 for anything else). Plugins without a .NET package are not installable here.</item>
/// <item><c>GET /plugins/{name}</c>: one plugin with its platforms and versions</item>
/// <item><c>GET /installed</c>: the installed plugins and how they run (<c>status</c>, <c>loadedVersion</c>, <c>error</c>, <c>updateAvailable</c>, <c>requires</c>, <c>dependencies</c>, <c>dependents</c>)</item>
/// <item><c>GET /plan?action=install|update|remove&amp;name=&amp;version=</c>: what the change does to the other plugins: installed or updated with it, already there, conflicts, dependents (<c>ok</c> false when it cannot be done as is)</item>
/// <item><c>POST /installed</c> <c>{ name, version?, dependencies? }</c>: 202, the installed plugin with <c>restartRequired</c> and <c>installed</c> (its dependencies first); <c>dependencies: false</c> installs it alone; 409 <c>dependency-conflict</c> with the plan</item>
/// <item><c>PUT /installed/{name}</c> <c>{ version?, force? }</c>: 202 (200 with <c>changed: false</c> when it already is that version); 409 <c>breaks-dependents</c> with the plan unless <c>force</c></item>
/// <item><c>DELETE /installed/{name}?force=true</c>: 202, the removed plugin; 409 <c>has-dependents</c> with them unless <c>force</c></item>
/// <item><c>GET /installed/{name}/setup</c>: the setup wizard's plan and state (<c>plugins:install</c>); 404 <c>no-setup</c> for a plugin without setup</item>
/// <item><c>PUT /installed/{name}/setup</c> <c>{ values?, grants?, finish? }</c>: saves the answers and grants of a step and answers the fresh view; <c>finish</c> marks it done (400 <c>setup-incomplete</c> with the top-level <c>missing</c> keys while a required setting has no value); 400 with <c>errors</c> per key; 409 <c>needs-load</c> / <c>vault-read-only</c></item>
/// <item><c>POST /installed/{name}/setup/skip</c>: marks the wizard skipped and answers the fresh view</item>
/// </list>
/// </summary>
[ApiController]
[Route("api/v1/qd/server/marketplace")]
public class ServerMarketplaceController(IServiceProvider services, ILogger<ServerMarketplaceController> logger) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private ContentResult Send(int status, object? body)
    {
        Response.Headers.CacheControl = "no-store";
        var json = body is JsonNode node ? node.ToJsonString(Json) : JsonSerializer.Serialize(body, Json);
        return new ContentResult { StatusCode = status, Content = json, ContentType = "application/json; charset=utf-8" };
    }

    private ContentResult Error(int status, string message, JsonObject? details = null, IReadOnlyDictionary<string, string>? errors = null)
    {
        var body = new JsonObject { ["error"] = message };
        if (errors != null)
        {
            var map = new JsonObject();
            foreach (var (key, text) in errors) map[key] = text;
            body["errors"] = map;
        }
        foreach (var (key, value) in details ?? []) body[key] = value?.DeepClone();
        return Send(status, body);
    }

    private async Task<IActionResult> Run(Func<ServerPluginMarketplace, Task<IActionResult>> action)
    {
        if (services.GetService(typeof(ServerPluginMarketplace)) is not ServerPluginMarketplace marketplace) return Error(404, "not found");
        try
        {
            return await action(marketplace);
        }
        catch (ConsoleMarketplaceException ex)
        {
            return Error(ex.Status, ex.Message, ex.Details, ex.Errors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("[qd-admin] server plugin store request failed: {Failure}", QdLogSafe.Failure(ex));
            return Error(500, "internal server error");
        }
    }

    /// <summary>The installer, or null with 403 <c>forbidden: missing permission plugins:install</c> (the static admin may do everything).</summary>
    private ConsoleMarketplaceActor? Installer(out IActionResult? denied)
    {
        denied = null;
        if (HttpContext.GetQdPrincipal() is { } principal)
        {
            if (principal.Can(QdRoutePolicy.PluginsInstall)) return new ConsoleMarketplaceActor(principal.UserId, principal.UserName);
            denied = Error(403, $"forbidden: missing permission {QdRoutePolicy.PluginsInstall}");
            return null;
        }
        var user = HttpContext.Items["AdminUser"] as ClaimsPrincipal;
        return new ConsoleMarketplaceActor(null, user?.Identity?.Name ?? ConsoleMarketplaceActor.Anonymous.UserName);
    }

    private int? IntParam(string name, int max)
    {
        if (!Request.Query.TryGetValue(name, out var values) || values.Count == 0 || string.IsNullOrEmpty(values[0])) return null;
        if (values.Count > 1 || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > max)
            throw new ConsoleMarketplaceException(400, $"invalid {name}");
        return n;
    }

    private static string NameOf(string? raw)
    {
        try
        {
            return Uri.UnescapeDataString(raw ?? string.Empty);
        }
        catch (UriFormatException)
        {
            throw new ConsoleMarketplaceException(400, "invalid plugin name");
        }
    }

    private async Task<JsonObject> BodyAsync()
    {
        using var reader = new StreamReader(Request.Body);
        var text = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        if (string.IsNullOrWhiteSpace(text)) return [];
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new ConsoleMarketplaceException(400, "invalid body");
        }
        catch (JsonException)
        {
            throw new ConsoleMarketplaceException(400, "invalid body");
        }
    }

    /// <summary>The body as JSON (null when empty).</summary>
    private async Task<JsonNode?> RawBodyAsync()
    {
        using var reader = new StreamReader(Request.Body);
        var text = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new ConsoleMarketplaceException(400, "invalid body");
        }
    }

    /// <summary>A string field; absent or null is null, another type an invalid value ("").</summary>
    private static string? Field(JsonObject body, string key) => body[key] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => string.Empty,
    };

    /// <summary>A boolean field: absent is null; anything but true or false is 400 <c>invalid &lt;key&gt; (true or false)</c>.</summary>
    private static bool? BoolField(JsonObject body, string key) => body[key] switch
    {
        null when !body.ContainsKey(key) => null,
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>(),
        _ => throw new ConsoleMarketplaceException(400, $"invalid {key} (true or false)"),
    };

    [HttpGet]
    public Task<IActionResult> Info() => Run(m => Task.FromResult<IActionResult>(Send(200, m.Info())));

    [HttpGet("plugins")]
    public Task<IActionResult> Search(CancellationToken cancellationToken) => Run(async m =>
    {
        var query = Request.Query.TryGetValue("query", out var q) ? q.ToString() : null;
        // platform=all&platform=node is "all,node": invalid
        var platform = Request.Query.TryGetValue("platform", out var p) ? p.ToString() : null;
        if (Refresh) await m.Lists.RefreshAsync("search");
        return Send(200, await m.SearchAsync(query, IntParam("page", 1_000_000), IntParam("pageSize", 100), platform, cancellationToken));
    });

    [HttpGet("plugins/{**name}")]
    public Task<IActionResult> Details(string name, CancellationToken cancellationToken) => Run(async m =>
    {
        if (Refresh) await m.Lists.RefreshAsync("details", NameOf(name) ?? "");
        return Send(200, await m.DetailsAsync(NameOf(name), cancellationToken));
    });

    /// <summary><c>?refresh=1</c>: ask the Plugin store again (at most once every 10 seconds for each list or detail).</summary>
    private bool Refresh => Request.Query.TryGetValue("refresh", out var r) && r.ToString() is "1" or "true";

    [HttpGet("plan")]
    public Task<IActionResult> Plan(CancellationToken cancellationToken) => Run(async m =>
    {
        string? One(string key) => Request.Query.TryGetValue(key, out var v) ? v.ToString() : null;
        return Send(200, await m.PlanAsync(One("action"), One("name"), One("version"), cancellationToken));
    });

    [HttpGet("installed")]
    public Task<IActionResult> Installed(CancellationToken cancellationToken) => Run(async m =>
        Send(200, await m.InstalledAsync(checkUpdates: true, cancellationToken)));

    [HttpPost("installed")]
    public Task<IActionResult> Install() => Run(async m =>
    {
        if (Installer(out var denied) is not { } actor) return denied!;
        var body = await BodyAsync();
        var dependencies = BoolField(body, "dependencies");
        return Send(202, await m.InstallPluginAsync(Field(body, "name"), Field(body, "version"), actor,
            new ServerPluginChangeOptions { Dependencies = dependencies != false }, HttpContext.RequestAborted));
    });

    /// <summary>The caller of a setup request: who they are, what they hold (everything for the static admin) and their language.</summary>
    private PluginSetupCaller SetupCaller(ConsoleMarketplaceActor actor)
    {
        var principal = HttpContext.GetQdPrincipal();
        var language = Request.Headers.AcceptLanguage.ToString();
        return new PluginSetupCaller(actor, principal?.Permissions ?? ["*"], string.IsNullOrEmpty(language) ? null : language, principal);
    }

    private PluginSetupService SetupService() =>
        services.GetService(typeof(PluginSetupService)) as PluginSetupService ?? throw new ConsoleMarketplaceException(404, "not found");

    /// <summary>The plugin name of <c>{name}/setup</c> (<paramref name="suffix"/> <c>/setup</c> or <c>/setup/skip</c>), null for any other path.</summary>
    private static string? SetupNameOf(string raw, string suffix)
    {
        var name = NameOf(raw);
        return name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length ? name[..^suffix.Length] : null;
    }

    [HttpGet("installed/{**name}")]
    public Task<IActionResult> SetupView(string name) => Run(async _ =>
    {
        if (SetupNameOf(name, "/setup") is not { } plugin) return Error(404, "not found");
        if (Installer(out var denied) is not { } actor) return denied!;
        return Send(200, await SetupService().ViewAsync(plugin, SetupCaller(actor)));
    });

    [HttpPost("installed/{**name}")]
    public Task<IActionResult> SetupSkip(string name) => Run(async _ =>
    {
        if (SetupNameOf(name, "/setup/skip") is not { } plugin) return Error(404, "not found");
        if (Installer(out var denied) is not { } actor) return denied!;
        return Send(200, await SetupService().SkipAsync(plugin, SetupCaller(actor)));
    });

    [HttpPut("installed/{**name}")]
    public Task<IActionResult> Update(string name) => Run(async m =>
    {
        if (Installer(out var denied) is not { } actor) return denied!;
        if (SetupNameOf(name, "/setup") is { } setupOf) return Send(200, await SetupService().SaveAsync(setupOf, await RawBodyAsync(), SetupCaller(actor)));
        var body = await BodyAsync();
        var force = BoolField(body, "force");
        var result = await m.UpdatePluginAsync(NameOf(name), Field(body, "version"), actor, new ServerPluginChangeOptions { Force = force == true },
            HttpContext.RequestAborted);
        return Send(result.Changed == false ? 200 : 202, result);
    });

    [HttpDelete("installed/{**name}")]
    public Task<IActionResult> Remove(string name) => Run(async m =>
    {
        if (Installer(out var denied) is not { } actor) return denied!;
        var force = Request.Query.TryGetValue("force", out var f) ? f.ToString() : null;
        if (force is not (null or "true" or "false")) throw new ConsoleMarketplaceException(400, "invalid force (true or false)");
        return Send(202, await m.RemovePluginAsync(NameOf(name), actor, new ServerPluginChangeOptions { Force = force == "true" }));
    });
}

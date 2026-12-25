using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Cli.Controllers;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The permissions of the plugin (contract section 3).</summary>
public static class DockerPermissions
{
    public const string Read = "docker:read";
    public const string Manage = "docker:manage";
    public const string Exec = "docker:exec";
    public const string Admin = "docker:admin";
}

/// <summary>
/// Cross-site requests under <c>allowUnprotected</c>: a call without a signed-in caller carrying an <c>Origin</c> whose
/// host (host:port) differs from the request's <c>Host</c> is a browser page of another site; it may not change anything.
/// An absent Origin (curl, scripts) passes.
/// </summary>
internal static class DockerCrossSite
{
    public const string Text = "cross-site requests are refused";

    /// <summary>Whether <paramref name="origin"/> (null: no Origin header) names another site than <paramref name="host"/> (the Host header); an Origin that is not a URL (<c>null</c>, empty) is another site.</summary>
    public static bool IsCrossSite(string? origin, string? host)
    {
        if (origin == null) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || o.Host.Length == 0) return true;
        if (string.IsNullOrEmpty(host) || !Uri.TryCreate($"{o.Scheme}://{host}", UriKind.Absolute, out var h)) return true;
        return !string.Equals(o.Authority, h.Authority, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCrossSite(Microsoft.AspNetCore.Http.HttpRequest request) =>
        IsCrossSite(request.Headers.TryGetValue("Origin", out var origin) ? origin.ToString() : null, request.Host.Value);
}

/// <summary>
/// The sign-in rule for every route (the socket is root-equivalent, see <see cref="DockerService.AssertCaller"/>) and the
/// answers of errors: <c>{ "error": text }</c> with the status of a <see cref="DockerEngineException"/>.
/// </summary>
internal sealed class DockerApiAttribute : ActionFilterAttribute, IExceptionFilter
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        try
        {
            var service = context.HttpContext.RequestServices.GetService(typeof(DockerService)) as DockerService;
            var request = context.HttpContext.Request;
            if (context.HttpContext.GetCliPrincipal() == null && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method)
                && DockerCrossSite.IsCrossSite(request))
                throw new DockerEngineException(403, DockerCrossSite.Text);
            service?.AssertCaller(DockerCaller.Of(context.HttpContext.GetCliPrincipal()));
            service?.AssertConfigured();
        }
        catch (DockerEngineException ex)
        {
            context.Result = DockerController.Error(ex.Status, ex.Message);
        }
    }

    public void OnException(ExceptionContext context)
    {
        if (context.Exception is DockerEngineException ex)
            context.Result = DockerController.Error(ex.Status, ex.Message);
        else if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
            context.Result = new EmptyResult();
        else
            context.Result = DockerController.Error(500, context.Exception.Message);
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// The Docker REST API (<c>/api/v1/qcli/docker</c>): <c>docker:read</c> on GET, <c>docker:manage</c> on the other
/// methods, <c>docker:exec</c> under <c>/exec</c> and <c>docker:admin</c> under <c>/admin</c> (route permissions).
/// Every answer is JSON written with <see cref="DockerJson"/>; errors are <c>{ "error": text }</c>.
/// </summary>
[ApiController]
[Route(Prefix)]
[DockerApi]
public sealed class DockerController(DockerService docker) : ControllerBase
{
    /// <summary>Where the API is served.</summary>
    public const string Prefix = "/api/v1/qcli/docker";

    private const int MaxBodyBytes = 512 * 1024;

    /// <summary>The service the routes call.</summary>
    internal DockerService Docker => docker;

    internal static ContentResult Error(int status, string message) => Json(new ErrorResponse(message), status);

    private static ContentResult Json(object value, int status = 200) => new()
    {
        Content = JsonSerializer.Serialize(value, value.GetType(), DockerJson.Options),
        ContentType = "application/json; charset=utf-8",
        StatusCode = status,
    };

    /// <summary>A registry server in a path (<c>https%3A%2F%2Findex.docker.io%2Fv1%2F</c>): the framework keeps <c>%2F</c> encoded in a route value, a server name is the whole decoded text.</summary>
    private static string Unslash(string value) => value.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    private CancellationToken Ct => HttpContext.RequestAborted;

    private DockerCaller Caller => DockerCaller.Of(HttpContext.GetCliPrincipal());

    // ---- request values ----

    private string? Str(string name) => Request.Query.TryGetValue(name, out var v) && v.Count == 1 && v[0] is { Length: > 0 } s ? s : null;

    private string? HostName => Str("host");

    /// <summary><c>true</c>/<c>1</c> and <c>false</c>/<c>0</c>; null when absent; 400 for anything else.</summary>
    private bool? Flag(string name)
    {
        var value = Str(name);
        if (value == null) return null;
        if (value is "true" or "1") return true;
        if (value is "false" or "0") return false;
        throw new DockerEngineException(400, $"{name} must be true or false");
    }

    private int? Whole(string name)
    {
        var value = Str(name);
        if (value == null) return null;
        if (!Regex.IsMatch(value, @"^-?\d+\z") || !int.TryParse(value, out var n)) throw new DockerEngineException(400, $"{name} must be a whole number");
        return n;
    }

    private async Task<JsonObject> BodyAsync()
    {
        if (Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true) return [];
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, Ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) throw new DockerEngineException(413, "the request body is too large");
        }
        if (buffer.Length == 0) return [];
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(buffer.ToArray())) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            throw new DockerEngineException(400, "invalid request body");
        }
    }

    // ---- read (docker:read) ----

    [HttpGet("hosts")]
    public async Task<IActionResult> Hosts() => Json(await docker.ListHostsAsync(Ct));

    [HttpGet("info")]
    public async Task<IActionResult> Info() => Json(await docker.InfoAsync(HostName, Ct));

    [HttpGet("df")]
    public async Task<IActionResult> Df() => Json(await docker.DfAsync(HostName, Ct));

    /// <summary>
    /// Without <c>page</c> the answer is the service's (<c>{ host, &lt;key&gt;: [...] }</c>); with it the rows are filtered, kept in the service's
    /// order (by name) and answered as <c>{ host, items, total }</c>.
    /// </summary>
    private IActionResult? PageOf<T>(string host, List<T> rows, Func<T, bool> matches, out bool paged)
    {
        paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (!paged) return null;
        var result = CliListPage.Of(rows.Where(matches).ToList(), page, size);
        return Json(new { host, items = result.Items, total = result.Total });
    }

    private bool Matches(params string?[] values) => CliListPage.Matches(Str("q"), values);

    [HttpGet("events")]
    public async Task<IActionResult> Events()
    {
        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var type = Str("type");
        if (!paged)
        {
            // as before (`since`, `limit`); `type` filters here too
            var plain = await docker.EventsAsync(HostName, Whole("since"), Whole("limit"), Ct);
            return Json(string.IsNullOrEmpty(type) ? plain : plain with { Events = plain.Events.Where(e => e.Type == type).ToList() });
        }
        // paged: the newest events (up to the engine's limit of 1000) of `since` seconds, filtered by `type`, newest first
        var all = await docker.EventsAsync(HostName, Whole("since"), 1000, Ct);
        var result = CliListPage.Of(all.Events.Where(e => string.IsNullOrEmpty(type) || e.Type == type).ToList(), page, size);
        return Json(new { host = all.Host, items = result.Items, total = result.Total });
    }

    [HttpGet("containers")]
    public async Task<IActionResult> Containers()
    {
        var all = await docker.ListContainersAsync(HostName, Flag("all"), Str("stack"), Ct);
        var state = Str("state");
        return PageOf(all.Host, all.Containers, c => (string.IsNullOrEmpty(state) || c.State == state) && Matches(c.Name, c.Image, c.Id, c.Stack, c.Status), out _) ?? Json(all);
    }

    [HttpGet("containers/{id}")]
    public async Task<IActionResult> Container(string id) => Json(await docker.GetContainerAsync(HostName, id, Ct));

    [HttpGet("containers/{id}/logs")]
    public async Task<IActionResult> Logs(string id) => Json(await docker.LogsAsync(HostName, id, Whole("tail"), Str("since"), Flag("timestamps"), Ct));

    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        var ids = Str("ids")?.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        return Json(await docker.StatsAsync(HostName, ids, Ct));
    }

    [HttpGet("stats/history")]
    public async Task<IActionResult> StatsHistory()
    {
        var ids = Str("ids")?.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        return Json(await docker.StatsHistoryAsync(HostName, ids, Str("from"), Str("to"), Str("step")));
    }

    [HttpGet("events/summary")]
    public async Task<IActionResult> EventsSummary() => Json(await docker.EventsSummaryAsync(HostName, Str("hours"), Ct));

    [HttpGet("compose")]
    public async Task<IActionResult> Compose() => Json(await docker.ComposeAsync(HostName, Ct));

    [HttpGet("images")]
    public async Task<IActionResult> Images()
    {
        var all = await docker.ImagesAsync(HostName, Ct);
        return PageOf(all.Host, all.Images, i => Matches([i.Id, i.ShortId, .. i.Tags]), out _) ?? Json(all);
    }

    [HttpGet("stacks")]
    public async Task<IActionResult> Stacks()
    {
        var all = await docker.StacksAsync(HostName, Ct);
        return PageOf(all.Host, all.Stacks, st => Matches([st.Name, .. st.Services]), out _) ?? Json(all);
    }

    [HttpGet("stacks/{name}")]
    public async Task<IActionResult> Stack(string name) => Json(await docker.StackAsync(HostName, name, Ct));

    [HttpGet("stacks/{name}/logs")]
    public async Task<IActionResult> StackLogs(string name) => Json(await docker.StackLogsAsync(HostName, name, Whole("tail"), Str("since"), Ct));

    [HttpGet("volumes")]
    public async Task<IActionResult> Volumes()
    {
        var all = await docker.VolumesAsync(HostName, Ct);
        return PageOf(all.Host, all.Volumes, v => Matches(v.Name, v.Driver, v.Stack), out _) ?? Json(all);
    }

    [HttpGet("volumes/{name}")]
    public async Task<IActionResult> Volume(string name) => Json(await docker.VolumeAsync(HostName, name, Ct));

    [HttpGet("networks")]
    public async Task<IActionResult> Networks()
    {
        var all = await docker.NetworksAsync(HostName, Ct);
        return PageOf(all.Host, all.Networks, n => Matches([n.Name, n.Id, n.Driver, n.Stack, .. n.Subnets]), out _) ?? Json(all);
    }

    [HttpGet("networks/{id}")]
    public async Task<IActionResult> Network(string id) => Json(await docker.NetworkAsync(HostName, id, Ct));

    [HttpGet("operations")]
    public IActionResult Operations() => Json(docker.Operations(Caller));

    [HttpGet("operations/{id}")]
    public IActionResult Operation(string id) => Json(docker.Operation(id, Caller));

    // ---- manage (docker:manage) ----

    [HttpPost("containers/{id}/{verb}")]
    public async Task<IActionResult> ContainerAction(string id, string verb)
    {
        if (!DockerService.ContainerActions.Contains(verb)) throw new DockerEngineException(404, $"unknown action: {verb}");
        return Json(await docker.ContainerActionAsync(HostName, id, verb, Caller, Ct));
    }

    [HttpPost("images/pull")]
    public async Task<IActionResult> Pull()
    {
        var body = await BodyAsync();
        return Json(new OperationResponse(await docker.PullAsync(HostName, body["image"], Caller)), 202);
    }

    [HttpPost("stacks/{name}/{verb}")]
    public async Task<IActionResult> StackAction(string name, string verb)
    {
        if (verb == "pull") return Json(new OperationResponse(await docker.StackPullAsync(HostName, name, Caller, Ct)), 202);
        if (verb is not ("start" or "stop" or "restart")) throw new DockerEngineException(404, $"unknown action: {verb}");
        return Json(await docker.StackActionAsync(HostName, name, verb, Caller, Ct));
    }

    // ---- exec (docker:exec) ----

    [HttpPost("exec/{id}")]
    public async Task<IActionResult> Exec(string id) =>
        Json(await docker.ExecAsync(HostName, id, DockerExecOptions.From(await BodyAsync()), Caller, Ct));

    // ---- admin (docker:admin) ----

    [HttpPost("admin/containers")]
    public async Task<IActionResult> CreateContainer() => Json(new OperationResponse(await docker.CreateContainerAsync(HostName, await BodyAsync(), Caller, Ct)), 202);

    [HttpGet("admin/containers/{id}/spec")]
    public async Task<IActionResult> ContainerSpec(string id) => Json(await docker.ContainerSpecAsync(HostName, id, Ct));

    [HttpPut("admin/containers/{id}")]
    public async Task<IActionResult> UpdateContainer(string id) => Json(new OperationResponse(await docker.UpdateContainerAsync(HostName, id, await BodyAsync(), Caller, false, Ct)), 202);

    [HttpPost("admin/containers/prune")]
    public async Task<IActionResult> PruneContainers() => Json(await docker.PruneContainersAsync(HostName, Caller, Ct));

    [HttpDelete("admin/containers/{id}")]
    public async Task<IActionResult> RemoveContainer(string id) =>
        Json(await docker.RemoveContainerAsync(HostName, id, Flag("force") == true, Flag("volumes") == true, Caller, Ct));

    [HttpPost("admin/images/prune")]
    public async Task<IActionResult> PruneImages()
    {
        var all = (await BodyAsync())["all"];
        if (all != null && !(all is JsonValue v && v.TryGetValue<bool>(out _))) throw new DockerEngineException(400, "all must be true or false");
        return Json(await docker.PruneImagesAsync(HostName, Raw.IsTrue(all), Caller, Ct));
    }

    [HttpDelete("admin/images/{id}")]
    public async Task<IActionResult> RemoveImage(string id) => Json(await docker.RemoveImageAsync(HostName, id, Flag("force") == true, Caller, Ct));

    [HttpPost("admin/volumes/prune")]
    public async Task<IActionResult> PruneVolumes() => Json(await docker.PruneVolumesAsync(HostName, Caller, Ct));

    [HttpPost("admin/volumes")]
    public async Task<IActionResult> CreateVolume() => Json(await docker.CreateVolumeAsync(HostName, await BodyAsync(), Caller, Ct), 201);

    [HttpDelete("admin/volumes/{name}")]
    public async Task<IActionResult> RemoveVolume(string name) => Json(await docker.RemoveVolumeAsync(HostName, name, Flag("force") == true, Caller, Ct));

    [HttpGet("admin/registries")]
    public IActionResult Registries() => Json(docker.Registries());

    [HttpPost("admin/registries")]
    public async Task<IActionResult> AddRegistry() => Json(await docker.AddRegistryAsync(HostName, await BodyAsync(), Caller, Ct), 201);

    [HttpPut("admin/registries/{server}")]
    public async Task<IActionResult> UpdateRegistry(string server) => Json(await docker.UpdateRegistryAsync(HostName, Unslash(server), await BodyAsync(), Caller, Ct));

    [HttpDelete("admin/registries/{server}")]
    public async Task<IActionResult> RemoveRegistry(string server) => Json(await docker.RemoveRegistryAsync(Unslash(server), Caller));

    [HttpPost("admin/registries/{server}/test")]
    public async Task<IActionResult> TestRegistry(string server) => Json(await docker.TestRegistryAsync(HostName, Unslash(server), Caller, Ct));

    [HttpPost("admin/networks/{id}/connect")]
    public async Task<IActionResult> ConnectNetwork(string id) => Json(await docker.ChangeNetworkAsync(HostName, id, "connect", await BodyAsync(), Caller, Ct));

    [HttpPost("admin/networks/{id}/disconnect")]
    public async Task<IActionResult> DisconnectNetwork(string id) => Json(await docker.ChangeNetworkAsync(HostName, id, "disconnect", await BodyAsync(), Caller, Ct));

    [HttpPost("admin/networks/prune")]
    public async Task<IActionResult> PruneNetworks() => Json(await docker.PruneNetworksAsync(HostName, Caller, Ct));

    [HttpPost("admin/networks")]
    public async Task<IActionResult> CreateNetwork() => Json(await docker.CreateNetworkAsync(HostName, await BodyAsync(), Caller, Ct), 201);

    [HttpDelete("admin/networks/{id}")]
    public async Task<IActionResult> RemoveNetwork(string id) => Json(await docker.RemoveNetworkAsync(HostName, id, Caller, Ct));

    [HttpPost("admin/stacks/{name}/down")]
    public async Task<IActionResult> StackDown(string name) => Json(await docker.StackDownAsync(HostName, name, Caller, Ct, (await BodyAsync())["volumes"]));

    [HttpPost("admin/stacks/{name}/up")]
    public async Task<IActionResult> StackUp(string name) => Json(new OperationResponse(await docker.UpStackAsync(HostName, name, await BodyAsync(), Caller, Ct)), 202);

    [HttpPut("admin/stacks/{name}/compose")]
    public async Task<IActionResult> WriteStackCompose(string name) => Json(await docker.WriteStackComposeAsync(HostName, name, await BodyAsync(), Caller, Ct));

    [HttpDelete("admin/stacks/{name}/compose")]
    public async Task<IActionResult> DeleteStackCompose(string name) => Json(await docker.DeleteStackComposeAsync(HostName, name, Caller, Ct));
}

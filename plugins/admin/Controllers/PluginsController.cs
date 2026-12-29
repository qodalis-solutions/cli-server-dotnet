using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Admin.Controllers;

/// <summary>
/// Admin controller for listing and toggling registered CLI plugin modules.
/// </summary>
[ApiController]
[Route("api/v1/qd/plugins")]
public class PluginsController : ControllerBase
{
    private readonly ModuleRegistry _moduleRegistry;
    private readonly QdInstalledPlugins _installedPlugins;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginsController"/> class.
    /// </summary>
    public PluginsController(ModuleRegistry moduleRegistry, QdInstalledPlugins installedPlugins)
    {
        _moduleRegistry = moduleRegistry;
        _installedPlugins = installedPlugins;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginsController"/> class with the server's services (the runtime
    /// plugins' states, for the dependencies).
    /// </summary>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public PluginsController(ModuleRegistry moduleRegistry, QdInstalledPlugins installedPlugins, IServiceProvider services)
        : this(moduleRegistry, installedPlugins)
    {
        _services = services;
    }

    private static readonly System.Text.Json.JsonSerializerOptions RelaxedJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private IReadOnlyList<QdServerPluginState> States() =>
        (_services?.GetService(typeof(QdServerPlugins)) as QdServerPlugins)?.States() ?? [];

    /// <summary>
    /// Lists the installed server plugin packages (users, admin, jobs, storage providers, ...) with their versions; each
    /// with its <c>pluginId</c>, a plugin loaded through its entry with <c>requires</c>, <c>optional</c>,
    /// <c>requiresCapability</c>, <c>provides</c>, <c>dependencies</c>, and the plugins that require it (<c>dependents</c>).
    /// </summary>
    [HttpGet("installed")]
    public IActionResult Installed()
    {
        return Ok(PluginDependencyGraph.InstalledWithIds(_installedPlugins.All, States()));
    }

    /// <summary>The plugins' dependency graph (<c>{ nodes, edges }</c>): this start's plugins, host packages, missing dependencies.</summary>
    [HttpGet("dependencies")]
    public IActionResult Dependencies()
    {
        return Content(PluginDependencyGraph.Of(States(), _installedPlugins.All).ToJson().ToJsonString(RelaxedJson), "application/json; charset=utf-8");
    }

    /// <summary>
    /// Lists all registered plugin modules with their status and command processors.
    /// </summary>
    [HttpGet]
    public IActionResult List()
    {
        return Ok(_moduleRegistry.List());
    }

    /// <summary>
    /// Gets details of a specific plugin by ID.
    /// </summary>
    /// <param name="id">The plugin identifier (module name).</param>
    [HttpGet("{id}")]
    public IActionResult GetById(string id)
    {
        var plugin = _moduleRegistry.GetById(id);
        if (plugin == null)
            return NotFound(new { error = "Plugin not found", code = "PLUGIN_NOT_FOUND" });

        return Ok(plugin);
    }

    /// <summary>
    /// Toggles the enabled/disabled state of a plugin module.
    /// </summary>
    /// <param name="id">The plugin identifier (module name).</param>
    [HttpPost("{id}/toggle")]
    public IActionResult Toggle(string id)
    {
        var result = _moduleRegistry.Toggle(id);
        if (result == null)
            return NotFound(new { error = "Plugin not found", code = "PLUGIN_NOT_FOUND" });

        return Ok(new
        {
            message = result.Enabled ? "Plugin enabled" : "Plugin disabled",
            enabled = result.Enabled,
        });
    }
}

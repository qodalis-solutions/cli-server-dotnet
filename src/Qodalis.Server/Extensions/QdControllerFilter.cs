using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Qodalis.Server.Extensions;

/// <summary>
/// With the CLI routes turned off (<see cref="QdBuilder.WithoutQdRoutes"/>), removes the CLI's controllers from
/// whatever MVC discovered. A Web SDK host lists every referenced assembly that uses MVC as an application part
/// (<c>[assembly: ApplicationPart("Qodalis.Server")]</c>, generated at build time), so core's and the plugins' controllers
/// would be routable even though <c>AddQd</c> did not add them. Removed: every controller of <c>Qodalis.Server</c>, of
/// an assembly named <c>Qodalis.Server.Plugin.*</c> and of an assembly a plugin registered with
/// <see cref="QdBuilder.AddApplicationPart"/>. The host's own controllers stay. Runs after MVC's own provider.
/// </summary>
internal sealed class QdControllerFilter : IApplicationFeatureProvider<ControllerFeature>
{
    private const string PluginPrefix = "Qodalis.Server.Plugin.";
    private readonly HashSet<Assembly> _cliAssemblies;

    public QdControllerFilter(IEnumerable<Assembly> pluginParts)
    {
        _cliAssemblies = [typeof(QdControllerFilter).Assembly, .. pluginParts];
    }

    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var controller in feature.Controllers.Where(IsQdController).ToList())
            feature.Controllers.Remove(controller);
    }

    private bool IsQdController(TypeInfo controller)
    {
        var assembly = controller.Assembly;
        return _cliAssemblies.Contains(assembly) ||
               assembly.GetName().Name?.StartsWith(PluginPrefix, StringComparison.Ordinal) == true;
    }
}

/// <summary>
/// With the CLI routes on, removes the controllers of a plugin assembly (<c>Qodalis.Server.Plugin.*</c>) the host references
/// but no plugin added (<see cref="QdBuilder.AddApplicationPart"/>): a host carrying <c>Qodalis.Server.Plugin.Databases</c>
/// as a dependency (an EF Core store) without <c>AddDatabases</c> would otherwise route <c>/api/v1/qd/databases</c>
/// to a controller whose services are missing (500 instead of 404, so the Console could not tell the plugin is not
/// installed). Runs after MVC's own provider.
/// </summary>
internal sealed class QdUnusedPluginControllerFilter(IReadOnlyCollection<Assembly> pluginParts) : IApplicationFeatureProvider<ControllerFeature>
{
    private const string PluginPrefix = "Qodalis.Server.Plugin.";

    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var controller in feature.Controllers.Where(c =>
                     c.Assembly.GetName().Name?.StartsWith(PluginPrefix, StringComparison.Ordinal) == true && !pluginParts.Contains(c.Assembly)).ToList())
            feature.Controllers.Remove(controller);
    }
}

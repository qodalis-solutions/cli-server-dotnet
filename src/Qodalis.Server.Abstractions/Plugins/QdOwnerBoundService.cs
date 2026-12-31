namespace Qodalis.Server.Abstractions.Plugins;

/// <summary>
/// A shared plugin service that knows who asks: the loader hands a plugin the service bound to that plugin's identity (<c>QdPluginContext.Service</c>), so what the plugin does through it (registering blocks
/// in the site builder) is done as that plugin and no other. The owner is the loader's word, not an argument of the plugin. A host that uses the service in code, with no loader, gets the unbound service and names the owner itself.
/// </summary>
public interface IQdOwnerBoundService
{
    /// <summary>The service as <paramref name="owner"/> (the id of the plugin being initialised) sees it.</summary>
    object BindTo(string owner);
}

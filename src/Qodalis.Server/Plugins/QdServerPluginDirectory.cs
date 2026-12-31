namespace Qodalis.Server.Plugins;

/// <summary>The plugin service <c>server.plugins</c> (<see cref="Name"/>): what the loader knows of the plugins it loaded (Node: <c>server.plugins</c>).</summary>
public sealed class QdServerPluginDirectory(Func<string, IReadOnlyList<string>?> capabilitiesOf)
{
    /// <summary>The name the service is shared under.</summary>
    public const string Name = "server.plugins";

    /// <summary>The capabilities a loaded plugin declared (empty: none); null for a plugin the loader did not load (the host's own code).</summary>
    public IReadOnlyList<string>? CapabilitiesOf(string plugin) => capabilitiesOf(plugin);
}

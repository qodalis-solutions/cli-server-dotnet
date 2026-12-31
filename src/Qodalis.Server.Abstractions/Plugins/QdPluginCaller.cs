namespace Qodalis.Server.Abstractions.Plugins;

/// <summary>
/// The plugin whose code is running right now, as the loader knows it: the loader sets it around a plugin's <c>Register</c> (and what that call starts), so a shared service that acts for a plugin
/// (the site plugin's block registry) does not depend on which object the plugin reached it through (the builder's shared services, dependency injection, <c>context.Service</c>).
/// Null for the host's own code. In-process plugin code is trusted code and not sandboxed: this keeps a plugin from acting in another's name, it does not stop code that suppresses the execution context or uses reflection.
/// </summary>
public static class QdPluginCaller
{
    private static readonly AsyncLocal<string?> Id = new();

    /// <summary>The id of the plugin being initialised on this flow of execution, null outside a plugin.</summary>
    public static string? Current => Id.Value;

    /// <summary>Makes <paramref name="plugin"/> the current plugin until the result is disposed.</summary>
    public static IDisposable Enter(string plugin)
    {
        var before = Id.Value;
        Id.Value = plugin;
        return new Scope(before);
    }

    private sealed class Scope(string? before) : IDisposable
    {
        public void Dispose() => Id.Value = before;
    }
}

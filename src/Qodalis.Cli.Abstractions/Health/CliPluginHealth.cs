namespace Qodalis.Cli.Abstractions.Health;

/// <summary>
/// What a plugin holds for one entry it put in the health list (<see cref="CliPluginHealth.Register"/>): <see cref="Ok"/> after the thing it depends on worked,
/// <see cref="Failing(string)"/> when it could not be reached, <see cref="Unregister"/> when the thing the entry describes is gone (a removed provider, the plugin
/// stopped). Without a registry (a host that has none) every call does nothing.
/// </summary>
public sealed class CliPluginHealthHandle
{
    private readonly ICliServiceHealth? _health;
    private int _removed;

    internal CliPluginHealthHandle(ICliServiceHealth? health, string id)
    {
        _health = health;
        Id = id;
    }

    /// <summary>The entry's id.</summary>
    public string Id { get; }

    /// <summary>The thing worked.</summary>
    public void Ok()
    {
        if (Volatile.Read(ref _removed) == 0) _health?.ReportOk(Id);
    }

    /// <summary>The thing could not be reached or refused.</summary>
    public void Failing(string error)
    {
        if (Volatile.Read(ref _removed) == 0) _health?.ReportFailure(Id, error);
    }

    /// <summary>The thing could not be reached or refused (the exception's message).</summary>
    public void Failing(Exception error) => Failing(error.Message);

    /// <summary>Takes the entry out of the list; reports after this are ignored.</summary>
    public void Unregister()
    {
        if (Interlocked.Exchange(ref _removed, 1) == 0) _health?.Unregister(Id);
    }
}

/// <summary>How a plugin lists what it depends on outside the process in the health list (contract 37).</summary>
public static class CliPluginHealth
{
    /// <summary>The name of the plugin service that holds the registry (<c>PluginServices.Get&lt;ICliServiceHealth&gt;("health")</c>); a plugin resolves <see cref="ICliServiceHealth"/> from the container as well.</summary>
    public const string Service = "health";

    /// <summary>
    /// Lists a service when the plugin starts: <c>unknown</c> until its first <see cref="CliPluginHealthHandle.Ok"/> or <see cref="CliPluginHealthHandle.Failing(string)"/>.
    /// <paramref name="health"/> null (no registry): the handle does nothing.
    /// </summary>
    public static CliPluginHealthHandle Register(ICliServiceHealth? health, string id, string name, string? description = null)
    {
        health?.Register(id, name, description);
        return new CliPluginHealthHandle(health, id);
    }

    /// <summary>
    /// A configured URL as a health description: scheme, host, port (when not the scheme's own) and path, never the user info, the query string or the fragment (a feed token
    /// in <c>?apikey=</c> is not shown to everyone who reads the health list). Text that is not an absolute URL is returned as it is.
    /// </summary>
    public static string DescribeUrl(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return url ?? string.Empty;
        var path = uri.AbsolutePath.TrimEnd('/');
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.Host;
        return $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}{path}";
    }
}

using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>One place a file is used.</summary>
/// <param name="Plugin">The plugin that uses it (<c>site</c>, <c>content</c>, ...).</param>
/// <param name="Label">What it is used for, for a person (<c>Site Blog: 3 pages</c>).</param>
/// <param name="Link">Where to see it (a Console route).</param>
public sealed record FileUsage(string Plugin, string Label, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Link = null);

/// <summary>
/// What a plugin tells the filesystem plugin about the files it links to (<see cref="FileUsageRegistry.Register"/>). A provider that throws, in
/// <see cref="UsagesAsync"/> or a hook, never blocks the operation: it goes through with the warning <c>usage_unknown</c>.
/// </summary>
public interface IFileUsageProvider
{
    /// <summary>The plugin id (one provider per id: a second one replaces the first).</summary>
    string Plugin { get; }

    /// <summary>Where each of the files is used (a path without usage may be left out of the map). Paths are normalised, exactly as the API holds them.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>> UsagesAsync(IReadOnlyList<string> paths, CancellationToken ct = default);

    /// <summary>The usages of every file below <paramref name="folder"/> (a prefix query); null: the API walks the folder and asks <see cref="UsagesAsync"/>.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>?> UsagesUnderAsync(string folder, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>?>(null);

    /// <summary>A used file was moved or renamed: follow it (a moved folder: once for each used file below it).</summary>
    Task OnMovedAsync(string from, string to, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>A used file was deleted.</summary>
    Task OnRemovedAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>A file this provider reports as used was overwritten.</summary>
    Task OnChangedAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// The registry of <see cref="IFileUsageProvider"/>s: the server's service <c>filesystem.usage</c> (<c>QdPluginServices</c>) and a singleton of its
/// container. With no provider registered, none of the usage checks costs a call.
/// </summary>
public sealed class FileUsageRegistry
{
    /// <summary>The name of the plugin service that shares this registry.</summary>
    public const string ServiceName = "filesystem.usage";

    private readonly object _lock = new();
    private readonly List<IFileUsageProvider> _providers = [];

    /// <summary>Adds a provider (one per plugin id: a second one replaces the first). Dispose the result to remove it.</summary>
    public IDisposable Register(IFileUsageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_lock)
        {
            _providers.RemoveAll(p => p.Plugin == provider.Plugin);
            _providers.Add(provider);
        }
        return new Removal(this, provider);
    }

    /// <summary>A snapshot of the providers.</summary>
    public IReadOnlyList<IFileUsageProvider> List()
    {
        lock (_lock) return [.. _providers];
    }

    /// <summary>The number of providers.</summary>
    public int Count
    {
        get
        {
            lock (_lock) return _providers.Count;
        }
    }

    private sealed class Removal(FileUsageRegistry registry, IFileUsageProvider provider) : IDisposable
    {
        public void Dispose()
        {
            lock (registry._lock) registry._providers.Remove(provider);
        }
    }
}

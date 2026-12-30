using System.Collections.Concurrent;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The in-memory store's files (lost on a restart).</summary>
public sealed class MemorySiteMediaFiles : ISiteMediaFiles
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new();

    public Task PutAsync(string id, byte[] bytes, CancellationToken ct = default)
    {
        _files[id] = (byte[])bytes.Clone();
        return Task.CompletedTask;
    }

    public Task<byte[]?> GetAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(_files.TryGetValue(id, out var bytes) ? (byte[]?)bytes.Clone() : null);

    public Task DeleteAsync(string id, CancellationToken ct = default)
    {
        _files.TryRemove(id, out _);
        return Task.CompletedTask;
    }
}

/// <summary>Files on local disk under <see cref="Directory"/>, one per media id.</summary>
public sealed class DiskSiteMediaFiles(string directory) : ISiteMediaFiles
{
    public string Directory { get; } = directory;

    private static bool IsSafeId(string id)
    {
        if (id.Length is 0 or > 64) return false;
        foreach (var c in id) if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        return true;
    }

    public async Task PutAsync(string id, byte[] bytes, CancellationToken ct = default)
    {
        if (!IsSafeId(id)) throw new InvalidOperationException("unsafe media id");
        System.IO.Directory.CreateDirectory(Directory);
        await File.WriteAllBytesAsync(Path.Combine(Directory, id), bytes, ct);
    }

    public async Task<byte[]?> GetAsync(string id, CancellationToken ct = default)
    {
        if (!IsSafeId(id)) return null;
        try
        {
            return await File.ReadAllBytesAsync(Path.Combine(Directory, id), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (IsSafeId(id)) File.Delete(Path.Combine(Directory, id));
        return Task.CompletedTask;
    }
}

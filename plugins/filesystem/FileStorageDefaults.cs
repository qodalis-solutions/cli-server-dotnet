using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>The default of every optional member of <see cref="IFileStorageProvider"/>, and the helpers the built-in storages share.</summary>
public static class FileStorageDefaults
{
    /// <summary>The default etag: the first 32 hex characters of SHA-256 of <c>"size:modified"</c>.</summary>
    public static string DefaultEtag(long size, string modified) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{size}:{modified}"))).ToLowerInvariant()[..32];

    /// <summary>Joins a folder path and a name with one <c>/</c>.</summary>
    public static string Join(string folder, string name) => folder.EndsWith('/') ? folder + name : $"{folder}/{name}";

    /// <summary>Default for <see cref="IFileStorageProvider.RootsAsync"/>.</summary>
    public static Task<List<FileRoot>> RootsAsync(IFileStorageProvider provider, CancellationToken ct) =>
        Task.FromResult(new List<FileRoot> { new() { Path = "/", Name = "/", Writable = true } });

    /// <summary>Default for <see cref="IFileStorageProvider.EtagAsync"/>.</summary>
    public static async Task<string> EtagAsync(IFileStorageProvider provider, string path, CancellationToken ct)
    {
        var stat = await provider.StatAsync(path, ct);
        if (stat.Type == "directory") throw new FileStorageIsADirectoryError(path);
        // a storage that fills FileStat.Etag without overriding EtagAsync is still asked the same thing everywhere
        return stat.Etag ?? DefaultEtag(stat.Size, stat.Modified);
    }

    /// <summary>Default for <see cref="IFileStorageProvider.ReadRangeAsync"/>.</summary>
    public static async Task<Stream> ReadRangeAsync(IFileStorageProvider provider, string path, long start, long end, CancellationToken ct)
    {
        var source = await provider.GetDownloadStreamAsync(path, ct);
        return Slice(source, start, end - start + 1);
    }

    /// <summary>A stream of <paramref name="length"/> bytes of <paramref name="source"/> from <paramref name="start"/> (seeks when it can, else skips). Disposing it disposes the source.</summary>
    public static Stream Slice(Stream source, long start, long length) => new SliceStream(source, start, length);

    /// <summary>Default for <see cref="IFileStorageProvider.ReadBytesAsync"/>.</summary>
    public static async Task<byte[]> ReadBytesAsync(IFileStorageProvider provider, string path, long max, CancellationToken ct)
    {
        await using var source = await provider.GetDownloadStreamAsync(path, ct);
        return await ReadUpToAsync(source, max, ct);
    }

    /// <summary>Reads at most <paramref name="max"/> bytes of a stream.</summary>
    public static async Task<byte[]> ReadUpToAsync(Stream source, long max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (buffer.Length < max)
        {
            var read = await source.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, max - buffer.Length)), ct);
            if (read <= 0) break;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Default for <see cref="IFileStorageProvider.WriteFileIfAsync"/>.</summary>
    public static Task<string> WriteFileIfAsync(IFileStorageProvider provider, string path, byte[] content, WriteCondition condition, CancellationToken ct) =>
        FileStoragePathLocks.RunAsync(provider, path, async () =>
        {
            string? current = null;
            try
            {
                current = await provider.EtagAsync(path, ct);
            }
            catch (FileStorageNotFoundError)
            {
                // a missing file is "gone"
            }
            Check(path, current, condition);
            await provider.WriteFileAsync(path, content, ct);
            return await provider.EtagAsync(path, ct);
        });

    /// <summary>Throws what <paramref name="condition"/> says when <paramref name="current"/> (null: gone) does not meet it.</summary>
    public static void Check(string path, string? current, WriteCondition condition)
    {
        if (condition.IfNoneMatch == "*" && current != null) throw new FileStorageExistsError(path);
        if (condition.IfMatch != null && (current == null || current != condition.IfMatch)) throw new FileStorageWriteConflictError(path, current);
    }

    /// <summary>Default for <see cref="IFileStorageProvider.WriteStreamAsync"/>.</summary>
    public static async Task WriteStreamAsync(IFileStorageProvider provider, string path, Stream content, long size, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        await provider.UploadFileAsync(path, buffer.ToArray(), ct);
    }

    /// <summary>Default for <see cref="IFileStorageProvider.SearchAsync"/>.</summary>
    public static async Task<SearchResult> SearchAsync(IFileStorageProvider provider, string root, string q, SearchOptions options, CancellationToken ct)
    {
        var needle = q.Trim().ToLowerInvariant();
        var result = new SearchResult();
        var clock = Stopwatch.StartNew();
        var visited = 0;
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0 && !result.Truncated)
        {
            var folder = queue.Dequeue();
            List<FileEntry> entries;
            try
            {
                entries = await provider.ListAsync(folder, ct);
            }
            catch (Exception) when (folder != root && !ct.IsCancellationRequested)
            {
                // the root must exist; a folder that vanished or cannot be read below it is skipped
                continue;
            }
            foreach (var entry in entries)
            {
                if (visited >= options.MaxVisited || (options.TimeoutMs > 0 && clock.ElapsedMilliseconds > options.TimeoutMs))
                {
                    result.Truncated = true;
                    break;
                }
                visited++;
                var path = Join(folder, entry.Name);
                if (needle.Length == 0 || entry.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                {
                    if (result.Items.Count >= options.Limit)
                    {
                        result.Truncated = true;
                        break;
                    }
                    result.Items.Add(new SearchHit(path, entry));
                }
                if (entry.Type == "directory" && entry.Symlink != true) queue.Enqueue(path);
            }
        }
        return result;
    }

    private sealed class SliceStream(Stream source, long start, long length) : Stream
    {
        private long _position;
        private long _remaining = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < start && source.CanSeek)
            {
                source.Seek(start, SeekOrigin.Begin);
                _position = start;
            }
            var scratch = new byte[81920];
            while (_position < start)
            {
                var skipped = await source.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, start - _position)), cancellationToken);
                if (skipped <= 0) return 0;
                _position += skipped;
            }
            if (_remaining <= 0) return 0;
            var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>Per-path locks of this process, by the object (a storage) they belong to. A lock lives while someone holds or waits for it and is dropped with its last user.</summary>
public static class FileStoragePathLocks
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<string, Entry>> Locks = new();

    /// <summary>How many path locks of <paramref name="owner"/> are held or waited for right now.</summary>
    public static int ActiveLocks(object owner)
    {
        if (!Locks.TryGetValue(owner, out var map)) return 0;
        lock (map) return map.Count;
    }

    /// <summary>Runs <paramref name="action"/> after every earlier call for the same (owner, key) finished.</summary>
    public static async Task<T> RunAsync<T>(object owner, string key, Func<Task<T>> action)
    {
        var map = Locks.GetValue(owner, _ => new Dictionary<string, Entry>(StringComparer.Ordinal));
        Entry entry;
        lock (map)
        {
            if (!map.TryGetValue(key, out entry!)) map[key] = entry = new Entry();
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync();
            try
            {
                return await action();
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            lock (map)
            {
                if (--entry.Users == 0) map.Remove(key);
            }
        }
    }
}

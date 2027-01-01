namespace Qodalis.Server.Http;

/// <summary>
/// The compressed bytes of static files, kept in memory: one entry per source and encoding, valid while the source's length and
/// last-write time are unchanged, compressed once even under concurrent requests, and bounded in total size (the least recently
/// used entries go first). Used by <see cref="QdStaticCompression"/>.
/// </summary>
public sealed class QdCompressionCache(long maxBytes = QdStaticCompression.DefaultCacheBytes)
{
    private sealed class Entry(long length, DateTimeOffset modified, Lazy<byte[]> value)
    {
        public readonly long Length = length;
        public readonly DateTimeOffset Modified = modified;
        public readonly Lazy<byte[]> Value = value;
        public long Size;
        public long Used;
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string Source, string Encoding), Entry> _entries = new();
    private long _total;
    private long _clock;
    private long _compressions;

    /// <summary>The most bytes the cache keeps.</summary>
    public long MaxBytes { get; } = maxBytes;

    /// <summary>The bytes kept now.</summary>
    public long TotalBytes { get { lock (_lock) return _total; } }

    /// <summary>The entries kept now.</summary>
    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>How many times <c>compress</c> ran (a cache hit does not count).</summary>
    public long Compressions => Interlocked.Read(ref _compressions);

    /// <summary>The compressed bytes for <paramref name="source"/> in <paramref name="encoding"/>: the kept ones while <paramref name="length"/> and <paramref name="modified"/> match, else <paramref name="compress"/> runs (once, for all concurrent callers).</summary>
    public byte[] GetOrAdd(string source, string encoding, long length, DateTimeOffset modified, Func<byte[]> compress)
    {
        var key = (source, encoding);
        Entry entry;
        var created = false;
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var found) && found.Length == length && found.Modified == modified)
            {
                entry = found;
                entry.Used = ++_clock;
            }
            else
            {
                if (found != null) { _total -= found.Size; _entries.Remove(key); }
                entry = new Entry(length, modified, new Lazy<byte[]>(() =>
                {
                    Interlocked.Increment(ref _compressions);
                    return compress();
                }, LazyThreadSafetyMode.ExecutionAndPublication)) { Used = ++_clock };
                _entries[key] = entry;
                created = true;
            }
        }

        byte[] bytes;
        try
        {
            bytes = entry.Value.Value;
        }
        catch
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) { _total -= entry.Size; _entries.Remove(key); }
            }
            throw;
        }

        if (created)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    if (bytes.Length > MaxBytes) _entries.Remove(key);
                    else
                    {
                        entry.Size = bytes.Length;
                        _total += entry.Size;
                        while (_total > MaxBytes)
                        {
                            var oldest = _entries.Where(e => e.Value.Size > 0 && !ReferenceEquals(e.Value, entry)).OrderBy(e => e.Value.Used).Select(e => (KeyValuePair<(string, string), Entry>?)e).FirstOrDefault();
                            if (oldest == null) break;
                            _total -= oldest.Value.Value.Size;
                            _entries.Remove(oldest.Value.Key);
                        }
                    }
                }
            }
        }
        return bytes;
    }
}

using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Logs;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// A fixed-size ring buffer that stores recent log entries for the admin logs endpoint.
/// Implements ILoggerProvider to plug into the ASP.NET Core logging pipeline, and is the default
/// <see cref="ILogStore"/>: the latest entries of this process, lost on restart.
/// </summary>
public class LogRingBuffer : ILoggerProvider, ILogStore
{
    /// <summary>The levels, lowest first.</summary>
    public static readonly IReadOnlyList<string> Levels = ["DEBUG", "INFO", "WARN", "ERROR"];

    /// <summary>The smallest and largest buffer sizes <see cref="Resize"/> accepts.</summary>
    public const int MinCapacity = 100;

    /// <inheritdoc cref="MinCapacity"/>
    public const int MaxCapacity = 100_000;

    private LogEntry[] _buffer;
    private int _capacity;
    private string _minLevel = "DEBUG";
    private long _writeIndex;
    private long _count;
    private readonly object _lock = new();

    /// <summary>Raised after an entry was added (see <see cref="LogEntryEvents"/>).</summary>
    public event Action<LogEntry>? EntryAdded;

    /// <summary>
    /// Initializes a new instance with the specified capacity.
    /// </summary>
    /// <param name="capacity">Maximum number of log entries to retain.</param>
    public LogRingBuffer(int capacity = 1000)
    {
        _capacity = capacity;
        _buffer = new LogEntry[capacity];
    }

    /// <summary>
    /// Adds a log entry to the ring buffer, overwriting the oldest entry if at capacity, and raises <see cref="EntryAdded"/>.
    /// </summary>
    /// <param name="entry">The log entry to add.</param>
    public void Add(LogEntry entry)
    {
        // A safety net: entries are served to the Console and sent to sockets
        entry.Message = Qodalis.Server.Logging.QdLogRedaction.Redact(entry.Message);
        lock (_lock)
        {
            var rank = IndexOfLevel(entry.Level);
            if (rank >= 0 && rank < IndexOfLevel(_minLevel)) return;
            var index = _writeIndex % _capacity;
            _buffer[index] = entry;
            _writeIndex++;
            if (_count < _capacity) _count++;
        }
        EntryAdded?.Invoke(entry);
    }

    /// <summary>
    /// Queries log entries with optional filtering by level and search text, returning most recent first.
    /// </summary>
    /// <param name="level">Optional log level filter.</param>
    /// <param name="search">Optional text to search in message and source.</param>
    /// <param name="limit">Maximum number of entries to return.</param>
    /// <param name="offset">Number of entries to skip for pagination.</param>
    /// <returns>A <see cref="LogQueryResult"/> containing the matched entries and total count.</returns>
    public LogQueryResult Query(string? level = null, string? search = null, int limit = 100, int offset = 0)
    {
        var snapshot = Snapshot();

        // Apply filters
        IEnumerable<LogEntry> filtered = snapshot;

        if (!string.IsNullOrEmpty(level))
        {
            filtered = filtered.Where(e => e.Level.Equals(level, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(e =>
                e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Source.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        // Most recent first
        var ordered = filtered.Reverse().ToList();
        var total = ordered.Count;
        var items = ordered.Skip(offset).Take(Math.Min(limit, 500)).ToList();

        return new LogQueryResult { Items = items, Total = total, Limit = limit, Offset = offset };
    }

    /// <inheritdoc />
    public string Name => "memory";

    /// <inheritdoc />
    public bool Persistent => false;

    /// <inheritdoc />
    public Task<LogPage> QueryAsync(LogQueryOptions options, CancellationToken cancellationToken = default)
    {
        var ordered = Matching(options).Reverse().ToList();
        var limit = Math.Clamp(options.Limit, 1, LogQueryOptions.MaxLimit);
        var offset = Math.Max(options.Offset, 0);
        return Task.FromResult(new LogPage
        {
            Entries = ordered.Skip(offset).Take(limit).Select(e => new LogRecord
            {
                Timestamp = new DateTimeOffset(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc)),
                Level = e.Level,
                Message = e.Message,
                Source = e.Source,
                Copy = e.Copy,
                InstanceId = e.InstanceId,
            }).ToList(),
            Total = ordered.Count,
            HasMore = offset + limit < ordered.Count,
        });
    }

    /// <inheritdoc />
    public Task<LogHistogram> HistogramAsync(LogHistogramOptions options, CancellationToken cancellationToken = default)
    {
        var histogram = new LogHistogram(options.Range);
        foreach (var entry in Matching(options.RangeFilter()))
            histogram.Add(DateTime.SpecifyKind(entry.Timestamp, DateTimeKind.Utc), entry.Level);
        return Task.FromResult(histogram);
    }

    /// <summary>The entries matching the filters of <paramref name="options"/> (not its paging), oldest first.</summary>
    private IEnumerable<LogEntry> Matching(LogQueryOptions options)
    {
        IEnumerable<LogEntry> matches = Snapshot();
        if (options.Levels.Count > 0)
            matches = matches.Where(e => options.Levels.Contains(e.Level, StringComparer.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(options.Search))
        {
            matches = matches.Where(e =>
                e.Message.Contains(options.Search, StringComparison.OrdinalIgnoreCase) ||
                e.Source.Contains(options.Search, StringComparison.OrdinalIgnoreCase));
        }
        // Entries here carry no service: a service filter matches none of them.
        if (!string.IsNullOrEmpty(options.Service)) matches = [];
        if (options.From is { } from) matches = matches.Where(e => e.Timestamp >= from.UtcDateTime);
        if (options.To is { } to) matches = matches.Where(e => e.Timestamp < to.UtcDateTime);
        return matches;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetServicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    private static int IndexOfLevel(string? level) =>
        Levels.ToList().FindIndex(l => string.Equals(l, level, StringComparison.OrdinalIgnoreCase));

    /// <summary>How many entries the buffer keeps.</summary>
    public int Capacity
    {
        get
        {
            lock (_lock) return _capacity;
        }
    }

    /// <summary>Keeps up to <paramref name="capacity"/> entries from now on (the newest ones stay). Changed at runtime by the <c>logs</c> config provider.</summary>
    public void Resize(int capacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), capacity, $"invalid log buffer capacity: {capacity}");
        var kept = Snapshot();
        lock (_lock)
        {
            if (capacity == _capacity) return;
            if (kept.Count > capacity) kept = kept.GetRange(kept.Count - capacity, capacity);
            _buffer = new LogEntry[capacity];
            for (var i = 0; i < kept.Count; i++) _buffer[i] = kept[i];
            _capacity = capacity;
            _count = kept.Count;
            _writeIndex = kept.Count;
        }
    }

    /// <summary>The lowest level kept (default <c>DEBUG</c>: everything); lower entries are neither kept nor broadcast.</summary>
    public string MinLevel
    {
        get
        {
            lock (_lock) return _minLevel;
        }
        set
        {
            var index = IndexOfLevel(value);
            if (index < 0) throw new ArgumentException($"invalid log level: {value}", nameof(value));
            lock (_lock) _minLevel = Levels[index];
        }
    }

    /// <summary>The entries, oldest first.</summary>
    private List<LogEntry> Snapshot()
    {
        lock (_lock)
        {
            var startIndex = _count < _capacity ? 0 : _writeIndex % _capacity;
            var snapshot = new List<LogEntry>((int)_count);
            for (long i = 0; i < _count; i++)
                snapshot.Add(_buffer[(startIndex + i) % _capacity]);
            return snapshot;
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        return new RingBufferLogger(categoryName, this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>
/// Represents a single log entry captured by the ring buffer.
/// </summary>
public class LogEntry
{
    /// <summary>UTC timestamp when the entry was recorded.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    /// <summary>Log severity level (e.g., "INFO", "ERROR", "WARN", "DEBUG").</summary>
    public string Level { get; set; } = "information";
    /// <summary>The log message text.</summary>
    public string Message { get; set; } = string.Empty;
    /// <summary>The logger category name (source of the log entry).</summary>
    public string Source { get; set; } = string.Empty;
    /// <summary>The name of the copy that wrote it, for a line forwarded from another copy (contract 29.1); null for this copy's own.</summary>
    public string? Copy { get; set; }
    /// <summary>That copy's instance id.</summary>
    public string? InstanceId { get; set; }
}

/// <summary>
/// Paginated result from a log query.
/// </summary>
public class LogQueryResult
{
    /// <summary>The matched log entries for the current page.</summary>
    public List<LogEntry> Items { get; set; } = [];
    /// <summary>Total number of entries matching the filter.</summary>
    public int Total { get; set; }
    /// <summary>Maximum entries per page.</summary>
    public int Limit { get; set; }
    /// <summary>Number of entries skipped.</summary>
    public int Offset { get; set; }
}

internal class RingBufferLogger : ILogger
{
    private readonly string _category;
    private readonly LogRingBuffer _buffer;

    public RingBufferLogger(string category, LogRingBuffer buffer)
    {
        _category = category;
        _buffer = buffer;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var message = formatter(state, exception);
        if (exception != null)
        {
            message += Environment.NewLine + exception;
        }

        _buffer.Add(new LogEntry
        {
            Timestamp = DateTime.UtcNow,
            Level = MapLogLevel(logLevel),
            Message = message,
            Source = _category,
        });
    }

    private static string MapLogLevel(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "DEBUG",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "ERROR",
        _ => "INFO",
    };
}

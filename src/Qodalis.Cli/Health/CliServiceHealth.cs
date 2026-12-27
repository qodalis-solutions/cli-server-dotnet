using Qodalis.Cli.Abstractions.Health;

namespace Qodalis.Cli.Health;

/// <summary>The default <see cref="ICliServiceHealth"/>: in memory, one lock, hourly buckets for the 24 hour counts.</summary>
public sealed class CliServiceHealth(TimeProvider? timeProvider = null) : ICliServiceHealth
{
    private const int Hours = 24;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _services = new(StringComparer.Ordinal);
    // Ids unregistered: late reports for them are ignored until the id is registered again (contract 38)
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public required string Id;
        public required string Name;
        public string? Description;
        public DateTimeOffset? LastOkAt;
        public DateTimeOffset? LastFailureAt;
        public string? LastError;
        public DateTimeOffset Since;
        public bool Failing;
        public bool Reported;
        public int FailuresInRow;
        // hour index (UTC hours since the epoch) -> (checks, failures)
        public readonly Dictionary<long, (int Checks, int Failures)> Buckets = [];
    }

    /// <summary>
    /// What the list shows of a text: URLs as scheme, host, port and path (<see cref="CliUrlRedaction"/>), then the data explorer's scrubber over the rest, so a
    /// connection string (<c>Password=</c>, <c>pwd=</c>), <c>user:pass@host</c> of a URL or a bearer token in a driver's message never reaches the list.
    /// </summary>
    private static string? Redact(string? text) =>
        string.IsNullOrEmpty(text) ? text : Qodalis.Cli.Abstractions.DataExplorer.DataExplorerSecrets.Scrub(CliUrlRedaction.RedactUrlsInText(text));

    /// <inheritdoc />
    public void Register(string id, string name, string? description = null)
    {
        ValidateId(id);
        description = Redact(description);
        lock (_lock)
        {
            _removed.Remove(id);
            if (_services.TryGetValue(id, out var entry))
            {
                entry.Name = string.IsNullOrWhiteSpace(name) ? id : name;
                entry.Description = description;
            }
            else
            {
                _services[id] = new Entry { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name, Description = description, Since = _time.GetUtcNow() };
            }
        }
    }

    /// <inheritdoc />
    public void Unregister(string id)
    {
        ValidateId(id);
        lock (_lock)
        {
            _services.Remove(id);
            _removed.Add(id);
        }
    }

    /// <inheritdoc />
    public void ReportOk(string id) => Report(id, null);

    /// <inheritdoc />
    public void ReportFailure(string id, string error) => Report(id, error ?? "");

    /// <summary>Reports a failure with the exception's message.</summary>
    public void ReportFailure(string id, Exception error) => Report(id, error.Message);

    private void Report(string id, string? error)
    {
        ValidateId(id);
        error = Redact(error);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_removed.Contains(id)) return;
            if (!_services.TryGetValue(id, out var entry))
                _services[id] = entry = new Entry { Id = id, Name = id, Since = now };

            var hour = HourOf(now);
            var (checks, failures) = entry.Buckets.GetValueOrDefault(hour);
            entry.Buckets[hour] = (checks + 1, failures + (error == null ? 0 : 1));
            foreach (var old in entry.Buckets.Keys.Where(h => h <= hour - Hours).ToList())
                entry.Buckets.Remove(old);

            var failingNow = error != null;
            if (!entry.Reported || entry.Failing != failingNow) entry.Since = now;
            entry.Reported = true;
            if (error == null)
            {
                entry.Failing = false;
                entry.LastOkAt = now;
                entry.FailuresInRow = 0;
            }
            else
            {
                entry.Failing = true;
                entry.LastFailureAt = now;
                entry.LastError = error.Length > ICliServiceHealth.MaxErrorLength ? error[..ICliServiceHealth.MaxErrorLength] : error;
                entry.FailuresInRow++;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CliServiceStatus> GetAll()
    {
        var now = HourOf(_time.GetUtcNow());
        lock (_lock)
        {
            return _services.Values
                .Select(e =>
                {
                    var recent = e.Buckets.Where(b => b.Key > now - Hours).ToList();
                    return new CliServiceStatus
                    {
                        Id = e.Id,
                        Name = e.Name,
                        Description = e.Description,
                        State = !e.Reported ? CliServiceStates.Unknown : e.Failing ? CliServiceStates.Failing : CliServiceStates.Ok,
                        Since = e.Since,
                        LastOkAt = e.LastOkAt,
                        LastFailureAt = e.LastFailureAt,
                        LastError = e.LastError,
                        FailuresInRow = e.FailuresInRow,
                        Checks24h = recent.Sum(b => b.Value.Checks),
                        Failures24h = recent.Sum(b => b.Value.Failures),
                    };
                })
                .OrderBy(s => s.State == CliServiceStates.Failing ? 0 : 1)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList();
        }
    }

    private static long HourOf(DateTimeOffset time) => time.ToUnixTimeSeconds() / 3600;

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("a service id is required", nameof(id));
    }
}

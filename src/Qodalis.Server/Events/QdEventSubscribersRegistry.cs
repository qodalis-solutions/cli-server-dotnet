using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Services;

namespace Qodalis.Server.Events;

/// <summary>
/// Who reacts to events (contract 26.1): plugins register providers for what their catch-all groups do, the bus lists the rest, the sockets are counted by
/// pattern. Asked on every request, nothing is kept. <see cref="ForSource"/> gives a plugin its handle, which stamps the plugin's source.
/// </summary>
public sealed class QdEventSubscribersRegistry(
    Func<QdEventBus?> bus,
    Func<IReadOnlyList<QdSocketPatterns>> sockets,
    ILogger? logger = null,
    TimeProvider? time = null,
    TimeSpan? timeout = null) : IQdEventSubscribers
{
    /// <summary>A provider that takes longer than this is left out of the answer.</summary>
    public static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(2);

    private readonly object _lock = new();
    private readonly List<Registration> _registrations = [];
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private sealed record Registration(string Source, string? Group, Func<CancellationToken, Task<IReadOnlyList<QdEventSubscriberDraft>>> Provider);

    public IQdEventSubscribersRegistrar ForSource(string source) => new Registrar(this, source);

    private sealed class Registrar(QdEventSubscribersRegistry owner, string source) : IQdEventSubscribersRegistrar
    {
        public IDisposable Register(string? group, Func<CancellationToken, Task<IReadOnlyList<QdEventSubscriberDraft>>> provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            var registration = new Registration(source, string.IsNullOrEmpty(group) ? null : group, provider);
            lock (owner._lock) owner._registrations.Add(registration);
            return new Removal(() => { lock (owner._lock) owner._registrations.Remove(registration); });
        }

        public void Count(string id, QdEventSubscriberOutcome outcome, string? kind = null) => owner.Count(source, id, outcome, kind);
    }

    private void Count(string source, string id, QdEventSubscriberOutcome outcome, string? kind)
    {
        // The kind is the plugin's to say; the official ones are known by their id
        var k = kind ?? (source.EndsWith("flows", StringComparison.Ordinal) ? QdEventSubscriberKinds.Flow : source.EndsWith("jobs", StringComparison.Ordinal) ? QdEventSubscriberKinds.Job : null);
        if (k is QdEventSubscriberKinds.Flow or QdEventSubscriberKinds.Job) bus()?.CountSubscriber(source, k, id, outcome);
    }

    private sealed class Removal(Action remove) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) remove();
        }
    }

    /// <summary>Every subscriber of this copy, unordered, with the read permission still on it; <c>Incomplete</c> when a provider threw or was too slow.</summary>
    public async Task<(IReadOnlyList<QdEventSubscriber> Entries, bool Incomplete)> CollectAsync(CancellationToken ct = default)
    {
        Registration[] registrations;
        lock (_lock) registrations = [.. _registrations];
        var incomplete = false;
        var entries = new List<QdEventSubscriber>();
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        // A provider that names a group replaces that group's handler entry, even when it fails
        foreach (var r in registrations) if (r.Group != null) replaced.Add(r.Group);
        var answers = await Task.WhenAll(registrations.Select(r => AskAsync(r, ct)));
        for (var i = 0; i < registrations.Length; i++)
        {
            var (drafts, error) = answers[i];
            if (error != null)
            {
                incomplete = true;
                logger?.LogWarning("events: the subscribers of {Source}{Group} are left out: {Message}", registrations[i].Source, registrations[i].Group != null ? $" ({registrations[i].Group})" : "", error);
                continue;
            }
            var source = registrations[i].Source;
            foreach (var d in drafts!)
            {
                // A malformed entry (null, an unknown kind, no pattern, a negative count) is left out and the answer says it is incomplete; it never fails the route
                if (!IsValid(d))
                {
                    incomplete = true;
                    logger?.LogWarning("events: a malformed subscriber entry of {Source} is left out", source);
                    continue;
                }
                entries.Add(new QdEventSubscriber
                {
                    Kind = d.Kind, Pattern = d.Pattern, Source = source, Id = d.Id, Title = d.Title, Link = d.Link, Group = d.Group, Count = d.Count,
                    // `system` is for the core and the official plugins, as for a subscription
                    System = d.System && QdEventSubscribers.MaySetSystem(source) ? true : null,
                    ReadPermission = d.ReadPermission,
                });
            }
        }
        if (bus() is { } b)
        {
            foreach (var s in b.Subscriptions())
            {
                if (s.Group != null && replaced.Contains(s.Group)) continue;
                entries.Add(new QdEventSubscriber { Kind = QdEventSubscriberKinds.Handler, Pattern = s.Pattern, Source = s.Source, Group = s.Group, Title = s.Title, System = s.System ? true : null });
            }
        }
        // Sockets: connections per pattern, never who. A version-1 socket receives everything it may see: pattern `*`
        var perPattern = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var socket in sockets())
            foreach (var pattern in (socket.Protocol == 1 ? ["*"] : socket.Patterns).Distinct(StringComparer.Ordinal))
                perPattern[pattern] = perPattern.GetValueOrDefault(pattern) + 1;
        foreach (var (pattern, count) in perPattern) entries.Add(new QdEventSubscriber { Kind = QdEventSubscriberKinds.Socket, Pattern = pattern, Source = "core", Count = count });
        return (entries, incomplete);
    }

    private static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        QdEventSubscriberKinds.Flow, QdEventSubscriberKinds.FlowWait, QdEventSubscriberKinds.Job, QdEventSubscriberKinds.Handler, QdEventSubscriberKinds.Socket,
    };

    /// <summary>A known kind, a non-empty pattern and a count of 0 or more (the shared vectors of section 32).</summary>
    private static bool IsValid(QdEventSubscriberDraft? d) =>
        d != null && d.Kind != null && KnownKinds.Contains(d.Kind) && !string.IsNullOrWhiteSpace(d.Pattern) && (d.Count is null or >= 0);

    private async Task<(IReadOnlyList<QdEventSubscriberDraft>? Drafts, string? Error)> AskAsync(Registration registration, CancellationToken ct)
    {
        var limit = timeout ?? ProviderTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var work = Task.Run(() => registration.Provider(cts.Token), CancellationToken.None);
            var delay = Task.Delay(limit, _time, cts.Token);
            if (await Task.WhenAny(work, delay) == work)
            {
                cts.Cancel();
                return (await work ?? [], null);
            }
            ct.ThrowIfCancellationRequested();
            await cts.CancelAsync();
            _ = work.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return (null, $"took longer than {(int)limit.TotalMilliseconds} ms");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}

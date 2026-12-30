using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The times of the lease (the defaults are the spec's; tests shorten them).</summary>
public sealed class AiLeaseOptions
{
    /// <summary>How long a lease lasts.</summary>
    public long LeaseMs { get; init; } = 60_000;

    /// <summary>How often a held lease is renewed.</summary>
    public int RenewMs { get; init; } = 15_000;

    /// <summary>How often the conversations whose lease ran out are looked at.</summary>
    public int ScanMs { get; init; } = 60_000;

    /// <summary>Events of a conversation whose turn is over are kept this long.</summary>
    public long EventsKeptMs { get; init; } = 24 * 3_600_000L;
}

/// <summary>
/// Who owns a running conversation (spec section 4.3, "Rules"): the copy of the server that started a turn holds the conversation with an owner id and a lease end it renews while the turn runs. Any copy takes over a
/// <c>running</c> or <c>restarting</c> conversation whose lease ran out, at start and once a minute. Every write the lease makes carries the owner id it expects, so a copy that lost the conversation can never write over
/// the one that has it now.
/// </summary>
public sealed class AiLease : IAiLease, IDisposable
{
    private readonly IAiStore _store;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<int> _retentionDays;
    private readonly ILogger? _logger;
    private readonly AiLeaseOptions _options;
    private readonly object _sync = new();
    private readonly Dictionary<string, (CancellationTokenSource Cts, Task Task)> _held = new(StringComparer.Ordinal);
    private IAiLeaseHandlers? _handlers;
    private CancellationTokenSource? _scanCts;
    private Task? _scanLoop;
    private Task? _scanning;
    private volatile bool _closing;

    public AiLease(IAiStore store, Func<DateTimeOffset> now, string? ownerId = null, Func<int>? retentionDays = null, ILogger? logger = null, AiLeaseOptions? options = null)
    {
        OwnerId = ownerId ?? Guid.NewGuid().ToString();
        _store = store;
        _now = now;
        _retentionDays = retentionDays ?? (() => 0);
        _logger = logger;
        _options = options ?? new AiLeaseOptions();
    }

    public string OwnerId { get; }

    /// <summary>True once a graceful shutdown began: nothing takes a conversation over and no run starts.</summary>
    public bool Closing => _closing;

    public void Bind(IAiLeaseHandlers handlers) => _handlers = handlers;

    /// <summary>The end of the lease a conversation gets when this copy starts or renews a turn on it.</summary>
    public string LeaseUntil() => AiBudget.Iso(_now().AddMilliseconds(_options.LeaseMs));

    /// <summary>The end of a lease that is already over (<c>restarting</c>: the next copy takes the conversation at once).</summary>
    public string Expired() => AiBudget.Iso(_now().AddMilliseconds(-1));

    /// <summary>Renews the lease of a conversation every <see cref="AiLeaseOptions.RenewMs"/> until the returned action is called. Holding it again replaces the earlier hold.</summary>
    public Action Hold(string conversationId)
    {
        var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(_options.RenewMs, cts.Token);
                    await RenewAsync(conversationId);
                }
            }
            catch (OperationCanceledException)
            {
                // released
            }
        });
        lock (_sync)
        {
            if (_held.Remove(conversationId, out var previous)) previous.Cts.Cancel();
            _held[conversationId] = (cts, task);
        }
        return () =>
        {
            lock (_sync)
            {
                if (!_held.TryGetValue(conversationId, out var current) || current.Cts != cts) return;
                _held.Remove(conversationId);
            }
            cts.Cancel();
        };
    }

    /// <summary>Renews the lease of every held conversation now (what the timers do; the tests call it).</summary>
    public async Task RenewAllAsync()
    {
        string[] ids;
        lock (_sync) ids = [.. _held.Keys];
        await Task.WhenAll(ids.Select(RenewAsync));
    }

    private async Task RenewAsync(string conversationId)
    {
        try
        {
            var kept = await _store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { LeaseUntil = LeaseUntil() }, new AiExpect { OwnerId = OwnerId });
            // Not ours any more (a copy took it over while this one was stalled): the turn must stop without writing
            if (!kept) _handlers?.Lost(conversationId);
        }
        catch (Exception e)
        {
            _logger?.LogError("ai: the lease of conversation {Conversation} could not be renewed: {Message}", conversationId, Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Redact(e.Message));
        }
    }

    /// <summary>Takes over the <c>running</c> and <c>restarting</c> conversations whose lease ran out and are not this copy's.</summary>
    public async Task TakeOverAsync()
    {
        var handlers = _handlers;
        if (handlers is null || _closing) return;
        var candidates = await _store.Conversations.TakeOverCandidatesAsync(AiBudget.Iso(_now()));
        foreach (var c in candidates)
        {
            if (_closing) return;
            if (handlers.Running().Contains(c.Id)) continue;
            var patch = new AiConversationPatch { OwnerId = OwnerId, LeaseUntil = LeaseUntil() };
            // Only one copy wins: the write finds the conversation as it was read
            if (!await _store.Conversations.UpdateAsync(c.Id, patch, new AiExpect { Status = c.Status, OwnerId = c.OwnerId })) continue;
            var release = Hold(c.Id);
            try
            {
                c.OwnerId = OwnerId;
                c.LeaseUntil = patch.LeaseUntil.Value;
                await (c.Status == "restarting" ? handlers.RestartedAsync(c) : handlers.InterruptedAsync(c));
            }
            catch (Exception e)
            {
                _logger?.LogError("ai: taking over conversation {Conversation} failed: {Message}", c.Id, Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Redact(e.Message));
            }
            finally
            {
                release();
            }
        }
    }

    /// <summary>What the minute timer does: takes over, deletes the conversations past their retention (never a running one) and the events of finished turns older than a day.</summary>
    public async Task MaintainAsync()
    {
        await TakeOverAsync();
        var now = _now();
        var days = _retentionDays();
        if (days > 0) await _store.Conversations.DeleteOlderThanAsync(AiBudget.Iso(now.AddDays(-days)));
        await _store.Events.PruneAsync(AiBudget.Iso(now.AddMilliseconds(-_options.EventsKeptMs)));
    }

    /// <summary>Looks at once, then every <see cref="AiLeaseOptions.ScanMs"/>. The timer never keeps the process alive.</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_scanCts is not null) return;
            _scanCts = new CancellationTokenSource();
        }
        var token = _scanCts.Token;
        _scanLoop = Task.Run(async () =>
        {
            try
            {
                Begin();
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(_options.ScanMs, token);
                    Begin();
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        });
    }

    private void Begin()
    {
        lock (_sync)
        {
            if (_scanning is { IsCompleted: false }) return;
            _scanning = Task.Run(async () =>
            {
                try
                {
                    await MaintainAsync();
                }
                catch (Exception e)
                {
                    _logger?.LogError("ai: the scan of the conversations failed: {Message}", Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Redact(e.Message));
                }
            });
        }
    }

    /// <summary>Graceful shutdown: the turns this copy owns become <c>restarting</c> for the copy that takes them over, then nothing of the lease runs.</summary>
    public async Task ShutdownAsync()
    {
        // First of all: no scan takes a conversation (this copy's own restarting ones included) and no request starts a run
        _closing = true;
        _scanCts?.Cancel();
        if (_handlers is not null) await _handlers.HaltAsync();
        Task? scanning;
        lock (_sync) scanning = _scanning;
        if (scanning is not null) await Task.WhenAny(scanning, Task.Delay(10_000));
        Dispose();
    }

    /// <summary>Stops every timer without touching a conversation.</summary>
    public void Dispose()
    {
        _scanCts?.Cancel();
        lock (_sync)
        {
            foreach (var (cts, _) in _held.Values) cts.Cancel();
            _held.Clear();
        }
    }
}

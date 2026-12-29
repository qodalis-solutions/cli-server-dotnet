using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Health;

/// <summary>"Needs attention" now: the items of every <see cref="IQdAttentionProvider"/>, errors first, then newest first.</summary>
public sealed class QdAttentionResult
{
    /// <summary>The items.</summary>
    public required IReadOnlyList<QdAttentionItem> Items { get; init; }

    /// <summary>When they were collected (UTC).</summary>
    public required DateTimeOffset GeneratedAt { get; init; }
}

/// <summary>
/// Collects the attention items of every registered <see cref="IQdAttentionProvider"/>. A provider that throws or
/// takes longer than <see cref="ProviderTimeout"/> is skipped and listed as one warning; the result is cached for
/// <see cref="CacheDuration"/> per process: in the server's process-memory cache (<c>cache.Local</c>, namespace <c>attention</c>, key <c>items</c>: it is about
/// this machine's health, so never shared) where <c>GetOrCreate</c> is the single flight (contract 35.5), else in this object.
/// </summary>
public sealed class QdAttentionService(
    IEnumerable<IQdAttentionProvider> providers,
    TimeProvider? timeProvider = null,
    ILogger<QdAttentionService>? logger = null,
    IQdCache? cache = null)
{
    /// <summary>The key of the list in the cache (the namespace <c>attention</c>, this machine's cache).</summary>
    public const string CacheKey = "items";

    /// <summary>How long a provider may take.</summary>
    public TimeSpan ProviderTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a result is reused.</summary>
    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly List<IQdAttentionProvider> _providers = providers.ToList();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private QdAttentionResult? _cached;
    private DateTimeOffset _cachedAt;

    /// <summary>The items now (cached).</summary>
    public async Task<QdAttentionResult> GetAsync(CancellationToken cancellationToken = default)
    {
        if (cache?.Local.Namespace("attention") is { } kept)
        {
            // One computation at a time, shared by the callers; a caller leaving does not cancel what the others wait for (every provider has its own timeout)
            return await kept.GetOrCreateAsync(CacheKey, () => CollectAllAsync(CancellationToken.None),
                new QdCacheOptions { Ttl = (int)Math.Max(1, Math.Ceiling(CacheDuration.TotalSeconds)) }, cancellationToken);
        }
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            if (_cached != null && now - _cachedAt < CacheDuration) return _cached;

            _cached = await CollectAllAsync(cancellationToken);
            _cachedAt = now;
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QdAttentionResult> CollectAllAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var lists = await Task.WhenAll(_providers.Select(p => CollectAsync(p, cancellationToken)));
        var items = lists.SelectMany(l => l)
            .OrderBy(i => i.Level == QdAttentionLevels.Error ? 0 : 1)
            .ThenByDescending(i => i.Time ?? DateTimeOffset.MinValue)
            .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new QdAttentionResult { Items = items, GeneratedAt = now };
    }

    private async Task<IReadOnlyList<QdAttentionItem>> CollectAsync(IQdAttentionProvider provider, CancellationToken cancellationToken)
    {
        var source = provider.Source;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var work = Task.Run(() => provider.GetAsync(cts.Token), CancellationToken.None);
            var timeout = Task.Delay(ProviderTimeout, _time, cancellationToken);
            if (await Task.WhenAny(work, timeout) != work)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cts.Cancel();
                // the abandoned task must not surface its exception later
                _ = work.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                logger?.LogWarning("The attention provider {Source} took over {Seconds} s", source, ProviderTimeout.TotalSeconds);
                return [CouldNotCheck(source)];
            }
            var list = await work;
            return (list ?? []).Select(i => string.IsNullOrEmpty(i.Source) ? Clone(i, source) : i).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("The attention provider {Source} failed: {Failure}", source, QdLogSafe.Failure(ex));
            return [CouldNotCheck(source)];
        }
    }

    private static QdAttentionItem CouldNotCheck(string source) => new()
    {
        Id = $"attention:{source}",
        Level = QdAttentionLevels.Warning,
        Title = $"{source} could not be checked",
        Source = source,
    };

    private static QdAttentionItem Clone(QdAttentionItem i, string source) => new()
    {
        Id = i.Id, Level = i.Level, Title = i.Title, Detail = i.Detail, Count = i.Count, Time = i.Time, Path = i.Path, Source = source,
    };
}

/// <summary>The built-in contributor: one error per failing outside service.</summary>
internal sealed class ServiceHealthAttentionProvider(IQdServiceHealth health) : IQdAttentionProvider
{
    public string Source => "services";

    public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<QdAttentionItem>>(health.GetAll()
            .Where(s => s.State == QdServiceStates.Failing)
            .Select(s => new QdAttentionItem
            {
                Id = $"service:{s.Id}",
                Level = QdAttentionLevels.Error,
                Title = $"{s.Name} failing",
                Detail = s.LastError,
                Time = s.LastFailureAt,
                Source = Source,
            })
            .ToList());
}

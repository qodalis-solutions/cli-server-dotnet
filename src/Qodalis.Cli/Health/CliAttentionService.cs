using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Health;

namespace Qodalis.Cli.Health;

/// <summary>"Needs attention" now: the items of every <see cref="ICliAttentionProvider"/>, errors first, then newest first.</summary>
public sealed class CliAttentionResult
{
    /// <summary>The items.</summary>
    public required IReadOnlyList<CliAttentionItem> Items { get; init; }

    /// <summary>When they were collected (UTC).</summary>
    public required DateTimeOffset GeneratedAt { get; init; }
}

/// <summary>
/// Collects the attention items of every registered <see cref="ICliAttentionProvider"/>. A provider that throws or
/// takes longer than <see cref="ProviderTimeout"/> is skipped and listed as one warning; the result is cached for
/// <see cref="CacheDuration"/> per process.
/// </summary>
public sealed class CliAttentionService(
    IEnumerable<ICliAttentionProvider> providers,
    TimeProvider? timeProvider = null,
    ILogger<CliAttentionService>? logger = null)
{
    /// <summary>How long a provider may take.</summary>
    public TimeSpan ProviderTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a result is reused.</summary>
    public TimeSpan CacheDuration { get; init; } = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly List<ICliAttentionProvider> _providers = providers.ToList();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CliAttentionResult? _cached;
    private DateTimeOffset _cachedAt;

    /// <summary>The items now (cached).</summary>
    public async Task<CliAttentionResult> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _time.GetUtcNow();
            if (_cached != null && now - _cachedAt < CacheDuration) return _cached;

            var lists = await Task.WhenAll(_providers.Select(p => CollectAsync(p, cancellationToken)));
            var items = lists.SelectMany(l => l)
                .OrderBy(i => i.Level == CliAttentionLevels.Error ? 0 : 1)
                .ThenByDescending(i => i.Time ?? DateTimeOffset.MinValue)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _cached = new CliAttentionResult { Items = items, GeneratedAt = now };
            _cachedAt = now;
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<CliAttentionItem>> CollectAsync(ICliAttentionProvider provider, CancellationToken cancellationToken)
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
            logger?.LogWarning(ex, "The attention provider {Source} failed", source);
            return [CouldNotCheck(source)];
        }
    }

    private static CliAttentionItem CouldNotCheck(string source) => new()
    {
        Id = $"attention:{source}",
        Level = CliAttentionLevels.Warning,
        Title = $"{source} could not be checked",
        Source = source,
    };

    private static CliAttentionItem Clone(CliAttentionItem i, string source) => new()
    {
        Id = i.Id, Level = i.Level, Title = i.Title, Detail = i.Detail, Count = i.Count, Time = i.Time, Path = i.Path, Source = source,
    };
}

/// <summary>The built-in contributor: one error per failing outside service.</summary>
internal sealed class ServiceHealthAttentionProvider(ICliServiceHealth health) : ICliAttentionProvider
{
    public string Source => "services";

    public Task<IReadOnlyList<CliAttentionItem>> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CliAttentionItem>>(health.GetAll()
            .Where(s => s.State == CliServiceStates.Failing)
            .Select(s => new CliAttentionItem
            {
                Id = $"service:{s.Id}",
                Level = CliAttentionLevels.Error,
                Title = $"{s.Name} failing",
                Detail = s.LastError,
                Time = s.LastFailureAt,
                Source = Source,
            })
            .ToList());
}

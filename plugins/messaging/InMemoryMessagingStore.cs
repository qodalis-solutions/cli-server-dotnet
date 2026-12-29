namespace Qodalis.Server.Plugin.Messaging;

/// <summary>The in-memory <see cref="IMessagingStore"/> (the default; lost on a restart): a lock-protected set of dictionaries.</summary>
public sealed class InMemoryMessagingStore : IMessagingStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MessageRecord> _messages = [];
    private readonly List<MessageEventRecord> _events = [];
    private readonly Dictionary<(string, string, string), TemplateRecord> _templates = [];
    private readonly Dictionary<(string, string), SuppressionRecord> _suppressions = [];
    private readonly Dictionary<string, ProviderRecord> _providers = [];
    private readonly List<CaptureRecord> _capture = [];

    /// <summary>The content of attachments by owner (a message or a capture item).</summary>
    private readonly Dictionary<string, List<MessageAttachment>> _attachments = [];

    /// <summary>A key older than 24 hours is released: the old message keeps no key, so the new one can use it.</summary>
    private void Release(MessageRecord message)
    {
        if (message.IdempotencyKey == null) return;
        foreach (var old in _messages.Values.Where(m => m.IdempotencyKey == message.IdempotencyKey && m.CreatedAt < message.CreatedAt - TimeSpan.FromHours(24))) old.IdempotencyKey = null;
    }

    public Task InsertMessageAsync(MessageRecord message, MessageEventRecord firstEvent, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            Release(message);
            if (message.IdempotencyKey != null && _messages.Values.Any(m => m.IdempotencyKey == message.IdempotencyKey && m.CreatedAt >= message.CreatedAt - TimeSpan.FromHours(24)))
                throw new DuplicateIdempotencyKeyException(message.IdempotencyKey);
            _messages[message.Id] = message.Clone();
            _events.Add(firstEvent);
            if (attachments is { Count: > 0 }) _attachments[message.Id] = [.. attachments];
        }
        return Task.CompletedTask;
    }

    public Task InsertMessagesAsync(IReadOnlyList<(MessageRecord Message, MessageEventRecord First, IReadOnlyList<MessageAttachment>? Attachments)> messages, CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var (m, _, _) in messages) Release(m);
            foreach (var (m, _, _) in messages)
                if (m.IdempotencyKey != null && _messages.Values.Any(x => x.IdempotencyKey == m.IdempotencyKey && x.CreatedAt >= m.CreatedAt - TimeSpan.FromHours(24)))
                    throw new DuplicateIdempotencyKeyException(m.IdempotencyKey);
            foreach (var (m, first, attachments) in messages)
            {
                _messages[m.Id] = m.Clone();
                _events.Add(first);
                if (attachments is { Count: > 0 }) _attachments[m.Id] = [.. attachments];
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MessageAttachment>> GetAttachmentsAsync(string ownerId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<MessageAttachment>>(_attachments.TryGetValue(ownerId, out var list) ? [.. list] : []);
    }

    public Task<MessageRecord?> GetMessageAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_messages.TryGetValue(id, out var m) ? m.Clone() : null);
    }

    public Task<MessageRecord?> FindByIdempotencyKeyAsync(string key, DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_messages.Values.Where(m => m.IdempotencyKey == key && m.CreatedAt >= since).OrderBy(m => m.CreatedAt).FirstOrDefault()?.Clone());
    }

    public Task<IReadOnlyList<MessageRecord>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<MessageRecord>>([.. _messages.Values
                .Where(m => m.Status == MessageStatuses.Queued && (m.SendAt == null || m.SendAt <= now) && (m.NextAttemptAt == null || m.NextAttemptAt <= now))
                .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id, StringComparer.Ordinal).Take(limit).Select(m => m.Clone())]);
    }

    public Task<bool> ClaimAsync(string id, DateTimeOffset now, bool onlyDue = true, string? claimToken = null, DateTimeOffset? leaseUntil = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(id, out var m) || m.Status != MessageStatuses.Queued) return Task.FromResult(false);
            // only while it is due: a retry or a scheduled send still waiting is not claimed
            if (onlyDue && ((m.SendAt != null && m.SendAt > now) || (m.NextAttemptAt != null && m.NextAttemptAt > now))) return Task.FromResult(false);
            m.Status = MessageStatuses.Sending;
            m.UpdatedAt = now;
            m.ClaimToken = claimToken;
            m.LeaseUntil = leaseUntil;
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpdateMessageAsync(MessageRecord message, MessageEventRecord? evt, WriteGuard? guard = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(message.Id, out var current)) return Task.FromResult(false);
            if (guard?.ClaimToken != null && (current.Status != MessageStatuses.Sending || current.ClaimToken != guard.ClaimToken)) return Task.FromResult(false);
            if (guard?.Statuses != null && !guard.Statuses.Contains(current.Status)) return Task.FromResult(false);
            var next = message.Clone();
            if (next.Status != MessageStatuses.Sending)
            {
                next.ClaimToken = null;
                next.LeaseUntil = null;
            }
            _messages[message.Id] = next;
            if (evt != null) _events.Add(evt);
        }
        return Task.FromResult(true);
    }

    public Task<int> RequeueStuckAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var n = 0;
            foreach (var m in _messages.Values.Where(m => m.Status == MessageStatuses.Sending && (m.LeaseUntil != null ? m.LeaseUntil < now : m.UpdatedAt < before)))
            {
                m.Status = MessageStatuses.Queued;
                m.ClaimToken = null;
                m.LeaseUntil = null;
                m.UpdatedAt = now;
                n++;
            }
            return Task.FromResult(n);
        }
    }

    public Task<(IReadOnlyList<MessageRecord> Items, int Total)> ListMessagesAsync(MessageQuery q, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IEnumerable<MessageRecord> items = _messages.Values;
            if (!string.IsNullOrEmpty(q.Status)) items = items.Where(m => m.Status == q.Status);
            if (!string.IsNullOrEmpty(q.Channel)) items = items.Where(m => m.Channel == q.Channel);
            if (!string.IsNullOrEmpty(q.To)) items = items.Where(m => m.To.Any(a => a.Contains(q.To, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrEmpty(q.Template)) items = items.Where(m => m.Template == q.Template);
            if (!string.IsNullOrEmpty(q.Tag)) items = items.Where(m => m.Tags.Contains(q.Tag));
            if (q.Since is { } since) items = items.Where(m => m.CreatedAt >= since);
            if (q.Until is { } until) items = items.Where(m => m.CreatedAt <= until);
            var list = items.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id, StringComparer.Ordinal).ToList();
            return Task.FromResult<(IReadOnlyList<MessageRecord>, int)>(([.. list.Skip(q.Skip).Take(q.Take).Select(m => m.Clone())], list.Count));
        }
    }

    public Task<IReadOnlyList<MessageEventRecord>> ListEventsAsync(string messageId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<MessageEventRecord>>([.. _events.Where(e => e.MessageId == messageId)]);
    }

    public Task<int> CountRecentAsync(string channel, string address, DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_messages.Values.Count(m => m.Channel == channel && m.CreatedAt >= since && MessageStatuses.CountsForRateLimit(m.Status)
                && m.To.Any(t => string.Equals(t, address, StringComparison.OrdinalIgnoreCase))));
    }

    public Task<MessageRecord?> FindByProviderMessageIdAsync(string provider, string providerMessageId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_messages.Values.FirstOrDefault(m => m.Provider == provider && m.ProviderMessageId == providerMessageId)?.Clone());
    }

    public Task<MessageStats> StatsAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var recent = _messages.Values.Where(m => m.CreatedAt >= since).ToList();
            var byStatus = recent.GroupBy(m => m.Status).ToDictionary(g => g.Key, g => g.Count());
            var providers = recent.Where(m => m.Provider != null).GroupBy(m => m.Provider!).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ProviderStats(g.Key, g.Count(m => m.Status == MessageStatuses.Sent), g.Count(m => m.Status == MessageStatuses.Delivered),
                    g.Count(m => m.Status == MessageStatuses.Failed), g.Count(m => m.Status is MessageStatuses.Bounced or MessageStatuses.Complained))).ToList();
            return Task.FromResult(new MessageStats(byStatus, providers));
        }
    }

    public Task<int> DeleteOlderThanAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var ids = _messages.Values.Where(m => m.UpdatedAt < before && m.Status is not (MessageStatuses.Queued or MessageStatuses.Sending)).Select(m => m.Id).ToList();
            foreach (var id in ids)
            {
                _messages.Remove(id);
                _attachments.Remove(id);
            }
            _events.RemoveAll(e => !_messages.ContainsKey(e.MessageId));
            return Task.FromResult(ids.Count);
        }
    }

    public Task<TemplateRecord?> GetTemplateAsync(string key, string channel, string language, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_templates.TryGetValue((key, channel, language), out var t) ? Copy(t) : null);
    }

    public Task<IReadOnlyList<TemplateRecord>> ListTemplatesAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<TemplateRecord>>([.. _templates.Values.Select(Copy)]);
    }

    public Task SaveTemplateAsync(TemplateRecord template, CancellationToken ct = default)
    {
        lock (_gate) _templates[(template.Key, template.Channel, template.Language)] = Copy(template);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteTemplateAsync(string key, string channel, string language, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_templates.Remove((key, channel, language)));
    }

    private static TemplateRecord Copy(TemplateRecord t) => new()
    {
        Key = t.Key, Language = t.Language, Channel = t.Channel, Subject = t.Subject, Text = t.Text, Html = t.Html, Version = t.Version,
        UpdatedAt = t.UpdatedAt, UpdatedBy = t.UpdatedBy, IsDefault = t.IsDefault,
    };

    public Task<SuppressionRecord?> GetSuppressionAsync(string channel, string address, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_suppressions.TryGetValue((channel, address), out var s) ? Copy(s) : null);
    }

    private static SuppressionRecord Copy(SuppressionRecord s) => new() { Channel = s.Channel, Address = s.Address, Reason = s.Reason, CreatedAt = s.CreatedAt, Detail = s.Detail };

    public Task<(IReadOnlyList<SuppressionRecord> Items, int Total)> ListSuppressionsAsync(string? channel, string? q, int skip, int take, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IEnumerable<SuppressionRecord> items = _suppressions.Values;
            if (!string.IsNullOrEmpty(channel)) items = items.Where(s => s.Channel == channel);
            if (!string.IsNullOrEmpty(q)) items = items.Where(s => s.Address.Contains(q, StringComparison.OrdinalIgnoreCase));
            var list = items.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Address, StringComparer.Ordinal).ToList();
            return Task.FromResult<(IReadOnlyList<SuppressionRecord>, int)>(([.. list.Skip(skip).Take(take).Select(Copy)], list.Count));
        }
    }

    public Task<bool> AddSuppressionAsync(SuppressionRecord record, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_suppressions.ContainsKey((record.Channel, record.Address))) return Task.FromResult(false);
            _suppressions[(record.Channel, record.Address)] = Copy(record);
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveSuppressionAsync(string channel, string address, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_suppressions.Remove((channel, address)));
    }

    public Task<IReadOnlyList<ProviderRecord>> ListProvidersAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ProviderRecord>>([.. _providers.Values.Select(Copy)]);
    }

    private static ProviderRecord Copy(ProviderRecord p) => new()
    {
        Id = p.Id, Type = p.Type, Channels = [.. p.Channels], Settings = (System.Text.Json.Nodes.JsonObject)p.Settings.DeepClone(), Priority = p.Priority, Enabled = p.Enabled,
    };

    public Task SaveProviderAsync(ProviderRecord provider, CancellationToken ct = default)
    {
        lock (_gate) _providers[provider.Id] = Copy(provider);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteProviderAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_providers.Remove(id));
    }

    public Task AddCaptureAsync(CaptureRecord record, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _capture.Add(record);
            if (attachments is { Count: > 0 }) _attachments[record.Id] = [.. attachments];
            if (_capture.Count > 500)
            {
                foreach (var old in _capture.Take(_capture.Count - 500)) _attachments.Remove(old.Id);
                _capture.RemoveRange(0, _capture.Count - 500);
            }
        }
        return Task.CompletedTask;
    }

    public Task<CaptureRecord?> GetCaptureAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_capture.FirstOrDefault(c => c.Id == id));
    }

    public Task<(IReadOnlyList<CaptureRecord> Items, int Total)> ListCapturePageAsync(int skip, int take, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<(IReadOnlyList<CaptureRecord>, int)>(([.. Enumerable.Reverse(_capture).Skip(skip).Take(take)], _capture.Count));
    }

    public Task<IReadOnlyList<CaptureRecord>> ListCaptureAsync(int limit, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<CaptureRecord>>([.. Enumerable.Reverse(_capture).Take(limit)]);
    }

    public Task DeleteCaptureOlderThanAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var c in _capture.Where(c => c.CreatedAt < before)) _attachments.Remove(c.Id);
            _capture.RemoveAll(c => c.CreatedAt < before);
        }
        return Task.CompletedTask;
    }

    public Task ClearCaptureAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var c in _capture) _attachments.Remove(c.Id);
            _capture.Clear();
        }
        return Task.CompletedTask;
    }
}

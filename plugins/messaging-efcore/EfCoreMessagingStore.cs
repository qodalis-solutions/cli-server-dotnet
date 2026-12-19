using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Messaging.EfCore;

/// <summary>Options of the EF Core messaging store (<c>AddMessagingEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreMessagingStoreOptions : QcliTableNameOptions
{
    /// <summary>
    /// Creates the messaging tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddMessagingEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQcliMessaging()</c>).
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="IMessagingStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's
/// <see cref="MessagingDbContext"/>, or a host's <c>DbContext</c> whose model has the messaging entities
/// (<see cref="MessagingModelBuilderExtensions.ApplyQcliMessaging"/>). Rows are read without tracking; a claim is one
/// <c>UPDATE … WHERE Status = 'queued'</c>.
/// </summary>
public sealed class EfCoreMessagingStore<TContext> : IMessagingStore where TContext : DbContext
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreMessagingStore(IServiceProvider services, EfCoreMessagingStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(MessagingDbContext);
    }

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    private async Task<Lease> OpenAsync(CancellationToken ct)
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory) lease = new Lease(await factory.CreateDbContextAsync(ct), null);
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _ensureCreated)
        {
            await _initLock.WaitAsync(ct);
            try
            {
                if (!_initialized)
                {
                    await QcliEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>(), ct);
                    // tables of an earlier release lack the attachments column (new tables have it)
                    await EnsureAttachmentColumnsAsync(lease.Db, ct);
                    _initialized = true;
                }
            }
            catch
            {
                await lease.DisposeAsync();
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }
        return lease;
    }

    /// <summary>The columns tables of an earlier release lack: <c>Attachments</c> of the messages and the capture items.</summary>
    internal static async Task EnsureAttachmentColumnsAsync(DbContext db, CancellationToken ct)
    {
        foreach (var entity in new[] { typeof(MessageEntity), typeof(MessageCaptureEntity) })
            if (db.Model.FindEntityType(entity)?.GetTableName() is { } table) await QcliEfStoreSchema.EnsureColumnsAsync(db, table, ["Attachments"], ct);
    }

    private static DateTime? Db(DateTimeOffset? value) => value?.UtcDateTime;
    private static DateTime Db(DateTimeOffset value) => value.UtcDateTime;
    private static DateTimeOffset? At(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
    private static DateTimeOffset At(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static List<string> Strings(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];
    private static JsonObject? Obj(string? json) => string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json) as JsonObject;

    // ---------------------------------------------------------------- messages

    private static MessageRecord Map(MessageEntity e) => new()
    {
        Id = e.Id, Channel = e.Channel, To = Strings(e.To), UserId = e.UserId, Subject = e.Subject, Text = e.Text, Html = e.Html, Template = e.Template, Data = Obj(e.Data),
        Language = e.Language, Category = e.Category, Tags = Strings(e.Tags), Priority = e.Priority, SendAt = At(e.SendAt), IdempotencyKey = e.IdempotencyKey,
        ProviderForced = e.ProviderForced, Provider = e.Provider, ProviderMessageId = e.ProviderMessageId, Status = e.Status, Attempts = e.Attempts,
        ProviderAttempts = e.ProviderAttempts, NextAttemptAt = At(e.NextAttemptAt), Error = e.Error, Attachments = Infos(e.Attachments), CreatedAt = At(e.CreatedAt),
        UpdatedAt = At(e.UpdatedAt), CreatedBy = e.CreatedBy, ClaimToken = e.ClaimToken, LeaseUntil = At(e.LeaseUntil),
    };

    private static void Fill(MessageEntity e, MessageRecord m)
    {
        e.Id = m.Id; e.Channel = m.Channel; e.To = JsonSerializer.Serialize(m.To, Json); e.UserId = m.UserId; e.Subject = m.Subject; e.Text = m.Text; e.Html = m.Html;
        e.Template = m.Template; e.Data = m.Data?.ToJsonString(); e.Language = m.Language; e.Category = m.Category; e.Tags = JsonSerializer.Serialize(m.Tags, Json);
        e.Priority = m.Priority; e.SendAt = Db(m.SendAt); e.IdempotencyKey = m.IdempotencyKey; e.ProviderForced = m.ProviderForced; e.Provider = m.Provider;
        e.ProviderMessageId = m.ProviderMessageId; e.Status = m.Status; e.Attempts = m.Attempts; e.ProviderAttempts = m.ProviderAttempts;
        e.NextAttemptAt = Db(m.NextAttemptAt); e.Error = m.Error is { Length: > 2000 } ? m.Error[..2000] : m.Error; e.CreatedAt = Db(m.CreatedAt); e.UpdatedAt = Db(m.UpdatedAt);
        e.CreatedBy = m.CreatedBy is { Length: > 256 } ? m.CreatedBy[..256] : m.CreatedBy;
        e.ClaimToken = m.ClaimToken; e.LeaseUntil = Db(m.LeaseUntil);
        e.Attachments = m.Attachments.Count > 0 ? JsonSerializer.Serialize(m.Attachments, Json) : null;
    }

    private static List<AttachmentInfo> Infos(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<AttachmentInfo>>(json, Json) ?? [];

    private static IEnumerable<MessageAttachmentEntity> AttachmentRows(string ownerId, IReadOnlyList<MessageAttachment>? attachments) =>
        (attachments ?? []).Select((a, position) => new MessageAttachmentEntity { OwnerId = ownerId, Position = position, Name = a.Name, ContentType = a.ContentType, Size = a.Size, Content = a.Content });

    public async Task<IReadOnlyList<MessageAttachment>> GetAttachmentsAsync(string ownerId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<MessageAttachmentEntity>().Where(a => a.OwnerId == ownerId).OrderBy(a => a.Position).ToListAsync(ct);
        return [.. rows.Select(a => new MessageAttachment(a.Name, a.ContentType, a.Content))];
    }

    private static MessageEventEntity EventRow(MessageEventRecord e) => new()
    {
        MessageId = e.MessageId, Status = e.Status, At = Db(e.At), Detail = e.Detail is { Length: > 2000 } ? e.Detail[..2000] : e.Detail,
    };

    public Task InsertMessageAsync(MessageRecord message, MessageEventRecord firstEvent, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default) =>
        InsertMessagesAsync([(message, firstEvent, attachments)], ct);

    public async Task InsertMessagesAsync(IReadOnlyList<(MessageRecord Message, MessageEventRecord First, IReadOnlyList<MessageAttachment>? Attachments)> messages, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        foreach (var (message, firstEvent, attachments) in messages)
        {
            if (message.IdempotencyKey != null)
            {
                // the key is unique: one older than 24 hours is released (its message keeps no key) so this message can use it
                var cutoff = Db(message.CreatedAt - TimeSpan.FromHours(24));
                await l.Db.Set<MessageEntity>().Where(m => m.IdempotencyKey == message.IdempotencyKey && m.CreatedAt < cutoff).ExecuteUpdateAsync(s => s.SetProperty(m => m.IdempotencyKey, (string?)null), ct);
            }
            var entity = new MessageEntity();
            Fill(entity, message);
            l.Db.Set<MessageEntity>().Add(entity);
            foreach (var address in message.To.Select(a => a.ToLowerInvariant()).Distinct())
                l.Db.Set<MessageRecipientEntity>().Add(new MessageRecipientEntity { MessageId = message.Id, Address = address, Channel = message.Channel, CreatedAt = Db(message.CreatedAt) });
            l.Db.Set<MessageEventEntity>().Add(EventRow(firstEvent));
            l.Db.Set<MessageAttachmentEntity>().AddRange(AttachmentRows(message.Id, attachments));
        }
        try
        {
            // one SaveChanges is one transaction
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            await l.Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (messages.Any(m => m.Message.IdempotencyKey != null) && QcliEfStoreSchema.IsUniqueViolation(ex))
        {
            throw new DuplicateIdempotencyKeyException(messages.First(m => m.Message.IdempotencyKey != null).Message.IdempotencyKey!);
        }
    }

    public async Task<MessageRecord?> GetMessageAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<MessageEntity>().FirstOrDefaultAsync(m => m.Id == id, ct);
        return row == null ? null : Map(row);
    }

    public async Task<MessageRecord?> FindByIdempotencyKeyAsync(string key, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(since);
        var row = await l.Db.Set<MessageEntity>().Where(m => m.IdempotencyKey == key && m.CreatedAt >= cutoff).OrderBy(m => m.CreatedAt).FirstOrDefaultAsync(ct);
        return row == null ? null : Map(row);
    }

    public async Task<IReadOnlyList<MessageRecord>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var at = Db(now);
        var rows = await l.Db.Set<MessageEntity>()
            .Where(m => m.Status == MessageStatuses.Queued && (m.SendAt == null || m.SendAt <= at) && (m.NextAttemptAt == null || m.NextAttemptAt <= at))
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Take(limit).ToListAsync(ct);
        return [.. rows.Select(Map)];
    }

    public async Task<bool> ClaimAsync(string id, DateTimeOffset now, bool onlyDue = true, string? claimToken = null, DateTimeOffset? leaseUntil = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var at = Db(now);
        return await l.Db.Set<MessageEntity>().Where(m => m.Id == id && m.Status == MessageStatuses.Queued && (!onlyDue || ((m.SendAt == null || m.SendAt <= at) && (m.NextAttemptAt == null || m.NextAttemptAt <= at))))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MessageStatuses.Sending).SetProperty(m => m.UpdatedAt, at).SetProperty(m => m.ClaimToken, claimToken).SetProperty(m => m.LeaseUntil, Db(leaseUntil)), ct) == 1;
    }

    public async Task<bool> UpdateMessageAsync(MessageRecord message, MessageEventRecord? evt, WriteGuard? guard = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        var id = message.Id;
        var token = guard?.ClaimToken;
        var statuses = guard?.Statuses?.ToArray();
        var leased = message.Status == MessageStatuses.Sending;
        var (claim, lease) = (leased ? message.ClaimToken : null, leased ? Db(message.LeaseUntil) : null);
        var error = message.Error is { Length: > 2000 } ? message.Error[..2000] : message.Error;
        var (updatedAt, nextAt) = (Db(message.UpdatedAt), Db(message.NextAttemptAt));
        // one conditional UPDATE of what a delivery or an admin action changes: the row must still be as the guard expects
        var rows = await l.Db.Set<MessageEntity>()
            .Where(m => m.Id == id && (token == null || (m.Status == MessageStatuses.Sending && m.ClaimToken == token)) && (statuses == null || statuses.Contains(m.Status)))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Provider, message.Provider).SetProperty(m => m.ProviderMessageId, message.ProviderMessageId).SetProperty(m => m.Status, message.Status)
                .SetProperty(m => m.Attempts, message.Attempts).SetProperty(m => m.ProviderAttempts, message.ProviderAttempts).SetProperty(m => m.NextAttemptAt, nextAt)
                .SetProperty(m => m.Error, error).SetProperty(m => m.UpdatedAt, updatedAt).SetProperty(m => m.ClaimToken, claim).SetProperty(m => m.LeaseUntil, lease), ct);
        if (rows != 1) return false;
        if (evt != null)
        {
            l.Db.Set<MessageEventEntity>().Add(EventRow(evt));
            await l.Db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<int> RequeueStuckAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var (b, n) = (Db(before), Db(now));
        return await l.Db.Set<MessageEntity>().Where(m => m.Status == MessageStatuses.Sending && (m.LeaseUntil != null ? m.LeaseUntil < n : m.UpdatedAt < b))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MessageStatuses.Queued).SetProperty(m => m.UpdatedAt, n).SetProperty(m => m.ClaimToken, (string?)null).SetProperty(m => m.LeaseUntil, (DateTime?)null), ct);
    }

    public async Task<(IReadOnlyList<MessageRecord> Items, int Total)> ListMessagesAsync(MessageQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<MessageEntity> q = l.Db.Set<MessageEntity>();
        if (!string.IsNullOrEmpty(query.Status)) q = q.Where(m => m.Status == query.Status);
        if (!string.IsNullOrEmpty(query.Channel)) q = q.Where(m => m.Channel == query.Channel);
        if (!string.IsNullOrEmpty(query.Template)) q = q.Where(m => m.Template == query.Template);
        if (!string.IsNullOrEmpty(query.To))
        {
            var to = query.To.ToLowerInvariant();
            q = q.Where(m => l.Db.Set<MessageRecipientEntity>().Any(r => r.MessageId == m.Id && r.Address.Contains(to)));
        }
        if (query.Since is { } since) { var s = Db(since); q = q.Where(m => m.CreatedAt >= s); }
        if (query.Until is { } until) { var u = Db(until); q = q.Where(m => m.CreatedAt <= u); }
        var total = 0;
        List<MessageEntity> rows;
        if (!string.IsNullOrEmpty(query.Tag))
        {
            // the tags are a JSON list: filtered after the SQL filters (a page of a tag is read in full)
            var all = await q.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).ToListAsync(ct);
            var tagged = all.Where(m => Strings(m.Tags).Contains(query.Tag)).ToList();
            total = tagged.Count;
            rows = [.. tagged.Skip(query.Skip).Take(query.Take)];
        }
        else
        {
            total = await q.CountAsync(ct);
            rows = await q.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Skip(query.Skip).Take(query.Take).ToListAsync(ct);
        }
        return ([.. rows.Select(Map)], total);
    }

    public async Task<IReadOnlyList<MessageEventRecord>> ListEventsAsync(string messageId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<MessageEventEntity>().Where(e => e.MessageId == messageId).OrderBy(e => e.Id).ToListAsync(ct);
        return [.. rows.Select(e => new MessageEventRecord(e.MessageId, e.Status, At(e.At), e.Detail))];
    }

    public async Task<int> CountRecentAsync(string channel, string address, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(since);
        var a = address.ToLowerInvariant();
        var excluded = new[] { MessageStatuses.Suppressed, MessageStatuses.RateLimited, MessageStatuses.Cancelled };
        return await l.Db.Set<MessageEntity>().CountAsync(m => m.Channel == channel && m.CreatedAt >= cutoff && !excluded.Contains(m.Status)
            && l.Db.Set<MessageRecipientEntity>().Any(r => r.MessageId == m.Id && r.Address == a), ct);
    }

    public async Task<MessageRecord?> FindByProviderMessageIdAsync(string provider, string providerMessageId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<MessageEntity>().FirstOrDefaultAsync(m => m.Provider == provider && m.ProviderMessageId == providerMessageId, ct);
        return row == null ? null : Map(row);
    }

    public async Task<MessageStats> StatsAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(since);
        var rows = await l.Db.Set<MessageEntity>().Where(m => m.CreatedAt >= cutoff).GroupBy(m => new { m.Status, m.Provider }).Select(g => new { g.Key.Status, g.Key.Provider, Count = g.Count() }).ToListAsync(ct);
        var byStatus = rows.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Sum(r => r.Count));
        var providers = rows.Where(r => r.Provider != null).GroupBy(r => r.Provider!).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ProviderStats(g.Key, g.Where(r => r.Status == MessageStatuses.Sent).Sum(r => r.Count), g.Where(r => r.Status == MessageStatuses.Delivered).Sum(r => r.Count),
                g.Where(r => r.Status == MessageStatuses.Failed).Sum(r => r.Count), g.Where(r => r.Status is MessageStatuses.Bounced or MessageStatuses.Complained).Sum(r => r.Count))).ToList();
        return new MessageStats(byStatus, providers);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(before);
        var ids = await l.Db.Set<MessageEntity>().Where(m => m.UpdatedAt < cutoff && m.Status != MessageStatuses.Queued && m.Status != MessageStatuses.Sending).Select(m => m.Id).ToListAsync(ct);
        foreach (var chunk in ids.Chunk(500))
        {
            var part = chunk.ToList();
            await l.Db.Set<MessageEventEntity>().Where(e => part.Contains(e.MessageId)).ExecuteDeleteAsync(ct);
            await l.Db.Set<MessageRecipientEntity>().Where(r => part.Contains(r.MessageId)).ExecuteDeleteAsync(ct);
            await l.Db.Set<MessageAttachmentEntity>().Where(a => part.Contains(a.OwnerId)).ExecuteDeleteAsync(ct);
            await l.Db.Set<MessageEntity>().Where(m => part.Contains(m.Id)).ExecuteDeleteAsync(ct);
        }
        return ids.Count;
    }

    // ---------------------------------------------------------------- templates

    private static TemplateRecord Map(MessageTemplateEntity e) => new()
    {
        Key = e.Key, Channel = e.Channel, Language = e.Language, Subject = e.Subject, Text = e.Text, Html = e.Html, Version = e.Version, UpdatedAt = At(e.UpdatedAt), UpdatedBy = e.UpdatedBy,
    };

    public async Task<TemplateRecord?> GetTemplateAsync(string key, string channel, string language, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<MessageTemplateEntity>().FirstOrDefaultAsync(t => t.Key == key && t.Channel == channel && t.Language == language, ct);
        return row == null ? null : Map(row);
    }

    public async Task<IReadOnlyList<TemplateRecord>> ListTemplatesAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return [.. (await l.Db.Set<MessageTemplateEntity>().ToListAsync(ct)).Select(Map)];
    }

    public async Task SaveTemplateAsync(TemplateRecord template, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<MessageTemplateEntity>().FirstOrDefaultAsync(t => t.Key == template.Key && t.Channel == template.Channel && t.Language == template.Language, ct);
        if (row == null)
        {
            row = new MessageTemplateEntity { Key = template.Key, Channel = template.Channel, Language = template.Language };
            l.Db.Set<MessageTemplateEntity>().Add(row);
        }
        row.Subject = template.Subject; row.Text = template.Text; row.Html = template.Html; row.Version = template.Version;
        row.UpdatedAt = Db(template.UpdatedAt ?? DateTimeOffset.UtcNow); row.UpdatedBy = template.UpdatedBy is { Length: > 256 } ? template.UpdatedBy[..256] : template.UpdatedBy;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteTemplateAsync(string key, string channel, string language, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<MessageTemplateEntity>().Where(t => t.Key == key && t.Channel == channel && t.Language == language).ExecuteDeleteAsync(ct) > 0;
    }

    // ---------------------------------------------------------------- suppressions

    private static SuppressionRecord Map(MessageSuppressionEntity e) => new() { Channel = e.Channel, Address = e.Address, Reason = e.Reason, CreatedAt = At(e.CreatedAt), Detail = e.Detail };

    public async Task<SuppressionRecord?> GetSuppressionAsync(string channel, string address, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<MessageSuppressionEntity>().FirstOrDefaultAsync(s => s.Channel == channel && s.Address == address, ct);
        return row == null ? null : Map(row);
    }

    public async Task<(IReadOnlyList<SuppressionRecord> Items, int Total)> ListSuppressionsAsync(string? channel, string? q, int skip, int take, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<MessageSuppressionEntity> query = l.Db.Set<MessageSuppressionEntity>();
        if (!string.IsNullOrEmpty(channel)) query = query.Where(s => s.Channel == channel);
        if (!string.IsNullOrEmpty(q)) query = query.Where(s => s.Address.ToLower().Contains(q));
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Address).Skip(skip).Take(take).ToListAsync(ct);
        return ([.. rows.Select(Map)], total);
    }

    public async Task<bool> AddSuppressionAsync(SuppressionRecord record, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        if (await l.Db.Set<MessageSuppressionEntity>().AnyAsync(s => s.Channel == record.Channel && s.Address == record.Address, ct)) return false;
        l.Db.Set<MessageSuppressionEntity>().Add(new MessageSuppressionEntity
        {
            Channel = record.Channel, Address = record.Address, Reason = record.Reason, CreatedAt = Db(record.CreatedAt), Detail = record.Detail is { Length: > 500 } ? record.Detail[..500] : record.Detail,
        });
        try
        {
            await l.Db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // the same address at the same moment: the key decided
            await using var again = await OpenAsync(ct);
            if (await again.Db.Set<MessageSuppressionEntity>().AnyAsync(s => s.Channel == record.Channel && s.Address == record.Address, ct)) return false;
            throw;
        }
        return true;
    }

    public async Task<bool> RemoveSuppressionAsync(string channel, string address, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<MessageSuppressionEntity>().Where(s => s.Channel == channel && s.Address == address).ExecuteDeleteAsync(ct) > 0;
    }

    // ---------------------------------------------------------------- providers and capture

    private static ProviderRecord Map(MessageProviderEntity e) => new()
    {
        Id = e.Id, Type = e.Type, Channels = Strings(e.Channels), Settings = Obj(e.Settings) ?? [], Priority = e.Priority, Enabled = e.Enabled,
    };

    public async Task<IReadOnlyList<ProviderRecord>> ListProvidersAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return [.. (await l.Db.Set<MessageProviderEntity>().ToListAsync(ct)).Select(Map)];
    }

    public async Task SaveProviderAsync(ProviderRecord provider, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<MessageProviderEntity>().FirstOrDefaultAsync(p => p.Id == provider.Id, ct);
        if (row == null)
        {
            row = new MessageProviderEntity { Id = provider.Id };
            l.Db.Set<MessageProviderEntity>().Add(row);
        }
        row.Type = provider.Type; row.Channels = JsonSerializer.Serialize(provider.Channels, Json); row.Settings = provider.Settings.ToJsonString(); row.Priority = provider.Priority; row.Enabled = provider.Enabled;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteProviderAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<MessageProviderEntity>().Where(p => p.Id == id).ExecuteDeleteAsync(ct) > 0;
    }

    public async Task AddCaptureAsync(CaptureRecord record, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.Set<MessageCaptureEntity>().Add(new MessageCaptureEntity
        {
            Id = record.Id, MessageId = record.MessageId, Channel = record.Channel, To = JsonSerializer.Serialize(record.To, Json), Subject = record.Subject is { Length: > 500 } ? record.Subject[..500] : record.Subject,
            Text = record.Text, Html = record.Html, Data = record.Data?.ToJsonString(),
            Attachments = record.Attachments.Count > 0 ? JsonSerializer.Serialize(record.Attachments, Json) : null, CreatedAt = Db(record.CreatedAt),
        });
        l.Db.Set<MessageAttachmentEntity>().AddRange(AttachmentRows(record.Id, attachments));
        await l.Db.SaveChangesAsync(ct);
        // the inbox keeps the newest 500
        var stale = await l.Db.Set<MessageCaptureEntity>().OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).Skip(500).Select(c => c.Id).ToListAsync(ct);
        if (stale.Count > 0)
        {
            await l.Db.Set<MessageAttachmentEntity>().Where(a => stale.Contains(a.OwnerId)).ExecuteDeleteAsync(ct);
            await l.Db.Set<MessageCaptureEntity>().Where(c => stale.Contains(c.Id)).ExecuteDeleteAsync(ct);
        }
    }

    private static CaptureRecord Map(MessageCaptureEntity c) => new()
    {
        Id = c.Id, MessageId = c.MessageId, Channel = c.Channel, To = Strings(c.To), Subject = c.Subject, Text = c.Text, Html = c.Html, Data = Obj(c.Data),
        Attachments = Infos(c.Attachments), CreatedAt = At(c.CreatedAt),
    };

    public async Task<CaptureRecord?> GetCaptureAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<MessageCaptureEntity>().FirstOrDefaultAsync(c => c.Id == id, ct);
        return row == null ? null : Map(row);
    }

    public async Task<(IReadOnlyList<CaptureRecord> Items, int Total)> ListCapturePageAsync(int skip, int take, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var total = await l.Db.Set<MessageCaptureEntity>().CountAsync(ct);
        var rows = await l.Db.Set<MessageCaptureEntity>().OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).Skip(skip).Take(take).ToListAsync(ct);
        return ([.. rows.Select(Map)], total);
    }

    public async Task<IReadOnlyList<CaptureRecord>> ListCaptureAsync(int limit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<MessageCaptureEntity>().OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).Take(limit).ToListAsync(ct);
        return [.. rows.Select(Map)];
    }

    public async Task DeleteCaptureOlderThanAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(before);
        await l.Db.Set<MessageAttachmentEntity>().Where(a => l.Db.Set<MessageCaptureEntity>().Any(c => c.Id == a.OwnerId && c.CreatedAt < cutoff)).ExecuteDeleteAsync(ct);
        await l.Db.Set<MessageCaptureEntity>().Where(c => c.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }

    public async Task ClearCaptureAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        await l.Db.Set<MessageAttachmentEntity>().Where(a => l.Db.Set<MessageCaptureEntity>().Any(c => c.Id == a.OwnerId)).ExecuteDeleteAsync(ct);
        await l.Db.Set<MessageCaptureEntity>().ExecuteDeleteAsync(ct);
    }
}

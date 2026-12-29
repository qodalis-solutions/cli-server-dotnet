using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Messaging;

public sealed partial class MessagingService
{
    // ---------------------------------------------------------------- templates

    private static readonly Regex KeyPattern = new(@"^[\w.:-]{1,200}$", RegexOptions.CultureInvariant);

    private TemplateDto TemplateView(TemplateRecord t) => new()
    {
        Key = t.Key, Language = t.Language, Channel = t.Channel, Subject = t.Subject, Text = t.Text, Html = t.Html, Version = t.Version,
        UpdatedAt = t.IsDefault ? null : t.UpdatedAt, UpdatedBy = t.UpdatedBy, IsDefault = t.IsDefault,
    };

    /// <summary>The template keys (defaults and stored), one per key with the channels it has: what a form picks from (the caller's permission is checked by the choice provider).</summary>
    public async Task<IReadOnlyList<(string Key, IReadOnlyList<string> Channels)>> TemplateChoicesAsync(CancellationToken ct = default)
    {
        var keys = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var d in _defaults.Values) (keys.TryGetValue(d.Key, out var set) ? set : keys[d.Key] = new SortedSet<string>(StringComparer.Ordinal)).Add(d.Channel);
        foreach (var o in await Store.ListTemplatesAsync(ct)) (keys.TryGetValue(o.Key, out var set) ? set : keys[o.Key] = new SortedSet<string>(StringComparer.Ordinal)).Add(o.Channel);
        return [.. keys.Select(k => (k.Key, (IReadOnlyList<string>)[.. k.Value]))];
    }

    /// <summary>The channels and the providers that send on them (enabled ones only).</summary>
    public IReadOnlyList<(string Channel, IReadOnlyList<string> Providers)> ChannelChoices() =>
        [.. MessageChannels.All.Select(channel => (channel, (IReadOnlyList<string>)[.. _providers
            .Where(p => (p.Value.Record?.Enabled ?? true) && p.Value.Channels.Contains(channel))
            .Select(p => p.Key).Order(StringComparer.Ordinal)]))];

    public async Task<TemplatePage> ListTemplatesAsync(MessagingCaller caller, int skip, int take, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var all = new Dictionary<string, TemplateRecord>();
        foreach (var d in _defaults.Values) all[TemplateId(d.Key, d.Channel, d.Language)] = DefaultRecord(d);
        foreach (var o in await Store.ListTemplatesAsync(ct)) all[TemplateId(o.Key, o.Channel, o.Language)] = o;
        var ordered = all.Values.OrderBy(t => t.Key + t.Channel + t.Language, StringComparer.Ordinal).ToList();
        return new TemplatePage([.. ordered.Skip(skip).Take(take).Select(TemplateView)], ordered.Count);
    }

    public async Task<TemplateDto> GetTemplateAsync(MessagingCaller caller, string key, string channelRaw, string language, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var channel = CheckChannel(channelRaw);
        _defaults.TryGetValue(TemplateId(key, channel, language), out var d);
        var found = await Store.GetTemplateAsync(key, channel, language, ct) ?? (d != null ? DefaultRecord(d) : null) ?? throw MessagingException.NotFound("template not found");
        return TemplateView(found);
    }

    /// <summary>Compiles the parts that are set; a syntax error is a 400 with the position, line and column in that part.</summary>
    private static void CompileAll(string? subject, string? text, string? html)
    {
        foreach (var (field, source) in new[] { ("subject", subject), ("text", text), ("html", html) })
        {
            if (string.IsNullOrEmpty(source)) continue;
            try
            {
                MessagingTemplate.Compile(source);
            }
            catch (TemplateSyntaxException ex)
            {
                var (line, column) = MessagingTemplate.LineColumn(source, ex.Position);
                throw new MessagingException($"{field}: {ex.Message}", 400, field, ex.Position, line, column);
            }
        }
    }

    public async Task<TemplateDto> SaveTemplateAsync(MessagingCaller caller, string key, string channelRaw, string language, JsonElement body, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var channel = CheckChannel(channelRaw);
        CheckLanguage(language);
        if (!KeyPattern.IsMatch(key)) throw new MessagingException("the template key may contain letters, digits and . _ : -", 400, "key");
        var obj = body.ValueKind == JsonValueKind.Object ? body : default;
        var text = obj.ValueKind == JsonValueKind.Object ? MessagingInputs.Text(obj, "text") ?? "" : "";
        if (string.IsNullOrWhiteSpace(text)) throw new MessagingException("text is required", 400, "text");
        var subject = obj.ValueKind == JsonValueKind.Object ? MessagingInputs.Text(obj, "subject") : null;
        var html = obj.ValueKind == JsonValueKind.Object ? MessagingInputs.Text(obj, "html") : null;
        if (string.IsNullOrEmpty(subject)) subject = null;
        if (string.IsNullOrEmpty(html)) html = null;
        if (text.Length > 100_000 || (html?.Length ?? 0) > 200_000 || (subject?.Length ?? 0) > 500) throw new MessagingException("the template is too long", 400, "text");
        CompileAll(subject, text, html);
        var existing = await Store.GetTemplateAsync(key, channel, language, ct) ?? (_defaults.TryGetValue(TemplateId(key, channel, language), out var d) ? DefaultRecord(d) : null);
        var record = new TemplateRecord
        {
            Key = key, Channel = channel, Language = language, Subject = subject, Text = text, Html = html, Version = (existing?.Version ?? 0) + 1, UpdatedAt = Now,
            UpdatedBy = caller.Name, IsDefault = false,
        };
        await Store.SaveTemplateAsync(record, ct);
        await AuditAsync("messaging.template.save", caller, $"messaging:template/{key}/{channel}/{language}", $"Template saved: {key} {channel} {language}",
            new() { ["key"] = key, ["channel"] = channel, ["language"] = language, ["version"] = record.Version });
        return TemplateView(record);
    }

    public async Task ResetTemplateAsync(MessagingCaller caller, string key, string channelRaw, string language, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var channel = CheckChannel(channelRaw);
        if (!await Store.DeleteTemplateAsync(key, channel, language, ct)) throw MessagingException.NotFound("there is no override to reset");
        await AuditAsync("messaging.template.reset", caller, $"messaging:template/{key}/{channel}/{language}", $"Template reset to its default: {key} {channel} {language}",
            new() { ["key"] = key, ["channel"] = channel, ["language"] = language });
    }

    /// <summary>Renders <c>{ key?, source?: { subject, text, html }, channel, language, data }</c>: unsaved <c>source</c> text wins over the stored template.</summary>
    public async Task<RenderedDto> PreviewAsync(MessagingCaller caller, JsonElement body, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        if (body.ValueKind != JsonValueKind.Object) throw new MessagingException("the body must be an object");
        var data = MessagingInputs.Object(body, "data") ?? [];
        if (MessagingInputs.Object(body, "source") is { } source)
        {
            string? Part(string name) => source[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var parts = new TemplateRecord { Subject = Part("subject"), Text = Part("text") ?? "", Html = Part("html") };
            CompileAll(parts.Subject, parts.Text, parts.Html);
            var rendered = RenderParts(parts, data);
            return new RenderedDto(rendered.Subject, rendered.Text, rendered.Html);
        }
        var channel = CheckChannel(MessagingInputs.Text(body, "channel"));
        var template = await FindTemplateAsync(MessagingInputs.Text(body, "key") ?? "", channel, CheckLanguage(MessagingInputs.Text(body, "language")), ct)
            ?? throw new MessagingException("template not found", 404, "key");
        var r = RenderParts(template, data);
        return new RenderedDto(r.Subject, r.Text, r.Html);
    }

    /// <summary>Sends the stored template to <c>to</c> (tagged <c>test</c>, high priority).</summary>
    public async Task<SendResult> TestSendAsync(MessagingCaller caller, JsonElement body, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        if (body.ValueKind != JsonValueKind.Object) throw new MessagingException("the body must be an object");
        var to = body.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.String ? [t.GetString()!] : MessagingInputs.List(body, "to") ?? [];
        // sent as the real caller (audited and stored under their name), whatever the send permission they hold: the manage permission is the gate
        var sender = new MessagingCaller(caller.UserId, caller.Name, caller.SignedIn, p => p == MessagingPermissions.Send || caller.Can(p));
        return await SendAsync(new SendInput
        {
            Channel = MessagingInputs.Text(body, "channel"), To = to, Template = MessagingInputs.Text(body, "key") ?? "", Language = MessagingInputs.Text(body, "language"),
            Data = MessagingInputs.Object(body, "data") ?? [], Tags = ["test"], Priority = MessagePriorities.High,
        }, sender, ct);
    }

    // ---------------------------------------------------------------- messages

    private static MessageDto View(MessageRecord m, bool full) => new()
    {
        Id = m.Id, Channel = m.Channel, To = full ? m.To : [.. m.To.Select(MessagingIds.MaskAddress)], UserId = m.UserId, Subject = full ? m.Subject : null,
        Text = full ? m.Text : null, Html = full ? m.Html : null, Template = m.Template, Data = full ? m.Data : null, Language = m.Language, Category = m.Category,
        Tags = m.Tags, Priority = m.Priority, SendAt = m.SendAt, IdempotencyKey = m.IdempotencyKey, Provider = m.Provider, ProviderMessageId = m.ProviderMessageId,
        Status = m.Status, Attempts = m.Attempts, NextAttemptAt = m.NextAttemptAt, Error = full ? m.Error : null,
        // Name, type and size only, never the content
        Attachments = m.Attachments, CreatedAt = m.CreatedAt, UpdatedAt = m.UpdatedAt, CreatedBy = m.CreatedBy,
    };

    /// <summary>Reads the log filters: <c>status</c>, <c>channel</c>, <c>to</c>, <c>template</c>, <c>tag</c>, <c>since</c>, <c>until</c>, <c>page</c>, <c>size</c>.</summary>
    public MessageQuery ParseQuery(Func<string, string?> get)
    {
        string? One(string name) => get(name) is { Length: > 0 } v ? v : null;
        var status = One("status");
        if (status != null && !MessageStatuses.All.Contains(status)) throw new MessagingException($"status must be one of: {string.Join(", ", MessageStatuses.All)}", 400, "status");
        var channel = One("channel");
        if (channel != null) CheckChannel(channel);
        var (page, size) = MessagingInputs.Paging(get);
        return new MessageQuery
        {
            Status = status, Channel = channel, To = One("to")?.ToLowerInvariant(), Template = One("template"), Tag = One("tag"),
            Since = MessagingInputs.Date(One("since"), "since"), Until = MessagingInputs.Date(One("until"), "until"), Skip = (page - 1) * size, Take = size,
        };
    }

    public async Task<MessagePage> ListMessagesAsync(MessagingCaller caller, MessageQuery query, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Read);
        var (items, total) = await Store.ListMessagesAsync(query, ct);
        var full = caller.Can(MessagingPermissions.Manage);
        return new MessagePage([.. items.Select(m => View(m, full))], total);
    }

    public async Task<MessageDetailDto> GetMessageAsync(MessagingCaller caller, string id, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Read);
        var m = await Store.GetMessageAsync(id, ct) ?? throw MessagingException.NotFound("message not found");
        return await DetailAsync(m, caller.Can(MessagingPermissions.Manage), ct);
    }

    /// <summary>The message with its events and the rendered content: what <c>GET /messages/{id}</c>, retry and cancel answer.</summary>
    private async Task<MessageDetailDto> DetailAsync(MessageRecord m, bool full, CancellationToken ct = default)
    {
        var view = View(m, full);
        return new MessageDetailDto
        {
            Id = view.Id, Channel = view.Channel, To = view.To, UserId = view.UserId, Subject = view.Subject, Text = view.Text, Html = view.Html, Template = view.Template, Data = view.Data,
            Language = view.Language, Category = view.Category, Tags = view.Tags, Priority = view.Priority, SendAt = view.SendAt, IdempotencyKey = view.IdempotencyKey,
            Provider = view.Provider, ProviderMessageId = view.ProviderMessageId, Status = view.Status, Attempts = view.Attempts, NextAttemptAt = view.NextAttemptAt, Error = view.Error,
            Attachments = view.Attachments, CreatedAt = view.CreatedAt, UpdatedAt = view.UpdatedAt, CreatedBy = view.CreatedBy,
            Events = [.. (await Store.ListEventsAsync(m.Id, ct)).Select(e => new MessageEventDto(e.Status, e.At, full ? e.Detail : null))],
            Rendered = new RenderedDto(view.Subject, view.Text, view.Html),
        };
    }

    public async Task<MessageDetailDto> RetryAsync(MessagingCaller caller, string id, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var m = await Store.GetMessageAsync(id, ct) ?? throw MessagingException.NotFound("message not found");
        if (m.Status != MessageStatuses.Failed) throw MessagingException.Conflict("only a failed message can be retried");
        m.Provider = null;
        m.ProviderAttempts = 0;
        m.NextAttemptAt = null;
        m.Error = null;
        // conditional on still being failed: two retries (or a retry and a worker) cannot both win
        if (!await MoveAsync(m, MessageStatuses.Queued, $"retried by {caller.Name ?? "system"}", new WriteGuard(Statuses: [MessageStatuses.Failed])))
            throw MessagingException.Conflict("only a failed message can be retried");
        await AuditAsync("messaging.retry", caller, $"messaging:message/{id}", "Message retried", new() { ["id"] = id });
        Wake();
        return await DetailAsync(m, true, ct);
    }

    public async Task<MessageDetailDto> CancelAsync(MessagingCaller caller, string id, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var m = await Store.GetMessageAsync(id, ct) ?? throw MessagingException.NotFound("message not found");
        if (m.Status != MessageStatuses.Queued) throw MessagingException.Conflict("only a queued message can be cancelled");
        // Claim it so the worker cannot take it meanwhile; the write that follows is conditional on that claim
        var claim = MessagingIds.NewUlid(Now);
        if (!await Store.ClaimAsync(id, Now, onlyDue: false, claim, Now.AddSeconds(Options.LeaseSeconds), ct)) throw MessagingException.Conflict("only a queued message can be cancelled");
        if (!await MoveAsync(m, MessageStatuses.Cancelled, $"cancelled by {caller.Name ?? "system"}", new WriteGuard(claim)))
            throw MessagingException.Conflict("only a queued message can be cancelled");
        await AuditAsync("messaging.cancel", caller, $"messaging:message/{id}", "Message cancelled", new() { ["id"] = id });
        return await DetailAsync(m, true, ct);
    }

    public async Task<StatsDto> StatsAsync(MessagingCaller caller, string? sinceText = null, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Read);
        var since = MessagingInputs.Date(sinceText, "since") ?? Now - Day;
        var stats = await Store.StatsAsync(since, ct);
        return new StatsDto(since, stats.ByStatus, stats.ByProvider);
    }

    /// <summary>The daily cleanup: delivered, sent, failed and other final messages older than <c>RetentionDays</c>; the count.</summary>
    public async Task<int> CleanupAsync(CancellationToken ct = default)
    {
        var before = Now - TimeSpan.FromDays(Options.RetentionDays);
        await Store.DeleteCaptureOlderThanAsync(before, ct);
        return await Store.DeleteOlderThanAsync(before, ct);
    }

    // ---------------------------------------------------------------- suppressions

    public async Task<SuppressionPage> ListSuppressionsAsync(MessagingCaller caller, string? channelRaw, string? q, int skip, int take, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        var channel = string.IsNullOrEmpty(channelRaw) ? null : CheckChannel(channelRaw);
        var (items, total) = await Store.ListSuppressionsAsync(channel, string.IsNullOrEmpty(q) ? null : q.ToLowerInvariant(), skip, take, ct);
        return new SuppressionPage(items, total);
    }

    public async Task<SuppressionRecord> AddSuppressionAsync(MessagingCaller caller, JsonElement body, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        if (body.ValueKind != JsonValueKind.Object) throw new MessagingException("the body must be an object");
        var channel = CheckChannel(MessagingInputs.Text(body, "channel"));
        var address = NormalizeAddress(channel, MessagingInputs.Text(body, "address"));
        var reason = MessagingInputs.Text(body, "reason") ?? SuppressionReasons.Manual;
        if (!SuppressionReasons.All.Contains(reason)) throw new MessagingException($"reason must be one of: {string.Join(", ", SuppressionReasons.All)}", 400, "reason");
        var detail = MessagingInputs.Text(body, "detail");
        var record = new SuppressionRecord { Channel = channel, Address = address, Reason = reason, CreatedAt = Now, Detail = detail is { Length: > 500 } ? detail[..500] : detail };
        if (!await Store.AddSuppressionAsync(record, ct)) throw MessagingException.Conflict("the address is suppressed already");
        await AuditAsync("messaging.suppression.add", caller, $"messaging:suppression/{channel}/{MessagingIds.MaskAddress(address)}",
            $"Suppressed {channel} {MessagingIds.MaskAddress(address)} ({reason})", new() { ["channel"] = channel, ["reason"] = reason });
        return record;
    }

    public async Task RemoveSuppressionAsync(MessagingCaller caller, string channelRaw, string addressRaw, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        var channel = CheckChannel(channelRaw);
        var address = channel == MessageChannels.Email ? addressRaw.Trim().ToLowerInvariant() : addressRaw.Trim();
        if (!await Store.RemoveSuppressionAsync(channel, address, ct)) throw MessagingException.NotFound("suppression not found");
        await AuditAsync("messaging.suppression.remove", caller, $"messaging:suppression/{channel}/{MessagingIds.MaskAddress(address)}",
            $"Suppression removed: {channel} {MessagingIds.MaskAddress(address)}", new() { ["channel"] = channel });
    }

    // ---------------------------------------------------------------- providers

    private ProviderDto ProviderView(string id, ProviderRecord? stored = null)
    {
        _providers.TryGetValue(id, out var entry);
        var record = entry?.Record ?? stored;
        var typeName = record?.Type ?? entry?.Provider.Type ?? "";
        var secrets = SecretKeys(typeName);
        var settings = new JsonObject();
        var unreadable = false;
        if (record != null)
            foreach (var (key, value) in OpenSettings(record.Type, record.Settings, out unreadable))
                settings[key] = secrets.Contains(key) ? MessagingIds.MaskSecret(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToString()) : value?.DeepClone();
        return new ProviderDto
        {
            Id = id, Type = entry?.Provider.Type ?? record?.Type, Channels = entry?.Channels ?? record?.Channels, Settings = settings,
            Priority = entry?.Priority ?? record?.Priority ?? 100, Enabled = record?.Enabled ?? true, ReadOnly = entry?.ReadOnly ?? false,
            Attachments = entry?.Provider.SupportsAttachments == true,
            CertificateVerified = settings["rejectUnauthorized"] is JsonValue ru && ((ru.TryGetValue<bool>(out var verify) && !verify) || (ru.TryGetValue<string>(out var vs) && vs == "false")) ? false : null,
            Error = unreadable ? SecretUnreadable : null,
        };
    }

    public async Task<ProviderList> ListProvidersAsync(MessagingCaller caller, int skip, int take, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        var stored = (await Store.ListProvidersAsync(ct)).ToDictionary(p => p.Id);
        var ids = _providers.Keys.Concat(stored.Keys).Distinct();
        var items = ids.Select(id => ProviderView(id, stored.GetValueOrDefault(id))).OrderBy(p => p.Priority).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        return new ProviderList([.. items.Skip(skip).Take(take)], items.Count);
    }

    private static bool SameValue(JsonNode? a, JsonNode? b) => (a?.ToJsonString() ?? "") == (b?.ToJsonString() ?? "") || (a?.ToString() ?? "") == (b?.ToString() ?? "");

    private static readonly Regex ProviderIdPattern = new(@"^[A-Za-z0-9._-]{1,64}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<ProviderDto> SaveProviderAsync(MessagingCaller caller, string id, JsonElement body, bool creating, CancellationToken ct)
    {
        Require(caller, MessagingPermissions.Admin);
        if (!ProviderIdPattern.IsMatch(id)) throw new MessagingException("the provider id may contain letters, digits and . _ - (up to 64)", 400, "id");
        _providers.TryGetValue(id, out var existing);
        if (existing?.ReadOnly == true) throw MessagingException.Conflict("this provider is registered in code and cannot be changed here");
        var stored = (await Store.ListProvidersAsync(ct)).FirstOrDefault(p => p.Id == id);
        if (creating && (existing != null || stored != null)) throw new MessagingException("a provider with this id exists", 409, "id");
        if (!creating && stored == null) throw MessagingException.NotFound("provider not found");
        if (body.ValueKind != JsonValueKind.Object) throw new MessagingException("the body must be an object");
        var typeName = MessagingInputs.Text(body, "type") ?? stored?.Type ?? "";
        if (!_providerTypes.TryGetValue(typeName, out var type))
            throw new MessagingException($"unknown provider type: {(typeName.Length == 0 ? "(missing)" : typeName)}. Known: {string.Join(", ", _providerTypes.Keys.Order(StringComparer.Ordinal))}", 400, "type");
        var incoming = MessagingInputs.Object(body, "settings") ?? [];
        var secrets = SecretKeys(type.Type);
        var merged = stored != null && stored.Type == type.Type ? OpenSettings(stored.Type, stored.Settings, out _) : [];
        // Changing where a provider connects (host, port, url, ...) needs its secrets sent again: a stored secret never goes to a new address
        if (stored != null && stored.Type == type.Type)
        {
            var moved = type.Settings.Where(d => d.Endpoint && incoming.ContainsKey(d.Key) && !SameValue(merged[d.Key], incoming[d.Key])).ToList();
            if (moved.Count > 0)
            {
                var needed = type.Settings.Where(d => d.Secret).ToList();
                foreach (var def in needed)
                {
                    var sent = incoming[def.Key] is JsonValue sv && sv.TryGetValue<string>(out var st) && !string.IsNullOrEmpty(st) && !st.StartsWith(MessagingIds.SecretMask, StringComparison.Ordinal);
                    if (!sent && merged[def.Key] != null) throw new MessagingException($"secrets required: send {def.Key} again when you change {moved[0].Key}", 400, def.Key);
                }
                foreach (var def in needed) merged.Remove(def.Key);
            }
        }
        foreach (var def in type.Settings)
        {
            if (!incoming.ContainsKey(def.Key)) continue;
            var value = incoming[def.Key];
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            // an encrypted value is what the server stores, never what a caller sends
            if (secrets.Contains(def.Key) && text != null && text.StartsWith("enc1:", StringComparison.Ordinal)) throw new MessagingException($"invalid settings: {def.Key}", 400, def.Key);
            // A secret the body omits, sends empty or sends masked ("••••1234") stays as it was
            if (secrets.Contains(def.Key) && (string.IsNullOrEmpty(text) || text.StartsWith(MessagingIds.SecretMask, StringComparison.Ordinal))) continue;
            merged[def.Key] = value?.DeepClone();
        }
        foreach (var def in type.Settings)
            if (def.Default != null && merged[def.Key] == null) merged[def.Key] = JsonValue.Create(def.Default);
        foreach (var def in type.Settings)
            if (def.Required && (merged[def.Key] == null || (merged[def.Key] is JsonValue rv && rv.TryGetValue<string>(out var rs) && rs.Length == 0)))
                throw new MessagingException($"{def.Key} is required", 400, def.Key);
        List<string> channels;
        if (body.TryGetProperty("channels", out var ch) && ch.ValueKind == JsonValueKind.Array)
            channels = [.. ch.EnumerateArray().Select(c => CheckChannel(c.ValueKind == JsonValueKind.String ? c.GetString() : null)).Distinct()];
        else channels = stored?.Channels ?? [.. type.Channels];
        if (channels.Count == 0) throw new MessagingException("channels: at least one", 400, "channels");
        foreach (var c in channels)
            if (!type.Channels.Contains(c)) throw new MessagingException($"the {type.Type} provider does not support the {c} channel", 400, "channels");
        var priority = body.TryGetProperty("priority", out var pr) && pr.ValueKind == JsonValueKind.Number && pr.TryGetInt32(out var pri) ? pri : stored?.Priority ?? 100;
        var enabled = body.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False ? en.GetBoolean() : stored?.Enabled ?? true;
        var record = new ProviderRecord { Id = id, Type = type.Type, Channels = channels, Settings = SealSettings(type.Type, merged), Priority = priority, Enabled = enabled };
        // It must start with these settings
        try
        {
            var provider = type.Create(id, merged, _deps);
            WarnIfUnverified(id, merged);
            MarkLocalChange(id);
            _providers[id] = new ProviderEntry { Provider = provider, Priority = priority, ReadOnly = false, Channels = channels, Record = record };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or IOException)
        {
            // never the exception's text: it could carry what a file held. Only the field is named
            var field = ex is ArgumentException { ParamName: { Length: > 0 } name } ? name : "settings";
            throw new MessagingException($"invalid settings: {field}", 400, field);
        }
        await Store.SaveProviderAsync(record, ct);
        SyncHealth();
        MarkLocalChange(id); // after the write too: a reload that read the store before it must not undo it
        _providerErrors.TryRemove(id, out _);
        ProvidersChanged(id);
        await AuditAsync(creating ? "messaging.provider.create" : "messaging.provider.update", caller, $"messaging:provider/{id}",
            $"Provider {(creating ? "created" : "updated")}: {id} ({type.Type})", new() { ["id"] = id, ["type"] = type.Type, ["enabled"] = enabled });
        return ProviderView(id);
    }

    public Task<ProviderDto> CreateProviderAsync(MessagingCaller caller, JsonElement body, CancellationToken ct = default) =>
        SaveProviderAsync(caller, body.ValueKind == JsonValueKind.Object ? MessagingInputs.Text(body, "id") ?? "" : "", body, creating: true, ct);

    public Task<ProviderDto> UpdateProviderAsync(MessagingCaller caller, string id, JsonElement body, CancellationToken ct = default) =>
        SaveProviderAsync(caller, id, body, creating: false, ct);

    public async Task DeleteProviderAsync(MessagingCaller caller, string id, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        if (_providers.TryGetValue(id, out var entry) && entry.ReadOnly) throw MessagingException.Conflict("this provider is registered in code and cannot be deleted here");
        MarkLocalChange(id);
        if (!await Store.DeleteProviderAsync(id, ct)) throw MessagingException.NotFound("provider not found");
        MarkLocalChange(id);
        _providers.TryRemove(id, out _);
        _providerErrors.TryRemove(id, out _);
        SyncHealth();
        ProvidersChanged(id);
        await AuditAsync("messaging.provider.delete", caller, $"messaging:provider/{id}", $"Provider deleted: {id}", new() { ["id"] = id });
    }

    public async Task<(bool Ok, string? Error)> TestProviderAsync(MessagingCaller caller, string id, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Admin);
        if (!_providers.TryGetValue(id, out var entry)) throw MessagingException.NotFound("provider not found");
        try
        {
            await entry.Provider.TestAsync(ct);
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    // ---------------------------------------------------------------- webhooks

    /// <summary>A provider's webhook: verified by the provider, then statuses and suppressions follow; how many events changed a message.</summary>
    public async Task<int> HandleWebhookAsync(string providerId, ProviderWebhookRequest request, CancellationToken ct = default)
    {
        if (!_providers.TryGetValue(providerId, out var entry) || !entry.Provider.HasWebhook) throw MessagingException.NotFound("unknown provider");
        IReadOnlyList<ProviderWebhookEvent> events;
        try
        {
            events = entry.Provider.ParseWebhook(request);
        }
        catch (MessagingException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            throw new MessagingException("bad webhook");
        }
        var applied = 0;
        var allowed = new Dictionary<string, string[]>
        {
            [MessageStatuses.Delivered] = [MessageStatuses.Sent],
            [MessageStatuses.Bounced] = [MessageStatuses.Sent, MessageStatuses.Delivered],
            [MessageStatuses.Complained] = [MessageStatuses.Sent, MessageStatuses.Delivered],
            [MessageStatuses.Failed] = [MessageStatuses.Sent, MessageStatuses.Sending],
        };
        foreach (var evt in events)
        {
            var message = await Store.FindByProviderMessageIdAsync(providerId, evt.ProviderMessageId, ct);
            if (message == null) continue; // not ours (or deleted): ignored
            if (evt.Status == "event")
            {
                await Store.UpdateMessageAsync(message, new MessageEventRecord(message.Id, message.Status, Now, $"{providerId}: {evt.Detail ?? "event"}"), new WriteGuard(Statuses: [message.Status]), ct);
                continue;
            }
            // a bounce or complaint is about one address: it moves the message and suppresses only when that address is the message's only recipient
            if (evt.Status is MessageStatuses.Bounced or MessageStatuses.Complained
                && !(message.To.Count == 1 && (evt.Address == null || string.Equals(evt.Address, message.To[0], StringComparison.OrdinalIgnoreCase))))
            {
                await Store.UpdateMessageAsync(message, new MessageEventRecord(message.Id, message.Status, Now, $"{providerId}: {evt.Status} for one of {message.To.Count} recipients ({evt.Detail ?? evt.Status})"), new WriteGuard(Statuses: [message.Status]), ct);
                continue;
            }
            if (!allowed.TryGetValue(evt.Status, out var from) || !from.Contains(message.Status)) continue;
            if (!await MoveAsync(message, evt.Status, $"{providerId}: {evt.Detail ?? evt.Status}", new WriteGuard(Statuses: from))) continue; // changed meanwhile: not ours any more
            applied++;
            if (evt.Status == MessageStatuses.Complained || (evt.Status == MessageStatuses.Bounced && evt.Hard))
                foreach (var address in evt.Address != null ? [evt.Address] : message.To)
                    await SuppressAsync(message.Channel, address, evt.Status == MessageStatuses.Complained ? SuppressionReasons.Complaint : SuppressionReasons.Bounce, evt.Detail, ct);
        }
        return applied;
    }

    // ---------------------------------------------------------------- capture

    public async Task<CapturePage> ListCaptureAsync(MessagingCaller caller, int skip, int take, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Read);
        var (items, total) = await Store.ListCapturePageAsync(skip, take, ct);
        var full = caller.Can(MessagingPermissions.Manage);
        return new CapturePage([.. items.Select(c => new CaptureDto(c.Id, c.Channel, full ? c.To : [.. c.To.Select(MessagingIds.MaskAddress)], full ? c.Subject : null, full ? c.Text : null, full ? c.Html : null,
            full ? c.Data : null, c.Attachments, c.CreatedAt))], total);
    }

    /// <summary>One attachment of a capture item (<c>messaging:manage</c>, like the bodies): its bytes and type.</summary>
    public async Task<(string Name, string ContentType, byte[] Content)> GetCaptureAttachmentAsync(MessagingCaller caller, string id, int index, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        var item = await Store.GetCaptureAsync(id, ct);
        var attachment = item != null && index >= 0 ? (await Store.GetAttachmentsAsync(id, ct)).ElementAtOrDefault(index) : null;
        if (item == null || attachment == null) throw MessagingException.NotFound("not found");
        return (attachment.Name, attachment.ContentType, attachment.Content);
    }

    public async Task ClearCaptureAsync(MessagingCaller caller, CancellationToken ct = default)
    {
        Require(caller, MessagingPermissions.Manage);
        await Store.ClearCaptureAsync(ct);
        await AuditAsync("messaging.capture.clear", caller, "messaging:capture", "Capture inbox cleared");
    }
}

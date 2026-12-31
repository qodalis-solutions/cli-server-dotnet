using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// The delivery log, templates, providers and suppressions: the logic behind the API, the commands, the MCP tools and the worker.
/// <c>IQdMessaging.SendAsync</c> validates, renders, checks suppression and the rate limit and queues; <see cref="TickAsync"/>
/// (the worker, every 2 s) delivers with retries, backoff and failover. See the other partial files for the admin operations.
/// </summary>
public sealed partial class MessagingService : IQdMessaging, IDisposable
{
    /// <summary>Delays before the retries on one provider; after the last one the next provider is tried.</summary>
    public static readonly int[] BackoffSeconds = [30, 120, 600, 1800, 7200];

    private static readonly Regex EmailPattern = new(@"^[^\s@]+@[^\s@]+\.[^\s@]+$", RegexOptions.CultureInvariant);
    private static readonly Regex LanguagePattern = new(@"^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);

    private sealed class ProviderEntry
    {
        public required IQdMessageProvider Provider { get; init; }
        public required int Priority { get; set; }
        public required bool ReadOnly { get; init; }
        public required IReadOnlyList<string> Channels { get; init; }
        public ProviderRecord? Record { get; init; }
    }

    private readonly ConcurrentDictionary<string, MessageProviderType> _providerTypes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProviderEntry> _providers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TemplateDefault> _defaults = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _providerErrors = new(StringComparer.Ordinal);
    private readonly Lazy<HttpClient> _http;
    private readonly IServiceProvider _services;
    private readonly ILogger? _logger;
    // FROZEN (spec 2026-12-29-qd-rename-design): the HKDF info of the key that encrypts the stored provider secrets, the
    // same bytes in the three servers. Renaming it makes every stored provider secret unreadable. Never change.
    private static readonly byte[] FrozenKeyInfo = "qcli-messaging"u8.ToArray();

    private readonly byte[] _key;
    private readonly string _signSecret;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly ProviderDeps _deps;
    private bool _again;

    public MessagingService(IMessagingStore store, MessagingOptions options, TimeProvider time, IServiceProvider services, IEnumerable<MessageProviderType> providerTypes,
        ILogger<MessagingService>? logger = null)
    {
        Store = store;
        Options = options;
        _services = services;
        _logger = logger;
        Time = time;
        _signSecret = string.IsNullOrEmpty(options.Secret) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : options.Secret;
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(_signSecret), 32, info: FrozenKeyInfo);
        _http = new Lazy<HttpClient>(() => new HttpClient(options.HttpHandler?.Invoke() ?? new SocketsHttpHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(Math.Max(1, options.ProviderTimeoutSeconds)) });
        _deps = new ProviderDeps { Http = HttpProxyClient(), Timeout = TimeSpan.FromSeconds(Math.Max(1, options.ProviderTimeoutSeconds)), Time = time, Logger = logger, Capture = CaptureAsync };
        foreach (var type in MessagingBuiltinProviders.Types) _providerTypes[type.Type] = type;
        _providerTypes["webhook"] = new WebhookProviderType(options);
        foreach (var type in providerTypes) _providerTypes[type.Type] = type;
        foreach (var template in options.Templates) RegisterTemplate(template);
        foreach (var (provider, priority) in options.CodeProviders) AddProvider(provider, priority);
        if (string.IsNullOrEmpty(options.Secret))
            logger?.LogWarning("messaging: no secret is set: unsubscribe links stop working and stored provider secrets are not encrypted across a restart");
    }

    public IMessagingStore Store { get; }

    public MessagingOptions Options { get; }

    public TimeProvider Time { get; }

    public DateTimeOffset Now => Time.GetUtcNow();

    /// <summary>The HTTP client the providers share (created on first use).</summary>
    private HttpClient HttpProxyClient() => _http.Value;

    public void Dispose()
    {
        ClearHealth();
        _providersChanged?.Dispose();
        if (_http.IsValueCreated) _http.Value.Dispose();
    }

    // ---------------------------------------------------------------- plumbing

    internal async Task AuditAsync(string evt, MessagingCaller caller, string target, string details, Dictionary<string, object?>? properties = null)
    {
        var store = _services.GetService<IAuditStore>();
        if (store == null) return;
        try
        {
            var name = caller.Name ?? (caller.SignedIn ? caller.UserId : null) ?? "system";
            await store.LogAsync(new AuditEntry
            {
                Timestamp = Now.ToUnixTimeMilliseconds(), Event = evt, Username = name, UserId = caller.UserId, Actor = name, ActorId = caller.UserId,
                Target = target, Details = details, Properties = properties,
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("messaging: audit failed: {Message}", ex.Message);
        }
    }

    private static void Require(MessagingCaller caller, string permission)
    {
        if (!caller.Can(permission)) throw MessagingException.Forbidden($"requires {permission}");
    }

    private void PublishStatus(MessageRecord message)
    {
        if (_services.GetService<IQdEventBus>().ForSource(MessagingEvents.Source) is not { } bus) return;
        try
        {
            _ = bus.PublishAsync("messaging:status", new { id = message.Id, channel = message.Channel, status = message.Status },
                QdEventAudience.WithPermission(MessagingPermissions.Read)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("messaging: event failed: {Message}", ex.Message);
        }
    }

    // ---------------------------------------------------------------- secrets

    private string Encrypt(string text)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(text);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(iv, plain, cipher, tag);
        return $"enc1:{Convert.ToBase64String(iv)}.{Convert.ToBase64String(tag)}.{Convert.ToBase64String(cipher)}";
    }

    /// <summary>What a stored secret that cannot be decrypted (the server secret changed or was removed) counts as: missing, until it is entered again.</summary>
    internal const string SecretUnreadable = "secret cannot be decrypted; enter it again";

    private string Decrypt(string value)
    {
        if (!value.StartsWith("enc1:", StringComparison.Ordinal)) return value;
        try
        {
            var parts = value[5..].Split('.');
            var cipher = Convert.FromBase64String(parts[2]);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(Convert.FromBase64String(parts[0]), cipher, Convert.FromBase64String(parts[1]), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IndexOutOfRangeException or ArgumentException)
        {
            throw new InvalidOperationException(SecretUnreadable);
        }
    }

    private HashSet<string> SecretKeys(string type) =>
        _providerTypes.TryGetValue(type, out var t) ? [.. t.Settings.Where(s => s.Secret).Select(s => s.Key)] : [];

    /// <summary>The settings as stored: the secrets encrypted when the server has a secret.</summary>
    private JsonObject SealSettings(string type, JsonObject settings)
    {
        if (string.IsNullOrEmpty(Options.Secret)) return (JsonObject)settings.DeepClone();
        var secrets = SecretKeys(type);
        var result = new JsonObject();
        foreach (var (key, value) in settings)
        {
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            result[key] = secrets.Contains(key) && !string.IsNullOrEmpty(text) && !text.StartsWith("enc1:", StringComparison.Ordinal) ? Encrypt(text) : value?.DeepClone();
        }
        return result;
    }

    /// <summary>The settings with the secrets decrypted; an unreadable secret throws <see cref="InvalidOperationException"/> (<see cref="SecretUnreadable"/>).</summary>
    private JsonObject OpenSettings(string type, JsonObject settings) => OpenSettings(type, settings, out var unreadable) is var result && unreadable ? throw new InvalidOperationException(SecretUnreadable) : result;

    /// <summary>The settings with the secrets decrypted, leaving out those that cannot be (they count as missing).</summary>
    private JsonObject OpenSettings(string type, JsonObject settings, out bool unreadable)
    {
        unreadable = false;
        var secrets = SecretKeys(type);
        var result = new JsonObject();
        foreach (var (key, value) in settings)
        {
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (!secrets.Contains(key) || text == null)
            {
                result[key] = value?.DeepClone();
                continue;
            }
            try
            {
                result[key] = Decrypt(text);
            }
            catch (InvalidOperationException)
            {
                unreadable = true;
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- provider registry

    /// <summary>Registers a kind of provider (<c>smtp</c>, <c>resend</c>, …); stored providers of that type that could not start before start now.</summary>
    public void RegisterProviderType(MessageProviderType type)
    {
        _providerTypes[type.Type] = type;
        _ = StartStoredAsync(CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public IReadOnlyList<MessageProviderType> ProviderTypes => [.. _providerTypes.Values.OrderBy(t => t.Type, StringComparer.Ordinal)];

    /// <summary>Registers a provider instance made in code (read-only in the Console); <paramref name="priority"/> orders the failover (lower first).</summary>
    public void AddProvider(IQdMessageProvider provider, int priority = 100)
    {
        _providers[provider.Id] = new ProviderEntry { Provider = provider, Priority = priority, ReadOnly = true, Channels = provider.Channels };
        SyncHealth();
    }

    // ---------------------------------------------------------------- the health list (contract 37)

    private readonly Dictionary<string, QdPluginHealthHandle> _healthHandles = new(StringComparer.Ordinal);
    private readonly object _healthLock = new();
    private bool _healthOn;

    /// <summary>Lists every provider that reaches something outside the process (not <c>console</c> and <c>capture</c>) as <c>messaging:&lt;id&gt;</c>: <c>unknown</c> until its first send. Called after every change of the providers.</summary>
    private void SyncHealth()
    {
        lock (_healthLock)
        {
            if (!_healthOn) return;
            var health = _services.GetService<IQdServiceHealth>();
            var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, entry) in _providers)
                if (entry.Provider.Type is not ("console" or "capture")) wanted[id] = entry.Provider.Type;
            foreach (var (id, handle) in _healthHandles.ToArray())
                if (!wanted.ContainsKey(id))
                {
                    handle.Unregister();
                    _healthHandles.Remove(id);
                }
            foreach (var (id, type) in wanted)
                if (!_healthHandles.ContainsKey(id)) _healthHandles[id] = QdPluginHealth.Register(health, $"messaging:{id}", $"Messaging: {id}", $"{type} provider");
        }
    }

    /// <summary>Takes the entries out of the health list (the plugin stops).</summary>
    internal void ClearHealth()
    {
        lock (_healthLock)
        {
            _healthOn = false;
            foreach (var handle in _healthHandles.Values) handle.Unregister();
            _healthHandles.Clear();
        }
    }

    private QdPluginHealthHandle? HealthOf(string providerId)
    {
        lock (_healthLock) return _healthHandles.GetValueOrDefault(providerId);
    }

    /// <summary>Starts the stored providers and requeues messages a crash left in <c>sending</c> (called when the server starts).</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Options.DevProvider is "console" or "capture")
            AddProvider(_providerTypes[Options.DevProvider].Create(Options.DevProvider, [], _deps), 1000);
        await StartStoredAsync(ct);
        lock (_healthLock) _healthOn = true;
        SyncHealth();
        await Store.RequeueStuckAsync(Now - StuckAfter, Now, ct);
        // A provider changed on another copy: read the providers again now (contract 35.7); the one-minute reload stays as the safety net
        _providersChanged ??= _services.GetService<IQdEventBus>().ForSource(MessagingEvents.Source)?.Subscribe(MessagingEvents.ProvidersChangedEvent, async (_, _) =>
        {
            try
            {
                await ReloadProvidersIfDueAsync(CancellationToken.None, force: true);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("messaging: reloading the providers failed: {Message}", ex.Message);
            }
        }, new QdEventSubscribeOptions { Title = "Reloads the stored providers", System = true });
    }

    private IDisposable? _providersChanged;

    /// <summary>Tells every copy to read the providers again at once (contract 35.7); the one-minute reload is the safety net when this fails.</summary>
    internal void ProvidersChanged(string id)
    {
        if (_services.GetService<IQdEventBus>().ForSource(MessagingEvents.Source) is not { } bus) return;
        try
        {
            _ = bus.PublishAsync(MessagingEvents.ProvidersChangedEvent, new Dictionary<string, object?> { ["id"] = id }, new QdEventAudience(Internal: true))
                .ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("messaging: event failed: {Message}", ex.Message);
        }
    }

    /// <summary>The ids of the providers in use (code and stored).</summary>
    internal IReadOnlyCollection<string> ProviderIds => [.. _providers.Keys];

    private DateTimeOffset _lastReload = DateTimeOffset.MinValue;

    /// <summary>
    /// Several processes can share one database: the stored providers are read again every minute, so a provider another process added, changed
    /// or removed is seen here too (the process that made the change applies it at once).
    /// </summary>
    internal async Task ReloadProvidersIfDueAsync(CancellationToken ct, bool force = false)
    {
        if (!force && Now - _lastReload < TimeSpan.FromMinutes(1)) return;
        var seen = Volatile.Read(ref _reloads);
        await _reloadGate.WaitAsync(ct);
        try
        {
            // reloads run one at a time; one that finished while this call waited is the answer for it too
            if (Volatile.Read(ref _reloads) != seen) return;
            if (!force && Now - _lastReload < TimeSpan.FromMinutes(1)) return;
            _lastReload = Now;
            // a provider this process created, changed or deleted after the snapshot was read is newer than the snapshot: left alone
            var startedAt = Interlocked.Read(ref _localVersion);
            var stored = (await Store.ListProvidersAsync(ct)).ToDictionary(p => p.Id);
            bool ChangedLocally(string id) => _localChanges.TryGetValue(id, out var v) && v > startedAt;
            foreach (var (id, entry) in _providers.ToArray())
                if (!entry.ReadOnly && !stored.ContainsKey(id) && !ChangedLocally(id))
                {
                    _providers.TryRemove(id, out _);
                    _providerErrors.TryRemove(id, out _);
                }
            foreach (var record in stored.Values)
            {
                if (ChangedLocally(record.Id)) continue;
                if (_providers.TryGetValue(record.Id, out var known) && (known.ReadOnly || SameRecord(known.Record, record))) continue;
                try
                {
                    Instantiate(record);
                    _providerErrors.TryRemove(record.Id, out _);
                }
                catch (Exception ex)
                {
                    _providers.TryRemove(record.Id, out _);
                    _providerErrors[record.Id] = ex.Message;
                }
            }
            SyncHealth();
            Interlocked.Increment(ref _reloads);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private long _reloads;
    private long _localVersion;
    private readonly ConcurrentDictionary<string, long> _localChanges = new();

    /// <summary>Notes that this process created, changed or deleted a provider now, so a reload that began earlier does not undo it.</summary>
    private void MarkLocalChange(string id) => _localChanges[id] = Interlocked.Increment(ref _localVersion);

    private static bool SameRecord(ProviderRecord? a, ProviderRecord b) =>
        a != null && a.Type == b.Type && a.Priority == b.Priority && a.Enabled == b.Enabled && a.Channels.SequenceEqual(b.Channels) && a.Settings.ToJsonString() == b.Settings.ToJsonString();

    private async Task StartStoredAsync(CancellationToken ct)
    {
        foreach (var record in await Store.ListProvidersAsync(ct))
        {
            if (_providers.TryGetValue(record.Id, out var known) && known.ReadOnly) continue;
            try
            {
                Instantiate(record);
                _providerErrors.TryRemove(record.Id, out _);
            }
            catch (Exception ex)
            {
                _providerErrors[record.Id] = ex.Message;
            }
        }
    }

    private void WarnIfUnverified(string id, JsonObject settings)
    {
        if (settings["rejectUnauthorized"] is JsonValue v && ((v.TryGetValue<bool>(out var b) && !b) || (v.TryGetValue<string>(out var s) && s == "false")))
            _logger?.LogWarning("messaging: provider {Id} does not verify the server certificate (rejectUnauthorized is false)", id);
    }

    private void Instantiate(ProviderRecord record)
    {
        if (!_providerTypes.TryGetValue(record.Type, out var type)) throw new InvalidOperationException($"unknown provider type: {record.Type} (is its package installed?)");
        var opened = OpenSettings(record.Type, record.Settings);
        var provider = type.Create(record.Id, opened, _deps);
        WarnIfUnverified(record.Id, opened);
        _providers[record.Id] = new ProviderEntry { Provider = provider, Priority = record.Priority, ReadOnly = false, Channels = record.Channels, Record = record };
    }

    // ---------------------------------------------------------------- templates (lookup; the admin operations are in MessagingService.Admin.cs)

    public void RegisterTemplate(TemplateDefault template)
    {
        var language = string.IsNullOrEmpty(template.Language) ? "en" : template.Language;
        try
        {
            MessagingTemplate.Compile(template.Text);
            if (!string.IsNullOrEmpty(template.Subject)) MessagingTemplate.Compile(template.Subject);
            if (!string.IsNullOrEmpty(template.Html)) MessagingTemplate.Compile(template.Html);
        }
        catch (TemplateSyntaxException ex)
        {
            throw new ArgumentException($"default template {template.Key}: {ex.Message}");
        }
        _defaults[TemplateId(template.Key, template.Channel, language)] = template with { Language = language };
    }

    private static string TemplateId(string key, string channel, string language) => $"{key}\0{channel}\0{language}";

    private static TemplateRecord DefaultRecord(TemplateDefault t) => new()
    {
        Key = t.Key, Language = t.Language, Channel = t.Channel, Subject = t.Subject, Text = t.Text, Html = t.Html, Version = 1, IsDefault = true,
    };

    /// <summary>(key, channel, language), then the language's base (<c>pt-BR</c> to <c>pt</c>), then <c>en</c>; an override wins over a default at each step.</summary>
    public async Task<TemplateRecord?> FindTemplateAsync(string key, string channel, string language, CancellationToken ct = default)
    {
        foreach (var l in new[] { language, language.Split('-')[0], "en" }.Where(l => l.Length > 0).Distinct())
        {
            if (await Store.GetTemplateAsync(key, channel, l, ct) is { } over) return over;
            if (_defaults.TryGetValue(TemplateId(key, channel, l), out var d)) return DefaultRecord(d);
        }
        return null;
    }

    // ---------------------------------------------------------------- send

    private static string NormalizeAddress(string channel, string? address)
    {
        var a = address?.Trim();
        if (string.IsNullOrEmpty(a)) throw new MessagingException("every recipient must be a non-empty string", 400, "to");
        if (a.Length > 320) throw new MessagingException("a recipient is too long", 400, "to");
        if (channel != MessageChannels.Email) return a;
        if (!EmailPattern.IsMatch(a)) throw new MessagingException($"not a valid email address: {a}", 400, "to");
        return a.ToLowerInvariant();
    }

    internal static string CheckChannel(string? channel) =>
        channel != null && MessageChannels.All.Contains(channel) ? channel : throw new MessagingException($"channel must be one of: {string.Join(", ", MessageChannels.All)}", 400, "channel");

    internal static string CheckLanguage(string? language)
    {
        var l = string.IsNullOrEmpty(language) ? "en" : language;
        return LanguagePattern.IsMatch(l) ? l : throw new MessagingException("language must be a language code such as en or pt-BR", 400, "language");
    }

    /// <summary>Sends from a JSON request body (the API, MCP): every field is type-checked.</summary>
    public Task<SendResult> SendAsync(JsonElement body, MessagingCaller caller, CancellationToken ct = default) =>
        SendAsync(MessagingInputs.ParseSend(body), caller, ct);

    /// <summary>What a repeated send with the same key answers: the first message and every part it was split into (<c>key</c>, <c>key#2</c>, …).</summary>
    private async Task<SendResult?> RepeatAsync(string key, DateTimeOffset now, CancellationToken ct)
    {
        if (await Store.FindByIdempotencyKeyAsync(key, now - Day, ct) is not { } first) return null;
        var ids = new List<string> { first.Id };
        for (var n = 2; await Store.FindByIdempotencyKeyAsync($"{key}#{n}", now - Day, ct) is { } more; n++) ids.Add(more.Id);
        return new SendResult(first.Id, first.Status, ids);
    }

    /// <inheritdoc />
    public bool SupportsAttachments(string channel, string? provider = null) =>
        ChainFor(new MessageRecord { Channel = channel, ProviderForced = provider, Attachments = [new AttachmentInfo("", "", 0)] }).Count > 0;

    /// <summary>The enabled providers of a channel (the named one only, when given).</summary>
    private List<ProviderEntry> ProvidersFor(string channel, string? forced) =>
        [.. _providers.Values.Where(p => (p.Record?.Enabled ?? true) && p.Channels.Contains(channel) && (forced == null || p.Provider.Id == forced))];

    private static readonly Regex AttachmentNameForbidden = new(@"[\\/\u0000-\u001f\u007f]", RegexOptions.Compiled);
    private static readonly Regex MediaTypePattern = new(@"^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*(\s*;[ -~]*)?$", RegexOptions.Compiled);
    private static readonly Regex Base64Pattern = new(@"^[A-Za-z0-9+/]*={0,2}$", RegexOptions.Compiled);

    private static MessagingException BadAttachment(string message, int n) =>
        new($"attachments[{n}]: {message}", 400, "attachments", code: "invalid_attachment");

    private static MessagingException TooLarge(int max) => new($"attachments: at most {max} bytes in all", 400, "attachments", code: "attachments_too_large");

    /// <summary>Checks the attachments of a send and returns them with the size taken from the decoded bytes.</summary>
    private List<MessageAttachment> NormalizeAttachments(List<AttachmentInput>? raw)
    {
        if (raw == null || raw.Count == 0) return [];
        if (raw.Count > MessageAttachmentLimits.MaxAttachments)
            throw new MessagingException($"attachments: at most {MessageAttachmentLimits.MaxAttachments}", 400, "attachments", code: "too_many_attachments");
        var max = Options.MaxAttachmentBytes > 0 ? Options.MaxAttachmentBytes : MessageAttachmentLimits.DefaultMaxAttachmentBytes;
        long total = 0;
        var result = new List<MessageAttachment>(raw.Count);
        for (var n = 0; n < raw.Count; n++)
        {
            var item = raw[n] ?? throw BadAttachment("must be an object", n);
            // A name is shown and saved by receivers: a path or a control character would let a sender choose where it lands
            var name = item.Name;
            if (name == null || name.Length < 1 || name.Length > 200 || AttachmentNameForbidden.IsMatch(name) || name is "." or "..")
                throw BadAttachment("name: 1 to 200 characters, no path separators or control characters", n);
            var contentType = string.IsNullOrEmpty(item.ContentType) ? "application/octet-stream" : item.ContentType;
            if (contentType.Length > 255 || !MediaTypePattern.IsMatch(contentType)) throw BadAttachment("contentType must be a media type such as application/pdf", n);
            byte[] bytes;
            if (item.ContentBase64 != null)
            {
                var b64 = Regex.Replace(item.ContentBase64, @"\s+", "");
                if (b64.Length % 4 != 0 || !Base64Pattern.IsMatch(b64)) throw BadAttachment("content must be base64", n);
                // Refused from the length alone, before decoding a huge text
                if ((long)b64.Length * 3 / 4 - 2 > max - total) throw TooLarge(max);
                bytes = Convert.FromBase64String(b64);
            }
            else if (item.Content != null) bytes = item.Content;
            else throw BadAttachment("content must be base64 text or bytes", n);
            total += bytes.Length;
            if (total > max) throw TooLarge(max);
            result.Add(new MessageAttachment(name, contentType.Trim(), bytes));
        }
        return result;
    }

    /// <summary>A send after every check: what would be queued, before the suppression and the rate limit are looked at.</summary>
    private sealed record Prepared(string Channel, string Category, string Priority, List<string> Tags, string Language, DateTimeOffset Now, List<string> All, string? Subject, string? Text,
        string? Html, List<MessageAttachment> Attachments, List<AttachmentInfo> AttachmentInfo);

    /// <summary>
    /// Every check of a send, the one place both <see cref="SendAsync(SendInput, MessagingCaller?, CancellationToken)"/> and <see cref="CheckSendAsync"/> get them from: the shape
    /// of the message, the category, priority, tags, idempotency key, provider and language, a key already used within 24 hours (the answer is the first message), the
    /// recipients, the content with the template rendered and the attachments with the providers that take them. Writes nothing.
    /// </summary>
    private async Task<(SendResult? Repeat, Prepared? Prepared)> PrepareAsync(SendInput input, CancellationToken ct)
    {
        var channel = CheckChannel(input.Channel);
        var category = input.Category ?? MessageCategories.Transactional;
        if (!MessageCategories.All.Contains(category)) throw new MessagingException($"category must be one of: {string.Join(", ", MessageCategories.All)}", 400, "category");
        var priority = input.Priority ?? MessagePriorities.Normal;
        if (!MessagePriorities.All.Contains(priority)) throw new MessagingException($"priority must be one of: {string.Join(", ", MessagePriorities.All)}", 400, "priority");
        var tagsIn = input.Tags ?? [];
        if (tagsIn.Count > 20 || tagsIn.Any(t => string.IsNullOrEmpty(t) || t.Length > 64)) throw new MessagingException("tags: up to 20 texts of up to 64 characters", 400, "tags");
        var tags = tagsIn.Distinct().ToList();
        if (input.IdempotencyKey != null && (input.IdempotencyKey.Length is 0 or > 190 || input.IdempotencyKey.Contains('#'))) throw new MessagingException("idempotencyKey: a text of up to 190 characters without #", 400, "idempotencyKey");
        if (input.Provider != null && input.Provider.Length > 64) throw new MessagingException("provider: a provider id", 400, "provider");
        var language = CheckLanguage(input.Language);
        var now = Now;

        // The same idempotency key within 24 hours: the first message
        if (input.IdempotencyKey != null && await RepeatAsync(input.IdempotencyKey, now, ct) is { } repeat) return (repeat, null);

        // Recipients: the given ones, else what the host resolves for the user
        IReadOnlyList<string> recipients = input.To ?? [];
        if (recipients.Count == 0 && !string.IsNullOrEmpty(input.UserId))
        {
            if (Options.RecipientResolver == null) throw new MessagingException("no recipients: to is empty and the host has no recipient resolver", 400, "to");
            recipients = await Options.RecipientResolver(input.UserId, channel, ct);
        }
        if (recipients.Count == 0) throw new MessagingException("to: at least one recipient is required", 400, "to");
        if (recipients.Count > 50) throw new MessagingException("to: at most 50 recipients", 400, "to");
        var all = recipients.Select(a => NormalizeAddress(channel, a)).Distinct().ToList();

        // Content: a template rendered now (the log keeps what was sent), or the given parts
        var (subject, text, html) = (input.Subject, input.Text, input.Html);
        if (!string.IsNullOrEmpty(input.Template))
        {
            var template = await FindTemplateAsync(input.Template, channel, language, ct)
                ?? throw new MessagingException($"unknown template: {input.Template} ({channel}, {language})", 400, "template");
            (subject, text, html) = RenderParts(template, input.Data ?? [], input.TimeZone);
        }
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(html)) throw new MessagingException("text or html is required (or a template)", 400, "text");
        // a line break in a subject would end the header (and open the way to injected ones): it becomes a space
        if (subject != null) subject = Regex.Replace(subject, "[\r\n]+", " ");
        if (channel == MessageChannels.Email && string.IsNullOrEmpty(subject)) throw new MessagingException("subject is required for email", 400, "subject");
        if ((subject?.Length ?? 0) > 500) throw new MessagingException("subject is too long (500 characters)", 400, "subject");
        if ((text?.Length ?? 0) + (html?.Length ?? 0) > 1_000_000) throw new MessagingException("the message is too large", 400, "text");
        var attachments = NormalizeAttachments(input.Attachments);
        // Providers exist for the channel but none sends files: the caller decides what to do (the reports plugin sends links)
        if (attachments.Count > 0 && !SupportsAttachments(channel, input.Provider) && ProvidersFor(channel, input.Provider).Count > 0)
            throw new MessagingException($"no {channel} provider{(input.Provider != null ? $" named {input.Provider}" : "")} supports attachments", 400, "attachments", code: "attachments_unsupported");
        var attachmentInfo = attachments.Select(a => new AttachmentInfo(a.Name, a.ContentType, a.Size)).ToList();
        return (null, new Prepared(channel, category, priority, tags, language, now, all, subject, text, html, attachments, attachmentInfo));
    }

    /// <summary>Suppression and the rate limit, per recipient: who the message reaches and who it is dropped for (with the reason, the address masked).</summary>
    private async Task<(List<string> Kept, List<string> Dropped, bool SuppressedAny)> ScreenAsync(string channel, List<string> all, string category, string priority, DateTimeOffset now, CancellationToken ct)
    {
        var dropped = new List<string>();
        var kept = new List<string>();
        var suppressedAny = false;
        var limit = Options.PerRecipientPerHour;
        var exempt = priority == MessagePriorities.High && category == MessageCategories.Transactional;
        foreach (var address in all)
        {
            var s = await Store.GetSuppressionAsync(channel, address, ct);
            if (s != null && (s.Reason != SuppressionReasons.Unsubscribe || category == MessageCategories.Marketing))
            {
                dropped.Add($"{MessagingIds.MaskAddress(address)} suppressed ({s.Reason})");
                suppressedAny = true;
                continue;
            }
            if (!exempt && limit > 0 && await Store.CountRecentAsync(channel, address, now - TimeSpan.FromHours(1), ct) >= limit)
            {
                dropped.Add($"{MessagingIds.MaskAddress(address)} rate limited");
                continue;
            }
            kept.Add(address);
        }
        return (kept, dropped, suppressedAny);
    }

    /// <summary>A send as it would go out (<see cref="CheckSendAsync"/>).</summary>
    public sealed record SendCheck(string Channel, IReadOnlyList<string> To, IReadOnlyList<string> Dropped, string? Subject, string? Text, string? Html, string? Template, string Priority,
        DateTimeOffset? SendAt, string? DuplicateOf, IReadOnlyList<string> Attachments);

    /// <summary>
    /// What <see cref="SendAsync(SendInput, MessagingCaller?, CancellationToken)"/> checks before it writes (the permission, then <see cref="PrepareAsync"/> and the screening), and the message as it
    /// would go out. A repeated idempotency key answers <c>DuplicateOf</c> with the id of the first message. Queues nothing and calls no provider.
    /// </summary>
    public async Task<SendCheck> CheckSendAsync(SendInput input, MessagingCaller? callerOrNull = null, CancellationToken ct = default)
    {
        var caller = callerOrNull ?? MessagingCaller.System;
        Require(caller, MessagingPermissions.Send);
        var (repeat, p) = await PrepareAsync(input, ct);
        if (repeat != null) return new SendCheck(CheckChannel(input.Channel), [], [], null, null, null, null, MessagePriorities.Normal, null, repeat.Id, []);
        var (_, dropped, _) = await ScreenAsync(p!.Channel, p.All, p.Category, p.Priority, p.Now, ct);
        return new SendCheck(p.Channel, p.All, dropped, p.Subject, p.Text, p.Html, string.IsNullOrEmpty(input.Template) ? null : input.Template, p.Priority, input.SendAt?.ToUniversalTime(), null,
            p.AttachmentInfo.Select(a => a.Name).ToList());
    }

    public async Task<SendResult> SendAsync(SendInput input, MessagingCaller? callerOrNull = null, CancellationToken ct = default)
    {
        var caller = callerOrNull ?? MessagingCaller.System;
        Require(caller, MessagingPermissions.Send);
        var (repeat, prepared) = await PrepareAsync(input, ct);
        if (repeat != null) return repeat;
        var (channel, category, priority, tags, language, now, all, subject, text, html, attachments, attachmentInfo) = prepared!;
        var (kept, dropped, suppressedAny) = await ScreenAsync(channel, all, category, priority, now, ct);

        var message = new MessageRecord
        {
            Id = MessagingIds.NewUlid(now), Channel = channel, To = all, UserId = string.IsNullOrEmpty(input.UserId) ? null : input.UserId, Subject = subject, Text = text, Html = html,
            Template = string.IsNullOrEmpty(input.Template) ? null : input.Template, Data = input.Data, Language = string.IsNullOrEmpty(input.Template) ? null : language,
            Category = category, Tags = tags, Priority = priority, SendAt = input.SendAt?.ToUniversalTime(), IdempotencyKey = input.IdempotencyKey,
            ProviderForced = input.Provider, Status = MessageStatuses.Queued, Attachments = attachmentInfo, CreatedAt = now, UpdatedAt = now, CreatedBy = caller.Name,
        };
        if (kept.Count == 0)
        {
            // Nothing is sent: the final status is the answer
            message.Status = suppressedAny ? MessageStatuses.Suppressed : MessageStatuses.RateLimited;
            try
            {
                await Store.InsertMessageAsync(message, new MessageEventRecord(message.Id, message.Status, now, string.Join("; ", dropped)), ct: ct);
            }
            catch (DuplicateIdempotencyKeyException) when (message.IdempotencyKey != null)
            {
                // a concurrent send with the same key won: its message is the answer
                return await RepeatAsync(message.IdempotencyKey, now, ct) ?? throw MessagingException.Conflict("the idempotency key is in use");
            }
            await AuditAsync("messaging.send", caller, $"messaging:message/{message.Id}", $"Message {message.Status}", new() { ["id"] = message.Id });
            PublishStatus(message);
            return new SendResult(message.Id, message.Status);
        }
        // Push and chat go to devices and chats one by one: a dead token must not hold back the others. Email keeps one message for all.
        var parts = message.Channel is MessageChannels.Push or MessageChannels.Chat && kept.Count > 1 ? kept.Select(a => new List<string> { a }).ToList() : new List<List<string>> { kept };
        var batch = new List<(MessageRecord Message, MessageEventRecord First, IReadOnlyList<MessageAttachment>? Attachments)>();
        foreach (var (recipients1, index) in parts.Select((r, i) => (r, i)))
        {
            var part = index == 0 ? message : message.Clone();
            if (index > 0)
            {
                part.Id = MessagingIds.NewUlid(now);
                part.IdempotencyKey = input.IdempotencyKey == null ? null : $"{input.IdempotencyKey}#{index + 1}";
            }
            part.To = [.. recipients1];
            var note = index == 0 && dropped.Count > 0 ? $"dropped: {string.Join("; ", dropped)}" : null;
            // the content is kept per message (a retry, even after a restart, sends it again) and goes with the message's retention
            batch.Add((part, new MessageEventRecord(part.Id, MessageStatuses.Queued, now, note), attachments.Count > 0 ? attachments : null));
        }
        try
        {
            // all the parts in one transaction: a repeat of the send finds every one of them, or none
            await Store.InsertMessagesAsync(batch, ct);
        }
        catch (DuplicateIdempotencyKeyException) when (input.IdempotencyKey != null)
        {
            // a concurrent send with the same key won: its message(s) are the answer
            return await RepeatAsync(input.IdempotencyKey, now, ct) ?? throw MessagingException.Conflict("the idempotency key is in use");
        }
        var ids = new List<string>();
        foreach (var (part, _, _) in batch)
        {
            await AuditAsync("messaging.send", caller, $"messaging:message/{part.Id}", "Message queued", new() { ["id"] = part.Id });
            PublishStatus(part);
            ids.Add(part.Id);
        }
        Wake();
        return new SendResult(ids[0], MessageStatuses.Queued, ids);
    }

    private static (string? Subject, string? Text, string? Html) RenderParts(TemplateRecord t, JsonObject data, string? timeZone = null)
    {
        try
        {
            return (
                string.IsNullOrEmpty(t.Subject) ? null : MessagingTemplate.Render(t.Subject, data, false, timeZone),
                string.IsNullOrEmpty(t.Text) ? null : MessagingTemplate.Render(t.Text, data, false, timeZone),
                string.IsNullOrEmpty(t.Html) ? null : MessagingTemplate.Render(t.Html, data, true, timeZone));
        }
        catch (TemplateSyntaxException ex)
        {
            throw new MessagingException(ex.Message, 400, "template", ex.Position);
        }
    }

    // ---------------------------------------------------------------- the worker

    /// <summary>Wakes the worker after a send.</summary>
    public void Wake()
    {
        // one pending wake is enough: they do not pile up
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    internal Task<bool> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct) => _wake.WaitAsync(timeout, ct);

    /// <summary>One pass of the worker: delivers the queued messages that are due (a batch of 50, oldest first, up to <see cref="MessagingOptions.Concurrency"/> at a time); how many it handled.</summary>
    public async Task<int> TickAsync(CancellationToken ct = default)
    {
        // outside the delivery loop: a long send never holds the requeue back
        await RequeueStuckIfDueAsync(ct);
        try
        {
            await ReloadProvidersIfDueAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning("messaging: the providers were not reloaded: {Message}", ex.Message);
        }
        if (!await _tickGate.WaitAsync(0, ct))
        {
            _again = true;
            return 0;
        }
        var handled = 0;
        var running = new List<Task>();
        var attempted = new HashSet<string>(StringComparer.Ordinal); // one attempt per message in a pass: its retry waits for the next pass
        try
        {
            // up to Concurrency sends at a time; a slot that frees is filled at once (the list is read again), so a message that arrives while a slow send
            // is in flight does not wait for it. A shutdown only stops the claiming: the sends in flight are waited for, not cancelled.
            while (true)
            {
                running.RemoveAll(t => t.IsCompleted);
                var started = 0;
                if (!ct.IsCancellationRequested && running.Count < Math.Max(1, Options.Concurrency))
                {
                    _again = false;
                    foreach (var listed in await Store.ListDueAsync(Now, Math.Max(10, Options.Concurrency * 2), ct))
                    {
                        if (running.Count >= Math.Max(1, Options.Concurrency) || ct.IsCancellationRequested) break;
                        if (attempted.Contains(listed.Id)) continue;
                        // claimed only while it is still queued and due, with a lease; the row delivered is the one read after the claim, never the list's snapshot
                        var claim = MessagingIds.NewUlid(Now);
                        if (!await Store.ClaimAsync(listed.Id, Now, onlyDue: true, claim, Now.AddSeconds(Options.LeaseSeconds))) continue;
                        var row = await Store.GetMessageAsync(listed.Id);
                        if (row is not { Status: MessageStatuses.Sending } || row.ClaimToken != claim) continue;
                        handled++;
                        started++;
                        attempted.Add(row.Id);
                        running.Add(Task.Run(async () =>
                        {
                            try
                            {
                                await DeliverAsync(row, new WriteGuard(claim));
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogWarning("messaging: delivering {Id} failed: {Message}", row.Id, ex.Message);
                            }
                        }, CancellationToken.None));
                    }
                }
                if (running.Count == 0)
                {
                    if (started == 0 && !_again) break;
                    continue;
                }
                // wait for a send to finish, or look again soon for what came meanwhile
                await Task.WhenAny(Task.WhenAny(running), Task.Delay(150, CancellationToken.None));
            }
        }
        finally
        {
            await Task.WhenAll(running);
            _tickGate.Release();
        }
        return handled;
    }

    private DateTimeOffset _lastRequeue = DateTimeOffset.MinValue;

    /// <summary>Messages whose lease ended (a crashed or stopped worker) go back to the queue: every process checks every minute.</summary>
    private async Task RequeueStuckIfDueAsync(CancellationToken ct)
    {
        var now = Now;
        if (now - _lastRequeue < TimeSpan.FromMinutes(1)) return;
        _lastRequeue = now;
        await Store.RequeueStuckAsync(now - StuckAfter, now, ct);
    }

    /// <summary>The requeue on its own (the background service runs it every minute beside the delivery loop).</summary>
    internal Task RequeueStuckAsync(CancellationToken ct) => RequeueStuckIfDueAsync(ct);

    private List<ProviderEntry> ChainFor(MessageRecord message)
    {
        // A message with attachments goes only to providers that send them
        var enabled = _providers.Values.Where(p => (p.Record?.Enabled ?? true) && p.Channels.Contains(message.Channel) && (message.Attachments.Count == 0 || p.Provider.SupportsAttachments));
        if (message.ProviderForced != null) return [.. enabled.Where(p => p.Provider.Id == message.ProviderForced)];
        return [.. enabled.OrderBy(p => p.Priority).ThenBy(p => p.Provider.Id, StringComparer.Ordinal)];
    }

    /// <summary>Writes the new status and its event; false when the row was no longer as the guard expected (a lost lease, a concurrent change): nothing was written.</summary>
    private async Task<bool> MoveAsync(MessageRecord message, string status, string? detail, WriteGuard? guard = null)
    {
        var at = Now;
        message.Status = status;
        message.UpdatedAt = at;
        if (status != MessageStatuses.Queued) message.NextAttemptAt = null; // only a queued message waits for a time
        if (!await Store.UpdateMessageAsync(message, new MessageEventRecord(message.Id, status, at, detail), guard))
        {
            _logger?.LogWarning("messaging: {Id} was not moved to {Status}: it is no longer as expected (lease lost or changed meanwhile)", message.Id, status);
            return false;
        }
        PublishStatus(message);
        return true;
    }

    private async Task DeliverAsync(MessageRecord message, WriteGuard guard)
    {
        // a send forced to a provider this process does not know reloads the stored providers once before deciding (one created on another process is usable at once)
        if (message.ProviderForced != null && !_providers.ContainsKey(message.ProviderForced))
        {
            try
            {
                await ReloadProvidersIfDueAsync(CancellationToken.None, force: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning("messaging: the providers were not reloaded: {Message}", ex.Message);
            }
        }
        var chain = ChainFor(message);
        // the message names its current provider by id, so reordering the providers does not move what is in flight
        // (a provider that is gone restarts the chain from its start)
        var position = message.Provider == null ? 0 : chain.FindIndex(p => p.Provider.Id == message.Provider);
        if (position < 0)
        {
            position = 0;
            message.ProviderAttempts = 0;
        }
        if (position >= chain.Count)
        {
            message.Error = chain.Count == 0
                ? $"no provider for the {message.Channel} channel{(message.ProviderForced != null ? $" named {message.ProviderForced}" : "")}{(message.Attachments.Count > 0 ? " that supports attachments" : "")}"
                : "every provider failed";
            await MoveAsync(message, MessageStatuses.Failed, message.Error, guard);
            return;
        }
        // suppressed since it was queued (a bounce, an unsubscribe): those recipients are dropped now
        var stillOk = new List<string>();
        foreach (var address in message.To)
        {
            var s = await Store.GetSuppressionAsync(message.Channel, address);
            if (s == null || (s.Reason == SuppressionReasons.Unsubscribe && message.Category != MessageCategories.Marketing)) stillOk.Add(address);
        }
        string? suppressedNote = null;
        if (stillOk.Count < message.To.Count)
        {
            suppressedNote = $"suppressed since it was queued: {string.Join(", ", message.To.Except(stillOk).Select(MessagingIds.MaskAddress))}";
            if (stillOk.Count == 0)
            {
                message.Error = null;
                await MoveAsync(message, MessageStatuses.Suppressed, suppressedNote, guard);
                return;
            }
            message.To = stillOk;
        }
        var provider = chain[position].Provider;
        // The content of the attachments is read from the store on every attempt: a retry never depends on memory
        IReadOnlyList<MessageAttachment> attachments = [];
        if (message.Attachments.Count > 0)
        {
            attachments = await Store.GetAttachmentsAsync(message.Id);
            if (attachments.Count != message.Attachments.Count)
            {
                message.Error = "the attachments of this message are no longer stored";
                await MoveAsync(message, MessageStatuses.Failed, message.Error, guard);
                return;
            }
        }
        message.Provider = provider.Id;
        message.Attempts++;
        message.ProviderAttempts++;
        var outbound = new OutboundMessage
        {
            Id = message.Id, Channel = message.Channel, To = message.To, Subject = message.Subject, Text = message.Text, Html = message.Html, Data = message.Data,
            Category = message.Category, Tags = message.Tags, Priority = message.Priority, Headers = HeadersFor(message),
            Attachments = attachments.Count > 0 ? attachments : null,
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, Options.SendDeadlineSeconds)));
        ProviderSendResult result;
        try
        {
            result = await provider.SendAsync(outbound, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            await OnFailureAsync(message, provider.Id, new ProviderException($"the send took longer than {Options.SendDeadlineSeconds} s", false, "deadline"), guard);
            return;
        }
        catch (Exception ex)
        {
            await OnFailureAsync(message, provider.Id, ex, guard);
            return;
        }
        HealthOf(provider.Id)?.Ok();
        message.ProviderMessageId = result.ProviderMessageId;
        message.Error = null;
        message.NextAttemptAt = null;
        // the lease may have ended while the provider worked: then another worker owns the row and this result is dropped
        var detail = $"{provider.Id} accepted it (attempt {message.ProviderAttempts})";
        if (suppressedNote != null) detail += $"; {suppressedNote}";
        if (result.Unaccepted is { Count: > 0 } skipped) detail += $"; not accepted (will not be retried): {string.Join(", ", skipped)}";
        if (!await MoveAsync(message, result.Status, detail, guard)) return;
        foreach (var address in result.InvalidAddresses ?? [])
            await SuppressAsync(message.Channel, address, SuppressionReasons.Invalid, "the provider refused the address");
    }

    private async Task OnFailureAsync(MessageRecord message, string providerId, Exception error, WriteGuard guard)
    {
        var pe = error as ProviderException ?? new ProviderException(error.Message, false, "unexpected");
        message.Error = pe.Message;
        // A temporary error (the provider unreachable, a deadline, a rate limit) fails the entry; a permanent one is about the message, not the provider
        if (!pe.Permanent) HealthOf(providerId)?.Failing(pe.Message);
        if (pe.Permanent)
        {
            if (await MoveAsync(message, MessageStatuses.Failed, $"{providerId}: {pe.Message}", guard))
                foreach (var address in pe.InvalidAddresses ?? []) await SuppressAsync(message.Channel, address, SuppressionReasons.Invalid, pe.Message);
            return;
        }
        var now = Now;
        if (message.ProviderAttempts <= BackoffSeconds.Length)
        {
            var delay = Math.Min(pe.RetryAfterSeconds ?? BackoffSeconds[message.ProviderAttempts - 1], 7200); // a provider's Retry-After counts up to 2 hours
            message.NextAttemptAt = now.AddSeconds(delay);
            await MoveAsync(message, MessageStatuses.Queued, $"{providerId}: {pe.Message}; retry {message.ProviderAttempts} in {delay} s", guard);
            return;
        }
        // This provider is out of attempts: the next one, from the start
        var chain = ChainFor(message);
        var at = chain.FindIndex(p => p.Provider.Id == providerId);
        if (at < 0)
        {
            // the provider was removed or disabled meanwhile: the chain starts again
            message.Provider = null;
            message.ProviderAttempts = 0;
            message.NextAttemptAt = now;
            await MoveAsync(message, MessageStatuses.Queued, $"{providerId}: {pe.Message}; the provider is gone, starting the chain again", guard);
            return;
        }
        if (at + 1 < chain.Count)
        {
            message.Provider = chain[at + 1].Provider.Id;
            message.ProviderAttempts = 0;
            message.NextAttemptAt = now;
            await MoveAsync(message, MessageStatuses.Queued, $"{providerId}: {pe.Message}; failing over to the next provider", guard);
            return;
        }
        await MoveAsync(message, MessageStatuses.Failed, $"{providerId}: {pe.Message}; no provider is left", guard);
    }

    private Dictionary<string, string>? HeadersFor(MessageRecord message)
    {
        if (message.Channel != MessageChannels.Email || message.Category != MessageCategories.Marketing || string.IsNullOrEmpty(Options.PublicUrl) || message.To.Count != 1) return null;
        var url = UnsubscribeUrl(message.Channel, message.To[0]);
        return new() { ["List-Unsubscribe"] = $"<{url}>", ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click" };
    }

    // ---------------------------------------------------------------- suppressions and unsubscribe

    private Task<bool> SuppressAsync(string channel, string address, string reason, string? detail, CancellationToken ct = default) =>
        Store.AddSuppressionAsync(new SuppressionRecord
        {
            Channel = channel, Address = channel == MessageChannels.Email ? address.Trim().ToLowerInvariant() : address.Trim(), Reason = reason, CreatedAt = Now, Detail = detail,
        }, ct);

    private string Sign(string payload) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_signSecret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    /// <summary>A signed link that unsubscribes the address from marketing messages (<c>GET/POST /api/qd/messaging/unsubscribe?t=</c>).</summary>
    public string UnsubscribeUrl(string channel, string address)
    {
        var payload = Base64Url(Encoding.UTF8.GetBytes($"{channel}\n{address}"));
        return $"{(Options.PublicUrl ?? "").TrimEnd('/')}/api/qd/messaging/unsubscribe?t={payload}.{Sign(payload)}";
    }

    /// <summary>Checks a signed unsubscribe token without doing anything; any malformed token is a 400, never an error.</summary>
    public (string Channel, string Address) ReadUnsubscribeToken(string token)
    {
        try
        {
            var parts = (token ?? "").Split('.');
            var payload = parts.Length == 2 ? parts[0] : "";
            var expected = payload.Length > 0 ? Sign(payload) : "";
            if (payload.Length == 0 || parts[1].Length != expected.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), Encoding.ASCII.GetBytes(expected)))
                throw new MessagingException("the unsubscribe link is not valid");
            var decoded = Encoding.UTF8.GetString(FromBase64Url(payload)).Split('\n');
            if (decoded.Length != 2 || decoded[1].Length == 0) throw new MessagingException("the unsubscribe link is not valid");
            return (CheckChannel(decoded[0]), decoded[1]);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or DecoderFallbackException)
        {
            throw new MessagingException("the unsubscribe link is not valid");
        }
    }

    public async Task<(string Channel, string Address)> UnsubscribeAsync(string token, CancellationToken ct = default)
    {
        var (channel, address) = ReadUnsubscribeToken(token);
        var decoded = new[] { channel, address };
        await SuppressAsync(channel, decoded[1], SuppressionReasons.Unsubscribe, "unsubscribed through the link", ct);
        await AuditAsync("messaging.suppression.add", MessagingCaller.System, $"messaging:suppression/{channel}/{MessagingIds.MaskAddress(decoded[1])}",
            $"Unsubscribed {channel} {MessagingIds.MaskAddress(decoded[1])}", new() { ["channel"] = channel, ["reason"] = SuppressionReasons.Unsubscribe });
        return (channel, decoded[1]);
    }

    // ---------------------------------------------------------------- capture

    private async Task CaptureAsync(OutboundMessage m) =>
        await Store.AddCaptureAsync(new CaptureRecord
        {
            Id = MessagingIds.NewUlid(Now), MessageId = m.Id, Channel = m.Channel, To = m.To, Subject = m.Subject, Text = m.Text, Html = m.Html, Data = m.Data,
            Attachments = [.. (m.Attachments ?? []).Select(a => new AttachmentInfo(a.Name, a.ContentType, a.Size))], CreatedAt = Now,
        }, m.Attachments);
}

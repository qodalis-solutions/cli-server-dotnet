using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(AiPluginEntry), Id = "ai", Order = 66)]

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The AI assistant core from the Console (or <c>qd.AddPlugin&lt;AiPluginEntry&gt;(new { connection = "main", model = "..." })</c>): the settings, the plugin service <c>ai</c> the provider
/// plugins register on, the conversation store (memory, or the database the setting <c>database</c> names) and the turn. Without a connection and a model it is
/// <c>needs-configuration</c> (the service still exists, so a provider plugin can join).
/// </summary>
public sealed class AiPluginEntry : IQdPluginEntry
{
    internal const string NoDatabasesMessage = "the databases plugin is not loaded: add it (builder.AddDatabases) before ai, or empty the database setting";

    public IReadOnlyList<string>? Provides => ["ai"];

    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["databases"] = "*", ["users"] = "*" };

    /// <summary>The permissions of the plugin (group "AI assistant").</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> Permissions =
    [
        ("ai:use", "Talk to the assistant and see its own conversations and usage"),
        ("ai:admin", "See which model provider the assistant uses, list its models, and change its settings"),
        ("ai:audit", "Read other people's conversations with the assistant and the usage of everyone"),
    ];

    private static readonly string[] CapabilityFlags = ["tools", "parallelTools", "streaming", "images", "files", "reasoning", "structuredOutput", "promptCaching"];

    public static IReadOnlyList<QdConfigSettingDefinition> Settings => BuildSettings(null, null);

    /// <summary>The settings; <paramref name="onChange"/> runs when one that changes the models changes, <paramref name="read"/> says what to check a model against.</summary>
    internal static IReadOnlyList<QdConfigSettingDefinition> BuildSettings(Action? onChange, Func<AiModelCheck>? read)
    {
        string? CheckModel(JsonNode value, string key)
        {
            var id = QdConfigValues.AsString(value)?.Trim() ?? "";
            if (id.Length == 0 || read is null) return null;
            var found = read().Find(id);
            // Only a model known to lack tools is refused: an id the provider does not list (a new one) is accepted
            return found is { Capabilities.Tools: false } && key == "model" ? $"{id} cannot call tools (capabilities.tools is false), and the assistant needs them" : null;
        }
        return
        [
            new()
            {
                Key = "connection", Group = "Model", Label = "Model connection", Type = QdConfigEntryTypes.Connection, Required = true, Apply = _ => onChange?.Invoke(),
                Description = "The connection (kind ai) of the model provider the assistant talks to",
                Connection = new QdConfigConnectionDeclaration { Kind = "ai" },
            },
            new()
            {
                Key = "model", Group = "Model", Label = "Model", Type = QdConfigEntryTypes.String, Required = true, Validation = new QdConfigValidation { Max = 200 }, Apply = _ => onChange?.Invoke(),
                Choices = new QdConfigChoicesDeclaration { Provider = "ai.models", AllowCustom = true },
                Description = "The model the assistant uses; it must be able to call tools", Validate = v => CheckModel(v, "model"),
            },
            new()
            {
                Key = "smallModel", Group = "Model", Label = "Small model", Type = QdConfigEntryTypes.String, Validation = new QdConfigValidation { Max = 200 },
                Choices = new QdConfigChoicesDeclaration { Provider = "ai.models", AllowCustom = true },
                Description = "A cheaper model for titles and summaries; empty: the model",
            },
            new()
            {
                Key = "effort", Group = "Model", Label = "Effort", Type = QdConfigEntryTypes.Enum, Default = "medium", Validation = new QdConfigValidation { Options = ["off", "low", "medium", "high"] },
                Description = "How much a reasoning model thinks: off (no reasoning, fastest), low, medium or high (ignored by a model that does not reason)",
                Validate = v => read is not null && read().Find(read().Current) is { Capabilities.Reasoning: false } && QdConfigValues.AsString(v) is not ("medium" or "off")
                    ? $"{read().Current} has no reasoning capability, so effort does not apply to it" : null,
            },
            new()
            {
                Key = "models", Group = "Model", Label = "Extra models", Type = QdConfigEntryTypes.Json, Default = new JsonArray(), Advanced = true, Apply = _ => onChange?.Invoke(),
                Description = "Models the provider does not list (or lists wrongly): { id, title?, capabilities { tools, parallelTools, streaming, images, files, reasoning, structuredOutput, promptCaching, contextWindow, maxOutput, prices? } }",
                Validate = v => v is JsonArray rows
                    ? rows.Select((r, i) => r is JsonObject o ? AiSettings.Problem(o) is { } p ? $"row {i + 1}: {p}" : null : $"row {i + 1} must be an object").FirstOrDefault(m => m is not null)
                    : "must be a list",
            },
            new()
            {
                Key = "database", Group = "Storage", Label = "Database", Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
                Description = "Where the conversations are kept (a SQL connection); empty: in memory, lost on a restart",
                Connection = new QdConfigConnectionDeclaration { Kind = "sql", Optional = true, NoneLabel = "None (in memory)" },
            },
            new()
            {
                Key = "instructions", Group = "Behaviour", Label = "Instructions", Type = QdConfigEntryTypes.String, Default = "", Advanced = true, Editor = "multiline", Validation = new QdConfigValidation { Max = 8000 },
                Description = "Added to the assistant's system prompt (how to talk, what this server is for)",
            },
            new()
            {
                Key = "tools", Group = "Tools", Label = "Tools allowed", Type = QdConfigEntryTypes.StringList, Default = new JsonArray(), Advanced = true,
                Description = "Only these tools (names or prefix*); empty: every tool the person may use",
            },
            new() { Key = "exclude", Group = "Tools", Label = "Tools excluded", Type = QdConfigEntryTypes.StringList, Default = new JsonArray(), Advanced = true, Description = "Tools (names or prefix*) the assistant never sees" },
            new()
            {
                Key = "alwaysAsk", Group = "Tools", Label = "Always ask", Type = QdConfigEntryTypes.StringList, Default = new JsonArray("plugins_install", "plugins_update"), Advanced = true,
                Description = "Tools (names or prefix*) that always ask for approval, even after the person approved them for the conversation",
            },
            new() { Key = "shell", Group = "Tools", Label = "Shell tools", Type = QdConfigEntryTypes.Boolean, Default = false, Description = "Let the assistant run shell commands (every one asks for approval)" },
            new()
            {
                Key = "maxSteps", Group = "Limits", Label = "Steps per turn", Type = QdConfigEntryTypes.Number, Default = 25, Validation = new QdConfigValidation { Min = 1, Max = 200 },
                Description = "The most model calls in one turn",
            },
            new()
            {
                Key = "dailyTokensPerUser", Group = "Limits", Label = "Daily tokens per person", Type = QdConfigEntryTypes.Number, Default = 2_000_000, Unit = "tokens", Validation = new QdConfigValidation { Min = 0 },
                Description = "Billable tokens one person may use per UTC day; 0: no limit",
            },
            new()
            {
                Key = "monthlyTokens", Group = "Limits", Label = "Monthly tokens", Type = QdConfigEntryTypes.Number, Default = 0, Unit = "tokens", Validation = new QdConfigValidation { Min = 0 },
                Description = "Billable tokens the whole server may use per UTC month; 0: no limit",
            },
            new()
            {
                Key = "retentionDays", Group = "Limits", Label = "Retention", Type = QdConfigEntryTypes.Number, Default = 90, Unit = "days", Validation = new QdConfigValidation { Min = 0, Max = 36500 },
                Description = "Conversations not touched for this long are deleted; 0: keep them",
            },
        ];
    }

    public void Register(QdPluginContext context)
    {
        var providers = new AiProviders();
        QdStoredConfigProvider? provider = null;
        var service = new AiService(providers, () => provider is null ? new AiSettings() : AiSettings.Read(provider));
        // What a model is checked against: the manual models and the last list its connection's provider gave (never asked while a value is checked)
        AiModelCheck Check() => new(provider is null ? new AiSettings() : AiSettings.Read(provider), providers, context.Connections);
        provider = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "AI assistant", Description = "An assistant that calls the server's tools as the person it talks to", Settings = [.. BuildSettings(providers.Invalidate, Check)],
        });
        context.Provide(AiConstants.Service, service);
        // The model pickers: registered before the check for a missing setting, so they answer while the plugin is being set up
        context.Builder.AddChoiceProvider(AiModelChoices.ProviderId, request => request.Caller is { } caller && !caller.HasPermission("ai:admin") ? Task.FromResult<IReadOnlyList<QdConfigChoice>>([]) : AiModelChoices.ListAsync(service.Settings, providers, context.Connections.ForSetting("connection")), new QdChoiceProviderOptions { Replace = true });

        context.Builder.AddEventsOnce("ai", AiEvents.Declare);
        context.Builder.AddPermissionsOnce("ai", p =>
        {
            var group = p.Group("AI assistant");
            foreach (var (name, description) in Permissions) group.Add(name, description);
        });

        var settings = AiSettings.Read(provider);
        if (settings.Connection.Length == 0 || settings.Model.Length == 0)
        {
            context.NeedsConfiguration(settings.Connection.Length == 0 ? "connection" : "model");
            if (settings.Connection.Length > 0 && settings.Model.Length == 0) context.NeedsConfiguration("model");
            else if (settings.Connection.Length == 0 && settings.Model.Length == 0) context.NeedsConfiguration("model");
            return;
        }
        // A database named in the setting needs the databases plugin: without it the plugin fails to load (an unknown name is found once the connections started)
        if (settings.Database.Trim().Length > 0 && !context.Services.Any(d => d.ServiceType == typeof(QdDatabases)) && context.Services.LastOrDefault(d => d.ServiceType == typeof(AiOptions))?.ImplementationInstance is not AiOptions { Store: not null })
            throw new InvalidOperationException(NoDatabasesMessage);
        // What the host gave in code (`AddAi`), else the defaults
        var options = context.Services.LastOrDefault(d => d.ServiceType == typeof(AiOptions))?.ImplementationInstance as AiOptions ?? new AiOptions();
        context.Services.TryAddSingleton(options);
        service.Connection = () => context.Connections.ForSetting("connection");
        service.Clock = options.Now ?? (() => DateTimeOffset.UtcNow);
        var completion = new AiCompletion(() => service.Store, providers, () => service.Settings, service.Connection, options.Now, options.RetryDelayMs, context.Logger);
        service.Bind(completion);
        var hub = new AiEventHub();
        var streams = new AiStreams(() => service.Store, hub, options.Stream, context.Logger);
        context.Services.AddSingleton(service);
        context.Services.AddSingleton(hub);
        context.Services.AddSingleton(streams);
        context.Services.AddSingleton<IQdAttentionProvider>(sp => new AiAttentionProvider(service));
        context.Services.AddSingleton<IHostedService>(sp => new AiHost(service, sp, context.Connections, context.Logger, options, hub, streams, completion));
        // The API: any signed-in caller with ai:use reaches it; the routes check ai:admin and ai:audit themselves
        var assembly = typeof(AiPluginEntry).Assembly;
        context.Builder.AddRoutePermission(AiConstants.Prefix, "ai:use", "ai:use");
        context.Builder.AddApplicationPart(assembly);
        // The Console's assistant, when the package carries its build (the module may not be built yet)
        context.Builder.AddConsoleModule(AiConsolePage.Module, assembly);
    }
}

/// <summary>What a model setting is checked against.</summary>
internal sealed class AiModelCheck(AiSettings settings, AiProviders providers, Qodalis.Server.Connections.QdPluginConnections connections)
{
    public string Current => settings.Model;

    public AiModelInfo? Find(string id)
    {
        var manual = settings.Models.FirstOrDefault(m => m.Id == id);
        if (manual is not null) return manual;
        if (settings.Connection.Length == 0) return null;
        return providers.CachedModels(settings.Connection)?.FirstOrDefault(m => m.Id == id);
    }
}

/// <summary>Tells the Needs attention list that the conversations are lost on a restart (the memory store).</summary>
internal sealed class AiAttentionProvider(AiService service) : IQdAttentionProvider
{
    public string Source => "ai";

    public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken)
    {
        if (service.StartProblem is { } problem)
            return Task.FromResult<IReadOnlyList<QdAttentionItem>>(
                [new QdAttentionItem { Id = "ai.start", Level = QdAttentionLevels.Error, Source = "ai", Title = "The assistant could not start", Detail = problem }]);
        IReadOnlyList<QdAttentionItem> items = service.Started && service.Store.Kind == "memory"
            ?
            [
                new QdAttentionItem
                {
                    Id = "ai.memory", Level = QdAttentionLevels.Warning, Source = "ai", Title = "The assistant's conversations are kept in memory and are lost on restart",
                    Detail = "Set the setting database of the ai plugin to a SQL connection to keep them.",
                },
            ]
            : [];
        return Task.FromResult(items);
    }
}

/// <summary>Starts the plugin with the host: chooses the store (the one the host gave, else the database the setting names, else memory) and prepares it; on stop it ends the turns and the streams first.</summary>
internal sealed class AiHost(AiService service, IServiceProvider services, Qodalis.Server.Connections.QdPluginConnections connections, ILogger logger, AiOptions options, AiEventHub hub, AiStreams streams, AiCompletion completion) : IHostedService
{
    /// <summary>What changes the list of a person's conversations: a turn starts or ends, an approval is asked, a title is made.</summary>
    private static readonly HashSet<string> Listed = ["turn", "done", "title", "approval"];

    private AiLease? _lease;
    private IDisposable? _cleanup;
    private IDisposable? _stopping;
    private IDisposable? _started;
    private IQdEventBus? _events;
    private Task? _shutdown;
    private readonly object _sync = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The store, the runner and the lease start once the whole server started (ApplicationStarted): the server's secrets, connections and settings stores start as hosted services
        // registered after the plugins, so a connection (the database setting) and the vault do not answer before that, and a conversation left restarting must not be taken over before them.
        // Until then the routes answer 503 not_configured.
        // A shutdown begins with the host's first step, not after the web server has drained its connections: the streams of the turns that run get `restarting` at once
        var lifetime = services.GetService<IHostApplicationLifetime>();
        _stopping = lifetime?.ApplicationStopping.Register(() => _ = ShutdownAsync());
        if (lifetime is null) return InitializeAsync();
        // The callbacks run on the thread that starts the host, one after the other: the plugin is ready when the host's StartAsync returns
        _started = lifetime.ApplicationStarted.Register(() => InitializeAsync().GetAwaiter().GetResult());
        return Task.CompletedTask;
    }

    private async Task InitializeAsync()
    {
        try
        {
            await StartPluginAsync();
        }
        catch (Exception e)
        {
            // A failure here (an unknown or unavailable database) leaves the plugin without a runner: the routes answer 503 and the Needs attention list says why
            service.StartProblem = AiResults.RedactText(e.Message);
            logger.LogError("ai: the plugin could not start: {Message}", service.StartProblem);
        }
    }

    private async Task StartPluginAsync()
    {
        var settings = service.Settings;
        IAiStore store = options.Store ?? await ChooseStoreAsync(settings);
        await store.ReadyAsync();
        service.SetStore(store);
        var bus = services.GetService<IQdEventBus>();
        _events = bus is null ? null : Qodalis.Server.Abstractions.Events.QdEventBusSourceExtensions.ForSource(bus, "ai");
        var identity = new AiIdentity(
            AiCaller.AnonymousAdministrator, service.Clock, () => services.GetService<Qodalis.Server.Security.IQdAuthBridge>(),
            // Whether the server protects its routes is the setting of the server (the users plugin's ProtectServer), not whether the users plugin is there
            () => services.GetService<Qodalis.Server.Security.QdServerOptions>()?.RequireAuthentication ?? false);
        service.Identity = identity;
        service.Announce = Announce;
        service.WriteAudit = entry => WriteAudit(entry);
        // The tool service exists from the start of the host (not while the plugin registers)
        var tools = services.GetService<Qodalis.Server.Tools.IQdTools>();
        if (tools is null)
        {
            logger.LogWarning("ai: the tool service is not available: the assistant cannot run turns");
            return;
        }
        var shellRunner = services.GetService<Qodalis.Server.Services.QdShellRunner>();
        var lease = new AiLease(store, service.Clock, null, () => service.Settings.RetentionDays, logger);
        var turns = new AiTurnRunner(new AiTurnDeps
        {
            Store = store, Tools = tools, Providers = service.Providers, Settings = () => service.Settings, Connection = service.Connection, Logger = logger, Now = service.Clock,
            Bus = bus, Lease = lease, Shell = shellRunner is null ? null : new AiShellAdapter(shellRunner), Identity = identity, Completion = completion,
            IdleTimeoutMs = options.IdleTimeoutMs, ShutdownGraceMs = options.ShutdownGraceMs, ForceMs = options.ForceMs, RetryDelayMs = options.RetryDelayMs,
            OnEvent = OnEvent, Audit = AuditApproval, ServerInfo = caller => ServerInfoAsync(tools, caller),
        });
        service.SetRunner(turns);
        _lease = lease;
        if (bus is not null) _cleanup = AiUserCleanup.Subscribe(bus, store, logger);
        lease.Start();
    }

    /// <summary>
    /// The database the setting names; unset: the default SQL connection when the databases plugin is loaded, else memory. A name the databases plugin does not know, or a database
    /// that cannot be opened, is an error (never a silent fall back to memory).
    /// </summary>
    private async Task<IAiStore> ChooseStoreAsync(AiSettings settings)
    {
        var explicitName = settings.Database.Trim();
        var databases = services.GetService<QdDatabases>();
        if (databases is null)
        {
            if (explicitName.Length > 0) throw new InvalidOperationException(AiPluginEntry.NoDatabasesMessage);
            logger.LogWarning("ai: the databases plugin is not loaded: the conversations stay in memory");
            return new AiMemoryStore();
        }
        var runner = databases.Database(explicitName.Length > 0 ? explicitName : null);
        if (runner is null)
        {
            if (explicitName.Length > 0) throw new InvalidOperationException($"unknown database: {explicitName}");
            return new AiMemoryStore();
        }
        var sql = new AiSqlStore(runner);
        await sql.ReadyAsync();
        return sql;
    }

    private void OnEvent(string conversationId, string type)
    {
        hub.Wake(conversationId);
        if (!Listed.Contains(type)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await service.Store.Conversations.GetAsync(conversationId) is { } c) Announce(c.UserId, c.Id);
            }
            catch (Exception)
            {
                // the list refreshes on the next change
            }
        });
    }

    /// <summary>Tells the Console's socket (the owner's only) that a conversation of the person changed.</summary>
    private void Announce(string userId, string conversationId)
    {
        if (_events is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _events.PublishAsync(AiEvents.ConversationUpdated, new Dictionary<string, object?> { ["conversationId"] = conversationId }, QdEventAudience.User(userId));
            }
            catch (Exception)
            {
                // an event nobody receives is no failure of the turn
            }
        });
    }

    private void AuditApproval(AiAuditEntry a) => WriteAudit(new AuditEntry
    {
        Event = a.Action, Username = a.UserName, Actor = a.UserName, ActorId = a.UserId, Target = a.ConversationId,
        Properties = new Dictionary<string, object?> { ["tool"] = a.Tool, ["argsHash"] = a.ArgsHash, ["class"] = a.Class },
    });

    private void WriteAudit(AuditEntry entry)
    {
        var store = services.GetService<IAuditStore>();
        if (store is null) return;
        entry.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _ = Task.Run(async () =>
        {
            try
            {
                await store.LogAsync(entry);
            }
            catch (Exception e)
            {
                logger.LogError("ai: the audit of {Event} failed: {Message}", entry.Event, AiResults.RedactText(e.Message));
            }
        });
    }

    /// <summary>What the instructions say of the server: from the tool <c>server_info</c> (name, version and the plugins that are loaded).</summary>
    private static async Task<AiServerInfo?> ServerInfoAsync(Qodalis.Server.Tools.IQdTools tools, AiCaller caller)
    {
        var result = await tools.CallAsync(caller.ToPrincipal(), "server_info", new JsonObject());
        var info = result.Structured ?? JsonNode.Parse(result.Text) as JsonObject;
        if (info is null) return null;
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return new AiServerInfo(Str(info["name"]) is { Length: > 0 } name ? name : AiServerInfo.None.Name, Str(info["version"]) ?? "",
            AiInstructions.PluginsOf(info));
    }

    /// <summary>The streams of the turns that run get <c>restarting</c> and end, the turns stop their provider calls, give the tool calls the grace and leave <c>restarting</c>; then nothing of the plugin runs. Once.</summary>
    public Task ShutdownAsync()
    {
        lock (_sync) return _shutdown ??= RunShutdownAsync();
    }

    private async Task RunShutdownAsync()
    {
        _cleanup?.Dispose();
        try
        {
            // The lease halts the runner (the turns become restarting for the next copy, each writing its restarting event)
            if (_lease is not null) await _lease.ShutdownAsync();
        }
        finally
        {
            // Then the streams read once more and end: they carry restarting to their clients, and no open stream keeps the host from stopping
            streams.CloseAll();
            if (service.Runner is { } runner) await runner.DisposeAsync();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _started?.Dispose();
        _stopping?.Dispose();
        await ShutdownAsync();
    }
}

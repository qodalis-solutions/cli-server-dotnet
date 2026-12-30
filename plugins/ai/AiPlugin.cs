using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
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
    public IReadOnlyList<string>? Provides => ["ai"];

    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["databases"] = "*", ["users"] = "*" };

    /// <summary>The permissions of the plugin (group "AI assistant").</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> Permissions =
    [
        ("ai:use", "Talk to the assistant: it calls the server's tools as you, with your approval for changes"),
        ("ai:admin", "See the usage of every account and the assistant's conversations of others"),
        ("ai:audit", "Read the audit of the assistant's tool calls"),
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
                Key = "effort", Group = "Model", Label = "Effort", Type = QdConfigEntryTypes.Enum, Default = "medium", Validation = new QdConfigValidation { Options = ["low", "medium", "high"] },
                Description = "How much a reasoning model thinks (ignored by a model that does not reason)",
                Validate = v => read is not null && read().Find(read().Current) is { Capabilities.Reasoning: false } && QdConfigValues.AsString(v) != "medium"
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
        context.Builder.AddChoiceProvider(AiModelChoices.ProviderId, _ => AiModelChoices.ListAsync(service.Settings, providers, context.Connections.ForSetting("connection")), new QdChoiceProviderOptions { Replace = true });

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
        context.Services.AddSingleton(service);
        context.Services.AddSingleton<IQdAttentionProvider>(sp => new AiAttentionProvider(service));
        context.Services.AddSingleton<IHostedService>(sp => new AiHost(service, sp, context.Connections, context.Logger));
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

/// <summary>Starts the plugin with the host: chooses the store (the database the setting names, else memory) and prepares it.</summary>
internal sealed class AiHost(AiService service, IServiceProvider services, Qodalis.Server.Connections.QdPluginConnections connections, ILogger logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = service.Settings;
        IAiStore store = new AiMemoryStore();
        if (settings.Database.Length > 0)
        {
            var runner = services.GetService<QdDatabases>()?.Database(settings.Database);
            if (runner is null) logger.LogWarning("ai: the database {Database} is not available: the conversations are kept in memory", settings.Database);
            else
            {
                var sql = new AiSqlStore(runner);
                await sql.ReadyAsync();
                store = sql;
            }
        }
        await store.ReadyAsync();
        service.SetStore(store);
        // The tool service exists from the start of the host (not while the plugin registers)
        var tools = services.GetService<Qodalis.Server.Tools.IQdTools>();
        if (tools is null)
        {
            logger.LogWarning("ai: the tool service is not available: the assistant cannot run turns");
            return;
        }
        var bus = services.GetService<Qodalis.Server.Abstractions.Events.IQdEventBus>();
        var shellRunner = services.GetService<Qodalis.Server.Services.QdShellRunner>();
        var lease = new AiLease(store, () => DateTimeOffset.UtcNow, null, () => service.Settings.RetentionDays, logger);
        var turns = new AiTurnRunner(new AiTurnDeps
        {
            Store = store, Tools = tools, Providers = service.Providers, Settings = () => service.Settings, Connection = () => connections.ForSetting("connection"), Logger = logger,
            Bus = bus, Lease = lease, Shell = shellRunner is null ? null : new AiShellAdapter(shellRunner), Identity = new AiIdentity(
                () => new AiCaller { UserId = "anonymous", UserName = "Anonymous", Permissions = ["*"] }, () => DateTimeOffset.UtcNow, () => services.GetService<Qodalis.Server.Security.IQdAuthBridge>(),
                () => services.GetService<Qodalis.Server.Security.IQdAuthBridge>() is not null || (services.GetService<Qodalis.Server.Security.QdServerOptions>()?.RequireAuthentication ?? false)),
        });
        service.SetRunner(turns);
        _lease = lease;
        if (bus is not null) _cleanup = AiUserCleanup.Subscribe(bus, store, logger);
        lease.Start();
    }

    private AiLease? _lease;
    private IDisposable? _cleanup;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cleanup?.Dispose();
        // The lease halts the runner (the turns become restarting for the next copy), then nothing of it runs
        if (_lease is not null) await _lease.ShutdownAsync();
        if (service.Runner is { } runner) await runner.DisposeAsync();
    }
}

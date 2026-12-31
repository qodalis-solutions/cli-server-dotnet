using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tools;

/// <summary>
/// The tool service (<see cref="IQdTools"/>): the one place that lists, finds, checks, classifies, previews and calls the tools of every
/// <see cref="IMcpToolProvider"/> for a caller. The MCP endpoint (<see cref="QdMcpServer"/>) keeps JSON-RPC and its own filters
/// (<c>Tools</c>, <c>Exclude</c>, <c>ReadOnly</c>, the shell, the bearer token) and runs every lookup, permission check and call through it.
/// </summary>
public sealed class QdTools : IQdTools
{
    /// <summary>The plugin service name of the tool service.</summary>
    public const string PluginService = "tools";

    private readonly ICliCommandRegistry _registry;
    private readonly IQdServerInfoService _serverInfo;
    private readonly QdServerOptions _serverOptions;
    private readonly ILogger<QdTools> _logger;
    private readonly IServiceProvider _services;
    private readonly Lazy<IReadOnlyList<IMcpToolProvider>> _providersLazy;
    private IReadOnlyList<IMcpToolProvider> _providers => _providersLazy.Value;
    private readonly ConcurrentDictionary<string, byte> _warnedCollisions = new();

    /// <summary>Initializes a new instance of <see cref="QdTools"/>.</summary>
    public QdTools(
        ICliCommandRegistry registry,
        ICliCommandExecutorService executor,
        IQdServerInfoService serverInfo,
        QdServerOptions serverOptions,
        ILogger<QdTools> logger,
        IServiceProvider services,
        IEnumerable<IMcpToolProvider> providers)
    {
        _registry = registry;
        _serverInfo = serverInfo;
        _serverOptions = serverOptions;
        _logger = logger;
        _services = services;

        // Built on first use, not here: the host creates the tool service at startup, and resolving the data explorer registry then would build it
        // before the plugins' settings and connections are ready (their sources would be left out for good)
        _providersLazy = new Lazy<IReadOnlyList<IMcpToolProvider>>(() =>
        {
            // Order = collision priority: built-in feature tools, then plugin providers (registration order), then command tools.
            var list = new List<IMcpToolProvider>
            {
                new ServerInfoProvider(this),
                new FileSystemMcpToolProvider(services.GetService<Qodalis.Server.FileSystem.FileService>(),
                    enabled: services.GetService<FileSystemOptions>() != null, logger),
                new DataExplorerMcpToolProvider(services.GetRequiredService<IDataExplorerRegistry>(),
                    services.GetRequiredService<IDataExplorerExecutorService>(),
                    services.GetService<IDataExplorerWorkbench>(),
                    services.GetService<DataExplorerSavedQueryHost>(),
                    services.GetService<DataExplorerSchemaCache>()),
            };
            list.AddRange(providers);
            list.Add(new CommandsMcpToolProvider(registry, executor, logger));
            return list;
        });
    }

    /// <summary>A tool with the name of the provider that supplies it.</summary>
    public sealed record Entry(McpToolDefinition Tool, string Provider);

    // -- what a caller sees ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every tool of every provider (before visibility filtering), with the providers' feature names. On a name collision the first tool wins
    /// (a warning is logged once per name).
    /// </summary>
    public async Task<(List<Entry> Entries, List<string> Features)> CollectEntriesAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var entries = new List<Entry>();
        var features = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in _providers)
        {
            IReadOnlyList<McpToolDefinition> provided;
            try
            {
                provided = await provider.GetToolsAsync(context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("MCP tool provider {Provider} failed: {Failure}", provider.GetType().Name, QdLogSafe.Failure(ex));
                continue;
            }

            if (provided.Count > 0 && provider.Feature != null && !features.Contains(provider.Feature))
                features.Add(provider.Feature);
            foreach (var tool in provided)
            {
                if (names.Add(tool.Name)) entries.Add(new Entry(tool, provider.Name));
                else if (_warnedCollisions.TryAdd(tool.Name, 0))
                    _logger.LogWarning("MCP tool name collision: '{Tool}' from {Provider} is skipped (the first one wins)",
                        tool.Name, provider.GetType().Name);
            }
        }
        return (entries, features);
    }

    /// <summary>Like <see cref="CollectEntriesAsync"/>, the tools only.</summary>
    public async Task<(List<McpToolDefinition> Tools, List<string> Features)> CollectToolsAsync(McpToolContext context,
        CancellationToken cancellationToken)
    {
        var (entries, features) = await CollectEntriesAsync(context, cancellationToken);
        return (entries.Select(e => e.Tool).ToList(), features);
    }

    /// <summary>
    /// The tools the caller may use: covered by the caller's permissions (a caller who is not signed in: on a server without authentication,
    /// every tool but those that install plugins or change settings, see <see cref="CliCommandPermissions.SignInRequired"/>; on a protected one, none).
    /// </summary>
    public async Task<List<Entry>> VisibleEntriesAsync(McpToolContext context, CancellationToken cancellationToken) =>
        (await CollectEntriesAsync(context, cancellationToken)).Entries.Where(e => IsVisible(e.Tool, context.Principal)).ToList();

    private bool IsVisible(McpToolDefinition tool, QdPrincipal? principal)
    {
        if (principal == null)
        {
            // Without sign-in: nothing on a protected server; on an unprotected one all but installing and changing settings
            return !_serverOptions.RequireAuthentication &&
                   CliCommandPermissions.RefusedAnonymously(_serverOptions, tool.RequiredPermissions).Count == 0;
        }
        return CliCommandPermissions.Missing(principal, tool.RequiredPermissions).Count == 0;
    }

    private async Task<Entry> FindAsync(McpToolContext context, string name, CancellationToken cancellationToken) =>
        (await VisibleEntriesAsync(context, cancellationToken)).FirstOrDefault(e => e.Tool.Name == name)
        ?? throw new QdToolNotFoundException(name);

    private static QdToolInfo InfoOf(Entry entry) => new(entry.Tool.Name, entry.Tool.Description, entry.Tool.InputSchema,
        entry.Tool.RequiredPermissions, entry.Tool.Annotations, entry.Provider, entry.Tool.PreviewAsync != null);

    // The context a tool sees: the request's caller on the MCP endpoint (as it always did); in process, the caller only when an authentication
    // provider protects the server, so an unprotected server's tool never gets a caller's auth
    private McpToolContext ContextOf(QdPrincipal? caller, HttpContext? http = null) =>
        new(http != null || _serverOptions.RequireAuthentication ? caller : null, http?.RequestServices ?? _services, http);

    // -- the public service ------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<QdToolInfo>> ListAsync(QdPrincipal? caller, bool readOnly = false, CancellationToken cancellationToken = default) =>
        (await VisibleEntriesAsync(ContextOf(caller), cancellationToken))
        .Where(e => !readOnly || e.Tool.Annotations?.ReadOnlyHint == true)
        .Select(InfoOf).ToList();

    /// <inheritdoc />
    public async Task<QdToolInfo?> GetAsync(QdPrincipal? caller, string name, CancellationToken cancellationToken = default)
    {
        var entry = (await VisibleEntriesAsync(ContextOf(caller), cancellationToken)).FirstOrDefault(e => e.Tool.Name == name);
        return entry == null ? null : InfoOf(entry);
    }

    /// <inheritdoc />
    public async Task<QdToolClass> ClassifyAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default)
    {
        var context = ContextOf(caller);
        var tool = (await FindAsync(context, name, cancellationToken)).Tool;
        return await RunAsAsync(caller, null, null, () => ClassOfAsync(tool, args, context, cancellationToken));
    }

    /// <summary>The class of a call: the tool's own classify, else its annotations (destructive, read-only, otherwise a change).</summary>
    public static async Task<QdToolClass> ClassOfAsync(McpToolDefinition tool, JsonObject args, McpToolContext context, CancellationToken cancellationToken)
    {
        if (tool.ClassifyAsync != null) return await tool.ClassifyAsync(args, context, cancellationToken);
        return ClassOf(tool.Annotations);
    }

    /// <summary>The class the annotations say.</summary>
    public static QdToolClass ClassOf(McpToolAnnotations? annotations) =>
        annotations?.DestructiveHint == true ? QdToolClass.Destructive
        : annotations?.ReadOnlyHint == true ? QdToolClass.Read
        : QdToolClass.Change;

    /// <inheritdoc />
    public async Task<string?> ValidateAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default) =>
        McpSchema.Validate((await FindAsync(ContextOf(caller), name, cancellationToken)).Tool.InputSchema, args);

    /// <inheritdoc />
    public async Task<QdToolPreview?> PreviewAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default)
    {
        var context = ContextOf(caller);
        var tool = (await FindAsync(context, name, cancellationToken)).Tool;
        if (tool.PreviewAsync == null) return null;
        return await RunAsAsync(caller, null, null, () => tool.PreviewAsync(args, context, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<McpToolResult> CallAsync(QdPrincipal? caller, string name, JsonObject args, QdToolCallOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var http = options?.HttpContext;
        // The tool sees the caller with the origin on it (a flow caller stays one); with no caller, only the origin travels
        var acting = caller != null && options?.Origin != null ? caller.WithOrigin(options.Origin) : caller;
        var context = ContextOf(acting, http);
        var tool = (await FindAsync(ContextOf(caller, http), name, cancellationToken)).Tool;
        var invalid = McpSchema.Validate(tool.InputSchema, args);
        if (invalid != null) return McpToolResult.Error($"Invalid arguments for tool {name}: {invalid}");
        try
        {
            return await RunAsAsync(caller, options?.Origin, http, () => tool.CallAsync(args, context, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("MCP tool {Tool} failed: {Failure}", name, QdLogSafe.Failure(ex));
            return McpToolResult.Error($"Error executing command: {ex.Message}");
        }
    }

    // The tool runs as the caller (ambient, for code that has no request) and with the origin; an HTTP request carries its own caller
    private static async Task<T> RunAsAsync<T>(QdPrincipal? caller, QdToolOrigin? origin, HttpContext? http, Func<Task<T>> run)
    {
        using var callerScope = http == null && caller != null ? QdCallerScope.Begin(origin != null ? caller.WithOrigin(origin) : caller) : null;
        using var originScope = http == null && caller == null && origin != null ? QdToolOriginScope.Begin(origin) : null;
        return await run();
    }

    // -- the server_info tool ----------------------------------------------------------------------------------------------------

    /// <summary>The <c>server_info</c> tool: version, capabilities, enabled features, loaded plugins, registered command names.</summary>
    private sealed class ServerInfoProvider(QdTools tools) : IMcpToolProvider
    {
        public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpToolDefinition>>(
            [
                new McpToolDefinition
                {
                    Name = "server_info",
                    Description = "Show the server version, capabilities, enabled features, loaded plugins and registered commands",
                    InputSchema = McpSchema.Object(),
                    Annotations = McpToolAnnotations.ReadOnly,
                    CallAsync = tools.ServerInfoAsync,
                },
            ]);
    }

    /// <summary>The ids of the server plugins that are loaded (code, installed and wired-in ones; a plugin that waits for settings or dependencies is not), without duplicates, ordinal order.</summary>
    private IEnumerable<string> LoadedPlugins() =>
        (_services.GetService<QdServerPlugins>()?.States() ?? [])
            .Where(s => s.Status == QdServerPluginStatuses.Loaded).Select(s => s.Name)
            // the plugins a host wires in code (the Add* extensions): installed packages that carry no server-plugin status
            .Concat((_services.GetService<QdInstalledPlugins>()?.All ?? []).Where(p => string.IsNullOrEmpty(p.Status)).Select(p => p.Id))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    private async Task<McpToolResult> ServerInfoAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var (_, features) = await CollectToolsAsync(context, ct);
        if (_serverOptions.EnableShell) features.Add("shell");
        if (_serverOptions.RequireAuthentication) features.Add("authentication");
        features.Insert(0, "mcp");

        var structured = new JsonObject
        {
            ["name"] = QdMcpServer.ServerName,
            ["version"] = QdMcpServer.PackageVersion,
            ["capabilities"] = JsonSerializer.SerializeToNode(_serverInfo.GetCapabilities(), _serverInfo.GetCapabilities().GetType(), McpJson.Options),
            ["features"] = new JsonArray(features.Select(f => (JsonNode)f).ToArray()),
            ["plugins"] = new JsonArray(LoadedPlugins().Select(f => (JsonNode)f).ToArray()),
            ["commands"] = new JsonArray(_registry.Processors.Select(p => (JsonNode)p.Command).ToArray()),
        };
        return McpToolResult.Ok(McpJson.Pretty(structured), structured);
    }
}

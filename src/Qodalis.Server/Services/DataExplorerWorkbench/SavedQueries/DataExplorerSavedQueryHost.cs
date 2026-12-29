using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>
/// What the data explorer plugin's entry says about the saved queries: how they are kept (<c>auto</c>, <c>memory</c>,
/// <c>json</c> or <c>off</c>) and the directory of the JSON file. Read when the store is first used (the settings load
/// after the services are registered).
/// </summary>
public sealed class DataExplorerSavedQueryChoice
{
    /// <summary>Gets the setting <c>savedQueries</c>: <c>auto</c>, <c>memory</c>, <c>json</c> or <c>off</c>.</summary>
    public required Func<string> Mode { get; init; }

    /// <summary>Gets the plugin's data directory, where <c>saved-queries.json</c> lives.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Gets the logger.</summary>
    public ILogger? Logger { get; init; }
}

/// <summary>
/// Gives the routes the saved query store and its service. A store registered in the services (the EF Core package's)
/// wins over the plugin entry's choice (a JSON file in the plugin's data directory, or memory); the setting <c>off</c>
/// turns saved queries off. Without the entry and without a registered store there are none: the routes answer 404 and
/// the sources say <c>savedQueries: false</c>. Read on every request, because the plugin that owns the choice may load
/// after the routes are mapped.
/// </summary>
public sealed class DataExplorerSavedQueryHost(IServiceProvider services)
{
    private readonly object _gate = new();
    private IDataExplorerSavedQueryStore? _chosen;
    private DataExplorerSavedQueryService? _service;

    /// <summary>The store, or <c>null</c> when the server keeps no saved queries.</summary>
    public IDataExplorerSavedQueryStore? Store
    {
        get
        {
            var choice = services.GetService<DataExplorerSavedQueryChoice>();
            var mode = choice?.Mode().Trim().ToLowerInvariant() ?? "auto";
            if (mode == "off") return null;
            var registered = services.GetService<IDataExplorerSavedQueryStore>();
            if (mode == "database") return registered ?? throw new InvalidOperationException(NoDatabaseStore);
            // auto: a registered store (the EF Core package) wins; memory and json are explicit choices
            if (mode == "auto" && registered != null) return registered;
            if (choice == null) return registered;
            lock (_gate)
            {
                return _chosen ??= mode == "memory"
                    ? new MemoryDataExplorerSavedQueryStore(services.GetService<TimeProvider>())
                    : new JsonDataExplorerSavedQueryStore(Path.Combine(choice.DataDirectory, "saved-queries.json"), choice.Logger, services.GetService<TimeProvider>());
            }
        }
    }

    /// <summary>The startup error of the setting <c>savedQueries = database</c> without a registered database store.</summary>
    public const string NoDatabaseStore =
        "The data explorer setting savedQueries is \"database\", but no database store is registered. Add the NuGet package Qodalis.Server.Plugin.DataExplorer.EfCore and call cli.AddDataExplorerEfCore(...), or set savedQueries to auto, json, memory or off.";

    /// <summary>Checks the setting against what is registered; called when the server starts (<c>UseQd()</c>).</summary>
    /// <exception cref="InvalidOperationException">The setting is <c>database</c> and no store is registered.</exception>
    public void Validate() => _ = Store;

    /// <summary>The service over <see cref="Store"/>, or <c>null</c> without a store.</summary>
    public DataExplorerSavedQueryService? Service
    {
        get
        {
            var store = Store;
            if (store == null) return null;
            lock (_gate)
            {
                if (_service == null || !ReferenceEquals(_service.Store, store))
                {
                    var registry = services.GetRequiredService<IDataExplorerRegistry>();
                    _service = new DataExplorerSavedQueryService(
                        store,
                        caller => SourceViews(registry, caller),
                        services,
                        services.GetService<TimeProvider>(),
                        services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.DataExplorer.SavedQueries"));
                }
                return _service;
            }
        }
    }

    /// <summary>The capabilities the sources report about saved queries for a caller.</summary>
    public DataExplorerCapabilityExtras ExtrasFor(DataExplorerCaller? caller)
    {
        var has = Store != null;
        return new DataExplorerCapabilityExtras(has, has && DataExplorerSavedQueryService.CanManage(caller));
    }

    /// <summary>The sources as the service sees them: all registered, each marked usable by the caller's permissions.</summary>
    public static IReadOnlyList<DataExplorerSavedQuerySourceView> SourceViews(IDataExplorerRegistry registry, DataExplorerCaller? caller) =>
        registry.Names()
            .Select(name => registry.Get(name))
            .OfType<(IDataExplorerProvider Provider, DataExplorerProviderOptions Options)>()
            .Select(e => new DataExplorerSavedQuerySourceView(e.Options.Name, JsonNamingPolicy.CamelCase.ConvertName(e.Options.Language.ToString()), DataExplorerPolicy.CanUseSource(e.Options, caller)))
            .ToList();
}

/// <summary>Checks the saved queries setting against what is registered when the host starts, so a wrong setting stops the server at startup.</summary>
internal sealed class DataExplorerSavedQueryValidator(DataExplorerSavedQueryHost host) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        host.Validate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

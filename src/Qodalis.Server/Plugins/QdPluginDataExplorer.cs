using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugins;

/// <summary>What a data explorer source plugin is: its defaults and how it builds its provider.</summary>
public sealed class QdDataExplorerSourceSpec
{
    /// <summary>The default source name (<c>postgres</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The default description (<c>PostgreSQL database</c>).</summary>
    public required string Description { get; init; }

    public DataExplorerLanguage Language { get; init; } = DataExplorerLanguage.Sql;

    /// <summary>The SQL dialect of a <c>sql</c> source whose database is known (what a query builder or report compiles to).</summary>
    public DataExplorerDialect? Dialect { get; init; }

    public DataExplorerOutputFormat OutputFormat { get; init; } = DataExplorerOutputFormat.Table;

    /// <summary>The settings besides name, description, readOnly, timeoutMs and maxRows (the connection, ...).</summary>
    public required IReadOnlyList<QdConfigSettingDefinition> Connection { get; init; }

    /// <summary>The provider from the settings (called once they are all set).</summary>
    public required Func<QdStoredConfigProvider, IDataExplorerProvider> Create { get; init; }
}

public static class QdPluginDataExplorerExtensions
{
    /// <summary>The settings every data explorer source has around its connection settings.</summary>
    public static List<QdConfigSettingDefinition> SourceSettings(QdDataExplorerSourceSpec spec) =>
    [
        new()
        {
            Key = "name", Label = "Source name", Description = "Shown in the data explorer", Type = QdConfigEntryTypes.String, Default = spec.Name,
            RequiresRestart = true, Validation = new QdConfigValidation { Required = true, Pattern = "^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$" },
        },
        new() { Key = "description", Label = "Description", Type = QdConfigEntryTypes.String, Default = spec.Description, RequiresRestart = true },
        .. spec.Connection,
        new() { Key = "readOnly", Label = "Read-only", Description = "Queries may only read", Type = QdConfigEntryTypes.Boolean, Default = true, RequiresRestart = true },
        new()
        {
            Key = "timeoutMs", Label = "Timeout (ms)", Type = QdConfigEntryTypes.Number, Default = 30000, RequiresRestart = true,
            Validation = new QdConfigValidation { Min = 1000, Max = 600000 },
        },
        new()
        {
            Key = "maxRows", Label = "Rows at most", Type = QdConfigEntryTypes.Number, Default = 1000, RequiresRestart = true,
            Validation = new QdConfigValidation { Min = 1, Max = 100000 },
        },
    ];

    /// <summary>
    /// Adds one data explorer source from its settings: built when the data explorer is first used, left out while a
    /// required setting is missing (the plugin is then <c>needs-configuration</c>); a change applies after a restart.
    /// </summary>
    public static QdStoredConfigProvider AddDataExplorerSource(this QdPluginContext context, string title, string description, QdDataExplorerSourceSpec spec)
    {
        var settings = context.Settings(new QdPluginSettingsOptions { Title = title, Description = description, Settings = SourceSettings(spec) });
        context.Builder.AddDataExplorerProvider(() =>
        {
            if (settings.Missing().Count > 0) return null;
            var options = new DataExplorerProviderOptions
            {
                Name = settings.Text("name") is { Length: > 0 } name ? name : spec.Name,
                Description = settings.Text("description") is { Length: > 0 } text ? text : spec.Description,
                Language = spec.Language,
                Dialect = spec.Dialect,
                DefaultOutputFormat = spec.OutputFormat,
                ReadOnly = settings.Flag("readOnly", true),
                Timeout = (int)settings.Number("timeoutMs", 30000),
                MaxRows = (int)settings.Number("maxRows", 1000),
            };
            return (spec.Create(settings), options);
        });
        return settings;
    }
}

/// <summary>
/// The data explorer's entry (<c>qd.AddPlugin&lt;DataExplorerPluginEntry&gt;(new { forceReadOnly = true })</c>). The data
/// explorer itself is part of the server; this entry sets the rules every source added after it follows (it loads at
/// <see cref="QdPluginOrder.Core"/>, before the sources at <see cref="QdPluginOrder.Source"/>): read-only for all, a row
/// cap, a rate limit for sources without their own. It also keeps the saved queries (a JSON file in its data directory, memory,
/// or the database of <c>Qodalis.Server.Plugin.DataExplorer.EfCore</c>). Read when the data explorer is first used (a restart applies a change).
/// </summary>
[QdPlugin(typeof(DataExplorerPluginEntry), Id = "data-explorer", Order = QdPluginOrder.Core)]
public sealed class DataExplorerPluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new() { Key = "forceReadOnly", Label = "Read-only for all", Description = "Every source may only read, whatever its own setting", Type = QdConfigEntryTypes.Boolean, Default = false, RequiresRestart = true },
        new()
        {
            Key = "maxRows", Unit = "rows", Label = "Rows at most", Description = "The most rows any source returns; 0: each source its own", Type = QdConfigEntryTypes.Number,
            Default = 0, RequiresRestart = true, Validation = new QdConfigValidation { Min = 0, Max = 1_000_000 },
        },
        new()
        {
            Key = "rateLimitQueries", Unit = "queries", Label = "Queries per window", Description = "Per caller and source, for sources without their own limit; 0: none",
            Type = QdConfigEntryTypes.Number, Default = 0, RequiresRestart = true, Validation = new QdConfigValidation { Min = 0 },
        },
        new()
        {
            Key = "rateLimitWindowSeconds", Unit = "seconds", Label = "Window (seconds)", Type = QdConfigEntryTypes.Number, Default = 60, RequiresRestart = true,
            Validation = new QdConfigValidation { Min = 1, Max = 86400 },
        },
        new()
        {
            Key = "confirmationSecret", Label = "Confirmation secret", Type = QdConfigEntryTypes.Secret, Default = string.Empty, Sensitive = true, RequiresRestart = true,
            Description = "Signs the tokens that confirm a write. Several server instances behind a load balancer must all have the same value; empty: a key made when the process starts (a restart means confirming again)",
        },
        new()
        {
            Key = "savedQueries", Label = "Saved queries",
            Description = "Where saved queries are kept: auto (a database when the EF Core package of the data explorer is added, else a file in the plugin data directory), memory, json, database (needs the EF Core package: the server refuses to start without it), or off (no saved queries)",
            Type = QdConfigEntryTypes.Enum, Default = "auto", RequiresRestart = true,
            Validation = new QdConfigValidation { Options = ["auto", "memory", "json", "database", "off"] },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions { Title = "Data explorer", Description = "Rules every data explorer source follows", Settings = [.. Settings] });
        // The saved queries: a JSON file in the plugin's data directory, or memory (a store registered by the EF Core package wins)
        context.Services.AddSingleton(new DataExplorerSavedQueryChoice
        {
            Mode = () => settings.Text("savedQueries") is { Length: > 0 } mode ? mode : "auto",
            DataDirectory = context.DataDir,
            Logger = context.Logger,
        });
        // Signs the write confirmation tokens (read on every use: the settings may load after the executor exists)
        context.Services.AddSingleton(new DataExplorerConfirmationSecret { Secret = () => settings.Text("confirmationSecret") });
        context.Services.AddSingleton(new DataExplorerSourcePolicy
        {
            After = context.Builder.DataExplorerSourceCount,
            ForceReadOnly = () => settings.Flag("forceReadOnly", false),
            MaxRows = () => (int)settings.Number("maxRows", 0),
            RateLimit = () => (int)settings.Number("rateLimitQueries", 0) is var queries and > 0
                ? new DataExplorerRateLimit { MaxQueries = queries, WindowSeconds = Math.Max(1, (int)settings.Number("rateLimitWindowSeconds", 60)) }
                : null,
        });
    }
}

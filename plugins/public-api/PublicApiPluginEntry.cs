using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.PublicApi.PublicApiPluginEntry), Id = "public-api")]

namespace Qodalis.Server.Plugin.PublicApi;

/// <summary>
/// The public-api plugin from the Console (or <c>qd.AddPlugin&lt;PublicApiPluginEntry&gt;(new { requestsPerDay = 1000 })</c>):
/// the guard of the host's public routes (tokens of the users plugin, per-account quotas), usage counters, and the
/// OpenAPI document (<c>public</c>, added when the host has none) with Swagger UI at <c>basePath</c>. Needs the users
/// plugin (it authenticates the tokens): without it, it is <c>needs-configuration</c>. Settings are read while the
/// server starts.
/// </summary>
public sealed class PublicApiPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// The users plugin is optional (the host may add it in code; without it, this plugin needs configuration): loaded
    /// first when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["users"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "basePath", Label = "Path", Description = "Where the OpenAPI document and Swagger UI are served", Type = QdConfigEntryTypes.String,
            Default = "/qd/api", RequiresRestart = true, Validation = new QdConfigValidation { Required = true, Pattern = "^(/[A-Za-z0-9._~-]+)+$" },
        },
        new() { Key = "title", Label = "Title", Type = QdConfigEntryTypes.String, Default = "API reference", RequiresRestart = true, Validation = new QdConfigValidation { Required = true, Max = 100 } },
        new() { Key = "serverUrl", Label = "Server URL", Description = "The document's servers URL; empty: the request's", Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true },
        new() { Key = "requestsPerDay", Label = "Requests per day", Description = "Per account; 0: unlimited", Type = QdConfigEntryTypes.Number, Default = 0, RequiresRestart = true, Validation = new QdConfigValidation { Min = 0 } },
        new() { Key = "requestsPerMinute", Label = "Requests per minute", Description = "Per account; 0: unlimited", Type = QdConfigEntryTypes.Number, Default = 0, RequiresRestart = true, Validation = new QdConfigValidation { Min = 0 } },
        new() { Key = "usageRetentionDays", Label = "Usage kept (days)", Type = QdConfigEntryTypes.Number, Default = 31, RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 3660 } },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "Public API", Description = "The guard, quotas and reference of the host's public API", Settings = [.. Settings],
        });
        if (!context.Services.Any(d => d.ServiceType == typeof(UsersModuleOptions)))
        {
            context.NeedsConfiguration("users plugin");
            return;
        }
        long? Limit(string key) => settings.Number(key, 0) is var n and > 0 ? (long)n : null;
        var quota = new PublicApiQuota(Limit("requestsPerDay"), Limit("requestsPerMinute"));
        var documentName = "public";
        context.Builder.AddPublicApi(o =>
        {
            o.BasePath = settings.Text("basePath") is { Length: > 0 } path ? path : o.BasePath;
            o.Title = settings.Text("title") is { Length: > 0 } title ? title : o.Title;
            o.ServerUrl = settings.Text("serverUrl") is { Length: > 0 } url ? url : null;
            o.UsageRetentionDays = (int)settings.Number("usageRetentionDays", 31);
            o.UseQuotaResolver((_, _, _) => ValueTask.FromResult(quota));
            documentName = o.DocumentName;
        });
        if (!context.Services.Any(d => d.ServiceKey is string key && key == documentName.ToLowerInvariant()
                && d.ServiceType.Name.Contains("OpenApi", StringComparison.Ordinal)))
            context.Services.AddOpenApi(documentName);
        context.Services.AddTransient<IStartupFilter, PublicApiStartupFilter>();
    }

    private sealed class PublicApiStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseQodalisPublicApi();
            next(app);
        };
    }
}

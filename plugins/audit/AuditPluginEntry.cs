using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Audit.AuditPluginEntry), Id = "audit")]

namespace Qodalis.Server.Plugin.Audit;

/// <summary>
/// The audit plugin installed from the Console (or <c>qd.AddPlugin&lt;AuditPluginEntry&gt;(new { maxEntries = 5000 })</c>):
/// the audit log (<c>/api/v1/qd/audit</c>) and the Console's Audit page, kept in memory with its size a setting
/// (read when the log is first used: a restart applies a change). A store the host set is kept.
/// </summary>
public sealed class AuditPluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (the marketplace's <c>config</c>; code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "maxEntries", Label = "Entries kept", Description = "The oldest are dropped beyond it", Type = QdConfigEntryTypes.Number,
            Default = InMemoryAuditStore.DefaultMaxEntries, RequiresRestart = true, Validation = new QdConfigValidation { Min = 100, Max = 1_000_000 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions
        {
            Title = "Audit", Description = "The audit log, kept in memory", Settings = [.. Settings],
        });
        context.Services.TryAddSingleton<IAuditStore>(_ =>
            new InMemoryAuditStore(double.TryParse(settings.GetValue("settings", "maxEntries")?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var max) ? (int)max : InMemoryAuditStore.DefaultMaxEntries));
        context.Builder.AddAudit();
    }
}

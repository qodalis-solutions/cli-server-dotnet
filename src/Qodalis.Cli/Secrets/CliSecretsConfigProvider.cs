using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Secrets;

/// <summary>The live values the vault reads (<c>secrets.keepVersions</c>, <c>secrets.dueSoonDays</c>); the provider's <c>Apply</c> updates them.</summary>
public sealed class CliSecretLiveSettings
{
    public const int DefaultKeepVersions = 10;
    public const double DefaultDueSoonDays = 14;

    private int _keepVersions = DefaultKeepVersions;
    private double _dueSoonDays = DefaultDueSoonDays;
    private string _environments = CliSecretEnvironments.Default;

    public int KeepVersions { get => Volatile.Read(ref _keepVersions); set => Volatile.Write(ref _keepVersions, value); }
    public double DueSoonDays { get => Volatile.Read(ref _dueSoonDays); set => Volatile.Write(ref _dueSoonDays, value); }

    /// <summary>The environments a secret can have a value for (spec 1b.6), comma separated.</summary>
    public string Environments { get => Volatile.Read(ref _environments); set => Volatile.Write(ref _environments, value); }
}

/// <c>secrets</c>: how many replaced versions a secret keeps and how early a secret counts as due soon (spec 1b.2, 1b.3).
public static class CliSecretsConfigProvider
{
    private static double? Number(JsonNode? value) => value is JsonValue v && v.TryGetValue<double>(out var d) ? d : value is JsonValue l && l.TryGetValue<long>(out var n) ? n : null;

    public static CliStoredConfigProvider Create(CliSecretLiveSettings live) => new(new CliStoredConfigProviderOptions
    {
        Id = "secrets",
        Title = "Secrets",
        Description = "The secrets vault: version history and the expiry warning",
        Order = 35,
        Sections =
        [
            new CliConfigSectionDefinition
            {
                Id = "secrets",
                Title = "Secrets vault",
                Settings =
                [
                    new CliConfigSettingDefinition
                    {
                        Key = "keepVersions",
                        Label = "Versions kept",
                        Description = "How many replaced versions of a secret are kept, so it can be restored (0 keeps none; a lower number drops the oldest at the next change)",
                        Type = CliConfigEntryTypes.Number,
                        Default = JsonValue.Create(CliSecretLiveSettings.DefaultKeepVersions),
                        Validation = new CliConfigValidation { Min = 0, Max = 50 },
                        Unit = "versions",
                        Placeholder = "10",
                        Group = "History",
                        Apply = value => live.KeepVersions = Number(value) is { } d ? (int)d : CliSecretLiveSettings.DefaultKeepVersions,
                    },
                    new CliConfigSettingDefinition
                    {
                        Key = "dueSoonDays",
                        Label = "Warn before expiry",
                        Description = "A secret counts as \"due soon\" this many days before it expires or before its rotation is due",
                        Type = CliConfigEntryTypes.Number,
                        Default = JsonValue.Create(CliSecretLiveSettings.DefaultDueSoonDays),
                        Validation = new CliConfigValidation { Min = 0, Max = 365 },
                        Unit = "days",
                        Placeholder = "14",
                        Group = "Expiry",
                        Apply = value => live.DueSoonDays = Number(value) ?? CliSecretLiveSettings.DefaultDueSoonDays,
                    },
                    new CliConfigSettingDefinition
                    {
                        Key = "environments",
                        Label = "Environments",
                        Description = "The environments a secret can have its own value for (comma separated, lower case). The server runs in one of them (QCLI_ENVIRONMENT) and reads its value, else the base value",
                        Type = CliConfigEntryTypes.String,
                        Default = JsonValue.Create(CliSecretEnvironments.Default),
                        Placeholder = "dev, staging, prod",
                        Group = "Environments",
                        Apply = value => live.Environments = value is JsonValue v && v.TryGetValue<string>(out var text) ? text : CliSecretEnvironments.Default,
                    },
                ],
            },
        ],
    });
}

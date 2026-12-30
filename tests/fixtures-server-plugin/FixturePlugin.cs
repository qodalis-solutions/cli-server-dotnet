using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.TestFixture.FixturePluginEntry), Id = "fixture", Order = QdPluginOrder.Source)]

namespace Qodalis.Server.Plugin.TestFixture;

/// <summary>Seen by the tests in the server's services (a type of the plugin's own assembly).</summary>
public sealed class FixtureMarker(string source, string dataDir)
{
    public string Source { get; } = source;
    public string DataDir { get; } = dataDir;
}

/// <summary>
/// Registers <c>fixture-hello</c> and its settings (<c>greeting</c>, default Hello; <c>apiKey</c>, a required secret).
/// A file <c>fail</c> in its data directory makes it throw after adding a service (the loader must take it back); a
/// file <c>share</c> makes it share its folder's assemblies, as a database driver does.
/// </summary>
public sealed class FixturePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions
        {
            Title = "Fixture",
            Settings =
            [
                new QdConfigSettingDefinition { Key = "greeting", Type = QdConfigEntryTypes.String, Default = "Hello" },
                new QdConfigSettingDefinition { Key = "apiKey", Type = QdConfigEntryTypes.Secret, Required = true },
            ],
        });
        // A file `boot` makes it read a boot setting (`mode`) while it registers, as a plugin that chooses its backend does; `fixture-boot` says what it saw
        if (File.Exists(Path.Combine(context.DataDir, "boot")))
        {
            var boot = context.BootSettings(new QdPluginSettingsOptions
            {
                Id = "fixture-boot",
                Title = "Fixture boot",
                Settings = [new QdConfigSettingDefinition { Key = "mode", Type = QdConfigEntryTypes.String, Default = "none" }],
            });
            var seen = boot.GetValue("settings", "mode")?.ToString() ?? "?";
            context.Builder.AddProcessor(new FixtureBootProcessor(seen));
        }
        if (File.Exists(Path.Combine(context.DataDir, "share"))) context.ShareAssemblies();
        context.Services.AddSingleton(new FixtureMarker(context.Source, context.DataDir));
        if (File.Exists(Path.Combine(context.DataDir, "fail"))) throw new InvalidOperationException("fixture asked to fail");
        context.Logger.LogFixture();
        context.Builder.AddProcessor(new FixtureProcessor(() => settings.GetValue("settings", "greeting")?.ToString() ?? "?"));
    }
}

internal static class FixtureLog
{
    public static void LogFixture(this Microsoft.Extensions.Logging.ILogger logger) =>
        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "fixture registered");
}

public sealed class FixtureProcessor(Func<string> greeting) : CliCommandProcessor
{
    public override string Command { get; set; } = "fixture-hello";
    public override string Description { get; set; } = "Says hello from the fixture plugin";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult($"{greeting()} from {AssemblyLoadContext.GetLoadContext(GetType().Assembly)?.Name}");
}

public sealed class FixtureBootProcessor(string seen) : CliCommandProcessor
{
    public override string Command { get; set; } = "fixture-boot";
    public override string Description { get; set; } = "The boot setting the fixture read while it registered";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => Task.FromResult(seen);
}

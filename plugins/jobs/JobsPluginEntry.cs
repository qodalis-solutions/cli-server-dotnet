using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Definitions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Jobs.Definitions;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Jobs.JobsPluginEntry), Id = "jobs")]

namespace Qodalis.Cli.Plugin.Jobs;

/// <summary>
/// The jobs plugin from the Console (or <c>cli.AddPlugin&lt;JobsPluginEntry&gt;()</c>): the job scheduler, its API
/// (<c>/api/v1/qcli/jobs</c>), the <c>jobs_*</c> MCP tools and the Console's Jobs page, and jobs defined at runtime (the Console, API, terminal and files:
/// <c>/api/v1/qcli/jobs/definitions</c>). Its settings are its own <c>jobs</c> config provider (run history retention) and the provider
/// <c>jobs-definitions</c> (job files and HTTP hosts of runtime jobs). Jobs come from other plugins, the host's code, the Console and files; the definitions of runtime jobs are kept in
/// <c>&lt;dataDir&gt;/jobs/definitions.json</c> unless jobs-efcore sets a database; runs are kept in memory unless jobs-efcore (or the host) sets a storage.
/// </summary>
public sealed class JobsPluginEntry : ICliPluginEntry
{
    /// <summary>Its settings. The file settings apply without a restart.</summary>
    public static IReadOnlyList<CliConfigSettingDefinition> Settings => SettingsWith(null);

    /// <summary>The settings; a change of a definition setting calls <paramref name="definitionsChanged"/> (the job file sources are rebuilt).</summary>
    internal static IReadOnlyList<CliConfigSettingDefinition> SettingsWith(Action? definitionsChanged) =>
    [
        new()
        {
            Key = "definitionFiles", Group = "Definitions", Placeholder = "jobs/*.job.yaml", Label = "Definition files", Description = "Paths or globs (*, **) of *.job.yaml files, relative to the server data directory; jobs are reloaded when the files change",
            Type = CliConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new CliConfigValidation { Max = 100 }, Apply = _ => definitionsChanged?.Invoke(),
        },
        new()
        {
            Key = "definitionDirectory", Group = "Definitions", Placeholder = "jobs", Label = "Definition directory", Description = "A directory whose *.job.yaml files are jobs (relative to the server data directory); empty: none",
            Type = CliConfigEntryTypes.String, Default = "", Validation = new CliConfigValidation { Max = 500 }, Apply = _ => definitionsChanged?.Invoke(),
        },
        new()
        {
            Key = "httpAllowedHosts", Group = "Limits", Placeholder = "*.example.com", Label = "HTTP allowed hosts", Description = "Host names an HTTP job may call (entries may start with *.); empty: any public host",
            Type = CliConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(), Validation = new CliConfigValidation { Max = 100 },
        },
    ];

    public void Register(CliPluginContext context)
    {
        // A change of a definition setting rebuilds the sources made from the settings (the link is set once the plugin is built)
        JobDefinitionSettings? definitions = null;
        var settings = context.BootSettings(new CliPluginSettingsOptions
        {
            Id = "jobs-definitions", Title = "Job definitions", Description = "Jobs defined at runtime: job files and HTTP hosts", Settings = [.. SettingsWith(() => definitions?.Changed())],
        });
        // Paths are relative to the server's data directory, and a bad file never stops the server (FailOnError false)
        definitions = new JobDefinitionSettings(() =>
        {
            var files = settings.List("definitionFiles").ToList();
            var directory = settings.Text("definitionDirectory");
            var sources = new List<IDefinitionSource<FileItem>>();
            if (files.Count > 0) sources.Add(JobDefinitionSources.FromFiles(files, new JobFilesOptions { Id = "settings.files", Title = "definition files", FailOnError = false, BaseDir = context.ServerDataDir }));
            if (!string.IsNullOrWhiteSpace(directory))
                sources.Add(JobDefinitionSources.FromDirectory(Path.GetFullPath(directory.Trim(), context.ServerDataDir), new JobFilesOptions { Id = "settings.directory", Title = "definition directory", FailOnError = false, BaseDir = context.ServerDataDir }));
            return (System.Text.Json.JsonSerializer.Serialize(new object[] { files, directory }), sources);
        });
        context.Builder.ConfigureJobs(o =>
        {
            o.DataDir ??= context.ServerDataDir;
            o.HttpAllowedHosts ??= () => [.. settings.List("httpAllowedHosts")];
        });
        context.Builder.SetJobSettingsSources(definitions);
    }
}

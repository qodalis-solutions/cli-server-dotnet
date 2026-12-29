using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Plugin.Jobs.EfCore;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The jobs plugin entry and its settings, the permission <c>jobs:edit</c>, and runtime jobs on a database store.</summary>
public sealed class JobsPluginEntryTests
{
    private static readonly QdPrincipal System = JobDefinitionsService.SystemCaller;

    [Fact]
    public void TheEntrySettingsAreTheJobFilesAndTheHttpHosts_WithTheirDefaults()
    {
        var settings = JobsPluginEntry.Settings;
        Assert.Equal(["definitionFiles", "definitionDirectory", "httpAllowedHosts"], settings.Select(s => s.Key));
        Assert.Equal(QdConfigEntryTypes.StringList, settings[0].Type);
        Assert.Equal(QdConfigEntryTypes.String, settings[1].Type);
        Assert.Equal("[]", settings[0].Default!.ToJsonString());
        Assert.Equal("", settings[1].Default!.GetValue<string>());
        // there is no definition mode: a job file is always read-only
        Assert.DoesNotContain(settings, s => s.Key == "definitionMode");
    }

    [Fact]
    public async Task JobsEditIsInThePermissionCatalogInTheGroupJobs_NextToJobsReadAndJobsManage()
    {
        await using var h = await JobsHost.StartAsync();
        var catalog = h.Service<IQdPermissionCatalog>();
        var edit = catalog.Find("jobs:edit")!;
        Assert.Equal(("Jobs", "Create, edit and delete jobs defined at runtime"), (edit.Group, edit.Description));
        Assert.Equal("Jobs", catalog.Find("jobs:manage")!.Group);
        Assert.Equal("Jobs", catalog.Find("jobs:read")!.Group);
        // holding jobs:manage alone gains nothing: a definition is written with jobs:edit
        Assert.False(new QdPrincipal("u", "u", ["jobs:read", "jobs:manage"]).Can("jobs:edit"));
        Assert.True(new QdPrincipal("a", "admin", ["*"]).Can("jobs:edit"));
    }

    [Fact]
    public async Task DefinitionsSurviveARestartWithADatabaseStore()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-jobs-{Guid.NewGuid():N}.db");
        try
        {
            void Sqlite(QdBuilder c) => c.AddEfCoreJobStorage(o => o.UseSqlite($"Data Source={file}"));
            var first = await JobsHost.StartAsync(new JobsHostOptions { Configure = Sqlite });
            await first.Jobs.CreateAsync(System, JobDefinitionsServiceTests.Cmd("sql", ["echo x"], d => d["interval"] = "1m"));
            await first.DisposeAsync();
            await using var second = await JobsHost.StartAsync(new JobsHostOptions { Configure = Sqlite });
            Assert.Equal(TimeSpan.FromMinutes(1), second.Scheduler.Jobs["def:sql"].Options.Interval);
            var view = await second.Jobs.GetAsync(System, "sql");
            Assert.Equal(("ui", "command", 1), (view.Origin, view.Kind, view.Revision));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task WithoutADataDirectoryOrADatabaseTheDefinitionsAreKeptInMemory_WithADataDirectoryInItsJsonFile()
    {
        await using var memory = await JobsHost.StartAsync();
        Assert.Equal("memory", memory.Service<IQdJobDefinitionStore>().Kind);
        var dir = Path.Combine(Path.GetTempPath(), $"qd-jobs-{Guid.NewGuid():N}");
        try
        {
            await using var json = await JobsHost.StartAsync(new JobsHostOptions { DataDir = dir });
            Assert.Equal("json", json.Service<IQdJobDefinitionStore>().Kind);
            await json.Jobs.CreateAsync(System, JobDefinitionsServiceTests.Cmd("kept", ["echo x"]));
            Assert.True(File.Exists(Path.Combine(dir, "jobs", "definitions.json")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task TheFileSourcesAreListedAndReloadable_AndJobFilesHaveNoMode()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-jobs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.job.yaml"), "name: filed\nschedule: \"0 4 * * *\"\npermissions: [commands:execute]\nrun:\n  type: command\n  commands: [echo filed]\n");
        try
        {
            await using var h = await JobsHost.StartAsync(new JobsHostOptions { Configure = c => c.AddJobFiles(["*.job.yaml"], new JobFilesOptions { BaseDir = dir, Id = "glob", Title = "Job files" }) });
            var row = Assert.Single(h.Sources.List());
            Assert.Equal(("glob", "Job files", "files", 1, null), (row.Id, row.Title, row.Kind, row.Jobs, row.Error));
            Assert.NotNull(row.LastLoadedAt);
            Assert.Equal(1, (await h.Sources.ReloadAsync("glob")).Jobs);
            await Assert.ThrowsAsync<Qodalis.Server.Definitions.DefinitionSourceNotFoundException>(() => h.Sources.ReloadAsync("nope"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

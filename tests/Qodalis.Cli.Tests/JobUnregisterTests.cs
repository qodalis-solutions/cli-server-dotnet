using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Jobs;

namespace Qodalis.Cli.Tests;

/// <summary>Removing a job registered at runtime: stopped, gone from the registry and every list, history kept, the id free again.</summary>
public class JobUnregisterTests
{
    private const string Jobs = "/api/v1/qcli/jobs";

    [Fact]
    public async Task AnUnregisteredJob_LeavesTheRegistryAndTheLists_ButItsHistoryStays()
    {
        await using var h = await McpPlainHost.StartAsync(cli => cli.AddJob(new McpNoopJob(), o => { o.Id = "keep"; o.Name = "keep"; o.Interval = TimeSpan.FromHours(1); }));
        var registry = h.Host.Services.GetRequiredService<ICliJobRegistry>();
        registry.Register(new McpNoopJob(), new CliJobOptions { Id = "runtime", Name = "runtime", Interval = TimeSpan.FromHours(1) });
        Assert.True(registry.IsRegistered("runtime"));
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsync($"{Jobs}/runtime/trigger", null)).StatusCode);
        await JobTestWaits.IdleAsync((CliJobScheduler)h.Host.Services.GetRequiredService<ICliJobScheduler>());

        Assert.True(registry.Unregister("runtime"));
        Assert.False(registry.IsRegistered("runtime"));
        Assert.False(registry.Unregister("runtime")); // nothing left to remove
        Assert.False(registry.Unregister("never-was"));
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync($"{Jobs}/runtime")).StatusCode);
        var ids = (await h.Client.GetFromJsonAsync<JsonElement>(Jobs)).EnumerateArray().Select(j => j.GetProperty("id").GetString()).ToList();
        Assert.Equal(["keep"], ids);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsync($"{Jobs}/runtime/trigger", null)).StatusCode);

        // the runs it made are still in the store
        var storage = h.Host.Services.GetRequiredService<ICliJobStorageProvider>();
        Assert.NotEmpty((await storage.GetExecutionsAsync("runtime")).Items);

        // the id can be registered again
        registry.Register(new McpNoopJob(), new CliJobOptions { Id = "runtime", Name = "runtime", Interval = TimeSpan.FromHours(1) });
        Assert.True(registry.IsRegistered("runtime"));
    }
}

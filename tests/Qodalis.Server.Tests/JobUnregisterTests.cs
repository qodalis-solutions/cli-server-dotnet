using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Jobs;

namespace Qodalis.Server.Tests;

/// <summary>Removing a job registered at runtime: stopped, gone from the registry and every list, history kept, the id free again.</summary>
public class JobUnregisterTests
{
    private const string Jobs = "/api/v1/qd/jobs";

    [Fact]
    public async Task AnUnregisteredJob_LeavesTheRegistryAndTheLists_ButItsHistoryStays()
    {
        await using var h = await McpPlainHost.StartAsync(qd => qd.AddJob(new McpNoopJob(), o => { o.Id = "keep"; o.Name = "keep"; o.Interval = TimeSpan.FromHours(1); }));
        var registry = h.Host.Services.GetRequiredService<IQdJobRegistry>();
        registry.Register(new McpNoopJob(), new QdJobOptions { Id = "runtime", Name = "runtime", Interval = TimeSpan.FromHours(1) });
        Assert.True(registry.IsRegistered("runtime"));
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsync($"{Jobs}/runtime/trigger", null)).StatusCode);
        await JobTestWaits.IdleAsync((QdJobScheduler)h.Host.Services.GetRequiredService<IQdJobScheduler>());

        Assert.True(registry.Unregister("runtime"));
        Assert.False(registry.IsRegistered("runtime"));
        Assert.False(registry.Unregister("runtime")); // nothing left to remove
        Assert.False(registry.Unregister("never-was"));
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync($"{Jobs}/runtime")).StatusCode);
        var ids = (await h.Client.GetFromJsonAsync<JsonElement>(Jobs)).EnumerateArray().Select(j => j.GetProperty("id").GetString()).ToList();
        Assert.Equal(["keep"], ids);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsync($"{Jobs}/runtime/trigger", null)).StatusCode);

        // the runs it made are still in the store
        var storage = h.Host.Services.GetRequiredService<IQdJobStorageProvider>();
        Assert.NotEmpty((await storage.GetExecutionsAsync("runtime")).Items);

        // the id can be registered again
        registry.Register(new McpNoopJob(), new QdJobOptions { Id = "runtime", Name = "runtime", Interval = TimeSpan.FromHours(1) });
        Assert.True(registry.IsRegistered("runtime"));
    }
}

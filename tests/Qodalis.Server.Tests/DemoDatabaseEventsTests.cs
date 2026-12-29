extern alias demo;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary><c>QD_DEMO_EVENTS=database</c>: the demo carries its events through the database transport (contract section 18).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DemoDatabaseEventsTests
{
    [Fact]
    public async Task TheDemo_WithQdDemoEventsDatabase_UsesTheDatabaseTransport_AndDemoFailEventReachesItsGroup()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-demo-events-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("QD_DEMO_EVENTS", "database");
        Environment.SetEnvironmentVariable("QD_DEMO_DB", file);
        try
        {
            await using var factory = new WebApplicationFactory<demo::Program>();
            var client = factory.CreateClient();
            Environment.SetEnvironmentVariable("QD_DEMO_EVENTS", null);
            var session = await client.PostAsJsonAsync("/api/v1/qd/sessions", new { username = "root", password = "root" });
            Assert.Equal(201, (int)session.StatusCode);
            var token = JsonNode.Parse(await session.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var executed = await client.PostAsJsonAsync("/api/v1/qd/execute", new { command = "demo", chainCommands = new[] { "fail-event" }, rawCommand = "demo fail-event", args = new { } });
            Assert.True(executed.IsSuccessStatusCode, await executed.Content.ReadAsStringAsync());

            JsonNode? stats = null;
            for (var i = 0; i < 100; i++)
            {
                stats = JsonNode.Parse(await client.GetStringAsync("/api/v1/qd/events/transport"));
                if (stats!["name"]!.GetValue<string>() == "database" && stats["groups"]!.AsArray().Any(g => g!["group"]!.GetValue<string>() == "demo.always-fails" && g["pending"]!.GetValue<int>() + g["inFlight"]!.GetValue<int>() + g["dead"]!.GetValue<int>() >= 1)) break;
                await Task.Delay(100);
            }
            Assert.Equal("database", stats!["name"]!.GetValue<string>());
            Assert.Contains(stats["groups"]!.AsArray(), g => g!["group"]!.GetValue<string>() == "demo.always-fails");
        }
        finally
        {
            Environment.SetEnvironmentVariable("QD_DEMO_EVENTS", null);
            Environment.SetEnvironmentVariable("QD_DEMO_DB", null);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + "*")) File.Delete(f);
        }
    }
}

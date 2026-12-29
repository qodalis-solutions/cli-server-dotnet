extern alias demo;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Qodalis.Server.Tests;

/// <summary>The demo server loads the example flows and jobs of demo/flows and demo/Jobs, seeds the people of their tasks (ann in finance, bob in it) and runs the simple ones.</summary>
[Collection(Qodalis.Server.Tests.Helpers.ProcessEnvironment.Collection)]
public sealed class DemoFlowsExamplesTests
{
    private static readonly string[] FlowFiles =
    [
        "debug-me", "employee-onboarding", "failed-job-alert", "hello", "incident-response", "nightly-report", "notify-on-call",
        "order-fulfilment", "refund-approval", "roll-dice", "weather-check", "welcome-user",
    ];

    private static readonly string[] JobFiles = ["daily-hello", "greet", "pack-order", "ping-site", "prune-flow-runs"];

    private const string Api = "/api/v1/qd";

    private static async Task<HttpClient> SignedInAsync(WebApplicationFactory<demo::Program> factory, string user, string password)
    {
        var client = factory.CreateClient();
        var res = await client.PostAsJsonAsync($"{Api}/sessions", new { username = user, password });
        Assert.Equal(201, (int)res.StatusCode);
        var token = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string url)
    {
        var res = await client.GetAsync(url);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{url}: {(int)res.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> PostAsync(HttpClient client, string url, object? body = null)
    {
        var res = await client.PostAsJsonAsync(url, body ?? new { });
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{url}: {(int)res.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> WaitAsync(Func<Task<JsonNode?>> probe, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            if (await probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException($"timed out waiting for {what}");
    }

    private static async Task<JsonNode> RunAsync(HttpClient client, string flow, object? input, params string[] status)
    {
        var started = await PostAsync(client, $"{Api}/flows/{flow}/run", new { input });
        var runId = started["runId"]!.GetValue<string>();
        return await WaitAsync(async () =>
        {
            var run = await GetAsync(client, $"{Api}/flows/runs/{runId}");
            var state = run["status"]!.GetValue<string>();
            if (state is "failed" or "cancelled" && !status.Contains(state)) throw new Xunit.Sdk.XunitException($"{flow} run {state}: {run}");
            return status.Contains(state) ? run : null;
        }, $"the run of {flow}");
    }

    [Fact]
    public async Task Demo_LoadsEveryExampleFlowAndJob_WithoutSourceErrors()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");

        var sources = (await GetAsync(root, $"{Api}/flows/sources")).AsArray();
        var files = sources.Single(s => s!["id"]!.GetValue<string>() == "demo-flows")!;
        Assert.Null(files["error"]);
        Assert.Equal(FlowFiles.Length, files["flows"]!.GetValue<int>());
        Assert.All(sources, s => Assert.Null(s!["error"]));

        var flows = await GetAsync(root, $"{Api}/flows?size=100");
        var names = flows["items"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToList();
        foreach (var name in FlowFiles.Append("hello-from-code")) Assert.Contains(name, names);

        foreach (var name in FlowFiles)
        {
            var check = await PostAsync(root, $"{Api}/flows/{name}/validate");
            Assert.True(check["ok"]?.GetValue<bool>() ?? check["valid"]?.GetValue<bool>() ?? false, $"{name}: {check}");
        }

        var jobs = (await GetAsync(root, $"{Api}/jobs")).AsArray().Select(j => j!["name"]!.GetValue<string>()).ToList();
        foreach (var name in JobFiles) Assert.Contains(name, jobs);
    }

    [Fact]
    public async Task Demo_SimpleExampleFlows_RunToCompletion()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");

        var hello = await RunAsync(root, "hello", new { name = "Ana" }, "completed");
        Assert.Equal("Hello, Ana!", hello["output"]!["greeting"]!.GetValue<string>());

        await RunAsync(root, "roll-dice", new { }, "completed");
        await RunAsync(root, "hello-from-code", new { }, "completed");
        var onCall = await RunAsync(root, "notify-on-call", new { message = "disk is full" }, "completed");
        Assert.True(onCall["output"]!["sent"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Demo_DeclaresItsOwnEvents_AndFailEventLeavesAnEventTheAlwaysFailingGroupWorksOn()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");
        var catalog = await GetAsync(root, $"{Api}/events/catalog?q=demo:&size=100");
        var types = catalog["items"]!.AsArray().Select(i => i!["type"]!.GetValue<string>()).ToList();
        Assert.Equal(["demo:fail", "demo:order-placed", "demo:ping"], types.Order(StringComparer.Ordinal));
        var executed = await PostAsync(root, $"{Api}/execute", new { command = "demo", chainCommands = new[] { "fail-event" }, rawCommand = "demo fail-event", args = new { } });
        Assert.Equal(0, executed["exitCode"]!.GetValue<int>());
        var transport = await GetAsync(root, $"{Api}/events/transport");
        var group = transport["groups"]!.AsArray().Single(g => g!["group"]!.GetValue<string>() == "demo.always-fails")!;
        Assert.Equal("demo", group["source"]!.GetValue<string>());
        // the first delivery failed at once: the group retries after 5 s (three attempts in all), then the event is a dead letter
        Assert.True(group["pending"]!.GetValue<int>() + group["dead"]!.GetValue<int>() >= 1);
    }

    [Fact]
    public async Task Demo_DebugMe_CanBeDebugged_PauseFirstStepTraceContinue()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");

        var started = await PostAsync(root, $"{Api}/flows/debug-me/run", new { input = new { amount = 1500 }, debug = true, pause = "first" });
        var runId = started["runId"]!.GetValue<string>();
        var paused = await WaitAsync(async () =>
        {
            var run = await GetAsync(root, $"{Api}/flows/runs/{runId}");
            return run["waitingFor"]?["kind"]?.GetValue<string>() == "debugger" ? run : null;
        }, "the pause before the first step");
        Assert.Equal("quote", paused["waitingFor"]!["nodeId"]!.GetValue<string>());
        await PostAsync(root, $"{Api}/flows/runs/{runId}/debug", new { action = "step" });
        await WaitAsync(async () => (await GetAsync(root, $"{Api}/flows/runs/{runId}"))["waitingFor"]?["nodeId"]?.GetValue<string>() == "big" ? true : null, "the pause before big");
        await PostAsync(root, $"{Api}/flows/runs/{runId}/debug", new { action = "continue" });
        // 1500 > 1000: the run takes the branch that waits a minute
        var parked = await WaitAsync(async () =>
        {
            var run = await GetAsync(root, $"{Api}/flows/runs/{runId}");
            return run["waitingFor"]?["kind"]?.GetValue<string>() == "timer" ? run : null;
        }, "the wait of the long branch");
        Assert.Equal("pause", parked["waitingFor"]!["nodeId"]!.GetValue<string>());
        var steps = await GetAsync(root, $"{Api}/flows/runs/{runId}/steps");
        var quote = steps["items"]!.AsArray().Single(r => r!["nodeId"]!.GetValue<string>() == "quote")!;
        Assert.Contains("Order of 1500", quote["trace"]!["evaluations"]!.ToJsonString());
        var big = steps["items"]!.AsArray().Single(r => r!["nodeId"]!.GetValue<string>() == "big")!;
        Assert.Equal("true", big["trace"]!["decision"]!["port"]!.GetValue<string>());
    }

    [Fact]
    public async Task Demo_GreetJob_RunsFromItsFile()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");

        var greet = (await GetAsync(root, $"{Api}/jobs")).AsArray().Single(j => j!["name"]!.GetValue<string>() == "greet")!["id"]!.GetValue<string>();
        await PostAsync(root, $"{Api}/jobs/{greet}/trigger", new { @params = new { name = "Ana" } });

        var run = await WaitAsync(async () =>
        {
            var history = await GetAsync(root, $"{Api}/jobs/{greet}/history");
            return history["items"]!.AsArray().FirstOrDefault(e => e!["status"]!.GetValue<string>() is "completed" or "failed" or "success");
        }, "the greet job's run");
        Assert.NotEqual("failed", run["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Demo_EmployeeOnboarding_TasksAreCompletedByAnnAndBob()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");
        var ann = await SignedInAsync(factory, "ann", "demo");
        var bob = await SignedInAsync(factory, "bob", "demo");

        var started = await PostAsync(root, $"{Api}/flows/employee-onboarding/run", new
        {
            input = new { name = "Eve", email = "eve@demo.local", team = "it", startDate = "2020-01-01T00:00:00Z", manager = "ann" },
        });
        var runId = started["runId"]!.GetValue<string>();

        async Task<JsonNode> CompleteOpenTaskAsync(HttpClient who, string outcome)
        {
            JsonNode task;
            try
            {
                task = await WaitAsync(async () =>
                    (await GetAsync(who, $"{Api}/flows/tasks?status=open"))["items"]!.AsArray().FirstOrDefault(t => t!["runId"]!.GetValue<string>() == runId), "an open task");
            }
            catch (Xunit.Sdk.XunitException e)
            {
                throw new Xunit.Sdk.XunitException($"{e.Message}; the run: {await GetAsync(root, $"{Api}/flows/runs/{runId}")}; its tasks: {await GetAsync(root, $"{Api}/flows/tasks?status=open")}");
            }
            return await PostAsync(who, $"{Api}/flows/tasks/{task!["id"]!.GetValue<string>()}/complete", new { outcome });
        }

        // The manager (ann) confirms the equipment; bob is not asked
        Assert.Empty((await GetAsync(bob, $"{Api}/flows/tasks?status=open"))["items"]!.AsArray().Where(t => t!["runId"]!.GetValue<string>() == runId));
        await CompleteOpenTaskAsync(ann, "ready");

        // One task per checklist item goes to the group it (bob)
        for (var i = 0; i < 3; i++) await CompleteOpenTaskAsync(bob, "done");

        var run = await WaitAsync(async () =>
        {
            var r = await GetAsync(root, $"{Api}/flows/runs/{runId}");
            return r["status"]!.GetValue<string>() == "completed" ? r : null;
        }, "the onboarding run");
        Assert.Equal("onboarded", run["output"]!["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Demo_SeedsTheDemoPeople_AnnInFinanceAndBobInIt()
    {
        await using var factory = new WebApplicationFactory<demo::Program>();
        var root = await SignedInAsync(factory, "root", "root");

        var users = await GetAsync(root, $"{Api}/users");
        var list = (users as JsonArray ?? users["items"]!.AsArray());
        string[] GroupsOf(string name) => list.Single(u => u!["name"]!.GetValue<string>() == name)!["groups"]!.AsArray().Select(g => g!.GetValue<string>()).ToArray();
        Assert.Contains("finance", GroupsOf("ann"));
        Assert.Contains("it", GroupsOf("bob"));
        Assert.Contains("admin", GroupsOf("root"));
        await SignedInAsync(factory, "ann", "demo");
    }
}

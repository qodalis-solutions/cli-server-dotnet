using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>An answer of the tasks API: the status and the JSON body (null when there is none).</summary>
internal sealed record TasksReply(HttpStatusCode Status, JsonNode? Body)
{
    public int Code => (int)Status;

    public JsonNode? this[string name] => Body?[name];

    public string Error => Body?["error"]?.GetValue<string>() ?? "";
}

/// <summary>The accounts of a test server: <c>u-name</c> is the id of <c>name</c>.</summary>
internal sealed class TestTasksDirectory : ITasksDirectory
{
    private readonly List<DirectoryUser> _users = [];
    public int UserReads { get; private set; }

    /// <summary>The account of a name, read without counting as a read of the plugin.</summary>
    public DirectoryUser Find(string name) => _users.First(u => u.Name == name);

    public static string IdOf(string name) => $"u-{name}";

    public TestTasksDirectory Add(string name, string[]? groups = null, string[]? permissions = null, bool disabled = false)
    {
        _users.RemoveAll(u => u.Name == name);
        _users.Add(new DirectoryUser(IdOf(name), name, disabled, groups ?? [], permissions ?? ["tasks:use"]));
        return this;
    }

    public Task<IReadOnlyList<string>> GroupsOfAsync(string userId) => Task.FromResult<IReadOnlyList<string>>(_users.FirstOrDefault(u => u.Id == userId)?.Groups ?? []);

    public Task<IReadOnlyList<DirectoryUser>> UsersAsync()
    {
        UserReads++;
        return Task.FromResult<IReadOnlyList<DirectoryUser>>([.. _users]);
    }

    public Task<IReadOnlyList<string>> GroupNamesAsync() => Task.FromResult<IReadOnlyList<string>>([.. _users.SelectMany(u => u.Groups).Distinct()]);
}

/// <summary>
/// The tasks plugin on a test server (<c>qd.AddTasks</c>, the in-memory store unless given) with a fixed clock and a directory of test accounts; the caller is given by
/// the <c>X-Test-User: name;perm,perm</c> header (none: no sign-in, so the system).
/// </summary>
internal sealed class TasksApiHost : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/tasks";

    private TasksApiHost(IHost host, TestTasksDirectory directory)
    {
        Host = host;
        Directory = directory;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public TestTasksDirectory Directory { get; }
    public HttpClient Client { get; }
    public List<QdEvent> Events { get; } = [];
    public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();
    public TasksService Tasks => Service<TasksService>();

    /// <summary>The clock of the plugin (moved by tests).</summary>
    public static DateTimeOffset Now { get; set; }

    public static async Task<TasksApiHost> StartAsync(Action<TestTasksDirectory>? accounts = null, Action<QdTasksBuilder>? tasks = null, Action<QdBuilder>? qd = null, DateTimeOffset? now = null,
        Action<TasksSettings>? _ = null, Action<IServiceCollection>? services = null)
    {
        var directory = new TestTasksDirectory();
        directory.Add("root", [], ["tasks:admin"]);
        accounts?.Invoke(directory);
        var clock = new Clock(now ?? new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero));
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddControllers().AddQd(c =>
            {
                c.ConfigureNotifications(o => o.Persist = false);
                qd?.Invoke(c);
                c.AddTasks(t =>
                {
                    t.Background(false).SetDirectory(() => directory).SetClock(clock.Read);
                    tasks?.Invoke(t);
                });
                c.Services.AddSingleton(clock);
            }));
            // After the server's own registrations: what a test replaces here wins
            web.ConfigureServices(s => services?.Invoke(s));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user) && user.ToString() is { Length: > 0 } text)
                    {
                        var parts = text.Split(';');
                        var permissions = parts.Length > 1 ? parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
                        context.SetQdPrincipal(new QdPrincipal(TestTasksDirectory.IdOf(parts[0]), parts[0], permissions));
                    }
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        var h = new TasksApiHost(host, directory);
        host.Services.GetRequiredService<IQdEventBus>().Subscribe("task:*", (e, _) =>
        {
            lock (h.Events) h.Events.Add(e);
            return Task.CompletedTask;
        });
        return h;
    }

    /// <summary>The clock of a host.</summary>
    internal sealed class Clock(DateTimeOffset now)
    {
        public DateTimeOffset Value { get; set; } = now;

        public DateTimeOffset Read() => Value;
    }

    public Clock TheClock => Service<Clock>();

    /// <summary>A header value for a signed-in test caller: <c>who</c> holds the permissions of the directory.</summary>
    public string As(string name)
    {
        var user = Directory.Find(name);
        return $"{name};{string.Join(',', user.Permissions)}";
    }

    public async Task<TasksReply> SendAsync(HttpMethod method, string path, string? who = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, $"{Api}{path}");
        if (who != null) request.Headers.Add("X-Test-User", As(who));
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? json = null;
        if (text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json") json = JsonNode.Parse(text);
        // The notifications of a write are sent after its answer: a test that reads the bell next waits for them
        await Tasks.WhenNotifiedAsync();
        return new TasksReply(response.StatusCode, json);
    }

    public Task<TasksReply> Get(string path, string? who = "root") => SendAsync(HttpMethod.Get, path, who);
    public Task<TasksReply> Post(string path, object? body = null, string? who = "root") => SendAsync(HttpMethod.Post, path, who, body == null ? null : body as string ?? System.Text.Json.JsonSerializer.Serialize(body));
    public Task<TasksReply> Put(string path, object body, string? who = "root") => SendAsync(HttpMethod.Put, path, who, body as string ?? System.Text.Json.JsonSerializer.Serialize(body));
    public Task<TasksReply> Delete(string path, string? who = "root") => SendAsync(HttpMethod.Delete, path, who);

    /// <summary>Creates a project (a key and a name) as <paramref name="who"/>; answers it.</summary>
    public async Task<JsonNode> ProjectAsync(string key = "RB", string? who = "root", bool isPrivate = false, object? members = null)
    {
        var body = new JsonObject { ["key"] = key, ["name"] = $"Project {key}", ["private"] = isPrivate };
        if (members != null) body["members"] = System.Text.Json.JsonSerializer.SerializeToNode(members);
        var made = await Post("/projects", body.ToJsonString(), who);
        Assert.Equal(201, made.Code);
        return made.Body!;
    }

    /// <summary>Creates a task as <paramref name="who"/>; answers it.</summary>
    public async Task<JsonNode> TaskAsync(string project = "RB", string title = "A task", string? who = "root", object? more = null)
    {
        var body = new JsonObject { ["project"] = project, ["title"] = title };
        if (more != null) foreach (var (k, v) in System.Text.Json.JsonSerializer.SerializeToNode(more)!.AsObject()) body[k] = v?.DeepClone();
        var made = await Post("/tasks", body.ToJsonString(), who);
        Assert.Equal(201, made.Code);
        return made.Body!;
    }

    /// <summary>The id of a status of a project by its name.</summary>
    public async Task<string> StatusIdAsync(string project, string name) =>
        (await Get($"/projects/{project}/statuses"))["items"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();

    public QdNotificationService Notifications => Service<QdNotificationService>();

    /// <summary>The notifications <paramref name="who"/> sees.</summary>
    public IReadOnlyList<QdNotification> BellOf(string who) =>
        Notifications.List(new QdNotificationViewer(TestTasksDirectory.IdOf(who), _ => true), limit: 200).Items;

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}

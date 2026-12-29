using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>What the command and tool tests of the tasks plugin share: running a <c>todo</c> line, calling a tool, and the doubles of a store, the notifications and the logger.</summary>
internal static class TasksTestSupport
{
    /// <summary>An answer of the execute route: the exit code, the text of the output blocks and the first JSON block (null when there is none).</summary>
    public sealed record CommandResult(int ExitCode, string Text, JsonNode? Json);

    /// <summary>Runs a <c>todo</c> line as <paramref name="who"/> through <c>/api/v1/qd/execute</c>.</summary>
    public static async Task<CommandResult> RunAsync(TasksApiHost h, string who, string line)
    {
        var words = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute");
        request.Headers.Add("X-Test-User", h.As(who));
        request.Content = new StringContent(new JsonObject
        {
            ["command"] = words[0],
            ["chainCommands"] = new JsonArray([.. words.Skip(1).Take(1).Select(w => (JsonNode)JsonValue.Create(w)!)]),
            ["rawCommand"] = line,
        }.ToJsonString(), Encoding.UTF8, "application/json");
        var response = await h.Client.SendAsync(request);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var text = new StringBuilder();
        JsonNode? json = null;
        foreach (var output in body["outputs"]?.AsArray() ?? [])
        {
            if (output!["type"]?.GetValue<string>() == "json") json ??= output["value"]?.DeepClone();
            else if (output["value"] is JsonValue v && v.TryGetValue<string>(out var s)) text.AppendLine(s);
        }
        await h.Tasks.WhenNotifiedAsync();
        var all = text.ToString().Trim();
        // `--json` prints the answer of the matching route as text
        if (json == null && (all.StartsWith('{') || all.StartsWith('['))) json = JsonNode.Parse(all);
        return new CommandResult(body["exitCode"]?.GetValue<int>() ?? -1, all, json);
    }

    /// <summary>Calls a <c>tasks_*</c> tool as <paramref name="who"/> (their permissions in the directory, or the given ones: a token that narrows them).</summary>
    public static async Task<McpToolResult> CallToolAsync(TasksApiHost h, string who, string tool, object? args = null, string[]? permissions = null)
    {
        var principal = new QdPrincipal(TestTasksDirectory.IdOf(who), who, permissions ?? [.. h.Directory.Find(who).Permissions]);
        var context = new McpToolContext(principal, h.Host.Services);
        var tools = await new TasksMcpToolProvider(h.Host.Services).GetToolsAsync(context, default);
        var result = await tools.Single(t => t.Name == tool).CallAsync(System.Text.Json.JsonSerializer.SerializeToNode(args ?? new { })!.AsObject(), context, default);
        await h.Tasks.WhenNotifiedAsync();
        return result;
    }

    /// <summary>The kinds of the tasks notifications in a person's bell, oldest first.</summary>
    public static string[] KindsOf(TasksApiHost h, string who) => [.. h.BellOf(who).Where(n => n.Kind.StartsWith("tasks.")).Reverse().Select(n => n.Kind)];

    public static QdNotification[] InboxOf(TasksApiHost h, string who) => [.. h.BellOf(who).Where(n => n.Kind.StartsWith("tasks.")).Reverse()];

    /// <summary>The server's notifications with a hook before each <c>Notify</c> (to fail one) and a count.</summary>
    public sealed class SpyNotifications(IQdNotifications inner) : IQdNotifications
    {
        public int Calls { get; private set; }

        /// <summary>Runs for each call, with its number from 1.</summary>
        public Action<int>? OnNotify { get; set; }

        public QdNotification Notify(QdNotificationInput input)
        {
            var n = ++Calls;
            OnNotify?.Invoke(n);
            return inner.Notify(input);
        }

        public bool Resolve(string key) => inner.Resolve(key);

        public int ResolveMissing(string prefix, IEnumerable<string> keep) => inner.ResolveMissing(prefix, keep);

        public QdNotification? Get(string key) => inner.Get(key);
    }

    /// <summary>The messages the plugin logs.</summary>
    public sealed class LogCapture : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public List<string> Messages
        {
            get
            {
                lock (_messages) return [.. _messages];
            }
        }

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._messages) owner._messages.Add($"{logLevel}: {formatter(state, exception)}");
            }
        }
    }

    /// <summary>A tasks host over a store that is the in-memory one or a SQLite file (<c>"sqlite"</c>), with the files removed when it is disposed.</summary>
    public sealed class StoreHost : IAsyncDisposable
    {
        private readonly string? _file;

        private StoreHost(TasksApiHost host, string? file)
        {
            Host = host;
            _file = file;
        }

        public TasksApiHost Host { get; }

        public static async Task<StoreHost> StartAsync(string store, Action<TestTasksDirectory>? accounts = null, Action<QdTasksBuilder>? tasks = null, Action<QdBuilder>? qd = null, DateTimeOffset? now = null)
        {
            string? file = store == "sqlite" ? Path.Combine(Path.GetTempPath(), $"qd-tasks-host-{Guid.NewGuid():N}.db") : null;
            var host = await TasksApiHost.StartAsync(accounts, tasks, c =>
            {
                if (file != null) c.AddTasksEfCore(o => o.UseSqlite($"Data Source={file}"));
                qd?.Invoke(c);
            }, now);
            return new StoreHost(host, file);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            if (_file == null) return;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" }) if (File.Exists(f)) File.Delete(f);
        }
    }
}

/// <summary>A store whose every call goes through <see cref="Before"/> first (to fail it or hold it): a decorator made at run time, so it follows the interface.</summary>
public class TasksStoreProxy : DispatchProxy
{
    private ITasksStore _inner = null!;

    /// <summary>Runs before the call of the named method; what it throws is what the call throws.</summary>
    public Func<string, Task>? Before { get; set; }

    public static (ITasksStore Store, TasksStoreProxy Control) Wrap(ITasksStore inner)
    {
        var store = Create<ITasksStore, TasksStoreProxy>();
        var control = (TasksStoreProxy)(object)store;
        control._inner = inner;
        return (store, control);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var m = method!;
        if (!typeof(Task).IsAssignableFrom(m.ReturnType)) return Unwrap(m, args);
        if (m.ReturnType == typeof(Task)) return RunAsync(m, args);
        var result = m.ReturnType.GetGenericArguments()[0];
        return typeof(TasksStoreProxy).GetMethod(nameof(RunAsyncOf), BindingFlags.NonPublic | BindingFlags.Instance)!.MakeGenericMethod(result).Invoke(this, [m, args]);
    }

    private object? Unwrap(MethodInfo m, object?[]? args)
    {
        try
        {
            return m.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            throw e.InnerException;
        }
    }

    private async Task RunAsync(MethodInfo m, object?[]? args)
    {
        if (Before != null) await Before(m.Name);
        await (Task)Unwrap(m, args)!;
    }

    private async Task<T> RunAsyncOf<T>(MethodInfo m, object?[]? args)
    {
        if (Before != null) await Before(m.Name);
        return await (Task<T>)Unwrap(m, args)!;
    }
}

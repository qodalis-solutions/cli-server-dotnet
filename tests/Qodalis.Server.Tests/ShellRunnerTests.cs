using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>Whether a process whose command line has this text is running (the tests start <c>sleep &lt;unique number&gt;</c>).</summary>
internal static class Leftovers
{
    public static bool Running(string text)
    {
        using var p = Process.Start(new ProcessStartInfo("pgrep", ["-f", text]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var pids = p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(x => int.Parse(x) != Environment.ProcessId).ToList();
        p.WaitForExit();
        return pids.Count > 0;
    }

    /// <summary>Kills what a failed test left (the tests must still leave nothing behind).</summary>
    public static void Sweep(string text)
    {
        using var p = Process.Start(new ProcessStartInfo("pkill", ["-9", "-f", text]) { UseShellExecute = false })!;
        p.WaitForExit();
    }
}

public class ShellRunnerTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qd-shell-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _sleeps = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        foreach (var s in _sleeps) Leftovers.Sweep(s);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    /// <summary>A command line of a long sleep no other test or process uses.</summary>
    private string Sleep(int seconds = 600)
    {
        var text = $"sleep {seconds}{Random.Shared.Next(100, 999)}";
        _sleeps.Add(text);
        return text;
    }

    private Task<McpPlainHost> Anonymous(Action<QdShellOptions>? shell = null, Action<QdBuilder>? more = null) => McpPlainHost.StartAsync(qd =>
    {
        qd.EnableShell(o =>
        {
            o.AllowAnonymous = true;
            o.WorkingDirectory = _dir;
            shell?.Invoke(o);
        });
        qd.AddMcp();
        more?.Invoke(qd);
    });

    private Task<UsersTestHost> Users(Action<QdShellOptions>? shell = null, Action<UsersModuleOptions>? users = null) => UsersTestHost.StartAsync(users, configureQd: qd =>
    {
        qd.EnableShell(o =>
        {
            o.WorkingDirectory = _dir;
            shell?.Invoke(o);
        });
        qd.AddMcp();
    });

    private static QdShellRunner Runner(IServiceProvider s) => s.GetRequiredService<QdShellRunner>();

    private static QdPrincipal Person(string id, params string[] permissions) => new(id, id, permissions, "s-" + id);

    // ------------------------------------------------------------------------------------------------------------ run

    [Fact]
    public async Task Run_returns_the_exit_code_and_the_output()
    {
        await using var h = await Anonymous();
        var result = await Runner(h.Host.Services).RunAsync(new ShellRunRequest("echo hi"), null);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hi", result.Output.Trim());
        Assert.False(result.Truncated);
        Assert.False(result.TimedOut);
        var failed = await Runner(h.Host.Services).RunAsync(new ShellRunRequest("echo oops >&2; exit 3"), null);
        Assert.Equal(3, failed.ExitCode);
        Assert.Equal("oops", failed.Output.Trim());
    }

    [Fact]
    public async Task Run_starts_in_the_shells_directory_or_the_one_asked_for()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        Assert.EndsWith(Path.GetFileName(_dir), (await runner.RunAsync(new ShellRunRequest("pwd"), null)).Output.Trim());
        Assert.EndsWith("sub", (await runner.RunAsync(new ShellRunRequest("pwd", "sub"), null)).Output.Trim());
        var ex = await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("pwd", "missing"), null));
        Assert.Equal("invalid_cwd", ex.Code);
    }

    [Fact]
    public async Task Run_keeps_the_first_and_the_last_part_of_a_long_output()
    {
        await using var h = await Anonymous();
        var result = await Runner(h.Host.Services).RunAsync(new ShellRunRequest("seq 1 200000"), null);
        Assert.True(result.Truncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Output) <= 256 * 1024);
        Assert.StartsWith("1\n2\n3\n", result.Output);
        Assert.EndsWith("199999\n200000\n", result.Output);
        Assert.Contains("bytes omitted", result.Output);
    }

    [Fact]
    public async Task Run_kills_the_command_at_its_timeout_and_leaves_no_child()
    {
        var sleep = Sleep();
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        var result = await runner.RunAsync(new ShellRunRequest($"{sleep}; echo not-reached", Timeout: TimeSpan.FromMilliseconds(300)), null);
        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.DoesNotContain("not-reached", result.Output);
        Assert.False(Leftovers.Running(sleep));
        Assert.Equal(0, runner.RunningCount);
    }

    [SkippableFact]
    public async Task Run_kills_what_the_command_left_running_in_the_background()
    {
        // The shell's marker is read from the process environment (/proc on Linux); macOS hides it for Apple's own binaries such as sleep
        Skip.If(OperatingSystem.IsMacOS(), "ps cannot show the environment of Apple platform binaries");
        var sleep = Sleep();
        await using var h = await Anonymous();
        var result = await Runner(h.Host.Services).RunAsync(new ShellRunRequest($"{sleep} & echo started"), null);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("started", result.Output);
        Assert.False(Leftovers.Running(sleep));
    }

    [Fact]
    public async Task A_cancelled_run_kills_the_command_and_leaves_no_job_behind()
    {
        var sleep = Sleep();
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(new ShellRunRequest($"{sleep}; echo x"), null, cts.Token);
        await WaitFor(() => Leftovers.Running(sleep));
        cts.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(Leftovers.Running(sleep));
        Assert.Equal(0, runner.RunningCount);
        Assert.Equal(0, runner.FinishedCount); // a foreground run is not kept to be read
        Assert.Equal(0, h.Host.Services.GetRequiredService<IQdShellSessions>().Count);
    }

    [Fact]
    public async Task Run_returns_binary_output_as_text_that_survives_a_JSON_round_trip()
    {
        await using var h = await Anonymous();
        var result = await Runner(h.Host.Services).RunAsync(new ShellRunRequest("printf 'a\\000\\377b\\033[31mred\\033[0m'"), null);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(result.Output, JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(result.Output)));
        Assert.Contains('\uFFFD', result.Output);
        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain('\0', result.Output);
        Assert.Contains("red", result.Output);
    }

    [Fact]
    public async Task The_command_gets_only_the_minimal_environment()
    {
        Environment.SetEnvironmentVariable("QD_TEST_SERVER_SECRET", "hunter2");
        try
        {
            await using var h = await Anonymous(o => o.EnvironmentSet["QD_TEST_SET"] = "yes");
            var env = (await Runner(h.Host.Services).RunAsync(new ShellRunRequest("env"), null)).Output;
            Assert.Contains("QD_TEST_SET=yes", env);
            Assert.Contains("PATH=", env);
            Assert.DoesNotContain("QD_TEST_SERVER_SECRET", env);
            Assert.DoesNotContain("hunter2", env);
            Assert.DoesNotContain("DOTNET_", env);
        }
        finally { Environment.SetEnvironmentVariable("QD_TEST_SERVER_SECRET", null); }
    }

    [Fact]
    public async Task A_huge_timeout_is_clamped_and_the_command_ends_normally_with_its_slot_freed()
    {
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        var result = await runner.RunAsync(new ShellRunRequest("echo ok", Timeout: TimeSpan.FromDays(60)), null);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, h.Host.Services.GetRequiredService<IQdShellSessions>().Count);
        Assert.Equal(0, runner.RunningCount);
        // The tool schema says the most a call can ask for
        var tool = (await h.Host.Services.GetRequiredService<IQdTools>().GetAsync(null, "shell_run"))!;
        Assert.Equal(86400, tool.InputSchema["properties"]!["timeoutSeconds"]!["maximum"]!.GetValue<int>());
        var big = await h.Host.Services.GetRequiredService<IQdTools>().CallAsync(null, "shell_run", new JsonObject { ["command"] = "echo big", ["timeoutSeconds"] = 5_000_000 });
        Assert.Contains("big", big.Text);
    }

    [Fact]
    public async Task A_failure_between_the_start_and_the_wait_leaves_no_process_no_slot_and_no_job()
    {
        var sleep = Sleep();
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        // Fail once the shell has started its child (a kill in the first milliseconds can precede the fork)
        runner.AfterStartForTests = () =>
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!Leftovers.Running(sleep) && DateTime.UtcNow < until) Thread.Sleep(50);
            throw new InvalidOperationException("boom");
        };
        var ex = await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest($"{sleep}; echo x"), null));
        Assert.Equal("spawn_failed", ex.Code);
        await WaitFor(() => !Leftovers.Running(sleep));
        Assert.Equal(0, h.Host.Services.GetRequiredService<IQdShellSessions>().Count);
        Assert.Equal(0, runner.RunningCount);
        Assert.Equal(0, runner.FinishedCount);
    }

    // ----------------------------------------------------------------------------------------------------- background

    [Fact]
    public async Task A_background_command_is_read_by_offset_and_stopped_with_its_tree()
    {
        var sleep = Sleep();
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        var id = await runner.StartAsync(new ShellRunRequest($"echo first; {sleep}; echo never"), null);
        await WaitFor(() => runner.Read(id, null).Output.Contains("first"));
        var read = runner.Read(id, null);
        Assert.True(read.Running);
        Assert.Null(read.ExitCode);
        Assert.Empty(runner.Read(id, null, read.Next).Output);
        Assert.Equal(1, h.Host.Services.GetRequiredService<IQdShellSessions>().Count);

        await runner.StopAsync(id, null);
        Assert.False(Leftovers.Running(sleep));
        var ended = runner.Read(id, null);
        Assert.False(ended.Running);
        Assert.DoesNotContain("never", ended.Output);
        Assert.Equal(0, h.Host.Services.GetRequiredService<IQdShellSessions>().Count);
    }

    [Fact]
    public async Task A_finished_background_command_stays_readable_with_its_exit_code()
    {
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        var id = await runner.StartAsync(new ShellRunRequest("echo done; exit 4"), null);
        await WaitFor(() => !runner.Read(id, null).Running);
        var read = runner.Read(id, null);
        Assert.Equal(4, read.ExitCode);
        Assert.Contains("done", read.Output);
    }

    [Fact]
    public async Task An_unknown_background_id_is_not_found()
    {
        await using var h = await Anonymous();
        var ex = Assert.Throws<QdShellRunException>(() => Runner(h.Host.Services).Read("cmd-99", null));
        Assert.Equal("not_found", ex.Code);
    }

    [Fact]
    public async Task One_person_cannot_read_or_stop_the_background_command_of_another()
    {
        var sleep = Sleep();
        await using var h = await Users();
        var runner = Runner(h.Host.Services);
        var ann = Person("ann", "shell:execute");
        var bob = Person("bob", "shell:execute");
        var id = await runner.StartAsync(new ShellRunRequest(sleep), ann);
        Assert.Equal("not_found", Assert.Throws<QdShellRunException>(() => runner.Read(id, bob)).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.StopAsync(id, bob))).Code);
        Assert.True(runner.Read(id, ann).Running);
        await runner.StopAsync(id, ann);
        Assert.False(Leftovers.Running(sleep));
    }

    // ---------------------------------------------------------------------------------------------------- permissions

    [Fact]
    public async Task In_users_mode_a_caller_needs_shell_execute()
    {
        await using var h = await Users();
        var runner = Runner(h.Host.Services);
        Assert.True(runner.Available());
        var ex = await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("echo hi"), Person("ann", "mcp:use")));
        Assert.Equal("permission_denied", ex.Code);
        Assert.Equal("permission_denied", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("echo hi"), null))).Code);
        Assert.Equal("permission_denied", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.StartAsync(new ShellRunRequest("echo hi"), Person("ann")))).Code);
        Assert.Equal("permission_denied", Assert.Throws<QdShellRunException>(() => runner.Read("cmd-1", Person("ann"))).Code);
        Assert.Equal(0, (await runner.RunAsync(new ShellRunRequest("true"), Person("ann", "shell:execute"))).ExitCode);
    }

    [Fact]
    public async Task In_users_mode_an_account_without_server_access_is_refused_before_shell_execute_is_looked_at()
    {
        await using var h = await Users(users: o => o.ServerAccessPermission = "app:use");
        var runner = Runner(h.Host.Services);
        var without = await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("echo hi"), Person("ann", "shell:execute")));
        Assert.Equal("permission_denied", without.Code);
        Assert.Contains("server access", without.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, (await runner.RunAsync(new ShellRunRequest("true"), Person("bob", "shell:execute", "app:use"))).ExitCode);
        var vouched = new QdPrincipal("cy", "cy", ["shell:execute"], "s-cy") { ServerAccessGranted = true };
        Assert.Equal(0, (await runner.RunAsync(new ShellRunRequest("true"), vouched)).ExitCode);
    }

    [Fact]
    public async Task Without_the_server_access_service_in_users_mode_the_runner_refuses()
    {
        // A host that authenticates with a bridge the runner cannot ask about server access refuses: it never skips the check
        await using var h = await Users();
        var runner = Runner(h.Host.Services);
        runner.UseAuthBridgeForTests(() => null);
        var ex = await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("true"), Person("ann", "shell:execute")));
        Assert.Equal("permission_denied", ex.Code);
    }

    [Fact]
    public async Task In_anonymous_mode_nobody_needs_to_sign_in()
    {
        await using var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        Assert.True(runner.Available());
        Assert.Equal(0, (await runner.RunAsync(new ShellRunRequest("true"), null)).ExitCode);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("custom")]
    [InlineData("locked")]
    [InlineData("disabled")]
    public async Task In_the_other_modes_the_runner_is_not_available_and_the_provider_has_no_tools(string mode)
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            if (mode == "token") qd.EnableShell(o => o.Token = "secret");
            else if (mode == "custom") qd.EnableShell(o => o.Authorize = _ => ValueTask.FromResult(true));
            else if (mode == "locked") qd.EnableShell();
            qd.AddMcp(m => m.Shell = true);
        });
        var runner = Runner(h.Host.Services);
        Assert.False(runner.Available());
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("true"), null))).Code);
        var names = (await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(null)).Select(t => t.Name);
        Assert.DoesNotContain(names, n => n.StartsWith("shell_"));
    }

    [Fact]
    public async Task A_token_on_top_of_users_mode_makes_the_runner_unavailable()
    {
        await using var h = await Users(o => o.Token = "secret");
        Assert.False(Runner(h.Host.Services).Available());
    }

    // ---------------------------------------------------------------------------------------------------------- limits

    [Fact]
    public async Task A_running_command_counts_against_the_sessions_of_the_person_and_the_terminals()
    {
        var sleep = Sleep();
        await using var h = await Users(o => { o.MaxSessionsPerUser = 1; o.MaxSessions = 2; });
        var runner = Runner(h.Host.Services);
        var ann = Person("ann", "shell:execute");
        var id = await runner.StartAsync(new ShellRunRequest(sleep), ann);
        Assert.Equal("too_many_sessions", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("true"), ann))).Code);
        Assert.Equal("too_many_sessions", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.StartAsync(new ShellRunRequest("true"), ann))).Code);
        // Another person has their own share, and the terminals' registry sees the running command
        var registry = h.Host.Services.GetRequiredService<IQdShellSessions>();
        var bob = Person("bob", "shell:execute");
        var bobId = await runner.StartAsync(new ShellRunRequest(sleep), bob);
        Assert.Equal(2, registry.Count);
        // The total of 2 is used up: a third person is refused
        Assert.Equal("too_many_sessions", (await Assert.ThrowsAsync<QdShellRunException>(() => runner.RunAsync(new ShellRunRequest("true"), Person("cy", "shell:execute")))).Code);
        await runner.StopAsync(id, ann);
        await runner.StopAsync(bobId, bob);
        Assert.Equal(0, registry.Count);
        Assert.Equal(0, (await runner.RunAsync(new ShellRunRequest("true"), ann)).ExitCode);
    }

    [Fact]
    public async Task Ending_the_session_of_the_person_ends_their_background_command()
    {
        var sleep = Sleep();
        await using var h = await Users();
        var runner = Runner(h.Host.Services);
        var ann = Person("ann", "shell:execute");
        var id = await runner.StartAsync(new ShellRunRequest(sleep), ann);
        h.Host.Services.GetRequiredService<IQdShellSessions>().CloseBySession("s-ann");
        await WaitFor(() => !runner.Read(id, ann).Running);
        Assert.False(Leftovers.Running(sleep));
    }

    [Fact]
    public async Task Stopping_the_server_kills_every_command_it_started()
    {
        var sleep = Sleep();
        var h = await Anonymous();
        var runner = Runner(h.Host.Services);
        await runner.StartAsync(new ShellRunRequest(sleep), null);
        await runner.StartAsync(new ShellRunRequest($"{sleep} & wait"), null);
        await WaitFor(() => Leftovers.Running(sleep));
        await h.DisposeAsync();
        await WaitFor(() => !Leftovers.Running(sleep));
    }

    // ----------------------------------------------------------------------------------------------------------- audit

    [Fact]
    public async Task Each_run_writes_one_audit_entry_without_the_output()
    {
        await using var h = await Anonymous(more: qd => qd.AddAudit());
        var runner = Runner(h.Host.Services);
        await runner.RunAsync(new ShellRunRequest("echo secret-output; exit 2", "."), null);
        var entries = (await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 20 })).Where(e => e.Event.StartsWith("shell.")).ToList();
        var entry = Assert.Single(entries);
        Assert.Equal("shell.run", entry.Event);
        Assert.Contains("echo secret-output", entry.Details);
        Assert.Equal(Path.GetFullPath(_dir), Path.GetFullPath(entry.Properties!["cwd"]!.ToString()!));
        Assert.Equal(2, Convert.ToInt32(entry.Properties["exitCode"]));
        Assert.DoesNotContain("secret-output\n", JsonSerializer.Serialize(entry));
    }

    [Fact]
    public async Task A_background_command_writes_start_stop_and_run_entries_and_keeps_the_origin_of_the_tool_call()
    {
        var sleep = Sleep();
        await using var h = await Anonymous(shell: null, more: qd => qd.AddAudit());
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var started = await tools.CallAsync(null, "shell_start", new JsonObject { ["command"] = sleep }, new QdToolCallOptions { Origin = new QdToolOrigin("ai", "chat-1") });
        Assert.False(started.IsError, started.Text);
        var id = started.Structured!["id"]!.GetValue<string>();
        var stopped = await tools.CallAsync(null, "shell_stop", new JsonObject { ["id"] = id }, new QdToolCallOptions { Origin = new QdToolOrigin("ai", "chat-1") });
        Assert.False(stopped.IsError, stopped.Text);
        var entries = (await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 20 }))
            .Where(e => e.Event.StartsWith("shell.")).OrderBy(e => e.Timestamp).Select(e => e.Event).ToList();
        Assert.Equal(["shell.start", "shell.stop", "shell.run"], entries.OrderBy(e => e == "shell.start" ? 0 : e == "shell.stop" ? 1 : 2).ToList());
        foreach (var e in await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 20 }))
            if (e.Event.StartsWith("shell.")) { Assert.Equal("ai", e.Metadata?.Via); Assert.Equal("chat-1", e.Metadata?.ViaId); }
    }

    // ------------------------------------------------------------------------------------------------------------ tools

    [Fact]
    public async Task The_shell_tools_are_in_the_tool_service_with_their_hints_and_permission()
    {
        await using var h = await Users();
        var tools = (await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(Person("ann", "shell:execute"))).Where(t => t.Name.StartsWith("shell_")).ToDictionary(t => t.Name);
        Assert.Equal(["shell_read", "shell_run", "shell_start", "shell_stop"], tools.Keys.Order());
        Assert.All(tools.Values, t => { Assert.Equal("shell", t.Provider); Assert.Equal(["shell:execute"], t.RequiredPermissions); });
        Assert.True(tools["shell_read"].Annotations?.ReadOnlyHint);
        foreach (var n in new[] { "shell_run", "shell_start", "shell_stop" }) Assert.True(tools[n].Annotations?.DestructiveHint, n);
        Assert.Contains("timeoutSeconds", tools["shell_run"].InputSchema.ToJsonString());
        // The person without shell:execute sees none of them
        Assert.DoesNotContain((await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(Person("bob", "mcp:use"))).Select(t => t.Name), n => n.StartsWith("shell_"));
    }

    [Fact]
    public async Task The_tool_runs_a_command_and_refuses_without_the_permission()
    {
        await using var h = await Users();
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var ok = await tools.CallAsync(Person("ann", "shell:execute"), "shell_run", new JsonObject { ["command"] = "echo from-tool" });
        Assert.False(ok.IsError, ok.Text);
        Assert.Contains("Exit code: 0", ok.Text);
        Assert.Contains("from-tool", ok.Text);
        Assert.Equal(0, ok.Structured!["exitCode"]!.GetValue<int>());
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => tools.CallAsync(Person("bob", "mcp:use"), "shell_run", new JsonObject { ["command"] = "true" }));
    }

    [Fact]
    public async Task The_tool_reports_a_timeout_and_the_refusal_code()
    {
        await using var h = await Anonymous();
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var slow = await tools.CallAsync(null, "shell_run", new JsonObject { ["command"] = "sleep 5", ["timeoutSeconds"] = 1 });
        Assert.Contains("timed out", slow.Text);
        Assert.True(slow.Structured!["timedOut"]!.GetValue<bool>());
        var bad = await tools.CallAsync(null, "shell_run", new JsonObject { ["command"] = "pwd", ["cwd"] = "nope" });
        Assert.True(bad.IsError);
        Assert.StartsWith("invalid_cwd:", bad.Text);
    }

    [Fact]
    public async Task Without_mcp_shell_the_endpoint_has_no_shell_tools_but_the_tool_service_has_them()
    {
        Assert.False(new McpOptions().Shell);
        await using var h = await Anonymous();
        Assert.Contains((await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(null)).Select(t => t.Name), n => n == "shell_run");

        Assert.DoesNotContain(await Mcp.ToolNamesAsync(h.Client), n => n.StartsWith("shell_"));
        var (_, message) = await Mcp.ErrorAsync(h.Client, "tools/call", new { name = "shell_run", arguments = new { command = "echo hi" } });
        Assert.Contains("Unknown tool", message);
    }

    [Fact]
    public async Task With_mcp_shell_the_endpoint_lists_and_runs_them()
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            qd.EnableShell(o => { o.AllowAnonymous = true; o.WorkingDirectory = _dir; });
            qd.AddMcp(m => m.Shell = true);
        });
        var names = await Mcp.ToolNamesAsync(h.Client);
        Assert.Equal(["shell_read", "shell_run", "shell_start", "shell_stop"], names.Where(n => n.StartsWith("shell_")).Order());
        Assert.Contains("hi", Mcp.Text(await Mcp.CallAsync(h.Client, "shell_run", new { command = "echo hi" })));
    }

    [Fact]
    public async Task In_read_only_mode_the_endpoint_answers_for_a_shell_tool_as_it_does_for_an_unknown_one_without_mcp_shell()
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            qd.EnableShell(o => { o.AllowAnonymous = true; o.WorkingDirectory = _dir; });
            qd.AddMcp(m => m.ReadOnly = true);
        });
        var (_, message) = await Mcp.ErrorAsync(h.Client, "tools/call", new { name = "shell_run", arguments = new { command = "echo hi" } });
        Assert.Contains("Unknown tool", message);
    }

    private static async Task WaitFor(Func<bool> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("the condition did not become true");
            await Task.Delay(50);
        }
    }
}

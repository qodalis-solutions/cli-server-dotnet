using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Config;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests.Connections;

/// <summary>No log call receives an exception object: a driver's exception quotes the connection string it was given, and the host's logger providers print the whole object.</summary>
public sealed class LogExceptionObjectTests
{
    private const string Password = "Sup3r,S3cret;pw\"1";
    private static string ConnString => $"Host=db.example.com;Database=d;Username=u;Password={Password}";
    private static string Boom => $"driver said: cannot open {ConnString}";
    private static InvalidOperationException Failure() => new("outer", new InvalidOperationException(Boom));

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }

    // A log call whose first argument is an exception (the overload that hands the object to the provider): Log*(ex, "template", …) or Log(level, ex, "template", …)
    private static readonly Regex ExceptionFirst = new(
        @"\.Log(?:Trace|Debug|Information|Warning|Error|Critical)\(\s*(?:exception\s*:\s*)?(?!\$?@?\$?""|nameof\()[A-Za-z_][\w.?!()]*\s*,\s*\$?@?\$?""" +
        @"|\.Log\(\s*[\w.]*LogLevel\.\w+\s*,\s*(?:new\s+EventId\([^)]*\)\s*,\s*)?(?!\$?@?\$?""|nameof\()[A-Za-z_][\w.?!()]*\s*,\s*\$?@?\$?""",
        RegexOptions.CultureInvariant);

    [Fact]
    public void NoLogCallInTheLibraryOrItsPluginsPassesAnExceptionObject()
    {
        var root = Root();
        var found = new List<string>();
        foreach (var top in new[] { "src", "plugins" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, top), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
                var text = File.ReadAllText(file);
                foreach (Match m in ExceptionFirst.Matches(text))
                    found.Add($"{Path.GetRelativePath(root, file)}:{text[..m.Index].Count(c => c == '\n') + 1}");
            }
        Assert.True(found.Count == 0, "log calls that receive an exception object (log QdLogSafe.Failure(ex) instead): " + string.Join(", ", found));
    }

    [Fact]
    public void TheSourceScan_SeesTheCallsItIsMeantToCatch()
    {
        Assert.Matches(ExceptionFirst, "_logger.LogWarning(ex, \"failed {X}\", x);");
        Assert.Matches(ExceptionFirst, "logger.LogError(\n    sendEx,\n    \"failed\");");
        Assert.Matches(ExceptionFirst, "logger.LogDebug(t.Exception?.GetBaseException(), \"failed\");");
        Assert.DoesNotMatch(ExceptionFirst, "_logger.LogWarning(\"failed {Failure}\", QdLogSafe.Failure(ex));");
        Assert.DoesNotMatch(ExceptionFirst, "_logger.LogWarning(message);");
    }

    [Fact]
    public void Failure_NamesTheTypeAndTheStackOfEveryException_AndMasksTheSecrets()
    {
        InvalidOperationException error;
        try { throw Failure(); }
        catch (InvalidOperationException e) { error = e; }
        var text = Qodalis.Server.Secrets.QdLogSafe.Failure(error);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("outer", text);
        Assert.Contains("cannot open", text);
        Assert.Contains(nameof(Failure_NamesTheTypeAndTheStackOfEveryException_AndMasksTheSecrets), text); // the stack trace
        Assert.DoesNotContain(Password, text);
        Assert.Equal(string.Empty, Qodalis.Server.Secrets.QdLogSafe.Failure(null));
    }

    [Fact]
    public async Task AFailingEventHandler_LogsNoSecret_ButTheTypeAndTheStack()
    {
        var log = new CapturingLoggerProvider();
        var bus = new QdEventBus(log.Typed<QdEventBus>());
        bus.Subscribe("thing:*", (_, _) => throw Failure());
        await bus.PublishAsync("thing:happened");
        var entry = await log.WaitForAsync(e => e.Message.Contains("Event handler"));
        log.AssertClean(Password);
        Assert.Null(entry.Exception);
        Assert.Contains("InvalidOperationException", entry.All);
        Assert.Contains("cannot open", entry.All);
    }

    [Fact]
    public async Task AConfigProviderThatFails_LogsNoSecret()
    {
        var log = new CapturingLoggerProvider();
        var registry = new QdConfigRegistry();
        registry.Add(new ReadOnlyProvider("bad", fail: Failure()));
        registry.Start();
        var service = new QdConfigService(registry, null, log.Typed<QdConfigService>());
        await service.ListAsync(QdConfigContext.For(null, "api"));
        Assert.NotEmpty(log.Entries);
        log.AssertClean(Password);
        Assert.All(log.Entries, e => Assert.Null(e.Exception));
    }

    private sealed class FailingProvider : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => throw Failure();
        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) => throw Failure();
    }

    [Fact]
    public async Task ADataExplorerDriverThatFails_LogsNoSecret()
    {
        var log = new CapturingLoggerProvider();
        var registry = new DataExplorerRegistry();
        registry.Register(new FailingProvider(), new DataExplorerProviderOptions { Name = "s", Description = "s", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Sqlite });
        var executor = new DataExplorerExecutorService(registry, log.Typed<DataExplorerExecutorService>(), new ServiceCollection().BuildServiceProvider());
        var caller = new DataExplorerCaller { UserId = "a", UserName = "A", HasPermission = _ => true };
        var result = await executor.ExecuteAsync(new DataExplorerExecuteRequest { Source = "s", Query = "SELECT 1" }, caller);
        Assert.False(result.Success);
        Assert.NotEmpty(log.Entries);
        log.AssertClean(Password);
        Assert.All(log.Entries, e => Assert.Null(e.Exception));
    }
}

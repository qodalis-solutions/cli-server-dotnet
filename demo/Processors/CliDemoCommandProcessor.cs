using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;

namespace Qodalis.Server.Demo.Processors;

/// <summary>The <c>demo</c> command: examples of what a server command can write.</summary>
public class CliDemoCommandProcessor : CliCommandProcessor
{
    public override string Command { get; set; } = "demo";
    public override string Description { get; set; } = "Examples of server command output";
    public override bool? AllowUnlistedCommands { get; set; } = false;

    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; } = new ICliCommandProcessor[]
    {
        new CliDemoOutputProcessor(),
        new CliDemoFailEventProcessor(),
        new CliDemoOrderProcessor(),
    };

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult("Usage: demo output [--prompt] | demo fail-event | demo order");
}

/// <summary><c>demo fail-event</c>: publishes <c>demo:fail</c>, which the group <c>demo.always-fails</c> never handles: after its attempts it is a dead letter.</summary>
public class CliDemoFailEventProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "fail-event";
    public override string Description { get; set; } = "Publishes an event a demo group always fails on, so dead letters and replay can be tried";

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (DemoEvents.Bus is not { } bus)
        {
            output.Error("The demo events are not set up.");
            return 1;
        }
        await bus.PublishAsync("demo:fail", new { n = Environment.TickCount64 % 1000 }, null, cancellationToken);
        output.Success("Published demo:fail. The group demo.always-fails fails on it three times (5 s and 30 s apart), then it is a dead letter: events dead-letters --group demo.always-fails");
        return 0;
    }
}

/// <summary><c>demo order</c>: publishes <c>demo:order-placed</c>, which only holders of <c>demo:read</c> receive.</summary>
public class CliDemoOrderProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "order";
    public override string Description { get; set; } = "Publishes demo:order-placed (only holders of demo:read receive it)";

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (DemoEvents.Bus is not { } bus) return 1;
        await bus.PublishAsync("demo:order-placed", new { orderId = $"o-{Environment.TickCount64 % 10000}", total = 42 }, null, cancellationToken);
        output.Success("Published demo:order-placed.");
        return 0;
    }
}

/// <summary>
/// <c>demo output [--prompt]</c>: one of every output v2 block with fixed data, the same in the Node, Python and
/// .NET servers so their output can be compared. <c>--prompt</c> also asks one confirm (flag <c>--yes</c>).
/// </summary>
public class CliDemoOutputProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "output";
    public override string Description { get; set; } = "Writes one of every output block (server output v2)";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor { Name = "prompt", Description = "Also ask one confirm", Type = CommandParameterType.Boolean },
        new CliCommandParameterDescriptor { Name = "yes", Description = "Answer the confirm with yes", Type = CommandParameterType.Boolean },
    ];

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Heading("Output v2", level: 1, icon: CliIcons.Star);
        output.Rich([Span.Of("2", bold: true), Span.Of(" jobs failed", tone: CliTones.Error)]);

        output.Table(
            new object?[][]
            {
                ["backup", "running", 1048576, 1500, "2026-12-03T10:15:00Z", true, new[] { "db", "nightly" }],
                ["prune", "failed", null, 303000, null, false, Array.Empty<string>()],
            },
            [
                Col.Text("Name"),
                Col.Status("State", new() { ["running"] = CliTones.Success, ["failed"] = CliTones.Error }),
                Col.Bytes("Size"),
                Col.Duration("Took"),
                Col.DateTime("Last run"),
                Col.Bool("On"),
                Col.Tags("Tags"),
            ],
            new CliTableOptions
            {
                Page = new(0, 2),
                Total = 5,
                HasMore = true,
                RowCommand = row => $"server jobs show {((object?[])row)[0]}",
            });

        output.KeyValue(
        [
            Entry("Uptime", CliTyped.Duration(7500000)),
            Entry("Memory", CliTyped.Bytes(1610612736)),
            Entry("State", CliTyped.Status("running", new() { ["running"] = CliTones.Success })),
            Entry("Version", "1.0.0"),
        ]);

        output.Panel("Server", inner =>
        {
            inner.KeyValue([Entry("Uptime", CliTyped.Duration(250))]);
            inner.Badges([new CliBadge { Label = "node", Tone = CliTones.Accent }, new CliBadge { Label = "beta" }]);
        }, tone: CliTones.Info);

        output.Tree(
        [
            new CliTreeNode
            {
                Label = "src",
                Icon = CliIcons.Folder,
                Children =
                [
                    new CliTreeNode { Label = "index.ts", Icon = CliIcons.File },
                    new CliTreeNode { Label = "lib", Children = [new CliTreeNode { Label = "a.ts" }] },
                ],
            },
            new CliTreeNode { Label = "README.md" },
        ]);

        output.Code("SELECT 1;", language: "sql", title: "Query");
        output.Diff("-a\n+b");
        output.Sparkline([1, 2.5, 3], title: "CPU", unit: "%");
        output.Bar(
        [
            new CliChartItem { Label = "data", Value = 12, Tone = CliTones.Warning },
            new CliChartItem { Label = "logs", Value = 1.5 },
        ], title: "Disk", unit: " GB");
        output.Callout("warning", "2 jobs failed", title: "Heads up");
        output.Link("https://cli.qodalis.com/docs", "Docs");

        output.Emit(new ProgressOutput { Id = "g1", Label = "Working", Value = 1, Total = 2 });
        output.Emit(new ProgressOutput { Id = "g1", Label = "Finished", Value = 2, Total = 2, Done = true });

        if (IsSet(command, "prompt"))
        {
            var yes = await output.ConfirmAsync("Continue?", @default: true, flag: "yes");
            output.Text(yes ? "Answer: yes" : "Answer: no");
        }

        output.Actions(
        [
            new CliAction { Label = "Restart", Command = "admin restart" },
            new CliAction { Label = "Logs", Command = "server logs", Tone = CliTones.Muted },
        ]);
        return 0;
    }

    private static KeyValuePair<string, object?> Entry(string key, object? value) => new(key, value);

    /// <summary>A flag set to true or "true".</summary>
    private static bool IsSet(CliProcessCommand command, string flag) =>
        command.Args.TryGetValue(flag, out var value) && value?.ToString() is "True" or "true";
}

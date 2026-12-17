using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Health;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Admin.Commands;

/// <summary>
/// <c>attention</c>: what needs attention on the server now (failing outside services, failing jobs, what other
/// plugins and the host contribute), as <c>GET /api/v1/qcli/attention</c>. Needs <c>admin:access</c>.
/// </summary>
public sealed class AttentionCommandProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "attention";
    public override string Description { get; set; } =
        "Lists what needs attention: failing outside services, failing jobs and what plugins and the host contribute";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliRoutePolicy.AdminAccess];
    public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("attention", "The items now (cached for 30 seconds)")];

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var result = await services.GetRequiredService<CliAttentionService>().GetAsync(cancellationToken);
        if (result.Items.Count == 0)
        {
            output.Success("Nothing needs attention.");
            return 0;
        }
        var rows = result.Items
            .Select(i => new object?[] { i.Level, i.Title, i.Detail, i.Count is { } c ? CliTyped.Number(c) : null })
            .ToList();
        output.Table(rows, [Col.Text("Level"), Col.Text("Title"), Col.Text("Detail"), Col.Text("Count")]);
        return 0;
    }
}

using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Reports;

/// <summary><c>reports origins</c>: the definition sources and what they hold; <c>reports origins reload &lt;id&gt;</c> loads one now.</summary>
internal sealed class OriginsGroup : ReportsProcessor
{
    public OriginsGroup(ReportsService service, IServiceProvider services) : base(service, services, "origins", "Where reports come from: the definition sources (reload <id> loads one now)")
    {
        RequiredPermissions = [ReportsPermissions.Admin];
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean)];
        Processors = [new OriginsReload(service, services)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var sources = await Service.DefinitionSourcesAsync(caller, ct);
        if (Flag(command, "json")) return Json(output, sources);
        output.Table(sources.Select(s => new object?[] { s.Id, s.Title, s.Kind, s.Mode, s.Reports, s.LastLoadedAt ?? "", s.Error ?? "" }).ToList(),
            [Col.Code("Id"), Col.Text("Title"), Col.Text("Kind"), Col.Text("Mode"), Col.Number("Reports"), Col.Text("Loaded"), Col.Text("Error")]);
        return 0;
    }
}

internal sealed class OriginsReload : ReportsProcessor
{
    public OriginsReload(ReportsService service, IServiceProvider services) : base(service, services, "reload", "Loads a definition source now: reports origins reload <id>")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Admin];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var info = await Service.ReloadDefinitionSourceAsync(Id(command, "name the source: reports origins reload <id>"), caller, ct);
        output.Success($"Reloaded {info.Id}: {info.Reports} report(s).");
        return 0;
    }
}

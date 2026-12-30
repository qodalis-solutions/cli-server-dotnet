using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Plugin.Flows.Yaml;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What the sources part of the service needs of the definition sources (set by the plugin once they exist).</summary>
public interface IFlowSourcesPort
{
    IReadOnlyList<FlowSourceRow> List();

    Task<FlowSourceRow> ReloadAsync(string id, CancellationToken ct);

    /// <summary>The title of a source (<c>OriginTitle</c> of a flow).</summary>
    string? TitleOf(string source);
}

/// <summary>A flow a definition source holds, applied with the source's trust (no permission or escalation checks).</summary>
/// <param name="Definition">The definition in the stored form (<c>{ schema: 1, nodes, edges }</c>).</param>
/// <param name="Enabled">The document's <c>enabled</c> key; null when it has none.</param>
/// <param name="Detail">The file the flow was read from; null for code.</param>
public sealed record SourceFlowInput(string Name, string Title, string Description, JsonNode? Definition, bool? Enabled, string Hash, string Source, string? Detail);

/// <summary>What <see cref="FlowsService.ApplySourceFlowAsync"/> did.</summary>
public enum FlowApplyResult
{
    Created,
    Updated,
    Restored,
    Unchanged,
}

/// <summary>The flow of a source that another source, code or the Console could clash with.</summary>
public sealed record FlowSourceLookup(string Origin, string? OriginSource, bool Missing);

public sealed partial class FlowsService
{
    private IFlowSourcesPort? _sources;

    /// <summary>Set by the plugin once the definition sources exist.</summary>
    public void SetSources(IFlowSourcesPort port) => _sources = port;

    private string? OriginTitleOf(string? source)
    {
        if (source == null) return null;
        var title = _options.OriginTitle?.Invoke(source) ?? _sources?.TitleOf(source);
        return string.IsNullOrEmpty(title) ? null : title;
    }

    /// <summary>The definition sources with their state (<c>flows:admin</c>).</summary>
    public IReadOnlyList<FlowSourceRow> ListSources(QdPrincipal caller)
    {
        Require(caller, FlowsPermissions.Admin);
        return _sources?.List() ?? [];
    }

    /// <summary>Reloads a source now (<c>flows:admin</c>; audited as <c>flows.source.reload</c>).</summary>
    public async Task<FlowSourceRow> ReloadSourceAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Admin);
        if (_sources == null) throw FlowsException.NotFound("source");
        var info = await _sources.ReloadAsync(id, ct);
        await AuditAsync("flows.source.reload", caller, $"flows-source:{id}", $"Reloaded the flow definition source {id}", new() { ["source"] = id }, ct);
        return info;
    }

    /// <summary>Reads source text like the API does (the permission catalog and command permissions count as warnings).</summary>
    public FlowYamlResult ReadSourceText(string text) => ReadYaml(JsonValue.Create(text), null);

    /// <summary>The problems of a definition (a source checks its flows before applying them).</summary>
    public IReadOnlyList<FlowIssue> DefinitionIssues(JsonNode? definition) => IssuesOf(DefinitionOf(definition));

    /// <summary>A flow by name, for a source's conflict checks (no permission: sources are the system).</summary>
    public async Task<FlowSourceLookup?> FindForSourceAsync(string name, CancellationToken ct = default)
    {
        var flow = await _store.GetFlowAsync(name, ct);
        return flow == null ? null : new FlowSourceLookup(flow.Origin, flow.OriginSource, flow.Missing);
    }

    private const int SourcePage = 100;

    /// <summary>The names of the code flows a source owns (also those it no longer lists).</summary>
    public async Task<IReadOnlyList<string>> SourceFlowNamesAsync(string source, CancellationToken ct = default)
    {
        var names = new List<string>();
        for (var page = 1; ; page++)
        {
            var rows = await _store.ListFlowsAsync(new FlowListQuery { Origin = source, Paging = new FlowPageRequest(page, SourcePage) }, ct);
            names.AddRange(rows.Items.Where(r => r.Origin == FlowOrigins.Code && r.OriginSource == source).Select(r => r.Name));
            if (rows.Items.Count < SourcePage) return names;
        }
    }

    /// <summary>Code flows whose source is not one of the known ones and which are not yet marked missing (a source taken out of the configuration).</summary>
    public async Task<IReadOnlyList<(string Name, string OriginSource)>> OrphanedSourceFlowsAsync(Func<string, bool> known, CancellationToken ct = default)
    {
        var found = new List<(string, string)>();
        for (var page = 1; ; page++)
        {
            var rows = await _store.ListFlowsAsync(new FlowListQuery { Origin = FlowOrigins.Code, Paging = new FlowPageRequest(page, SourcePage) }, ct);
            foreach (var row in rows.Items)
                if (row.Origin == FlowOrigins.Code && !row.Missing && row.OriginSource != null && !known(row.OriginSource)) found.Add((row.Name, row.OriginSource));
            if (rows.Items.Count < SourcePage) return found;
        }
    }

    /// <summary>
    /// Creates or updates the code flow of a source: a changed content hash publishes a new version (note <c>from &lt;detail&gt;</c>), an unchanged one does
    /// nothing, a missing one that came back is restored. <c>Enabled</c> follows the document when it has the key (then the Console may not change it),
    /// else a new flow is enabled and an existing one keeps its state.
    /// </summary>
    public async Task<FlowApplyResult> ApplySourceFlowAsync(SourceFlowInput input, CancellationToken ct = default)
    {
        var definition = DefinitionOf(input.Definition);
        var existing = await _store.GetFlowAsync(input.Name, ct);
        if (existing != null && existing.Origin != FlowOrigins.Code) throw FlowsException.NameTaken(input.Name);
        var now = Now();
        const string by = "system";
        var enabledBySource = input.Enabled != null;
        var note = $"from {input.Detail ?? "code"}";
        if (existing == null)
        {
            var enabled = input.Enabled ?? true;
            var flow = new FlowRecord
            {
                Id = Guid.NewGuid().ToString(), Name = input.Name, Title = input.Title, Description = input.Description, Enabled = enabled, PublishedVersion = 1, HasDraftChanges = false,
                Trigger = TriggerOf(definition), Limits = LimitsOf(definition), Runners = RunnersOf(definition), Scope = ScopeOf(definition), Origin = FlowOrigins.Code, OriginSource = input.Source, OriginDetail = input.Detail, ContentHash = input.Hash,
                Missing = false, EnabledBySource = enabledBySource, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, Draft = definition, DraftRevision = 1,
            };
            await InsertAsync(flow, ct);
            await _store.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = (JsonObject)definition.DeepClone(), Note = note, PublishedAt = now, PublishedBy = by }, ct);
            await EmitAsync("flow:created", flow, ct);
            await EmitAsync("flow:published", flow, ct, 1);
            if (enabled) await EmitAsync("flow:enabled", flow, ct);
            return FlowApplyResult.Created;
        }
        var restoring = existing.Missing;
        var nowEnabled = input.Enabled ?? (restoring || existing.Enabled);
        var sameDetail = existing.OriginSource == input.Source && existing.OriginDetail == input.Detail;
        if (existing.ContentHash == input.Hash && !restoring && sameDetail) return FlowApplyResult.Unchanged;
        var version = existing.PublishedVersion;
        if (existing.ContentHash != input.Hash || existing.PublishedVersion == null)
        {
            var next = existing with { Title = input.Title, Description = input.Description, Draft = definition, HasDraftChanges = false, UpdatedAt = now, UpdatedBy = by };
            if (!await _store.UpdateFlowAsync(next, existing.DraftRevision, ct))
                throw FlowsException.Conflict((await _store.GetFlowAsync(existing.Id, ct))?.DraftRevision ?? existing.DraftRevision);
            var newest = (await _store.ListVersionsAsync(existing.Id, new FlowPageRequest(1, 1), ct)).Items.FirstOrDefault();
            version = Math.Max(newest?.Version ?? 0, existing.PublishedVersion ?? 0) + 1;
            await _store.InsertVersionAsync(new FlowVersionRecord { FlowId = existing.Id, Version = version.Value, Definition = (JsonObject)definition.DeepClone(), Note = note, PublishedAt = now, PublishedBy = by }, ct);
        }
        await _store.SetFlowStateAsync(existing.Id, new FlowStatePatch
        {
            PublishedVersion = new FlowSet<int?>(version), DraftChanged = false, Trigger = TriggerOf(definition), Limits = LimitsOf(definition), Runners = new FlowSet<FlowActors?>(RunnersOf(definition)), Scope = new FlowSet<FlowScope?>(ScopeOf(definition)), ContentHash = new FlowSet<string?>(input.Hash),
            Origin = FlowOrigins.Code, OriginSource = new FlowSet<string?>(input.Source), OriginDetail = new FlowSet<string?>(input.Detail), Missing = false, EnabledBySource = enabledBySource, Enabled = nowEnabled,
        }, new FlowStamp(now, new FlowSet<string?>(by)), ct);
        if (version != existing.PublishedVersion) await EmitAsync("flow:published", existing, ct, version);
        if (nowEnabled != existing.Enabled) await EmitAsync(nowEnabled ? "flow:enabled" : "flow:disabled", existing, ct);
        return restoring ? FlowApplyResult.Restored : FlowApplyResult.Updated;
    }

    /// <summary>A flow a source no longer has: disabled and marked <c>missing</c>; its versions and runs stay.</summary>
    public async Task MarkSourceFlowsMissingAsync(string source, IEnumerable<string> names, CancellationToken ct = default)
    {
        var now = Now();
        foreach (var name in names)
        {
            var flow = await _store.GetFlowAsync(name, ct);
            if (flow == null || flow.Origin != FlowOrigins.Code || flow.OriginSource != source || flow.Missing) continue;
            await _store.SetFlowStateAsync(flow.Id, new FlowStatePatch { Missing = true, Enabled = false }, new FlowStamp(now, new FlowSet<string?>("system")), ct);
            if (flow.Enabled) await EmitAsync("flow:disabled", flow, ct);
        }
    }

    /// <summary>
    /// Imports a flow of a <c>seed</c> source once as a normal editable flow (origin <c>ui</c>, the source kept for information). False when the name exists.
    /// A document that marks the flow enabled has it published and enabled.
    /// </summary>
    public async Task<bool> SeedFlowAsync(SourceFlowInput input, CancellationToken ct = default)
    {
        var existing = await _store.GetFlowAsync(input.Name, ct);
        if (existing != null)
        {
            // a code flow of this very source that the source gave up (its mode changed from code to seed): it becomes an editable flow
            if (existing.Origin != FlowOrigins.Code || existing.OriginSource != input.Source || !existing.Missing) return false;
            await _store.SetFlowStateAsync(existing.Id, new FlowStatePatch
            {
                Origin = FlowOrigins.Ui, Missing = false, EnabledBySource = false, ContentHash = new FlowSet<string?>(null), OriginDetail = new FlowSet<string?>(input.Detail),
            }, new FlowStamp(Now(), new FlowSet<string?>("system")), ct);
            return true;
        }
        var view = await CreateAsync(SystemCaller, new FlowCreateRequest
        {
            Name = JsonValue.Create(input.Name), Title = JsonValue.Create(input.Title), Description = JsonValue.Create(input.Description), Definition = input.Definition?.DeepClone(),
        }, audit: false, ct);
        await _store.SetFlowStateAsync(view.Id, new FlowStatePatch { OriginSource = new FlowSet<string?>(input.Source), OriginDetail = new FlowSet<string?>(input.Detail) },
            new FlowStamp(Now(), new FlowSet<string?>("system")), ct);
        if (input.Enabled == true)
        {
            await PublishAsync(SystemCaller, view.Id, JsonValue.Create($"from {input.Detail ?? "code"}"), ct);
            await SetEnabledAsync(SystemCaller, view.Id, true, ct);
        }
        return true;
    }
}

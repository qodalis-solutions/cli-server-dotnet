using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>Who owns the reports of a definition source (definition sources contract, section 4).</summary>
public enum ReportDefinitionMode
{
    /// <summary>The source owns its reports: <c>origin: code</c>, read-only in the Console, replaced and removed as the source changes.</summary>
    Code,

    /// <summary>The source's reports are imported once as Console (<c>ui</c>) reports; an existing id is never touched and a deleted one is not made again.</summary>
    Seed,
}

/// <summary>What a source gets to load with.</summary>
public sealed class ReportDefinitionLoadContext
{
    public required ILogger Logger { get; init; }
    public required IServiceProvider Services { get; init; }

    /// <summary>The plugin's own state folder (null in a host without a data directory).</summary>
    public string? StateDir { get; init; }

    /// <summary>The folder relative paths of code-made sources are under (the host's content root).</summary>
    public required string ContentRoot { get; init; }
}

/// <summary>
/// A place report definitions come from: configuration, files, a folder, a package, a URL, or a store of the host's own. Register with
/// <c>o.AddDefinitionSource(source)</c> / <c>AddDefinitionSource&lt;T&gt;()</c>, or as <c>IReportDefinitionSource</c> in DI. <see cref="LoadAsync"/>
/// returns the whole set each time; the plugin compares it with the previous one (added, changed, removed) and validates every definition
/// exactly like <c>AddReport</c>.
/// </summary>
public interface IReportDefinitionSource
{
    /// <summary>Unique per server: <c>^[a-z0-9][a-z0-9._-]{0,63}$</c>.</summary>
    string Id { get; }

    /// <summary>Shown in the Console's origin badge (<c>From files</c>).</summary>
    string? Title => null;

    ReportDefinitionMode Mode => ReportDefinitionMode.Code;

    /// <summary>The whole set now. Set <see cref="ReportDefinition.OriginDetail"/> on each (a file, a key, a URL) for the messages.</summary>
    Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken);

    /// <summary>A token that fires when the source changed (the plugin reloads it, debounced, and asks for a new token each time); null: no change signal.</summary>
    IChangeToken? Watch() => null;
}

/// <summary>A definition that cannot be used: names where (<see cref="Detail"/>: file, key or URL) and what (<see cref="Path"/> inside the definition, <see cref="Reason"/>).</summary>
public sealed class ReportDefinitionSourceException : Exception
{
    public ReportDefinitionSourceException(string? detail, string? path, string reason, Exception? inner = null) : base(Compose(detail, path, reason), inner)
    {
        Detail = detail ?? "";
        Path = path ?? "";
        Reason = reason;
    }

    public string Detail { get; }
    public string Path { get; }
    public string Reason { get; }

    private static string Compose(string? detail, string? path, string reason) =>
        string.Join(": ", new[] { detail, path, reason }.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>Reads a text (a file, a URL answer, a resource) as definitions: one definition, a list, or the export wrappers <c>{ definition }</c> and <c>{ definitions }</c>.</summary>
internal static class ReportsDefinitionContent
{
    public static List<ReportDefinition> Parse(string text, string? detail)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text.TrimStart('﻿'));
        }
        catch (JsonException)
        {
            throw new ReportDefinitionSourceException(detail, "", "is not valid JSON");
        }
        var list = new List<ReportDefinition>();
        var (nodes, prefixed) = Unwrap(root, detail);
        for (var i = 0; i < nodes.Count; i++)
        {
            var prefix = prefixed ? $"[{i}]" : "";
            var def = One(nodes[i], detail, prefix);
            if (list.Any(d => d.Id == def.Id)) throw new ReportDefinitionSourceException(detail, Join(prefix, "id"), $"duplicate id \"{def.Id}\" in this file");
            list.Add(def);
        }
        return list;
    }

    /// <summary>A single definition (a configuration child); <paramref name="path"/> prefixes the paths of faults.</summary>
    public static ReportDefinition One(JsonNode? node, string? detail, string prefix = "")
    {
        if (node is not JsonObject) throw new ReportDefinitionSourceException(detail, prefix, "the definition must be an object");
        try
        {
            var def = ReportsValidation.Validate(node);
            def.OriginDetail = detail;
            return def;
        }
        catch (ReportException e) when (e.Code == "invalid_definition")
        {
            var path = e.Extra.TryGetValue("path", out var p) ? p?.ToString() ?? "" : "";
            throw new ReportDefinitionSourceException(detail, Join(prefix, path), e.Message);
        }
    }

    private static string Join(string prefix, string path) => prefix == "" ? path : path == "" ? prefix : $"{prefix}.{path}";

    private static (List<JsonNode?> Nodes, bool Prefixed) Unwrap(JsonNode? root, string? detail)
    {
        if (root is JsonArray array) return ([.. array], true);
        if (root is JsonObject obj && obj["id"] == null)
        {
            if (obj.ContainsKey("definitions"))
            {
                if (obj["definitions"] is not JsonArray many) throw new ReportDefinitionSourceException(detail, "definitions", "must be a list");
                return ([.. many], true);
            }
            if (obj.ContainsKey("definition"))
            {
                if (obj["definition"] is not JsonObject) throw new ReportDefinitionSourceException(detail, "definition", "the definition must be an object");
                return ([obj["definition"]], false);
            }
        }
        return ([root], false);
    }
}

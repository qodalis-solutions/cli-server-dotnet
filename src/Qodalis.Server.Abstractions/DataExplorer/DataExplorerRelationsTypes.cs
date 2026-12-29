using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>The limits of the relations and access operations.</summary>
public static class DataExplorerRelationLimits
{
    /// <summary>The most objects one relations answer holds when a request names no limit.</summary>
    public const int DefaultLimit = 200;

    /// <summary>The most objects one relations answer holds, whatever a request asks.</summary>
    public const int MaxLimit = 500;

    /// <summary>The most fields one object of a relations answer lists; the rest is counted in <c>MoreFields</c>.</summary>
    public const int MaxFields = 60;

    /// <summary>The most objects the server examines for one access answer.</summary>
    public const int AccessMaxObjects = 1000;
}

/// <summary>What the server asks of <see cref="IDataExplorerProvider.ListRelationsAsync"/>: the namespace and the search text the answer is narrowed by.</summary>
public class DataExplorerRelationsRequest
{
    /// <summary>Gets or sets the schema or database to read; <c>null</c> for all.</summary>
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the case-insensitive text an object's name contains.</summary>
    public string? Q { get; set; }
}

/// <summary>A field of an object in a relations answer.</summary>
public class DataExplorerRelationField
{
    /// <summary>Gets or sets the name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the type.</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets the kind of key the field is part of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerFieldKey? Key { get; set; }

    /// <summary>Gets or sets whether the field allows null values.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Nullable { get; set; }
}

/// <summary>An object (a table or view) of a relations answer, named as <c>/objects</c> names it.</summary>
public class DataExplorerRelationObject
{
    /// <summary>Gets or sets the name to pass back to the server.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the schema or database, when the source has that level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the name to show (a provider may leave it out: the server derives it).</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the type: <c>table</c>, <c>view</c>, ...</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets the fields.</summary>
    public List<DataExplorerRelationField> Fields { get; set; } = [];

    /// <summary>Gets or sets how many more fields the object has than <see cref="Fields"/> lists.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MoreFields { get; set; }
}

/// <summary>One end of a relation: an object and its fields, in key order.</summary>
public class DataExplorerRelationEnd
{
    /// <summary>Gets or sets the object's name.</summary>
    public required string Object { get; set; }

    /// <summary>Gets or sets the fields, in key order.</summary>
    public List<string> Fields { get; set; } = [];
}

/// <summary>A foreign key: <see cref="From"/> references <see cref="To"/>. Composite keys keep their fields in constraint order.</summary>
public class DataExplorerRelation
{
    /// <summary>Gets or sets the name of the key, when the engine names it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Gets or sets the referencing end.</summary>
    public required DataExplorerRelationEnd From { get; set; }

    /// <summary>Gets or sets the referenced end.</summary>
    public required DataExplorerRelationEnd To { get; set; }

    /// <summary>Gets or sets the delete rule, lower case: <c>no action</c>, <c>restrict</c>, <c>cascade</c>, <c>set null</c>, <c>set default</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnDelete { get; set; }

    /// <summary>Gets or sets the update rule, lower case.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnUpdate { get; set; }
}

/// <summary>What a provider answers for relations: its objects and every relation among them (the server filters and limits them).</summary>
public class DataExplorerRelationsResult
{
    /// <summary>Gets or sets the objects.</summary>
    public List<DataExplorerRelationObject> Objects { get; set; } = [];

    /// <summary>Gets or sets the relations.</summary>
    public List<DataExplorerRelation> Relations { get; set; } = [];
}

/// <summary>What <c>GET /relations</c> answers.</summary>
public class DataExplorerRelations
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets whether more objects exist than the answer holds.</summary>
    public bool Truncated { get; set; }

    /// <summary>Gets or sets how many objects match the filters before the limit.</summary>
    public int Total { get; set; }

    /// <summary>Gets or sets the objects, by name, at most the limit.</summary>
    public List<DataExplorerRelationObject> Objects { get; set; } = [];

    /// <summary>Gets or sets the relations whose two ends are listed and whose fields are all visible.</summary>
    public List<DataExplorerRelation> Relations { get; set; } = [];
}

/// <summary>How much of the objects an account may do something with.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerAccessLevel { All, Some, None, Unknown }

/// <summary>Whether an account may do one thing.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerAccessFlag { Yes, No, Unknown }

/// <summary>What the account may do, in four words.</summary>
public class DataExplorerAccessSummary
{
    /// <summary>Gets or sets whether the account reads the objects.</summary>
    public DataExplorerAccessLevel Read { get; set; }

    /// <summary>Gets or sets whether the account writes the objects.</summary>
    public DataExplorerAccessLevel Write { get; set; }

    /// <summary>Gets or sets whether the account changes the schema.</summary>
    public DataExplorerAccessFlag Ddl { get; set; }

    /// <summary>Gets or sets whether the account administers the server or database.</summary>
    public DataExplorerAccessFlag Admin { get; set; }
}

/// <summary>The effective privileges of the account on one object (lower-case verbs: select, insert, update, delete, ...).</summary>
public class DataExplorerAccessObject
{
    /// <summary>Gets or sets the object, named as <c>/objects</c> names it.</summary>
    public required string Object { get; set; }

    /// <summary>Gets or sets the schema or database, when the source has that level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the privileges, as the engine spells them, lower case.</summary>
    public List<string> Privileges { get; set; } = [];
}

/// <summary>What a provider receives for <see cref="IDataExplorerProvider.DescribeAccessAsync"/>.</summary>
public class DataExplorerAccessRequest
{
    /// <summary>
    /// Lists the objects the source lists for the caller (after <c>AllowedObjects</c>), at most
    /// <see cref="DataExplorerRelationLimits.AccessMaxObjects"/>. A provider that needs none (Redis, or one that reads its own
    /// catalog) does not call it, so the server lists nothing.
    /// </summary>
    public required Func<Task<List<DataExplorerObject>>> Objects { get; init; }

    /// <summary>Whether <c>AllowedObjects</c> allows an object (the name and the namespace), for a provider that enumerates objects itself.</summary>
    public required Func<string, string?, bool> Allowed { get; init; }
}

/// <summary>Who the source connects as.</summary>
public class DataExplorerAccessAccount
{
    /// <summary>Gets or sets the account's name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the host part of the account, when the engine has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Host { get; set; }

    /// <summary>Gets or sets the database the account is in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Database { get; set; }

    /// <summary>Gets or sets whether the account is a superuser.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Superuser { get; set; }
}

/// <summary>The server's product and version.</summary>
public class DataExplorerAccessServer
{
    /// <summary>Gets or sets the product's name.</summary>
    public string Product { get; set; } = string.Empty;

    /// <summary>Gets or sets the version text.</summary>
    public string Version { get; set; } = string.Empty;
}

/// <summary>What a provider answers for access; the server filters, pages and hides what the caller may not see.</summary>
public class DataExplorerAccessResult
{
    /// <summary>Gets or sets who the source connects as.</summary>
    public required DataExplorerAccessAccount Account { get; set; }

    /// <summary>Gets or sets the roles of the account.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Roles { get; set; }

    /// <summary>Gets or sets the server.</summary>
    public DataExplorerAccessServer Server { get; set; } = new();

    /// <summary>Gets or sets the summary.</summary>
    public DataExplorerAccessSummary Summary { get; set; } = new();

    /// <summary>Gets or sets the per-object privileges.</summary>
    public List<DataExplorerAccessObject> Objects { get; set; } = [];

    /// <summary>Gets or sets the engine's own statements or documents, verbatim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Grants { get; set; }

    /// <summary>Gets or sets the notes.</summary>
    public List<string> Notes { get; set; } = [];
}

/// <summary>The per-object list of <c>GET /access</c>, one page.</summary>
public class DataExplorerAccessObjects
{
    /// <summary>Gets or sets the objects of the page.</summary>
    public List<DataExplorerAccessObject> Items { get; set; } = [];

    /// <summary>Gets or sets how many objects match, after the search text.</summary>
    public int Total { get; set; }
}

/// <summary>What <c>GET /access</c> answers.</summary>
public class DataExplorerAccess
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets who the source connects as.</summary>
    public required DataExplorerAccessAccount Account { get; set; }

    /// <summary>Gets or sets the roles; left out for a caller without <c>data:manage</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Roles { get; set; }

    /// <summary>Gets or sets the server.</summary>
    public DataExplorerAccessServer Server { get; set; } = new();

    /// <summary>Gets or sets the source's own <c>ReadOnly</c>, repeated so a page can show both layers.</summary>
    public bool ReadOnlySource { get; set; }

    /// <summary>Gets or sets the summary.</summary>
    public DataExplorerAccessSummary Summary { get; set; } = new();

    /// <summary>Gets or sets the per-object privileges.</summary>
    public DataExplorerAccessObjects Objects { get; set; } = new();

    /// <summary>Gets or sets the grants; left out for a caller without <c>data:manage</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Grants { get; set; }

    /// <summary><c>true</c> when grants or roles exist and were left out because the caller lacks <c>data:manage</c>; absent otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GrantsHidden { get; set; }

    /// <summary>Gets or sets the notes.</summary>
    public List<string> Notes { get; set; } = [];
}

/// <summary>Helpers the providers share to shape the relations and access answers.</summary>
public static class DataExplorerAccessHelpers
{
    private static readonly string[] WriteVerbs = ["insert", "update", "delete"];

    /// <summary>A foreign key rule as text, lower case with spaces: <c>SET_NULL</c> and <c>SET NULL</c> become <c>set null</c>; <c>null</c> when there is none.</summary>
    /// <param name="rule">The rule as the engine wrote it.</param>
    public static string? ReferentialRuleOf(object? rule)
    {
        if (rule is null or DBNull) return null;
        var text = Convert.ToString(rule, System.Globalization.CultureInfo.InvariantCulture)!.Trim().ToLowerInvariant().Replace('_', ' ');
        return text.Length == 0 ? null : text;
    }

    private static DataExplorerAccessLevel LevelOf(int count, int total, DataExplorerAccessLevel empty)
    {
        if (total == 0) return empty;
        if (count == total) return DataExplorerAccessLevel.All;
        return count > 0 ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None;
    }

    /// <summary>
    /// The read and write words of a summary from the per-object privileges: <c>read</c> is <c>all</c> when every object has
    /// <c>select</c>, <c>some</c> when some has, <c>none</c> when none has; <c>write</c> is <c>all</c> when every object has
    /// <c>insert</c>, <c>update</c> and <c>delete</c>, <c>some</c> when some object has at least one of them. Without objects the
    /// answer is the given <paramref name="empty"/> words (<c>unknown</c> unless the provider knows better).
    /// </summary>
    /// <param name="objects">The per-object privileges.</param>
    /// <param name="emptyRead">The read word without objects.</param>
    /// <param name="emptyWrite">The write word without objects.</param>
    public static (DataExplorerAccessLevel Read, DataExplorerAccessLevel Write) AccessLevelsOf(
        IReadOnlyList<DataExplorerAccessObject> objects,
        DataExplorerAccessLevel emptyRead = DataExplorerAccessLevel.Unknown,
        DataExplorerAccessLevel emptyWrite = DataExplorerAccessLevel.Unknown)
    {
        var total = objects.Count;
        var reads = objects.Count(o => o.Privileges.Contains("select"));
        var someWrites = objects.Count(o => WriteVerbs.Any(v => o.Privileges.Contains(v)));
        var allWrites = objects.Count(o => WriteVerbs.All(v => o.Privileges.Contains(v)));
        return (
            LevelOf(reads, total, emptyRead),
            total == 0 ? emptyWrite : allWrites == total ? DataExplorerAccessLevel.All : someWrites > 0 ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None);
    }

    /// <summary>
    /// Runs one catalog call of an access report. A failure becomes a note and <c>default</c> (the report then says <c>unknown</c>
    /// for what the call would have told), except when the operation was cancelled or timed out: that is rethrown, so the server
    /// answers <c>cancelled</c> or <c>timeout</c>.
    /// </summary>
    /// <typeparam name="T">What the call returns.</typeparam>
    /// <param name="notes">Receives the note.</param>
    /// <param name="what">What the call reads, for the note ("the object privileges").</param>
    /// <param name="cancellationToken">The operation's token.</param>
    /// <param name="call">The catalog call.</param>
    public static async Task<T?> AttemptAccessAsync<T>(List<string> notes, string what, CancellationToken cancellationToken, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            notes.Add($"Could not read {what}: {DataExplorerSecrets.Scrub(ex.Message)}");
            return default;
        }
    }
}

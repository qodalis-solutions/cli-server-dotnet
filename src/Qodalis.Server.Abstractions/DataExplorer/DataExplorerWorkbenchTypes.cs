using System.Text.Json;
using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>What kind of database a source is: it decides what the object tree and the editor offer.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerKind { Relational, Document, Keyvalue, Search, Other }

/// <summary>What a source calls the things it holds.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerObjectTerm { Table, Collection, Key, Index, Object }

/// <summary>What a source calls the parts of a thing it holds.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerFieldTerm { Column, Field }

/// <summary>What groups the objects of a source, when it has such a level.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerNamespaceTerm { Schema, Database }

/// <summary>How a source browses an object. Travels as <c>false</c>, <c>"page"</c> or <c>"cursor"</c>.</summary>
[JsonConverter(typeof(DataExplorerBrowseModeConverter))]
public enum DataExplorerBrowseMode { None, Page, Cursor }

/// <summary>How a running query is stopped.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerCancelMode
{
    /// <summary>A running query is stopped on the database.</summary>
    Database,

    /// <summary>The server stops waiting and the database may finish the query.</summary>
    Request,
}

/// <summary>The kind of key a field is part of.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerFieldKey { Primary, Unique, Foreign }

/// <summary>The shape of a query plan.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerPlanFormat { Tree, Text }

/// <summary>Writes <see cref="DataExplorerBrowseMode"/> as <c>false</c>, <c>"page"</c> or <c>"cursor"</c>.</summary>
public sealed class DataExplorerBrowseModeConverter : JsonConverter<DataExplorerBrowseMode>
{
    /// <inheritdoc />
    public override DataExplorerBrowseMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.False:
            case JsonTokenType.Null:
                return DataExplorerBrowseMode.None;
            case JsonTokenType.String:
                return reader.GetString() switch
                {
                    "page" => DataExplorerBrowseMode.Page,
                    "cursor" => DataExplorerBrowseMode.Cursor,
                    _ => throw new JsonException("browse is false, \"page\" or \"cursor\""),
                };
            default:
                throw new JsonException("browse is false, \"page\" or \"cursor\"");
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DataExplorerBrowseMode value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case DataExplorerBrowseMode.Page:
                writer.WriteStringValue("page");
                break;
            case DataExplorerBrowseMode.Cursor:
                writer.WriteStringValue("cursor");
                break;
            default:
                writer.WriteBooleanValue(false);
                break;
        }
    }
}

/// <summary>The words a source uses for its things; the Console translates them.</summary>
public class DataExplorerTerms
{
    /// <summary>Gets or sets what the source calls its objects.</summary>
    public DataExplorerObjectTerm Object { get; set; }

    /// <summary>Gets or sets what the source calls the parts of an object.</summary>
    public DataExplorerFieldTerm Field { get; set; }

    /// <summary>Gets or sets what groups objects, when the source has such a level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerNamespaceTerm? Namespace { get; set; }
}

/// <summary>What a source can do, so the Console shows only what works.</summary>
public class DataExplorerCapabilities
{
    /// <summary>Gets or sets whether the source lists its objects.</summary>
    public bool Objects { get; set; }

    /// <summary>Gets or sets whether the source describes one object (fields, indexes, references, properties).</summary>
    public bool Describe { get; set; }

    /// <summary>Gets or sets how the source browses an object, by page or by cursor; none when it cannot.</summary>
    public DataExplorerBrowseMode Browse { get; set; }

    /// <summary>Gets or sets whether browse accepts one sort field.</summary>
    public bool BrowseSort { get; set; }

    /// <summary>Gets or sets whether the source counts the rows of an object.</summary>
    public bool Count { get; set; }

    /// <summary>Gets or sets whether the source explains a query.</summary>
    public bool Explain { get; set; }

    /// <summary>Gets or sets how a running query is stopped.</summary>
    public DataExplorerCancelMode Cancel { get; set; } = DataExplorerCancelMode.Request;

    /// <summary>Gets or sets whether one execute can answer with several result sets.</summary>
    public bool MultipleResults { get; set; }

    /// <summary>Gets or sets whether the query language has parameters.</summary>
    public bool Parameters { get; set; }

    /// <summary>Gets or sets whether the caller may export.</summary>
    public bool Export { get; set; }

    /// <summary>Gets or sets whether the server has the saved query store.</summary>
    public bool SavedQueries { get; set; }

    /// <summary>Gets or sets whether the caller may write shared saved queries.</summary>
    public bool ManageSavedQueries { get; set; }

    /// <summary>Gets or sets whether the source lists the relations between its objects (relational sources with foreign keys).</summary>
    public bool Relations { get; set; }

    /// <summary>Gets or sets whether the source reports who it connects as and what that account may do.</summary>
    public bool Access { get; set; }
}

/// <summary>
/// What a provider says it can do beyond what the server derives from the members it implements; a member left
/// <c>null</c> says nothing (the Node <c>Partial&lt;DataExplorerCapabilities&gt;</c>).
/// </summary>
public class DataExplorerCapabilityHints
{
    /// <summary>Gets or sets whether the source lists its objects.</summary>
    public bool? Objects { get; set; }

    /// <summary>Gets or sets whether the source describes one object.</summary>
    public bool? Describe { get; set; }

    /// <summary>Gets or sets how the source browses an object.</summary>
    public DataExplorerBrowseMode? Browse { get; set; }

    /// <summary>Gets or sets whether browse accepts one sort field.</summary>
    public bool? BrowseSort { get; set; }

    /// <summary>Gets or sets whether the source counts the rows of an object.</summary>
    public bool? Count { get; set; }

    /// <summary>Gets or sets whether the source explains a query.</summary>
    public bool? Explain { get; set; }

    /// <summary>Gets or sets how a running query is stopped (<see cref="DataExplorerCancelMode.Database"/> when the query is stopped on the database).</summary>
    public DataExplorerCancelMode? Cancel { get; set; }

    /// <summary>Gets or sets whether one execute can answer with several result sets.</summary>
    public bool? MultipleResults { get; set; }

    /// <summary>Gets or sets whether the query language has parameters.</summary>
    public bool? Parameters { get; set; }
}

/// <summary>A thing a source holds: a table, view, collection, key or index.</summary>
public class DataExplorerObject
{
    /// <summary>Gets or sets the name to pass back to the server (the server checks it is one the source lists).</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the schema or database, when the source has that level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the name to show.</summary>
    public required string Label { get; set; }

    /// <summary>Gets or sets the type: <c>table</c>, <c>view</c>, <c>collection</c>, <c>key</c>, <c>index</c>, ...</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets a finer type, such as the Redis type of a key.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subtype { get; set; }

    /// <summary>Gets or sets the row count, when cheap to know.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Rows { get; set; }
}

/// <summary>A request for one page of a source's objects. Paged by <c>Page</c> and <c>Size</c>, or by <c>Cursor</c>.</summary>
public class DataExplorerObjectsRequest
{
    /// <summary>Gets or sets the schema or database to list.</summary>
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the case-insensitive text the name contains.</summary>
    public string? Q { get; set; }

    /// <summary>Gets or sets the 1-based page.</summary>
    public int? Page { get; set; }

    /// <summary>Gets or sets the page size.</summary>
    public int? Size { get; set; }

    /// <summary>Gets or sets the cursor of the page, for a source that pages by cursor.</summary>
    public string? Cursor { get; set; }
}

/// <summary>What a provider answers for a page of objects (the server adds the source name).</summary>
public class DataExplorerObjectListing
{
    /// <summary>Gets or sets the objects of the page.</summary>
    public List<DataExplorerObject> Items { get; set; } = [];

    /// <summary>Gets or sets the total; absent when the source cannot tell (cursor paging).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Total { get; set; }

    /// <summary>Gets or sets the cursor of the next page; absent on the last.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

/// <summary>One page of a source's objects.</summary>
public class DataExplorerObjectsPage : DataExplorerObjectListing
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>A reference of a field to another object's field.</summary>
public class DataExplorerFieldReference
{
    /// <summary>Gets or sets the referenced object.</summary>
    public required string Object { get; set; }

    /// <summary>Gets or sets the referenced field.</summary>
    public required string Field { get; set; }
}

/// <summary>A column or field of an object.</summary>
public class DataExplorerField
{
    /// <summary>Gets or sets the name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the type.</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets whether the field allows null values.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Nullable { get; set; }

    /// <summary>Gets or sets the kind of key the field is part of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerFieldKey? Key { get; set; }

    /// <summary>Gets or sets the default value, as text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; set; }

    /// <summary>Gets or sets what the field references.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerFieldReference? References { get; set; }

    /// <summary>Gets or sets whether the values are replaced by <c>***</c> in results.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Masked { get; set; }
}

/// <summary>An index of an object.</summary>
public class DataExplorerIndex
{
    /// <summary>Gets or sets the name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the indexed fields.</summary>
    public List<string> Fields { get; set; } = [];

    /// <summary>Gets or sets whether the index is unique.</summary>
    public bool Unique { get; set; }

    /// <summary>Gets or sets whether the index is the primary key.</summary>
    public bool Primary { get; set; }

    /// <summary>Gets or sets the index type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }
}

/// <summary>A foreign key of an object.</summary>
public class DataExplorerReference
{
    /// <summary>Gets or sets the name of the key.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Gets or sets the fields of this object.</summary>
    public List<string> Fields { get; set; } = [];

    /// <summary>Gets or sets the referenced object.</summary>
    public required string Object { get; set; }

    /// <summary>Gets or sets the referenced fields.</summary>
    public List<string> ReferencedFields { get; set; } = [];
}

/// <summary>A name and a value the source reports about an object (size, engine, ttl, ...).</summary>
public class DataExplorerProperty
{
    /// <summary>Gets or sets the name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the value.</summary>
    public required string Value { get; set; }
}

/// <summary>What a provider answers when it describes an object (the server adds the source, the object and the sample).</summary>
public class DataExplorerObjectDescription
{
    /// <summary>Gets or sets the fields.</summary>
    public List<DataExplorerField> Fields { get; set; } = [];

    /// <summary>Gets or sets the indexes.</summary>
    public List<DataExplorerIndex> Indexes { get; set; } = [];

    /// <summary>Gets or sets the foreign keys.</summary>
    public List<DataExplorerReference> References { get; set; } = [];

    /// <summary>Gets or sets the properties.</summary>
    public List<DataExplorerProperty> Properties { get; set; } = [];
}

/// <summary>What <c>describe</c> answers for one object.</summary>
public class DataExplorerObjectDetails : DataExplorerObjectDescription
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the object described.</summary>
    public DataExplorerObject? Object { get; set; }

    /// <summary>Gets or sets a few rows, when the caller asked for them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerResultSet? Sample { get; set; }
}

/// <summary>
/// One result set. SQL rows travel as arrays with <see cref="Columns"/>, so two columns with the same name keep both
/// values; document sources send objects and <c>columns: null</c>.
/// </summary>
public class DataExplorerResultSet
{
    /// <summary>Gets or sets the column names; <c>null</c> (written as <c>null</c>) for document rows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public List<string>? Columns { get; set; }

    /// <summary>Gets or sets the type of each column, parallel to <see cref="Columns"/>; <c>null</c> where unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string?>? ColumnTypes { get; set; }

    /// <summary>Gets or sets the rows: arrays with <see cref="Columns"/>, or objects without.</summary>
    public List<object> Rows { get; set; } = [];

    /// <summary>Gets or sets the number of rows.</summary>
    public int RowCount { get; set; }

    /// <summary>Gets or sets whether the result was cut at the row limit.</summary>
    public bool Truncated { get; set; }

    /// <summary>Gets or sets the rows a write changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AffectedRows { get; set; }

    /// <summary>Gets or sets the statement that produced this set, in a script.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Statement { get; set; }

    /// <summary>Gets or sets the execution time in milliseconds.</summary>
    public long ExecutionTime { get; set; }

    /// <summary>
    /// Gets or sets why the statement of this set did not produce rows: the engine's message for the statement that failed, and
    /// <c>Not run: an earlier statement failed</c> for the ones after it. <c>null</c> for a statement that ran.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
}

/// <summary>The statements that change data and need confirming.</summary>
public class DataExplorerConfirmation
{
    /// <summary>Gets or sets the statements.</summary>
    public List<DataExplorerConfirmationStatement> Statements { get; set; } = [];

    /// <summary>
    /// Gets or sets the token that runs these statements: send it as <c>confirmationToken</c> with the same source, text and
    /// parameters after the person has seen the statements and agreed. It is opaque, single use, valid for 5 minutes and bound to
    /// the caller.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; set; }
}

/// <summary>One statement of a <see cref="DataExplorerConfirmation"/>.</summary>
public class DataExplorerConfirmationStatement
{
    /// <summary>Gets or sets the statement.</summary>
    public required string Statement { get; set; }

    /// <summary>Gets or sets the kind of write (<c>insert</c>, <c>update</c>, <c>delete</c>, <c>ddl</c>, <c>other-write</c>).</summary>
    public required string Kind { get; set; }

    /// <summary>Gets or sets the table or collection the statement changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Object { get; set; }

    /// <summary>Gets or sets how many rows the statement touches, when the server could count them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EstimatedRows { get; set; }
}

/// <summary>A request to browse an object: a page of its rows, sorted by one of its fields.</summary>
public class DataExplorerBrowseRequest
{
    /// <summary>Gets or sets an object the source lists.</summary>
    public required string Object { get; set; }

    /// <summary>Gets or sets the 1-based page.</summary>
    public int? Page { get; set; }

    /// <summary>Gets or sets the page size.</summary>
    public int? Size { get; set; }

    /// <summary>Gets or sets the cursor, for a source that browses by cursor.</summary>
    public string? Cursor { get; set; }

    /// <summary>Gets or sets the sort; its field is one <c>describe</c> lists.</summary>
    public DataExplorerBrowseSort? Sort { get; set; }
}

/// <summary>The sort of a browse request.</summary>
public class DataExplorerBrowseSort
{
    /// <summary>Gets or sets the field to sort by.</summary>
    public required string Field { get; set; }

    /// <summary>Gets or sets whether to sort from the highest.</summary>
    public bool? Descending { get; set; }
}

/// <summary>A page of an object's rows.</summary>
public class DataExplorerBrowseResult : DataExplorerResultSet
{
    /// <summary>Gets or sets the page, when the source browses by page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Page { get; set; }

    /// <summary>Gets or sets the page size.</summary>
    public int Size { get; set; }

    /// <summary>Gets or sets the total, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Total { get; set; }

    /// <summary>Gets or sets the cursor of the next page; absent on the last.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

/// <summary>The row count of an object, and whether it is an estimate.</summary>
/// <param name="Count">The count.</param>
/// <param name="Estimated">Whether the count is an estimate.</param>
public sealed record DataExplorerObjectCount(long Count, bool Estimated);

/// <summary>A node of a query plan.</summary>
public class DataExplorerPlanNode
{
    /// <summary>Gets or sets the label.</summary>
    public required string Label { get; set; }

    /// <summary>Gets or sets the detail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }

    /// <summary>Gets or sets the cost.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Cost { get; set; }

    /// <summary>Gets or sets the estimated rows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Rows { get; set; }

    /// <summary>Gets or sets the properties.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DataExplorerProperty>? Properties { get; set; }

    /// <summary>Gets or sets the child nodes.</summary>
    public List<DataExplorerPlanNode> Children { get; set; } = [];
}

/// <summary>What a provider answers when it explains a query (the server adds the source name).</summary>
public class DataExplorerPlanResult
{
    /// <summary>Gets or sets the shape of the plan.</summary>
    public DataExplorerPlanFormat Format { get; set; }

    /// <summary>Gets or sets the plan as a tree.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerPlanNode? Plan { get; set; }

    /// <summary>Gets or sets the plan as text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>Gets or sets the database's own answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public object? Raw { get; set; }
}

/// <summary>A query plan, as a tree or as text, with the database's own answer in <see cref="DataExplorerPlanResult.Raw"/>.</summary>
public class DataExplorerPlan : DataExplorerPlanResult
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>What a provider receives for an operation that is not a query.</summary>
public class DataExplorerOperationContext
{
    /// <summary>Gets or sets the provider options.</summary>
    public required DataExplorerProviderOptions Options { get; set; }

    /// <summary>Gets or sets how many rows the provider reads at most (it reads <c>MaxRows + 1</c>).</summary>
    public int MaxRows { get; set; }
}

/// <summary>
/// The answer of <see cref="IDataExplorerProvider.ResolveObjectAsync"/>: a provider that has no such member returns
/// <c>null</c> instead; <see cref="Object"/> is <c>null</c> when the provider has it and the source has no such object.
/// </summary>
/// <param name="Object">The object, or <c>null</c> when the source has none of that name.</param>
public sealed record DataExplorerObjectLookup(DataExplorerObject? Object);

/// <summary>
/// Thrown by <see cref="IDataExplorerProvider.ExecuteBatchAsync"/> when a statement fails: <see cref="Results"/>
/// holds the result sets of the statements that completed, which the server answers with the error.
/// </summary>
public class DataExplorerBatchException(string message, List<DataExplorerResultSet> results, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>The result sets of the statements that completed before the failure.</summary>
    public List<DataExplorerResultSet> Results { get; } = results;
}

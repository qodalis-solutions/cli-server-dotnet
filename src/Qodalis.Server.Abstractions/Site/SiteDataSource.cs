using System.Text.RegularExpressions;

namespace Qodalis.Server.Abstractions.Site;

/// <summary>
/// Data for the site builder: a plugin offers rows to sites by sharing an <see cref="ISiteDataSource"/> under the service name <c>site.sources:&lt;id&gt;</c>
/// (<see cref="SiteDataConstants.SourceService"/>; <c>context.Provide(name, source)</c> of a plugin entry). The site plugin looks the sources up when it needs them,
/// so load order does not matter, and a plugin that offers a source depends only on this assembly, not on the site plugin.
/// </summary>
public static class SiteDataConstants
{
    /// <summary>A service name starts with this: <c>site.sources:&lt;id&gt;</c>.</summary>
    public const string SourcesPrefix = "site.sources:";

    /// <summary>A source tells the site plugin its rows changed by publishing this event (<c>{ source, collection? }</c>): the plugin drops its row cache.</summary>
    public const string DataChangedEvent = "site:data-changed";

    /// <summary>The service name a source with this id is shared under.</summary>
    public static string SourceService(string id) => SourcesPrefix + id;

    /// <summary>A source id: <c>[a-z][a-z0-9-]{0,31}</c>.</summary>
    public static readonly Regex SourceIdPattern = new(@"^[a-z][a-z0-9-]{0,31}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A collection id: <c>[a-z0-9][a-z0-9-]{0,63}</c>.</summary>
    public static readonly Regex CollectionIdPattern = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A field name: <c>[A-Za-z][A-Za-z0-9_]{0,63}</c>.</summary>
    public static readonly Regex FieldNamePattern = new(@"^[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>What a row key may be (it is a path segment of an item page): <c>[A-Za-z0-9._~-]{1,200}</c>.</summary>
    public static readonly Regex KeyPattern = new(@"^[A-Za-z0-9._~-]{1,200}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}

/// <summary>The type of a field of a collection (its wire name is lower case: <c>text</c>, <c>longtext</c>, <c>markdown</c>, <c>number</c>, <c>boolean</c>, <c>date</c>, <c>url</c>, <c>image</c>, <c>list</c>).</summary>
public enum SiteFieldType
{
    Text,
    LongText,
    Markdown,
    Number,
    Boolean,
    Date,
    Url,
    Image,
    List,
}

/// <summary>The wire names of <see cref="SiteFieldType"/>.</summary>
public static class SiteFieldTypes
{
    /// <summary>The names, in the order of the enum.</summary>
    public static readonly IReadOnlyList<string> Names = ["text", "longtext", "markdown", "number", "boolean", "date", "url", "image", "list"];

    public static string Name(SiteFieldType type) => Names[(int)type];

    public static bool TryParse(string? name, out SiteFieldType type)
    {
        var index = name == null ? -1 : Names.ToList().IndexOf(name);
        type = index < 0 ? SiteFieldType.Text : (SiteFieldType)index;
        return index >= 0;
    }
}

/// <summary>A field a site may show of a collection.</summary>
public sealed record SiteCollectionField(string Name, string Label, SiteFieldType Type);

/// <summary>A set of rows a source offers: <c>Id</c> <c>[a-z0-9][a-z0-9-]{0,63}</c>; a site uses it as <c>&lt;source&gt;/&lt;collection&gt;</c>.</summary>
public sealed record SiteCollection(string Id, string Label, string? KeyField, IReadOnlyList<SiteCollectionField> Fields);

/// <summary>
/// A row: field name to value. A value fits its field's type (<c>string</c> for text, longtext, markdown, url, image and date (ISO text), a number (any numeric type;
/// it is read as a finite <c>double</c>) for number, <c>bool</c>, a list of strings for list) or is null; the site plugin treats a value that does not fit as null.
/// </summary>
public sealed class SiteRow : Dictionary<string, object?>
{
    public SiteRow() : base(StringComparer.Ordinal)
    {
    }

    public SiteRow(IEnumerable<KeyValuePair<string, object?>> values) : base(values, StringComparer.Ordinal)
    {
    }
}

/// <summary>What a plugin shares as <c>site.sources:&lt;id&gt;</c>.</summary>
public interface ISiteDataSource
{
    /// <summary><c>[a-z][a-z0-9-]{0,31}</c>; the same as in the service name.</summary>
    string Id { get; }

    string Label { get; }

    Task<IReadOnlyList<SiteCollection>> CollectionsAsync(CancellationToken cancellationToken = default);

    /// <summary>At most <paramref name="limit"/> rows, in the source's own order.</summary>
    Task<IReadOnlyList<SiteRow>> RowsAsync(string collection, int limit, CancellationToken cancellationToken = default);
}

/// <summary>A source that finds one row by key (an item page); without it the site plugin looks for the row whose key field matches among <see cref="ISiteDataSource.RowsAsync"/>.</summary>
public interface ISiteDataSourceLookup : ISiteDataSource
{
    /// <summary>The row with this key, null when there is none.</summary>
    Task<SiteRow?> GetAsync(string collection, string key, CancellationToken cancellationToken = default);
}

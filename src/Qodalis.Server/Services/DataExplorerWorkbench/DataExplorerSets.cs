using System.Collections;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>Row limits and the finishing of result sets, shared by <c>ExecuteAsync</c> and the structured operations.</summary>
internal static class DataExplorerSets
{
    /// <summary>Rows a source returns at most when its options give no <c>MaxRows</c>.</summary>
    public const int DefaultMaxRows = 1000;

    /// <summary>The row limit of a trusted run that has none (a plugin's own access): large enough to mean no cap, small enough for a 32-bit <c>LIMIT</c>.</summary>
    public const int UnlimitedRows = 2_147_483_646;

    /// <summary>
    /// The most rows a query returns on the source: its <c>MaxRows</c>, else <see cref="DefaultMaxRows"/> for an untrusted
    /// caller (the API and MCP). A trusted run with no limit of the source or the run is not capped.
    /// </summary>
    public static int RowLimitOf(DataExplorerProviderOptions options, bool trusted = false) =>
        options.HasMaxRows ? options.MaxRows : trusted ? UnlimitedRows : DefaultMaxRows;

    /// <summary>What finishing a result set needs to know.</summary>
    /// <param name="Limit">Rows kept at most; the rest is cut and <c>Truncated</c> set.</param>
    /// <param name="Query">The query that produced the set: lets the masked column check see a column that came back under another name.</param>
    /// <param name="Listing">The query is a listing (<c>show collections</c>) that <c>AllowedObjects</c> filters. Only for a single statement.</param>
    public readonly record struct FinishOptions(int Limit, string? Query = null, bool Listing = false, IReadOnlySet<string>? ParameterNames = null);

    /// <summary>
    /// Makes a result set safe to send, in place: cuts it to the row limit, withholds it when a masked or dropped column
    /// came back under another name, applies the column policy (masks and drops, also in <c>ColumnTypes</c>), then turns
    /// every cell into a value JSON can carry and fills <c>ColumnTypes</c> for array rows.
    /// </summary>
    /// <returns>The reason the set is withheld, or <c>null</c>.</returns>
    public static string? FinishSet(DataExplorerResultSet set, DataExplorerProviderOptions options, FinishOptions finish)
    {
        if (set.Rows.Count > finish.Limit)
        {
            set.Rows = set.Rows.Take(finish.Limit).ToList();
            set.RowCount = set.Rows.Count;
            set.Truncated = true;
        }
        if (finish.Query != null)
        {
            if (DataExplorerPolicy.MaskedResultError(options, finish.Query, set.Columns, finish.ParameterNames) is { } masked) return masked;
            if (finish.Listing) ThroughResult(set, r => DataExplorerPolicy.FilterListing(r, options, finish.Query));
        }
        var drop = DataExplorerPolicy.RuleColumns(options).DropColumns;
        bool[]? keep = set.Columns != null && drop.Count > 0 ? set.Columns.Select(c => !DataExplorerPolicy.IsColumnDropped(options, c)).ToArray() : null;
        ThroughResult(set, r => DataExplorerPolicy.ApplyColumnPolicy(r, options));
        if (set.ColumnTypes != null && keep != null) set.ColumnTypes = set.ColumnTypes.Where((_, i) => i < keep.Length && keep[i]).ToList();
        NormalizeRows(set);
        set.RowCount = set.Rows.Count;
        return null;
    }

    /// <summary>Runs a policy function written for a <see cref="DataExplorerResult"/> on the columns and rows of a set.</summary>
    private static void ThroughResult(DataExplorerResultSet set, Func<DataExplorerResult, DataExplorerResult> apply)
    {
        var holder = new DataExplorerResult { Success = true, Source = string.Empty, Columns = set.Columns, Rows = set.Rows, RowCount = set.RowCount };
        apply(holder);
        set.Columns = holder.Columns;
        set.Rows = holder.Rows ?? [];
        set.RowCount = holder.RowCount;
    }

    /// <summary>An array row (cells), not a document: an <c>OrderedDictionary</c> is also an <see cref="IList"/>, so dictionaries are excluded first.</summary>
    private static bool IsCells(object? row) => row is IList and not byte[] and not IDictionary and not IDictionary<string, object?> and not IReadOnlyDictionary<string, object?>;

    /// <summary>
    /// Normalises the cells of a set in place. Array rows get <c>ColumnTypes</c>: the type the provider gave, else the type
    /// of the column's first non-null value (<c>null</c> where every value is null). Object rows (documents) are
    /// normalised whole and get no <c>ColumnTypes</c>.
    /// </summary>
    private static void NormalizeRows(DataExplorerResultSet set)
    {
        var columns = set.Columns;
        if (columns == null)
        {
            set.Rows = set.Rows.Select(row => DataExplorerValues.Normalize(row).Value!).ToList();
            return;
        }
        var types = new string?[columns.Count];
        var given = new bool[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            if (set.ColumnTypes != null && i < set.ColumnTypes.Count && set.ColumnTypes[i] != null)
            {
                types[i] = set.ColumnTypes[i];
                given[i] = true;
            }
        }
        var sawArrayRow = false;
        var rows = new List<object>(set.Rows.Count);
        foreach (var row in set.Rows)
        {
            if (!IsCells(row))
            {
                rows.Add(DataExplorerValues.Normalize(row).Value!);
                continue;
            }
            sawArrayRow = true;
            var cells = (IList)row;
            var output = new List<object?>(cells.Count);
            for (var i = 0; i < cells.Count; i++)
            {
                var (value, type) = DataExplorerValues.Normalize(cells[i]);
                if (i < types.Length && !given[i] && types[i] == null && type != "null") types[i] = type;
                output.Add(value);
            }
            rows.Add(output.ToArray());
        }
        set.Rows = rows;
        if (set.ColumnTypes != null || sawArrayRow) set.ColumnTypes = types.ToList();
    }

    /// <summary>The result set a result holds as its top-level fields (the first set of a script).</summary>
    public static DataExplorerResultSet SetOfResult(DataExplorerResult result, string? statement = null) => new()
    {
        Columns = result.Columns,
        ColumnTypes = result.ColumnTypes,
        Rows = result.Rows ?? [],
        RowCount = result.RowCount,
        Truncated = result.Truncated,
        AffectedRows = result.AffectedRows,
        Statement = statement,
        ExecutionTime = result.ExecutionTime,
    };

    /// <summary>
    /// The notices of a run, in statement order: the rows a set has, the rows a write changed, and the query that ran
    /// when it is not the one sent. Short English text (clients do not translate server messages).
    /// </summary>
    public static List<string> MessagesOf(IEnumerable<DataExplorerResultSet> sets, string? executed = null)
    {
        var messages = new List<string>();
        foreach (var set in sets)
        {
            if (set.RowCount > 0) messages.Add($"{set.RowCount} rows");
            if (set.AffectedRows != null) messages.Add($"{set.AffectedRows} rows affected");
        }
        if (executed != null) messages.Add($"Ran as: {executed}");
        return messages;
    }

    /// <summary>
    /// One notice per supplied parameter that names a variable the statement declares or assigns itself (<c>DECLARE @x</c>,
    /// <c>SET @x = 1</c>, <c>@x := 1</c>): its value is not used. Empty for a source without a dialect that has such variables.
    /// </summary>
    public static IReadOnlyList<string> UnusedParameterMessages(DataExplorerProviderOptions options, string query, Dictionary<string, object>? parameters)
    {
        SqlParameterStyle? style = options.Dialect switch
        {
            DataExplorerDialect.Mssql or DataExplorerDialect.Sqlite => SqlParameterStyle.Named,
            DataExplorerDialect.Mysql => SqlParameterStyle.Question,
            _ => null,
        };
        if (style == null || parameters == null) return [];
        return DataExplorerParameterBinder.IgnoredParameterMessages(query, parameters.ToDictionary(kv => kv.Key, kv => (object?)kv.Value), style.Value);
    }
}

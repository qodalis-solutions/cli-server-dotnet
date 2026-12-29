using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>A statement the checks refuse.</summary>
/// <param name="Error">The message.</param>
/// <param name="ErrorCode"><c>read_only</c>, <c>object_not_allowed</c> or <c>masked_column</c>; null for a text that cannot be parsed: that fails like any other failure of a query, with the parse message and no code.</param>
internal sealed record DataExplorerStatementRefusal(string Error, string? ErrorCode);

/// <summary>
/// The checks of one statement in the order every statement gets them, for execute, explain, the write confirmation and
/// export. The checks themselves live in <see cref="DataExplorerPolicy"/>.
/// </summary>
internal static class DataExplorerStatementChecks
{
    /// <summary>Most statements one request may hold.</summary>
    public const int MaxStatements = 20;

    /// <summary>
    /// The checks every statement passes on its own, in this order: on a read-only run the read-only check (for a provider
    /// that only reads, <see cref="DataExplorerPolicy.OutsideAccessError"/> instead of the text check, which is the part of
    /// it that does not depend on what the provider does), on a source with allowed objects, masked or dropped columns the
    /// query-text function check, then the allowed objects and the masked columns. <c>null</c> when the statement may be
    /// sent to the provider.
    /// </summary>
    public static DataExplorerStatementRefusal? Refusal(DataExplorerProviderOptions options, string statement, bool readOnly, bool providerOnlyReads = false, IReadOnlySet<string>? parameterNames = null)
    {
        if (readOnly)
        {
            var error = providerOnlyReads
                ? DataExplorerPolicy.OutsideAccessError(options.Language, statement, options.Dialect)
                : DataExplorerPolicy.ReadOnlyError(options.Language, statement, options.Dialect);
            if (error != null)
            {
                // A text that cannot be read is not a write (it could not run anywhere): the parse message, no read_only
                if (DataExplorerPolicy.QueryParseError(options.Language, statement) is { } parseError) return new DataExplorerStatementRefusal(parseError, null);
                return new DataExplorerStatementRefusal(error, DataExplorerErrorCodes.ReadOnly);
            }
        }
        // Masks and drops add the query-text check only in `strict` masking (`results` and `off` never refuse text because of them)
        if (options.AllowedObjects.Count > 0 || (DataExplorerPolicy.MaskTextChecksOn(options) && (options.MaskColumns.Count > 0 || options.DropColumns.Count > 0)))
        {
            var error = DataExplorerPolicy.QueryTextFunctionError(options.Language, statement, options.Dialect);
            if (error != null) return new DataExplorerStatementRefusal(error, options.AllowedObjects.Count > 0 ? DataExplorerErrorCodes.ObjectNotAllowed : DataExplorerErrorCodes.MaskedColumn);
        }
        if (DataExplorerPolicy.ObjectsError(options, statement, parameterNames) is { } objects) return new DataExplorerStatementRefusal(objects, DataExplorerErrorCodes.ObjectNotAllowed);
        if (DataExplorerPolicy.MaskedColumnError(options, statement, null, parameterNames) is { } masked) return new DataExplorerStatementRefusal(masked, DataExplorerErrorCodes.MaskedColumn);
        return null;
    }

    /// <summary>The names of a request's parameters, for the <c>parameterNames</c> of the checks (null for none): on PostgreSQL only these <c>@name</c> are parameters.</summary>
    public static IReadOnlySet<string>? ParameterNamesOf(IEnumerable<string>? names)
    {
        var set = names is null ? null : new HashSet<string>(names, StringComparer.Ordinal);
        return set is { Count: > 0 } ? set : null;
    }

    /// <summary>
    /// The statements of a query: SQL text is split with the source's dialect, any other language is one statement. Text that
    /// holds no statement (empty, only comments) stays one, so the checks and the provider answer it as they always did.
    /// </summary>
    public static List<string> StatementsOf(DataExplorerProviderOptions options, string query)
    {
        if (options.Language != DataExplorerLanguage.Sql) return [query];
        var parts = DataExplorerPolicy.SplitSqlStatements(query, options.Dialect);
        return parts.Count > 0 ? parts : [query];
    }

    /// <summary>The source's options as one run sees them: a trusted caller's limits only tighten the source's own.</summary>
    public static DataExplorerProviderOptions EffectiveOptions(DataExplorerProviderOptions options, DataExplorerRunOptions run)
    {
        var effective = options;
        if (run.ReadOnly && !effective.ReadOnly)
        {
            effective = effective.Clone();
            effective.ReadOnly = true;
        }
        if (run.MaxRows is > 0 and var maxRows && (!effective.HasMaxRows || maxRows < effective.MaxRows))
        {
            if (ReferenceEquals(effective, options)) effective = effective.Clone();
            effective.MaxRows = maxRows;
        }
        return effective;
    }

    /// <summary>The source's timeout in milliseconds, lowered by a trusted caller's.</summary>
    public static int TimeoutOf(DataExplorerProviderOptions options, DataExplorerRunOptions run)
    {
        var timeout = options.Timeout > 0 ? options.Timeout : 30000;
        return run.TimeoutMs is > 0 and var t && t < timeout ? t : timeout;
    }

    /// <summary>The source's schema as its callers see it, or <c>null</c> when the provider has none. Errors of the provider are thrown.</summary>
    public static async Task<DataExplorerSchemaResult?> SchemaOfAsync(IDataExplorerProvider provider, DataExplorerProviderOptions options, CancellationToken cancellationToken)
    {
        var schema = await provider.GetSchemaAsync(options, cancellationToken);
        return schema == null ? null : DataExplorerPolicy.FilterSchema(schema, options);
    }
}

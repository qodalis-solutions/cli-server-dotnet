using System.Collections.Concurrent;
using System.Reflection;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>What the server knows about saved queries, which the executor does not hold.</summary>
/// <param name="SavedQueries">The server has the saved query store.</param>
/// <param name="ManageSavedQueries">The caller may write shared saved queries.</param>
public sealed record DataExplorerCapabilityExtras(bool SavedQueries, bool ManageSavedQueries)
{
    /// <summary>No saved queries.</summary>
    public static readonly DataExplorerCapabilityExtras None = new(false, false);
}

/// <summary>
/// Tells which optional members of <see cref="IDataExplorerProvider"/> a provider implements: those are the ones whose
/// class has its own member (the interface's default only says "not implemented").
/// </summary>
internal static class DataExplorerProviderMembers
{
    private static readonly ConcurrentDictionary<Type, HashSet<string>> Cache = new();

    /// <summary>Whether the provider's class implements the member <paramref name="name"/> of the interface itself.</summary>
    public static bool Has(IDataExplorerProvider provider, string name) => Implemented(provider.GetType()).Contains(name);

    private static HashSet<string> Implemented(Type type) => Cache.GetOrAdd(type, static t =>
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var map = t.GetInterfaceMap(typeof(IDataExplorerProvider));
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
        {
            var target = map.TargetMethods[i];
            if (target.DeclaringType != typeof(IDataExplorerProvider) && !target.IsAbstract) names.Add(map.InterfaceMethods[i].Name);
        }
        return names;
    });

    public static bool ListObjects(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ListObjectsAsync));
    public static bool ResolveObject(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ResolveObjectAsync));
    public static bool DescribeObject(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.DescribeObjectAsync));
    public static bool BrowseObject(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.BrowseObjectAsync));
    public static bool CountObject(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.CountObjectAsync));
    public static bool Explain(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ExplainAsync));
    public static bool ExecuteBatch(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ExecuteBatchAsync));
    public static bool ExportRows(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ExportRowsAsync));
    public static bool ListRelations(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.ListRelationsAsync));
    public static bool DescribeAccess(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.DescribeAccessAsync));
    public static bool GetSchema(IDataExplorerProvider p) => Has(p, nameof(IDataExplorerProvider.GetSchemaAsync));
}

/// <summary>What a source is, the words it uses and what it can do: derived from its options and the members its provider implements.</summary>
public static class DataExplorerCapabilityRules
{
    /// <summary>What a source is, when its options do not say: derived from the language.</summary>
    public static DataExplorerKind KindOf(DataExplorerProviderOptions options) => options.Kind ?? options.Language switch
    {
        DataExplorerLanguage.Sql => DataExplorerKind.Relational,
        DataExplorerLanguage.Json or DataExplorerLanguage.Shell => DataExplorerKind.Document,
        DataExplorerLanguage.Redis => DataExplorerKind.Keyvalue,
        DataExplorerLanguage.Elasticsearch => DataExplorerKind.Search,
        _ => DataExplorerKind.Other,
    };

    /// <summary>
    /// The words a source uses for its things, when its options do not say: derived from its kind. A relational source
    /// whose dialect is <c>postgres</c> or <c>mssql</c> has schemas inside a database (<c>namespace: schema</c>); MySQL
    /// and SQLite have none. An explicit <see cref="DataExplorerProviderOptions.Terms"/> wins whole.
    /// </summary>
    public static DataExplorerTerms TermsOf(DataExplorerProviderOptions options)
    {
        if (options.Terms != null) return options.Terms;
        switch (KindOf(options))
        {
            case DataExplorerKind.Relational:
                return new DataExplorerTerms
                {
                    Object = DataExplorerObjectTerm.Table,
                    Field = DataExplorerFieldTerm.Column,
                    Namespace = options.Dialect is DataExplorerDialect.Postgres or DataExplorerDialect.Mssql ? DataExplorerNamespaceTerm.Schema : null,
                };
            case DataExplorerKind.Document:
                return new DataExplorerTerms { Object = DataExplorerObjectTerm.Collection, Field = DataExplorerFieldTerm.Field };
            case DataExplorerKind.Keyvalue:
                return new DataExplorerTerms { Object = DataExplorerObjectTerm.Key, Field = DataExplorerFieldTerm.Field };
            case DataExplorerKind.Search:
                return new DataExplorerTerms { Object = DataExplorerObjectTerm.Index, Field = DataExplorerFieldTerm.Field };
            default:
                return new DataExplorerTerms { Object = DataExplorerObjectTerm.Object, Field = DataExplorerFieldTerm.Field };
        }
    }

    /// <summary>
    /// What a source can do for a caller. Each optional provider member that exists switches its capability on; the
    /// provider's own <see cref="IDataExplorerProvider.Capabilities"/> adds what the members cannot say (the browse mode,
    /// whether it sorts, how it cancels).
    /// </summary>
    public static DataExplorerCapabilities CapabilitiesOf(
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerCapabilityExtras extras)
    {
        var declared = provider.Capabilities;
        var hasBrowse = DataExplorerProviderMembers.BrowseObject(provider);
        return new DataExplorerCapabilities
        {
            Objects = DataExplorerProviderMembers.ListObjects(provider) || DataExplorerProviderMembers.GetSchema(provider),
            Describe = DataExplorerProviderMembers.DescribeObject(provider) || DataExplorerProviderMembers.GetSchema(provider),
            Browse = hasBrowse ? declared?.Browse ?? DataExplorerBrowseMode.Page : DataExplorerBrowseMode.None,
            BrowseSort = hasBrowse && declared?.BrowseSort == true,
            Count = DataExplorerProviderMembers.CountObject(provider),
            Explain = DataExplorerProviderMembers.Explain(provider),
            Cancel = declared?.Cancel ?? DataExplorerCancelMode.Request,
            MultipleResults = DataExplorerProviderMembers.ExecuteBatch(provider),
            Parameters = declared?.Parameters ?? options.Language == DataExplorerLanguage.Sql,
            Export = DataExplorerPolicy.CanExport(options, caller),
            SavedQueries = extras.SavedQueries,
            ManageSavedQueries = extras.ManageSavedQueries,
            Relations = DataExplorerProviderMembers.ListRelations(provider) && options.Relations,
            Access = DataExplorerProviderMembers.DescribeAccess(provider) && options.Access,
        };
    }
}

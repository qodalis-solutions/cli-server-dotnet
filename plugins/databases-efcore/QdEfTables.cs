using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>
/// The table names a CLI store's DbContext maps its entities to (<c>QdAuditEntries</c>, ...), carried in its
/// <see cref="DbContextOptions"/> so two stores with different names in one process each get their own model.
/// </summary>
public sealed class QdEfTables : IDbContextOptionsExtension
{
    private readonly Dictionary<string, string> _tables;
    private ExtensionInfo? _info;

    internal QdEfTables(Dictionary<string, string> tables, string? schema)
    {
        _tables = tables;
        Schema = schema;
    }

    /// <summary>The schema of the tables (null = the connection's default).</summary>
    public string? Schema { get; }

    /// <summary>The host's own migrations own the schema: the <c>Qcli*</c> tables of 3.0.0 are not renamed automatically (<see cref="QdTableNameOptions.OwnsSchema"/>).</summary>
    public bool OwnsSchema { get; private init; }

    /// <summary>The name of the table <paramref name="baseName"/> (<c>AuditEntries</c> → <c>QdAuditEntries</c>).</summary>
    public string Table(string baseName) => _tables.TryGetValue(baseName, out var name) ? name : QdTableNames.DefaultPrefix + baseName;

    internal string Signature => string.Join(";", _tables.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}")) + "|" + Schema;

    /// <summary>The names a context was configured with (<see cref="QdEfTablesExtensions.UseQdTables"/>), or the defaults.</summary>
    public static QdEfTables Of(DbContextOptions options) => options.FindExtension<QdEfTables>() ?? Default;

    /// <summary><c>Qd</c> + base name, no schema.</summary>
    public static readonly QdEfTables Default = new(new(StringComparer.Ordinal), null);

    /// <summary>Resolves <paramref name="baseNames"/> with <paramref name="options"/> (prefix, overrides, legacy names).</summary>
    public static QdEfTables Resolve(QdTableNameOptions? options, IReadOnlyDictionary<string, string> baseNames)
    {
        var tables = baseNames.ToDictionary(b => b.Key, b => QdTableNames.Resolve(b.Key, options, b.Value), StringComparer.Ordinal);
        return new QdEfTables(tables, options?.Schema) { OwnsSchema = options?.OwnsSchema == true };
    }

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    private sealed class ExtensionInfo(QdEfTables extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => $"QdTables={((QdEfTables)Extension).Signature} ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo["Qd:Tables"] = ((QdEfTables)Extension).Signature;
    }
}

/// <summary>Model cache key that tells contexts with different table names apart.</summary>
internal sealed class QdModelCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), context.GetService<IDbContextOptions>().FindExtension<QdEfTables>()?.Signature, designTime);
}

public static class QdEfTablesExtensions
{
    /// <summary>Maps a CLI store's tables to <paramref name="tables"/> (see <see cref="QdEfTables.Resolve"/>).</summary>
    public static DbContextOptionsBuilder UseQdTables(this DbContextOptionsBuilder builder, QdEfTables tables)
    {
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(tables);
        builder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, QdModelCacheKeyFactory>();
        return builder;
    }

    /// <inheritdoc cref="UseQdTables(DbContextOptionsBuilder, QdEfTables)"/>
    public static DbContextOptionsBuilder<TContext> UseQdTables<TContext>(this DbContextOptionsBuilder<TContext> builder, QdEfTables tables)
        where TContext : DbContext
    {
        UseQdTables((DbContextOptionsBuilder)builder, tables);
        return builder;
    }
}

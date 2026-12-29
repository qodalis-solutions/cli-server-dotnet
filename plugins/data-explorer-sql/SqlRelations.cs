using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Sql;

/// <summary>A column row of the SQLite relations query.</summary>
internal sealed record SqliteColumnRow(string TableName, string Kind, string? ColumnName, string? DataType, long? NotNull, long? Pk);

/// <summary>A unique index column row of the SQLite relations query.</summary>
internal sealed record SqliteUniqueRow(string TableName, string IndexName, string? ColumnName);

/// <summary>A foreign key column pair row of the SQLite relations query.</summary>
internal sealed record SqliteForeignKeyRow(string TableName, long Id, long Seq, string RefTable, string FromColumn, string? ToColumn, string OnUpdate, string OnDelete);

/// <summary>The rows of the three SQLite relations queries.</summary>
internal sealed record SqliteRelationRows(IReadOnlyList<SqliteColumnRow> Columns, IReadOnlyList<SqliteUniqueRow> Unique, IReadOnlyList<SqliteForeignKeyRow> ForeignKeys);

/// <summary>What the file system says about the database file.</summary>
/// <param name="Name">The file's base name, or <c>:memory:</c>.</param>
/// <param name="Memory">Whether the database lives in memory.</param>
/// <param name="Exists">Whether the file exists.</param>
/// <param name="Writable">Whether the process may write to the file (a memory database counts as writable).</param>
/// <param name="Version">The engine's version.</param>
internal sealed record SqliteAccessFacts(string Name, bool Memory, bool Exists, bool Writable, string Version);

/// <summary>
/// The SQLite relations and access reads of the data explorer provider: three catalog queries (a table-valued pragma joined to
/// the catalog, so one query per kind of thing and none per table) and the shaping of their rows. No name is spliced into SQL.
/// </summary>
internal static class SqlRelations
{
    /// <summary>Tables, views and their visible columns, in one query.</summary>
    public const string ColumnsSql = @"SELECT m.name AS table_name, m.type AS kind, c.name AS column_name, c.type AS data_type, c.""notnull"" AS not_null, c.pk AS pk
FROM sqlite_master m
LEFT JOIN pragma_table_xinfo(m.name) c ON c.hidden <> 1
WHERE m.type IN ('table', 'view') AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
ORDER BY m.name, c.cid";

    /// <summary>The columns of every unique index (a table's own primary key is read from the column rows), in index order.</summary>
    public const string UniqueSql = @"SELECT m.name AS table_name, il.name AS index_name, ii.name AS column_name
FROM sqlite_master m
JOIN pragma_index_list(m.name) il
JOIN pragma_index_info(il.name) ii
WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\' AND il.""unique"" = 1 AND il.partial = 0 AND il.origin <> 'pk'
ORDER BY m.name, il.name, ii.seqno";

    /// <summary>The foreign keys of every table, one row per column pair in key order.</summary>
    public const string ForeignKeysSql = @"SELECT m.name AS table_name, f.id AS id, f.seq AS seq, f.""table"" AS ref_table, f.""from"" AS from_column, f.""to"" AS to_column,
       f.on_update AS on_update, f.on_delete AS on_delete
FROM sqlite_master m
JOIN pragma_foreign_key_list(m.name) f
WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\_%' ESCAPE '\'
ORDER BY m.name, f.id, f.seq";

    /// <summary>
    /// Shapes the rows. A foreign key written without a target column points at the parent's primary key, found in the
    /// parent's column rows (in key order). SQLite names no foreign key, so a relation has no <c>Name</c>.
    /// </summary>
    public static DataExplorerRelationsResult RelationsOf(SqliteRelationRows rows)
    {
        List<string> PrimaryOf(string table) => rows.Columns
            .Where(c => c.TableName == table && c.ColumnName != null && (c.Pk ?? 0) > 0)
            .OrderBy(c => c.Pk ?? 0)
            .Select(c => c.ColumnName!)
            .ToList();
        var primary = rows.Columns.Where(c => c.ColumnName != null && (c.Pk ?? 0) > 0).Select(c => $"{c.TableName}\u0000{c.ColumnName}").ToHashSet(StringComparer.Ordinal);
        var uniqueGroups = new Dictionary<string, (string Table, List<string> Columns)>(StringComparer.Ordinal);
        foreach (var u in rows.Unique)
        {
            var id = $"{u.TableName}\u0000{u.IndexName}";
            if (!uniqueGroups.TryGetValue(id, out var group)) uniqueGroups[id] = group = (u.TableName, []);
            if (u.ColumnName != null) group.Columns.Add(u.ColumnName);
        }
        var unique = uniqueGroups.Values.Where(g => g.Columns.Count == 1).Select(g => $"{g.Table}\u0000{g.Columns[0]}").ToHashSet(StringComparer.Ordinal);
        var grouped = new Dictionary<string, DataExplorerRelation>(StringComparer.Ordinal);
        var order = new List<string>();
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fk in rows.ForeignKeys)
        {
            var id = $"{fk.TableName}\u0000{fk.Id}";
            if (!grouped.TryGetValue(id, out var relation))
            {
                relation = new DataExplorerRelation
                {
                    From = new DataExplorerRelationEnd { Object = fk.TableName },
                    To = new DataExplorerRelationEnd { Object = fk.RefTable },
                    OnDelete = DataExplorerAccessHelpers.ReferentialRuleOf(fk.OnDelete),
                    OnUpdate = DataExplorerAccessHelpers.ReferentialRuleOf(fk.OnUpdate),
                };
                grouped[id] = relation;
                order.Add(id);
            }
            relation.From.Fields.Add(fk.FromColumn);
            var target = PrimaryOf(fk.RefTable);
            relation.To.Fields.Add(fk.ToColumn ?? (fk.Seq >= 0 && fk.Seq < target.Count ? target[(int)fk.Seq] : string.Empty));
            foreign.Add($"{fk.TableName}\u0000{fk.FromColumn}");
        }
        var objects = new Dictionary<string, DataExplorerRelationObject>(StringComparer.Ordinal);
        var objectOrder = new List<string>();
        foreach (var row in rows.Columns)
        {
            if (!objects.TryGetValue(row.TableName, out var obj))
            {
                obj = new DataExplorerRelationObject { Name = row.TableName, Type = row.Kind };
                objects[row.TableName] = obj;
                objectOrder.Add(row.TableName);
            }
            if (row.ColumnName == null) continue;
            var id = $"{row.TableName}\u0000{row.ColumnName}";
            var field = new DataExplorerRelationField
            {
                Name = row.ColumnName,
                Type = string.IsNullOrEmpty(row.DataType) ? "TEXT" : row.DataType,
                Nullable = row.NotNull == 0 && !primary.Contains(id),
            };
            if (primary.Contains(id)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.Contains(id)) field.Key = DataExplorerFieldKey.Foreign;
            else if (unique.Contains(id)) field.Key = DataExplorerFieldKey.Unique;
            obj.Fields.Add(field);
        }
        return new DataExplorerRelationsResult
        {
            Objects = objectOrder.Select(n => objects[n]).ToList(),
            Relations = order.Select(i => grouped[i]).ToList(),
        };
    }

    /// <summary>
    /// SQLite has no accounts: the report is about the file. <c>Account.Name</c> is the file's name (<c>:memory:</c> for a memory
    /// database). The account may read everything it can open, so <c>read</c> is <c>all</c>; <c>write</c> is <c>all</c> when the
    /// file is writable on disk and <c>none</c> when it is not, <c>ddl</c> is <c>yes</c> exactly then, <c>admin</c> is <c>no</c>.
    /// Per object: <c>select</c>, and <c>insert</c>, <c>update</c> and <c>delete</c> on a table of a writable file. The source's own
    /// <c>ReadOnly</c> is a separate layer (<c>ReadOnlySource</c>).
    /// </summary>
    public static DataExplorerAccessResult AccessOf(SqliteAccessFacts facts, IReadOnlyList<DataExplorerObject> objects) => new()
    {
        Account = new DataExplorerAccessAccount { Name = facts.Name },
        Server = new DataExplorerAccessServer { Product = "SQLite", Version = facts.Version },
        Summary = new DataExplorerAccessSummary
        {
            Read = DataExplorerAccessLevel.All,
            Write = facts.Writable ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.None,
            Ddl = facts.Writable ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No,
            Admin = DataExplorerAccessFlag.No,
        },
        Objects = objects.Select(o => new DataExplorerAccessObject
        {
            Object = o.Name,
            Privileges = o.Type == "view" || !facts.Writable ? ["select"] : ["select", "insert", "update", "delete"],
        }).ToList(),
        Notes =
        [
            facts.Memory
                ? "SQLite has no accounts: this is an in-memory database."
                : $"SQLite has no accounts: the rights are those the file system gives the server on {facts.Name}.",
        ],
    };
}

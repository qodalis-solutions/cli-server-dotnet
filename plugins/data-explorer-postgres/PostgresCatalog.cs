using System.Globalization;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>A row of a catalog query by column name.</summary>
internal sealed class CatalogRow : Dictionary<string, object?>
{
    public CatalogRow() : base(StringComparer.Ordinal) { }

    /// <summary>The value as text, or <c>null</c> when it is missing or null.</summary>
    public string? Text(string name) => TryGetValue(name, out var v) && v is not (null or DBNull) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    /// <summary>The value as a list of text (a <c>text[]</c> column), empty when missing.</summary>
    public List<string> List(string name) => TryGetValue(name, out var v) && v is IEnumerable<string> items ? items.ToList() : [];

    /// <summary>The value as a boolean, <c>false</c> when it is missing.</summary>
    public bool Flag(string name) => TryGetValue(name, out var v) && v is true;

    /// <summary>The value as a number, <c>null</c> when it is missing or not a number.</summary>
    public double? Number(string name) => TryGetValue(name, out var v) && v is not (null or DBNull) ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;
}

/// <summary>The schema and table an object is in.</summary>
internal readonly record struct PostgresObjectRef(string Schema, string Table);

/// <summary>
/// PostgreSQL catalog queries and the shaping of their rows into data explorer objects, fields, indexes and references.
/// Every query takes the schema and the table as bound parameters (<c>$1</c>, <c>$2</c>); nothing is spliced.
/// </summary>
internal static class PostgresCatalog
{
    /// <summary>Tables of this schema keep their bare name; the tables of every other schema are named <c>schema.table</c>.</summary>
    public const string DefaultSchema = "public";

    /// <summary>A name quoted for PostgreSQL: double quotes, a quote inside the name doubled.</summary>
    public static string QuoteIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>The name this source gives a table: bare in the default schema, <c>schema.table</c> elsewhere.</summary>
    public static string ObjectNameOf(string schema, string table) => schema == DefaultSchema ? table : $"{schema}.{table}";

    /// <summary>Splits a listed object back into schema and table (the object comes from this provider's own listing).</summary>
    public static PostgresObjectRef ObjectRefOf(DataExplorerObject obj)
    {
        var schema = obj.Namespace ?? DefaultSchema;
        var prefix = schema + ".";
        var table = schema != DefaultSchema && obj.Name.StartsWith(prefix, StringComparison.Ordinal) ? obj.Name[prefix.Length..] : obj.Name;
        return new PostgresObjectRef(schema, table);
    }

    /// <summary>A qualified table name with each part quoted separately.</summary>
    public static string QualifiedName(PostgresObjectRef reference) => $"{QuoteIdent(reference.Schema)}.{QuoteIdent(reference.Table)}";

    /// <summary>
    /// Every table, view and similar object of every schema the account can use (system schemas left out) with its columns and
    /// primary key, in one query. A table with no column answers one row whose column is null.
    /// </summary>
    public const string SchemaSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name, c.relkind::text AS kind,
       a.attname::text AS column_name, pg_catalog.format_type(a.atttypid, a.atttypmod) AS data_type,
       NOT a.attnotnull AS nullable,
       COALESCE(a.attnum = ANY (pk.conkey), false) AS is_primary
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
LEFT JOIN pg_catalog.pg_constraint pk ON pk.conrelid = c.oid AND pk.contype = 'p'
WHERE c.relkind IN ('r', 'v', 'm', 'f', 'p')
  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
  AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
  AND pg_catalog.has_any_column_privilege(c.oid, 'SELECT')
ORDER BY n.nspname, c.relname, a.attnum";

    /// <summary>The columns of one table, with identity and generated markers.</summary>
    public const string ColumnsSql = @"SELECT a.attname::text AS name, pg_catalog.format_type(a.atttypid, a.atttypmod) AS type,
       NOT a.attnotnull AS nullable, pg_catalog.pg_get_expr(d.adbin, d.adrelid) AS default_value,
       a.attidentity::text AS identity, a.attgenerated::text AS generated
FROM pg_catalog.pg_attribute a
JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
WHERE n.nspname = $1 AND c.relname = $2 AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attnum";

    /// <summary>The primary key, unique and foreign key constraints of one table, columns in constraint order.</summary>
    public const string ConstraintsSql = @"SELECT con.conname::text AS name, con.contype::text AS kind,
       ARRAY(SELECT a.attname::text FROM pg_catalog.unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
             JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum ORDER BY k.ord) AS columns,
       fn.nspname::text AS ref_schema, fc.relname::text AS ref_table,
       ARRAY(SELECT a.attname::text FROM pg_catalog.unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
             JOIN pg_catalog.pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum ORDER BY k.ord) AS ref_columns
FROM pg_catalog.pg_constraint con
JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_catalog.pg_class fc ON fc.oid = con.confrelid
LEFT JOIN pg_catalog.pg_namespace fn ON fn.oid = fc.relnamespace
WHERE n.nspname = $1 AND c.relname = $2 AND con.contype IN ('p', 'u', 'f')
ORDER BY con.contype, con.conname";

    /// <summary>The indexes of one table: key columns (or expressions) in order, access method, unique and primary flags.</summary>
    public const string IndexesSql = @"SELECT i.relname::text AS name, ix.indisunique AS is_unique, ix.indisprimary AS is_primary,
       am.amname::text AS method,
       ARRAY(SELECT pg_catalog.pg_get_indexdef(ix.indexrelid, g.n, true) FROM pg_catalog.generate_series(1, ix.indnkeyatts::int) AS g(n) ORDER BY g.n) AS columns
FROM pg_catalog.pg_index ix
JOIN pg_catalog.pg_class i ON i.oid = ix.indexrelid
JOIN pg_catalog.pg_class t ON t.oid = ix.indrelid
JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
JOIN pg_catalog.pg_am am ON am.oid = i.relam
WHERE n.nspname = $1 AND t.relname = $2
ORDER BY i.relname";

    /// <summary>Row estimate, sizes, comment and (for a view) definition of one object.</summary>
    public const string PropertiesSql = @"SELECT c.relkind::text AS kind, c.reltuples::float8 AS estimated_rows,
       CASE WHEN c.relkind IN ('r', 'm') THEN pg_catalog.pg_size_pretty(pg_catalog.pg_total_relation_size(c.oid)) END AS total_size,
       CASE WHEN c.relkind IN ('r', 'm') THEN pg_catalog.pg_size_pretty(pg_catalog.pg_relation_size(c.oid)) END AS table_size,
       CASE WHEN c.relkind IN ('r', 'm') THEN pg_catalog.pg_size_pretty(pg_catalog.pg_indexes_size(c.oid)) END AS index_size,
       pg_catalog.obj_description(c.oid, 'pg_class') AS comment,
       CASE WHEN c.relkind IN ('v', 'm') THEN pg_catalog.pg_get_viewdef(c.oid, true) END AS definition
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = $1 AND c.relname = $2";

    /// <summary>The columns of one table in order, and the position of each in the primary key (0 when it is not part of it).</summary>
    public const string BrowseColumnsSql = @"SELECT a.attname::text AS name, COALESCE(pg_catalog.array_position(pk.conkey, a.attnum), 0)::int AS pk_position
FROM pg_catalog.pg_attribute a
JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_catalog.pg_constraint pk ON pk.conrelid = c.oid AND pk.contype = 'p'
WHERE n.nspname = $1 AND c.relname = $2 AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attnum";

    /// <summary>The planner's row estimate of one table (<c>-1</c> when it was never analysed).</summary>
    public const string EstimateSql = @"SELECT c.reltuples::float8 AS estimated_rows
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = $1 AND c.relname = $2";

    private static readonly Dictionary<string, string> KindTypes = new()
    {
        ["r"] = "table",
        ["v"] = "view",
        ["m"] = "materialized view",
        ["f"] = "foreign table",
        ["p"] = "partitioned table",
    };

    /// <summary>The object type name for a <c>pg_class.relkind</c> letter.</summary>
    public static string TypeOfKind(string? kind) => kind != null && KindTypes.TryGetValue(kind, out var type) ? type : "table";

    /// <summary>Shapes the rows of <see cref="SchemaSql"/>: one entry per table, columns in order.</summary>
    public static List<DataExplorerSchemaTable> SchemaTablesOf(IEnumerable<CatalogRow> rows)
    {
        var tables = new Dictionary<string, DataExplorerSchemaTable>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in rows)
        {
            var schema = row.Text("schema_name") ?? string.Empty;
            var table = row.Text("table_name") ?? string.Empty;
            var key = schema + "\u0000" + table;
            if (!tables.TryGetValue(key, out var entry))
            {
                entry = new DataExplorerSchemaTable { Name = ObjectNameOf(schema, table), Namespace = schema, Type = TypeOfKind(row.Text("kind")), Columns = [] };
                tables[key] = entry;
                order.Add(key);
            }
            if (row.Text("column_name") is { } column)
            {
                entry.Columns.Add(new DataExplorerSchemaColumn
                {
                    Name = column,
                    Type = row.Text("data_type") ?? string.Empty,
                    Nullable = row.Flag("nullable"),
                    PrimaryKey = row.Flag("is_primary"),
                });
            }
        }
        return order.Select(k => tables[k]).ToList();
    }

    /// <summary>The text of a field's type: the database's type plus an identity or generated marker.</summary>
    private static string FieldType(CatalogRow row)
    {
        var type = row.Text("type") ?? string.Empty;
        var identity = row.Text("identity");
        if (identity == "a") type += " (identity always)";
        else if (identity == "d") type += " (identity by default)";
        if (row.Text("generated") == "s") type += " (generated, stored)";
        return type;
    }

    /// <summary>Shapes the catalog answers for one table into the parts of an object description.</summary>
    public static DataExplorerObjectDescription DescribeParts(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> constraints, IReadOnlyList<CatalogRow> indexes, CatalogRow? info)
    {
        var primary = new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var foreign = new Dictionary<string, DataExplorerFieldReference>(StringComparer.Ordinal);
        var references = new List<DataExplorerReference>();
        foreach (var constraint in constraints)
        {
            var names = constraint.List("columns");
            var kind = constraint.Text("kind");
            if (kind == "p") foreach (var c in names) primary.Add(c);
            else if (kind == "u" && names.Count == 1) unique.Add(names[0]);
            else if (kind == "f")
            {
                var obj = ObjectNameOf(constraint.Text("ref_schema") ?? string.Empty, constraint.Text("ref_table") ?? string.Empty);
                var referenced = constraint.List("ref_columns");
                for (var i = 0; i < names.Count; i++) foreign[names[i]] = new DataExplorerFieldReference { Object = obj, Field = i < referenced.Count ? referenced[i] : string.Empty };
                references.Add(new DataExplorerReference { Name = constraint.Text("name"), Fields = names, Object = obj, ReferencedFields = referenced });
            }
        }
        var fields = columns.Select(row =>
        {
            var name = row.Text("name") ?? string.Empty;
            var field = new DataExplorerField { Name = name, Type = FieldType(row), Nullable = row.Flag("nullable") && !primary.Contains(name) };
            if (row.Text("default_value") is { } def) field.Default = def;
            if (primary.Contains(name)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.TryGetValue(name, out var reference))
            {
                field.Key = DataExplorerFieldKey.Foreign;
                field.References = reference;
            }
            else if (unique.Contains(name)) field.Key = DataExplorerFieldKey.Unique;
            return field;
        }).ToList();
        var indexList = indexes.Select(row => new DataExplorerIndex
        {
            Name = row.Text("name") ?? string.Empty,
            Fields = row.List("columns"),
            Unique = row.Flag("is_unique"),
            Primary = row.Flag("is_primary"),
            Type = row.Text("method"),
        }).ToList();
        var properties = new List<DataExplorerProperty>();
        if (info != null)
        {
            var estimate = info.Number("estimated_rows");
            if (estimate is >= 0) properties.Add(new DataExplorerProperty { Name = "estimated rows", Value = Math.Round(estimate.Value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) });
            foreach (var (key, name) in new[] { ("total_size", "total size"), ("table_size", "table size"), ("index_size", "index size") })
            {
                if (info.Text(key) is { } size) properties.Add(new DataExplorerProperty { Name = name, Value = size });
            }
            if (info.Text("comment") is { Length: > 0 } comment) properties.Add(new DataExplorerProperty { Name = "comment", Value = comment });
            if (info.Text("definition") is { } definition) properties.Add(new DataExplorerProperty { Name = "definition", Value = definition });
        }
        return new DataExplorerObjectDescription { Fields = fields, Indexes = indexList, References = references, Properties = properties };
    }
}

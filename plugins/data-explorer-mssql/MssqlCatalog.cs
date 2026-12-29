using System.Globalization;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mssql;

/// <summary>A row of a catalog query by column name.</summary>
internal sealed class CatalogRow : Dictionary<string, object?>
{
    public CatalogRow() : base(StringComparer.Ordinal) { }

    /// <summary>The value as text, or <c>null</c> when it is missing or null.</summary>
    public string? Text(string name) => TryGetValue(name, out var v) && v is not (null or DBNull) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    /// <summary>The value as a number, <c>null</c> when it is missing, null or not a number.</summary>
    public double? Number(string name)
    {
        if (!TryGetValue(name, out var v) || v is null or DBNull) return null;
        try
        {
            return Convert.ToDouble(v, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>Whether the value is the truth of the database (<c>1</c> or <c>true</c>).</summary>
    public bool Flag(string name) => TryGetValue(name, out var v) && v switch
    {
        bool b => b,
        string s => s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase),
        null or DBNull => false,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture) == 1,
    };
}

/// <summary>The schema and table an object is in.</summary>
internal readonly record struct MssqlObjectRef(string Schema, string Table);

/// <summary>
/// SQL Server catalog queries and the shaping of their rows into data explorer objects, fields, indexes and references. Every query
/// takes the schema (<c>@p1</c>) and the table (<c>@p2</c>) as bound parameters; nothing is spliced.
/// </summary>
internal static class MssqlCatalog
{
    /// <summary>Tables of this schema keep their bare name; the tables of every other schema are named <c>schema.table</c>.</summary>
    public const string DefaultSchema = "dbo";

    /// <summary>A name quoted for SQL Server: brackets, a closing bracket inside the name doubled.</summary>
    public static string QuoteIdent(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>The name this source gives a table: bare in the default schema, <c>schema.table</c> elsewhere.</summary>
    public static string ObjectNameOf(string schema, string table) => schema == DefaultSchema ? table : $"{schema}.{table}";

    /// <summary>Splits a listed object back into schema and table (the object comes from this provider's own listing).</summary>
    public static MssqlObjectRef ObjectRefOf(DataExplorerObject obj)
    {
        var schema = obj.Namespace ?? DefaultSchema;
        var prefix = schema + ".";
        var table = schema != DefaultSchema && obj.Name.StartsWith(prefix, StringComparison.Ordinal) ? obj.Name[prefix.Length..] : obj.Name;
        return new MssqlObjectRef(schema, table);
    }

    /// <summary>A qualified table name with each part quoted separately.</summary>
    public static string QualifiedName(MssqlObjectRef reference) => $"{QuoteIdent(reference.Schema)}.{QuoteIdent(reference.Table)}";

    /// <summary>
    /// Every table and view of every schema the account can see (the system schemas and the fixed database-role schemas left out) with
    /// its columns and primary key, in one query. The primary key comes from <c>sys.indexes.is_primary_key</c>.
    /// </summary>
    public const string SchemaSql = @"SELECT s.name AS schema_name, o.name AS table_name, o.type AS kind, c.name AS column_name,
       ty.name AS type_name, c.max_length AS max_length, c.precision AS precision, c.scale AS scale, c.is_nullable AS is_nullable,
       CASE WHEN ic.column_id IS NULL THEN 0 ELSE 1 END AS is_primary
FROM sys.objects o
JOIN sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN sys.columns c ON c.object_id = o.object_id
LEFT JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.indexes pk ON pk.object_id = o.object_id AND pk.is_primary_key = 1
LEFT JOIN sys.index_columns ic ON ic.object_id = pk.object_id AND ic.index_id = pk.index_id AND ic.column_id = c.column_id
WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
  AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') AND s.name NOT LIKE 'db[_]%'
ORDER BY s.name, o.name, c.column_id";

    /// <summary>The kind, description and (for a view) definition of one table or view; no row when the object does not exist.</summary>
    public const string PropertiesSql = @"SELECT o.type AS kind, CAST(ep.value AS nvarchar(4000)) AS comment,
       CASE WHEN o.type = 'V' THEN OBJECT_DEFINITION(o.object_id) END AS definition
FROM sys.objects o
JOIN sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description'
WHERE s.name = @p1 AND o.name = @p2 AND o.type IN ('U', 'V')";

    /// <summary>Row estimate and sizes of one table from the partition statistics (this needs the VIEW DATABASE STATE permission).</summary>
    public const string StatsSql = @"SELECT SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count END) AS row_count,
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.in_row_data_page_count + ps.lob_used_page_count + ps.row_overflow_used_page_count END) AS data_pages,
       SUM(ps.used_page_count) AS used_pages
FROM sys.dm_db_partition_stats ps
JOIN sys.objects o ON o.object_id = ps.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE s.name = @p1 AND o.name = @p2";

    /// <summary>The columns of one table, with identity and computed markers.</summary>
    public const string ColumnsSql = @"SELECT c.name AS name, ty.name AS type_name, c.max_length AS max_length, c.precision AS precision, c.scale AS scale,
       c.is_nullable AS is_nullable, c.is_identity AS is_identity, c.is_computed AS is_computed, cc.is_persisted AS is_persisted,
       dc.definition AS default_value
FROM sys.columns c
JOIN sys.objects o ON o.object_id = c.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
WHERE s.name = @p1 AND o.name = @p2
ORDER BY c.column_id";

    /// <summary>The indexes of one table, one row per key column.</summary>
    public const string IndexesSql = @"SELECT i.name AS index_name, i.is_unique AS is_unique, i.is_primary_key AS is_primary_key, i.type_desc AS type_desc, c.name AS column_name
FROM sys.indexes i
JOIN sys.objects o ON o.object_id = i.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE s.name = @p1 AND o.name = @p2 AND i.type > 0
ORDER BY i.index_id, ic.key_ordinal, ic.index_column_id";

    /// <summary>The foreign keys of one table, one row per column.</summary>
    public const string ForeignKeysSql = @"SELECT fk.name AS name, pc.name AS column_name, rs.name AS ref_schema, ro.name AS ref_table, rc.name AS ref_column
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.objects o ON o.object_id = fk.parent_object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
JOIN sys.objects ro ON ro.object_id = fkc.referenced_object_id
JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
WHERE s.name = @p1 AND o.name = @p2
ORDER BY fk.name, fkc.constraint_column_id";

    /// <summary>The columns of one table in order, and the position of each in the primary key (0 when it is not part of it).</summary>
    public const string BrowseColumnsSql = @"SELECT c.name AS name, ISNULL(ic.key_ordinal, 0) AS pk_position
FROM sys.columns c
JOIN sys.objects o ON o.object_id = c.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN sys.indexes pk ON pk.object_id = o.object_id AND pk.is_primary_key = 1
LEFT JOIN sys.index_columns ic ON ic.object_id = pk.object_id AND ic.index_id = pk.index_id AND ic.column_id = c.column_id
WHERE s.name = @p1 AND o.name = @p2 AND o.type IN ('U', 'V')
ORDER BY c.column_id";

    /// <summary>The partition statistics' row estimate of one table (null for a view).</summary>
    public const string EstimateSql = @"SELECT SUM(ps.row_count) AS estimated_rows
FROM sys.dm_db_partition_stats ps
JOIN sys.objects o ON o.object_id = ps.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE s.name = @p1 AND o.name = @p2 AND ps.index_id IN (0, 1)";

    /// <summary>A column's type as SQL Server writes it: <c>varchar(120)</c>, <c>nvarchar(max)</c>, <c>numeric(10,2)</c>, <c>datetime2(3)</c> (from <c>sys.columns</c>, whose length is in bytes).</summary>
    public static string TypeText(CatalogRow row)
    {
        var name = row.Text("type_name") ?? string.Empty;
        var length = (long)(row.Number("max_length") ?? 0);
        switch (name)
        {
            case "char" or "varchar" or "binary" or "varbinary":
                return $"{name}({(length == -1 ? "max" : length.ToString(CultureInfo.InvariantCulture))})";
            case "nchar" or "nvarchar":
                return $"{name}({(length == -1 ? "max" : (length / 2).ToString(CultureInfo.InvariantCulture))})";
            case "decimal" or "numeric":
                return $"{name}({(long)(row.Number("precision") ?? 0)},{(long)(row.Number("scale") ?? 0)})";
            case "datetime2" or "datetimeoffset" or "time":
                return $"{name}({(long)(row.Number("scale") ?? 0)})";
            default:
                return name;
        }
    }

    /// <summary>
    /// The database's name for a result column's type, with its length, precision or scale where the driver gives it. SqlClient reports
    /// the size of a <c>(n)varchar</c> in characters and a <c>max</c> type as <c>2147483647</c> (or <c>-1</c>).
    /// </summary>
    public static string? ColumnTypeName(string? dataTypeName, int? size, int? precision, int? scale)
    {
        if (string.IsNullOrEmpty(dataTypeName)) return null;
        var name = dataTypeName.ToLowerInvariant();
        // a type of a database's own schema comes as `schema.type`; the part after the last dot names the type
        var dot = name.LastIndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];
        var isMax = size is null or < 0 or >= 1_073_741_823;
        switch (name)
        {
            case "char" or "varchar" or "binary" or "varbinary" or "nchar" or "nvarchar":
                return size == null ? name : $"{name}({(isMax ? "max" : size.Value.ToString(CultureInfo.InvariantCulture))})";
            case "decimal" or "numeric":
                return precision is > 0 ? $"{name}({precision},{scale ?? 0})" : name;
            case "datetime2" or "datetimeoffset" or "time":
                return scale != null ? $"{name}({scale})" : name;
            default:
                return name;
        }
    }

    internal static string KindType(string? kind) => kind?.Trim() == "V" ? "view" : "table";

    /// <summary>Shapes the rows of <see cref="SchemaSql"/>: one entry per table, columns in order.</summary>
    public static List<DataExplorerSchemaTable> SchemaTablesOf(IEnumerable<CatalogRow> rows)
    {
        var tables = new Dictionary<string, DataExplorerSchemaTable>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in rows)
        {
            var schema = row.Text("schema_name")!;
            var table = row.Text("table_name")!;
            var key = $"{schema}\0{table}";
            if (!tables.TryGetValue(key, out var entry))
            {
                entry = new DataExplorerSchemaTable { Name = ObjectNameOf(schema, table), Namespace = schema, Type = KindType(row.Text("kind")), Columns = [] };
                tables[key] = entry;
                order.Add(key);
            }
            if (row.Text("column_name") is { } column)
                entry.Columns.Add(new DataExplorerSchemaColumn { Name = column, Type = TypeText(row), Nullable = row.Flag("is_nullable"), PrimaryKey = row.Flag("is_primary") });
        }
        return order.Select(k => tables[k]).ToList();
    }

    /// <summary>A size in pages of 8 kB as text.</summary>
    internal static string? PagesText(double? pages)
    {
        if (pages is not { } n || n < 0 || double.IsNaN(n)) return null;
        var value = n * 8192;
        string[] units = ["bytes", "kB", "MB", "GB", "TB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value.ToString(CultureInfo.InvariantCulture)} bytes" : $"{value.ToString(value >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>Shapes the catalog answers for one table into the parts of an object description.</summary>
    public static DataExplorerObjectDescription DescribeParts(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> indexRows, IReadOnlyList<CatalogRow> foreignKeys, CatalogRow info, CatalogRow? stats)
    {
        var indexByName = new Dictionary<string, DataExplorerIndex>(StringComparer.Ordinal);
        var indexOrder = new List<string>();
        foreach (var row in indexRows)
        {
            var name = row.Text("index_name")!;
            if (!indexByName.TryGetValue(name, out var index))
            {
                index = new DataExplorerIndex
                {
                    Name = name,
                    Unique = row.Flag("is_unique"),
                    Primary = row.Flag("is_primary_key"),
                    Type = (row.Text("type_desc") ?? string.Empty).ToLowerInvariant().Replace('_', ' '),
                };
                indexByName[name] = index;
                indexOrder.Add(name);
            }
            index.Fields.Add(row.Text("column_name")!);
        }
        var indexes = indexOrder.Select(n => indexByName[n]).ToList();
        var primary = indexes.Where(i => i.Primary).SelectMany(i => i.Fields).ToHashSet(StringComparer.Ordinal);
        var uniqueSingle = indexes.Where(i => i.Unique && !i.Primary && i.Fields.Count == 1).Select(i => i.Fields[0]).ToHashSet(StringComparer.Ordinal);
        var foreign = new Dictionary<string, DataExplorerFieldReference>(StringComparer.Ordinal);
        var grouped = new Dictionary<string, DataExplorerReference>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var row in foreignKeys)
        {
            var obj = ObjectNameOf(row.Text("ref_schema")!, row.Text("ref_table")!);
            var column = row.Text("column_name")!;
            var referenced = row.Text("ref_column")!;
            foreign[column] = new DataExplorerFieldReference { Object = obj, Field = referenced };
            var name = row.Text("name")!;
            if (!grouped.TryGetValue(name, out var reference))
            {
                reference = new DataExplorerReference { Name = name, Object = obj };
                grouped[name] = reference;
                groupOrder.Add(name);
            }
            reference.Fields.Add(column);
            reference.ReferencedFields.Add(referenced);
        }
        var fields = columns.Select(row =>
        {
            var name = row.Text("name")!;
            var type = TypeText(row);
            if (row.Flag("is_identity")) type += " (identity)";
            if (row.Flag("is_computed")) type += row.Flag("is_persisted") ? " (computed, persisted)" : " (computed)";
            var field = new DataExplorerField { Name = name, Type = type, Nullable = row.Flag("is_nullable") && !primary.Contains(name) };
            if (row.Text("default_value") is { } def) field.Default = def;
            if (primary.Contains(name)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.TryGetValue(name, out var reference))
            {
                field.Key = DataExplorerFieldKey.Foreign;
                field.References = reference;
            }
            else if (uniqueSingle.Contains(name)) field.Key = DataExplorerFieldKey.Unique;
            return field;
        }).ToList();
        var properties = new List<DataExplorerProperty> { new() { Name = "type", Value = KindType(info.Text("kind")) } };
        if (stats != null)
        {
            if (stats.Number("row_count") is { } rows) properties.Add(new DataExplorerProperty { Name = "estimated rows", Value = rows.ToString("0.###############", CultureInfo.InvariantCulture) });
            if (PagesText(stats.Number("data_pages")) is { } data) properties.Add(new DataExplorerProperty { Name = "data size", Value = data });
            if (stats.Number("used_pages") is { } used && stats.Number("data_pages") is { } dataPages && PagesText(used - dataPages) is { } index)
                properties.Add(new DataExplorerProperty { Name = "index size", Value = index });
        }
        if (info.Text("comment") is { Length: > 0 } comment) properties.Add(new DataExplorerProperty { Name = "comment", Value = comment });
        if (info.Text("definition") is { } definition) properties.Add(new DataExplorerProperty { Name = "definition", Value = definition });
        return new DataExplorerObjectDescription { Fields = fields, Indexes = indexes, References = groupOrder.Select(n => grouped[n]).ToList(), Properties = properties };
    }
}

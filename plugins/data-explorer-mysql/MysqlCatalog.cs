using System.Globalization;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mysql;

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

    /// <summary>Whether the value is the truth of the database (<c>1</c>, <c>true</c> or <c>"1"</c>).</summary>
    public bool Flag(string name) => TryGetValue(name, out var v) && v switch
    {
        bool b => b,
        string s => s == "1",
        null or DBNull => false,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture) == 1,
    };
}

/// <summary>
/// MySQL catalog queries and the shaping of their rows into data explorer objects, fields, indexes and references. MySQL has no
/// schemas inside a database: every query is about the connection's current database (<c>DATABASE()</c>), and the table name is
/// a bound parameter.
/// </summary>
internal static class MysqlCatalog
{
    /// <summary>A name quoted for MySQL: backticks, a backtick inside the name doubled.</summary>
    public static string QuoteIdent(string name) => "`" + name.Replace("`", "``") + "`";

    /// <summary>Every table and view of the current database with its columns and primary key, in one query.</summary>
    public const string SchemaSql = @"SELECT t.TABLE_NAME AS table_name, t.TABLE_TYPE AS table_type, c.COLUMN_NAME AS column_name,
       c.COLUMN_TYPE AS column_type, c.IS_NULLABLE AS is_nullable, c.COLUMN_KEY AS column_key
FROM information_schema.TABLES t
LEFT JOIN information_schema.COLUMNS c ON c.TABLE_SCHEMA = t.TABLE_SCHEMA AND c.TABLE_NAME = t.TABLE_NAME
WHERE t.TABLE_SCHEMA = DATABASE()
ORDER BY t.TABLE_NAME, c.ORDINAL_POSITION";

    /// <summary>The columns of one table.</summary>
    public const string ColumnsSql = @"SELECT COLUMN_NAME AS name, COLUMN_TYPE AS type, IS_NULLABLE AS nullable, COLUMN_DEFAULT AS default_value,
       COLUMN_KEY AS column_key, EXTRA AS extra
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name
ORDER BY ORDINAL_POSITION";

    /// <summary>The foreign keys of one table, one row per column.</summary>
    public const string ForeignKeysSql = @"SELECT CONSTRAINT_NAME AS name, COLUMN_NAME AS column_name, REFERENCED_TABLE_SCHEMA AS ref_schema,
       REFERENCED_TABLE_NAME AS ref_table, REFERENCED_COLUMN_NAME AS ref_column,
       (REFERENCED_TABLE_SCHEMA = DATABASE()) AS same_database
FROM information_schema.KEY_COLUMN_USAGE
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name AND REFERENCED_TABLE_NAME IS NOT NULL
ORDER BY CONSTRAINT_NAME, ORDINAL_POSITION";

    /// <summary>The indexes of one table, one row per indexed column.</summary>
    public const string IndexesSql = @"SELECT INDEX_NAME AS name, NON_UNIQUE AS non_unique, COLUMN_NAME AS column_name, INDEX_TYPE AS index_type
FROM information_schema.STATISTICS
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name
ORDER BY INDEX_NAME, SEQ_IN_INDEX";

    /// <summary>Engine, collation, estimated rows, sizes and comment of one table or view.</summary>
    public const string PropertiesSql = @"SELECT TABLE_TYPE AS table_type, ENGINE AS engine, TABLE_ROWS AS table_rows, DATA_LENGTH AS data_length,
       INDEX_LENGTH AS index_length, TABLE_COLLATION AS collation, TABLE_COMMENT AS comment
FROM information_schema.TABLES
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name";

    /// <summary>The definition of one view.</summary>
    public const string ViewSql = @"SELECT VIEW_DEFINITION AS definition
FROM information_schema.VIEWS
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name";

    /// <summary>The columns of one table in order, and the position of each in the primary key (0 when it is not part of it).</summary>
    public const string BrowseColumnsSql = @"SELECT c.COLUMN_NAME AS name, COALESCE(k.ORDINAL_POSITION, 0) AS pk_position
FROM information_schema.COLUMNS c
LEFT JOIN information_schema.KEY_COLUMN_USAGE k ON k.TABLE_SCHEMA = c.TABLE_SCHEMA AND k.TABLE_NAME = c.TABLE_NAME
     AND k.COLUMN_NAME = c.COLUMN_NAME AND k.CONSTRAINT_NAME = 'PRIMARY'
WHERE c.TABLE_SCHEMA = DATABASE() AND c.TABLE_NAME = @name
ORDER BY c.ORDINAL_POSITION";

    /// <summary>The engine's row estimate of one table (null for a view).</summary>
    public const string EstimateSql = @"SELECT TABLE_ROWS AS table_rows
FROM information_schema.TABLES
WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @name";

    private static bool IsView(string? tableType) => tableType != null && tableType.Contains("VIEW", StringComparison.Ordinal);

    /// <summary>Shapes the rows of <see cref="SchemaSql"/>: one entry per table, columns in order.</summary>
    public static List<DataExplorerSchemaTable> SchemaTablesOf(IEnumerable<CatalogRow> rows)
    {
        var tables = new Dictionary<string, DataExplorerSchemaTable>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in rows)
        {
            var name = row.Text("table_name") ?? string.Empty;
            if (!tables.TryGetValue(name, out var entry))
            {
                entry = new DataExplorerSchemaTable { Name = name, Type = IsView(row.Text("table_type")) ? "view" : "table", Columns = [] };
                tables[name] = entry;
                order.Add(name);
            }
            if (row.Text("column_name") is { } column)
            {
                entry.Columns.Add(new DataExplorerSchemaColumn
                {
                    Name = column,
                    Type = row.Text("column_type") ?? string.Empty,
                    Nullable = row.Text("is_nullable") == "YES",
                    PrimaryKey = row.Text("column_key") == "PRI",
                });
            }
        }
        return order.Select(n => tables[n]).ToList();
    }

    /// <summary>The text of a field's type: the database's type plus an auto increment or generated marker.</summary>
    private static string FieldType(CatalogRow row)
    {
        var type = row.Text("type") ?? string.Empty;
        var extra = (row.Text("extra") ?? string.Empty).ToLowerInvariant();
        if (extra.Contains("auto_increment")) type += " (auto_increment)";
        if (extra.Contains("stored generated")) type += " (generated, stored)";
        else if (extra.Contains("virtual generated")) type += " (generated)";
        return type;
    }

    /// <summary>A size in bytes as text.</summary>
    internal static string? SizeText(double? bytes)
    {
        if (bytes is not { } n || n < 0 || double.IsNaN(n)) return null;
        string[] units = ["bytes", "kB", "MB", "GB", "TB"];
        var value = n;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value.ToString(CultureInfo.InvariantCulture)} bytes" : $"{value.ToString(value >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>Shapes the catalog answers for one table into the parts of an object description.</summary>
    public static DataExplorerObjectDescription DescribeParts(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> foreignKeys, IReadOnlyList<CatalogRow> indexRows, CatalogRow? info, string? definition)
    {
        var foreign = new Dictionary<string, DataExplorerFieldReference>(StringComparer.Ordinal);
        var grouped = new Dictionary<string, DataExplorerReference>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var row in foreignKeys)
        {
            var obj = row.Flag("same_database") ? row.Text("ref_table")! : $"{row.Text("ref_schema")}.{row.Text("ref_table")}";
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
        var indexByName = new Dictionary<string, DataExplorerIndex>(StringComparer.Ordinal);
        var indexOrder = new List<string>();
        foreach (var row in indexRows)
        {
            var name = row.Text("name")!;
            if (!indexByName.TryGetValue(name, out var index))
            {
                index = new DataExplorerIndex { Name = name, Unique = row.Number("non_unique") == 0, Primary = name == "PRIMARY", Type = row.Text("index_type")?.ToLowerInvariant() };
                indexByName[name] = index;
                indexOrder.Add(name);
            }
            index.Fields.Add(row.Text("column_name") ?? "<expression>");
        }
        var indexes = indexOrder.Select(n => indexByName[n]).ToList();
        var uniqueSingle = indexes.Where(i => i.Unique && !i.Primary && i.Fields.Count == 1).Select(i => i.Fields[0]).ToHashSet(StringComparer.Ordinal);
        var fields = columns.Select(row =>
        {
            var name = row.Text("name")!;
            var field = new DataExplorerField { Name = name, Type = FieldType(row), Nullable = row.Text("nullable") == "YES" };
            if (row.Text("default_value") is { } def) field.Default = def;
            if (row.Text("column_key") == "PRI") field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.TryGetValue(name, out var reference))
            {
                field.Key = DataExplorerFieldKey.Foreign;
                field.References = reference;
            }
            else if (uniqueSingle.Contains(name)) field.Key = DataExplorerFieldKey.Unique;
            return field;
        }).ToList();
        var properties = new List<DataExplorerProperty>();
        if (info != null)
        {
            if (info.Text("table_type") is { } tableType) properties.Add(new DataExplorerProperty { Name = "type", Value = IsView(tableType) ? "view" : "table" });
            if (info.Text("engine") is { } engine) properties.Add(new DataExplorerProperty { Name = "engine", Value = engine });
            if (info.Text("collation") is { } collation) properties.Add(new DataExplorerProperty { Name = "collation", Value = collation });
            if (info.Number("table_rows") is { } rows) properties.Add(new DataExplorerProperty { Name = "estimated rows", Value = rows.ToString("0.###############", CultureInfo.InvariantCulture) });
            if (SizeText(info.Number("data_length")) is { } data) properties.Add(new DataExplorerProperty { Name = "data size", Value = data });
            if (SizeText(info.Number("index_length")) is { } index) properties.Add(new DataExplorerProperty { Name = "index size", Value = index });
            if (info.Text("comment") is { Length: > 0 } comment && comment != "VIEW") properties.Add(new DataExplorerProperty { Name = "comment", Value = comment });
        }
        if (definition != null) properties.Add(new DataExplorerProperty { Name = "definition", Value = definition });
        return new DataExplorerObjectDescription { Fields = fields, Indexes = indexes, References = groupOrder.Select(n => grouped[n]).ToList(), Properties = properties };
    }
}

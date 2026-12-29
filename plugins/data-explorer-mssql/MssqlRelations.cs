using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mssql;

/// <summary>
/// The relations and access reads of the SQL Server provider: one catalog query per kind of thing (tables and columns, keys,
/// foreign keys; the account, its database permissions, roles, permissions per table, grants) with the schema bound as a
/// parameter, and the shaping of their rows. Besides unit tests with fakes, the real reads run against Azure SQL Edge in the integration tests (<c>DataExplorerRealMssqlTests</c>).
/// </summary>
internal static class MssqlRelations
{
    // Relations: one query for the tables and columns, one for the primary and unique keys, one for the foreign keys.
    // @p1 is the schema to read, or null for every schema.

    /// <summary>Tables, views and their columns (the objects <c>SchemaSql</c> lists), narrowed to one schema when <c>@p1</c> is set.</summary>
    public const string ColumnsSql = @"SELECT s.name AS schema_name, o.name AS table_name, o.type AS kind, c.name AS column_name,
       ty.name AS type_name, c.max_length AS max_length, c.precision AS precision, c.scale AS scale, c.is_nullable AS is_nullable
FROM sys.objects o
JOIN sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN sys.columns c ON c.object_id = o.object_id
LEFT JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
  AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') AND s.name NOT LIKE 'db[_]%'
  AND (@p1 IS NULL OR s.name = @p1)
ORDER BY s.name, o.name, c.column_id";

    /// <summary>Primary key and unique indexes and constraints, one row per key column in key order.</summary>
    public const string KeysSql = @"SELECT s.name AS schema_name, o.name AS table_name, i.name AS index_name, i.is_primary_key AS is_primary_key,
       c.name AS column_name
FROM sys.indexes i
JOIN sys.objects o ON o.object_id = i.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE (i.is_primary_key = 1 OR i.is_unique = 1) AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0
  AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') AND s.name NOT LIKE 'db[_]%'
  AND (@p1 IS NULL OR s.name = @p1)
ORDER BY s.name, o.name, i.name, ic.key_ordinal";

    /// <summary>Foreign keys, one row per column pair in key order, with their ON DELETE and ON UPDATE actions.</summary>
    public const string ForeignKeysSql = @"SELECT s.name AS schema_name, o.name AS table_name, fk.name AS name, pc.name AS column_name,
       rs.name AS ref_schema, ro.name AS ref_table, rc.name AS ref_column,
       fk.delete_referential_action_desc AS on_delete, fk.update_referential_action_desc AS on_update
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.objects o ON o.object_id = fk.parent_object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
JOIN sys.objects ro ON ro.object_id = fkc.referenced_object_id
JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
WHERE (@p1 IS NULL OR s.name = @p1)
ORDER BY s.name, o.name, fk.name, fkc.constraint_column_id";

    /// <summary>Shapes the answers of the three relations queries. Names are the ones <c>/objects</c> gives; composite keys keep their order.</summary>
    public static DataExplorerRelationsResult RelationsOf(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> keys, IReadOnlyList<CatalogRow> foreignKeys)
    {
        var indexes = new Dictionary<string, (string Table, bool Primary, List<string> Columns)>(StringComparer.Ordinal);
        foreach (var row in keys)
        {
            var table = MssqlCatalog.ObjectNameOf(row.Text("schema_name") ?? string.Empty, row.Text("table_name") ?? string.Empty);
            var id = $"{table}\u0000{row.Text("index_name")}";
            if (!indexes.TryGetValue(id, out var entry)) indexes[id] = entry = (table, row.Flag("is_primary_key"), []);
            entry.Columns.Add(row.Text("column_name") ?? string.Empty);
        }
        var primary = new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in indexes.Values)
        {
            if (entry.Primary) foreach (var c in entry.Columns) primary.Add($"{entry.Table}\u0000{c}");
            else if (entry.Columns.Count == 1) unique.Add($"{entry.Table}\u0000{entry.Columns[0]}");
        }
        var grouped = new Dictionary<string, DataExplorerRelation>(StringComparer.Ordinal);
        var order = new List<string>();
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in foreignKeys)
        {
            var table = MssqlCatalog.ObjectNameOf(row.Text("schema_name") ?? string.Empty, row.Text("table_name") ?? string.Empty);
            var id = $"{table}\u0000{row.Text("name")}";
            if (!grouped.TryGetValue(id, out var relation))
            {
                relation = new DataExplorerRelation
                {
                    Name = row.Text("name"),
                    From = new DataExplorerRelationEnd { Object = table },
                    To = new DataExplorerRelationEnd { Object = MssqlCatalog.ObjectNameOf(row.Text("ref_schema") ?? string.Empty, row.Text("ref_table") ?? string.Empty) },
                    OnDelete = DataExplorerAccessHelpers.ReferentialRuleOf(row.Text("on_delete")),
                    OnUpdate = DataExplorerAccessHelpers.ReferentialRuleOf(row.Text("on_update")),
                };
                grouped[id] = relation;
                order.Add(id);
            }
            relation.From.Fields.Add(row.Text("column_name") ?? string.Empty);
            relation.To.Fields.Add(row.Text("ref_column") ?? string.Empty);
            foreign.Add($"{table}\u0000{row.Text("column_name")}");
        }
        var objects = new Dictionary<string, DataExplorerRelationObject>(StringComparer.Ordinal);
        var objectOrder = new List<string>();
        foreach (var row in columns)
        {
            var schema = row.Text("schema_name") ?? string.Empty;
            var name = MssqlCatalog.ObjectNameOf(schema, row.Text("table_name") ?? string.Empty);
            if (!objects.TryGetValue(name, out var obj))
            {
                obj = new DataExplorerRelationObject { Name = name, Namespace = schema, Type = MssqlCatalog.KindType(row.Text("kind")) };
                objects[name] = obj;
                objectOrder.Add(name);
            }
            if (row.Text("column_name") is not { } column) continue;
            var id = $"{name}\u0000{column}";
            var field = new DataExplorerRelationField { Name = column, Type = MssqlCatalog.TypeText(row), Nullable = row.Flag("is_nullable") && !primary.Contains(id) };
            if (primary.Contains(id)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.Contains(id)) field.Key = DataExplorerFieldKey.Foreign;
            else if (unique.Contains(id)) field.Key = DataExplorerFieldKey.Unique;
            obj.Fields.Add(field);
        }
        return new DataExplorerRelationsResult { Objects = objectOrder.Select(n => objects[n]).ToList(), Relations = order.Select(i => grouped[i]).ToList() };
    }

    // Access

    /// <summary>Who the connection is: the login and the database user, the server role and the version.</summary>
    public const string AccessIdentitySql = @"SELECT SUSER_SNAME() AS login_name, USER_NAME() AS user_name, DB_NAME() AS db,
       IS_SRVROLEMEMBER('sysadmin') AS is_sysadmin, IS_MEMBER('db_owner') AS is_db_owner,
       CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS version";

    /// <summary>The database permissions of the current user (<c>fn_my_permissions</c>), through its roles.</summary>
    public const string AccessDatabasePermissionsSql = "SELECT permission_name FROM fn_my_permissions(NULL, 'DATABASE')";

    /// <summary>The database roles the current user belongs to.</summary>
    public const string AccessRolesSql = @"SELECT r.name AS role_name
FROM sys.database_role_members m
JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
WHERE u.name = USER_NAME()
ORDER BY r.name";

    /// <summary>The effective permissions of the current user on every table and view (<c>HAS_PERMS_BY_NAME</c>), also those it cannot use (all 0): the summary is about all of them.</summary>
    public const string AccessObjectsSql = @"SELECT s.name AS schema_name, o.name AS table_name,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'SELECT') AS can_select,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'INSERT') AS can_insert,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'UPDATE') AS can_update,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'DELETE') AS can_delete,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'REFERENCES') AS can_references,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'ALTER') AS can_alter,
       HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'CONTROL') AS can_control
FROM sys.objects o
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
  AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') AND s.name NOT LIKE 'db[_]%'
ORDER BY s.name, o.name";

    /// <summary>The permissions granted or denied to the current user and to the roles it is in, at most 500 rows. The grants of the object class that name no object the account can resolve (the <c>public</c> role's grants on system objects) are left out: they would fill the 500 rows and hide the account's own grants.</summary>
    public const string AccessGrantsSql = @"SELECT TOP 500 p.state_desc AS state, p.permission_name AS permission, p.class_desc AS class_desc,
       s.name AS schema_name, o.name AS object_name, gr.name AS grantee
FROM sys.database_permissions p
JOIN sys.database_principals gr ON gr.principal_id = p.grantee_principal_id
LEFT JOIN sys.objects o ON p.class = 1 AND o.object_id = p.major_id
LEFT JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE (gr.name = USER_NAME() OR IS_MEMBER(gr.name) = 1)
  AND (p.class <> 1 OR o.object_id IS NOT NULL)
ORDER BY gr.name, s.name, o.name, p.permission_name";

    private static readonly (string Column, string Verb)[] PrivilegeColumns =
    [
        ("can_select", "select"), ("can_insert", "insert"), ("can_update", "update"), ("can_delete", "delete"),
        ("can_references", "references"), ("can_alter", "alter"), ("can_control", "control"),
    ];

    /// <summary>Database permissions that let the user create or change objects.</summary>
    private static readonly HashSet<string> DdlPermissions = ["CREATE TABLE", "CREATE VIEW", "CREATE PROCEDURE", "CREATE FUNCTION", "CREATE SCHEMA", "ALTER ANY SCHEMA", "ALTER", "CONTROL"];

    /// <summary>Database permissions that make the user an administrator of the database.</summary>
    private static readonly HashSet<string> AdminPermissions = ["CONTROL", "ALTER ANY USER", "ALTER ANY ROLE", "ALTER ANY DATABASE DDL TRIGGER", "TAKE OWNERSHIP"];

    /// <summary>The GRANT, DENY and REVOKE-style statements the permission rows stand for.</summary>
    public static List<string> GrantStatementsOf(IEnumerable<CatalogRow> rows) => rows.Select(row =>
    {
        var state = row.Text("state") ?? string.Empty;
        var verb = state.StartsWith("GRANT", StringComparison.Ordinal) ? "GRANT" : state;
        var classDesc = row.Text("class_desc");
        var target = row.Text("object_name") is { } objectName
            ? $" ON {MssqlCatalog.QualifiedName(new MssqlObjectRef(row.Text("schema_name") ?? string.Empty, objectName))}"
            : !string.IsNullOrEmpty(classDesc) && classDesc != "DATABASE" ? $" ON {classDesc}" : string.Empty;
        var withOption = state == "GRANT_WITH_GRANT_OPTION" ? " WITH GRANT OPTION" : string.Empty;
        return $"{verb} {row.Text("permission")}{target} TO {MssqlCatalog.QuoteIdent(row.Text("grantee") ?? string.Empty)}{withOption}";
    }).ToList();

    /// <summary>
    /// The access answer from the catalog rows, each <c>null</c> when its query failed (the matching words are then <c>unknown</c>).
    /// How the summary is decided:
    /// <list type="bullet">
    /// <item><description>read: <c>HAS_PERMS_BY_NAME(..., 'SELECT')</c> on every table and view the source allows (<c>all</c>), some (<c>some</c>), none (<c>none</c>); with no objects <c>all</c> for a sysadmin or db_owner and <c>unknown</c> otherwise.</description></item>
    /// <item><description>write: <c>all</c> when every object has insert, update and delete, <c>some</c> when any has one, else <c>none</c>.</description></item>
    /// <item><description>ddl: <c>yes</c> for a sysadmin or db_owner, with a database permission to create or alter objects (CREATE TABLE, CREATE VIEW, ALTER ANY SCHEMA, ALTER, CONTROL, ...) or with ALTER or CONTROL on a listed object; else <c>no</c>.</description></item>
    /// <item><description>admin: <c>yes</c> for a sysadmin or db_owner or with CONTROL, ALTER ANY USER, ALTER ANY ROLE or TAKE OWNERSHIP on the database; else <c>no</c>.</description></item>
    /// </list>
    /// </summary>
    /// <param name="identity">The row of <see cref="AccessIdentitySql"/>.</param>
    /// <param name="permissions">The rows of <see cref="AccessDatabasePermissionsSql"/>.</param>
    /// <param name="roles">The rows of <see cref="AccessRolesSql"/>.</param>
    /// <param name="objects">The rows of <see cref="AccessObjectsSql"/>.</param>
    /// <param name="grants">The rows of <see cref="AccessGrantsSql"/>.</param>
    /// <param name="notes">The notes so far.</param>
    /// <param name="allowed">Whether <c>AllowedObjects</c> allows an object.</param>
    public static DataExplorerAccessResult AccessOf(CatalogRow? identity, IReadOnlyList<CatalogRow>? permissions, IReadOnlyList<CatalogRow>? roles, IReadOnlyList<CatalogRow>? objects, IReadOnlyList<CatalogRow>? grants, List<string> notes, Func<string, string?, bool>? allowed = null)
    {
        var sysadmin = identity?.Flag("is_sysadmin");
        var dbOwner = identity?.Flag("is_db_owner");
        var listed = new List<DataExplorerAccessObject>();
        foreach (var row in objects ?? [])
        {
            var schema = row.Text("schema_name") ?? string.Empty;
            var name = MssqlCatalog.ObjectNameOf(schema, row.Text("table_name") ?? string.Empty);
            if (allowed?.Invoke(name, schema) == false) continue;
            listed.Add(new DataExplorerAccessObject { Object = name, Namespace = schema, Privileges = PrivilegeColumns.Where(p => row.Flag(p.Column)).Select(p => p.Verb).ToList() });
        }
        var powerful = sysadmin == true || dbOwner == true;
        var emptyWord = powerful ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown;
        var (read, write) = objects != null ? DataExplorerAccessHelpers.AccessLevelsOf(listed, emptyWord, emptyWord) : (DataExplorerAccessLevel.Unknown, DataExplorerAccessLevel.Unknown);
        var granted = permissions?.Select(r => (r.Text("permission_name") ?? string.Empty).ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var objectDdl = listed.Any(o => o.Privileges.Contains("alter") || o.Privileges.Contains("control"));
        var ddl = powerful || objectDdl || (granted?.Any(DdlPermissions.Contains) ?? false) ? DataExplorerAccessFlag.Yes
            : identity == null || granted == null ? DataExplorerAccessFlag.Unknown : DataExplorerAccessFlag.No;
        var admin = powerful || (granted?.Any(AdminPermissions.Contains) ?? false) ? DataExplorerAccessFlag.Yes
            : identity == null || granted == null ? DataExplorerAccessFlag.Unknown : DataExplorerAccessFlag.No;
        var roleNames = roles?.Select(r => r.Text("role_name") ?? string.Empty).ToList();
        if (roleNames != null && sysadmin == true) roleNames.Insert(0, "sysadmin");
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount
            {
                Name = identity != null ? identity.Text("login_name") ?? identity.Text("user_name") ?? string.Empty : "(unknown)",
                Database = identity?.Text("db"),
                Superuser = identity != null ? sysadmin == true : null,
            },
            Roles = roleNames,
            Server = new DataExplorerAccessServer { Product = "SQL Server", Version = identity?.Text("version") ?? string.Empty },
            Summary = new DataExplorerAccessSummary { Read = read, Write = write, Ddl = ddl, Admin = admin },
            Objects = listed,
            Grants = grants != null ? GrantStatementsOf(grants) : null,
            Notes = notes,
        };
    }
}

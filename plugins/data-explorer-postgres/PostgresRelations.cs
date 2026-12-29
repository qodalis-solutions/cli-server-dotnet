using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>
/// The relations and access reads of the PostgreSQL provider: one catalog query per kind of thing (tables and columns, keys,
/// foreign keys; the account, its roles, its privileges per table, the grants) with the schema bound as a parameter, and the
/// shaping of their rows. Nothing a client sent is ever spliced into a query.
/// </summary>
internal static class PostgresRelations
{
    // Relations: one query for the tables and columns, one for the primary and unique keys, one for the foreign keys.
    // $1 is the schema to read, or null for every schema the account can use.

    /// <summary>Tables, views and their columns (the same objects <c>SchemaSql</c> lists), narrowed to one schema when <c>$1</c> is set.</summary>
    public const string ColumnsSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name, c.relkind::text AS kind,
       a.attname::text AS column_name, pg_catalog.format_type(a.atttypid, a.atttypmod) AS data_type,
       NOT a.attnotnull AS nullable
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
WHERE c.relkind IN ('r', 'v', 'm', 'f', 'p')
  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
  AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
  AND pg_catalog.has_any_column_privilege(c.oid, 'SELECT')
  AND ($1::text IS NULL OR n.nspname = $1::text)
ORDER BY n.nspname, c.relname, a.attnum";

    /// <summary>Primary and unique key constraints with their columns in constraint order.</summary>
    public const string KeysSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name, con.conname::text AS name, con.contype::text AS kind,
       ARRAY(SELECT a.attname::text FROM pg_catalog.unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
             JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum ORDER BY k.ord) AS columns
FROM pg_catalog.pg_constraint con
JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
WHERE con.contype IN ('p', 'u')
  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
  AND ($1::text IS NULL OR n.nspname = $1::text)
ORDER BY n.nspname, c.relname, con.conname";

    /// <summary>Foreign keys with both column lists in constraint order and the ON DELETE and ON UPDATE rules (<c>a</c> no action, <c>r</c> restrict, <c>c</c> cascade, <c>n</c> set null, <c>d</c> set default).</summary>
    public const string ForeignKeysSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name, con.conname::text AS name,
       ARRAY(SELECT a.attname::text FROM pg_catalog.unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
             JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum ORDER BY k.ord) AS columns,
       fn.nspname::text AS ref_schema, fc.relname::text AS ref_table,
       ARRAY(SELECT a.attname::text FROM pg_catalog.unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
             JOIN pg_catalog.pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum ORDER BY k.ord) AS ref_columns,
       con.confdeltype::text AS on_delete, con.confupdtype::text AS on_update
FROM pg_catalog.pg_constraint con
JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
JOIN pg_catalog.pg_class fc ON fc.oid = con.confrelid
JOIN pg_catalog.pg_namespace fn ON fn.oid = fc.relnamespace
WHERE con.contype = 'f'
  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
  AND ($1::text IS NULL OR n.nspname = $1::text)
ORDER BY n.nspname, c.relname, con.conname";

    private static readonly Dictionary<string, string> ForeignKeyRules = new() { ["a"] = "no action", ["r"] = "restrict", ["c"] = "cascade", ["n"] = "set null", ["d"] = "set default" };

    /// <summary>Shapes the answers of the three relations queries. Names are the ones <c>/objects</c> gives; composite keys keep their order.</summary>
    public static DataExplorerRelationsResult RelationsOf(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> keys, IReadOnlyList<CatalogRow> foreignKeys)
    {
        var primary = new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var table = PostgresCatalog.ObjectNameOf(key.Text("schema_name") ?? string.Empty, key.Text("table_name") ?? string.Empty);
            var names = key.List("columns");
            if (key.Text("kind") == "p") foreach (var c in names) primary.Add($"{table}\u0000{c}");
            else if (names.Count == 1) unique.Add($"{table}\u0000{names[0]}");
        }
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        var relations = new List<DataExplorerRelation>();
        foreach (var fk in foreignKeys)
        {
            var from = PostgresCatalog.ObjectNameOf(fk.Text("schema_name") ?? string.Empty, fk.Text("table_name") ?? string.Empty);
            var names = fk.List("columns");
            foreach (var c in names) foreign.Add($"{from}\u0000{c}");
            relations.Add(new DataExplorerRelation
            {
                Name = fk.Text("name"),
                From = new DataExplorerRelationEnd { Object = from, Fields = names },
                To = new DataExplorerRelationEnd { Object = PostgresCatalog.ObjectNameOf(fk.Text("ref_schema") ?? string.Empty, fk.Text("ref_table") ?? string.Empty), Fields = fk.List("ref_columns") },
                OnDelete = fk.Text("on_delete") is { } d && ForeignKeyRules.TryGetValue(d, out var onDelete) ? onDelete : null,
                OnUpdate = fk.Text("on_update") is { } u && ForeignKeyRules.TryGetValue(u, out var onUpdate) ? onUpdate : null,
            });
        }
        var objects = new Dictionary<string, DataExplorerRelationObject>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in columns)
        {
            var schema = row.Text("schema_name") ?? string.Empty;
            var name = PostgresCatalog.ObjectNameOf(schema, row.Text("table_name") ?? string.Empty);
            if (!objects.TryGetValue(name, out var obj))
            {
                obj = new DataExplorerRelationObject { Name = name, Namespace = schema, Type = PostgresCatalog.TypeOfKind(row.Text("kind")) };
                objects[name] = obj;
                order.Add(name);
            }
            if (row.Text("column_name") is not { } column) continue;
            var id = $"{name}\u0000{column}";
            var field = new DataExplorerRelationField { Name = column, Type = row.Text("data_type") ?? string.Empty, Nullable = row.Flag("nullable") && !primary.Contains(id) };
            if (primary.Contains(id)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.Contains(id)) field.Key = DataExplorerFieldKey.Foreign;
            else if (unique.Contains(id)) field.Key = DataExplorerFieldKey.Unique;
            obj.Fields.Add(field);
        }
        return new DataExplorerRelationsResult { Objects = order.Select(n => objects[n]).ToList(), Relations = relations };
    }

    // Access

    /// <summary>Who the connection is, what the role may do at the server level, and the server's name and version.</summary>
    public const string AccessIdentitySql = @"SELECT r.rolname::text AS name, r.rolsuper AS superuser, r.rolcreaterole AS create_role, r.rolcreatedb AS create_db,
       r.rolreplication AS replication, r.rolbypassrls AS bypass_rls,
       pg_catalog.current_database()::text AS database,
       pg_catalog.current_setting('server_version') AS version,
       pg_catalog.has_database_privilege(pg_catalog.current_database(), 'CREATE') AS can_create_in_database,
       EXISTS (SELECT 1 FROM pg_catalog.pg_namespace s WHERE s.nspname <> 'information_schema' AND s.nspname !~ '^pg_'
                 AND pg_catalog.has_schema_privilege(s.oid, 'CREATE')) AS can_create_in_schema
FROM pg_catalog.pg_roles r
WHERE r.rolname = current_user";

    /// <summary>The roles the account belongs to, directly or through other roles.</summary>
    public const string AccessRolesSql = @"WITH RECURSIVE member_of(oid) AS (
    SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user
    UNION
    SELECT m.roleid FROM pg_catalog.pg_auth_members m JOIN member_of ON m.member = member_of.oid
)
SELECT g.rolname::text AS role_name FROM member_of JOIN pg_catalog.pg_roles g ON g.oid = member_of.oid
WHERE g.rolname <> current_user ORDER BY g.rolname";

    /// <summary>
    /// The effective table privileges of the account on every table, view and similar object of the non-system schemas, through
    /// ownership, grants and roles (<c>has_table_privilege</c>), also on the objects it cannot use (all <c>false</c>): the summary
    /// is about all of them. A schema without USAGE makes every privilege on its objects <c>false</c>.
    /// </summary>
    public const string AccessObjectsSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'SELECT') AS can_select,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'INSERT') AS can_insert,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'UPDATE') AS can_update,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'DELETE') AS can_delete,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'TRUNCATE') AS can_truncate,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'REFERENCES') AS can_references,
       pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND pg_catalog.has_table_privilege(c.oid, 'TRIGGER') AS can_trigger
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
WHERE c.relkind IN ('r', 'v', 'm', 'f', 'p') AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
ORDER BY n.nspname, c.relname";

    /// <summary>The grants (access control list entries) that apply to the account or to PUBLIC, at most 500, one row per table and grantee.</summary>
    public const string AccessGrantsSql = @"SELECT n.nspname::text AS schema_name, c.relname::text AS table_name,
       CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE g.rolname::text END AS grantee,
       pg_catalog.array_agg(DISTINCT a.privilege_type::text ORDER BY a.privilege_type::text) AS privileges
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
CROSS JOIN LATERAL pg_catalog.aclexplode(c.relacl) a
LEFT JOIN pg_catalog.pg_roles g ON g.oid = a.grantee
WHERE c.relacl IS NOT NULL AND c.relkind IN ('r', 'v', 'm', 'f', 'p')
  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
  AND (a.grantee = 0 OR pg_catalog.pg_has_role(current_user, a.grantee, 'MEMBER'))
GROUP BY n.nspname, c.relname, a.grantee, g.rolname
ORDER BY n.nspname, c.relname, 3
LIMIT 500";

    private static readonly (string Column, string Verb)[] PrivilegeColumns =
    [
        ("can_select", "select"), ("can_insert", "insert"), ("can_update", "update"), ("can_delete", "delete"),
        ("can_truncate", "truncate"), ("can_references", "references"), ("can_trigger", "trigger"),
    ];

    /// <summary>The per-object privileges from <see cref="AccessObjectsSql"/>, named as <c>/objects</c> names them.</summary>
    public static List<DataExplorerAccessObject> AccessObjectsOf(IEnumerable<CatalogRow> rows) => rows.Select(row =>
    {
        var schema = row.Text("schema_name") ?? string.Empty;
        return new DataExplorerAccessObject
        {
            Object = PostgresCatalog.ObjectNameOf(schema, row.Text("table_name") ?? string.Empty),
            Namespace = schema,
            Privileges = PrivilegeColumns.Where(p => row.Flag(p.Column)).Select(p => p.Verb).ToList(),
        };
    }).ToList();

    /// <summary>The GRANT statements the account's ACL entries stand for, one per table and grantee.</summary>
    public static List<string> GrantStatementsOf(IEnumerable<CatalogRow> rows) => rows.Select(row =>
    {
        var privileges = string.Join(", ", row.List("privileges"));
        var grantee = row.Text("grantee") == "PUBLIC" ? "PUBLIC" : PostgresCatalog.QuoteIdent(row.Text("grantee") ?? string.Empty);
        var table = PostgresCatalog.QualifiedName(new PostgresObjectRef(row.Text("schema_name") ?? string.Empty, row.Text("table_name") ?? string.Empty));
        return $"GRANT {privileges} ON {table} TO {grantee}";
    }).ToList();

    /// <summary>
    /// The access answer from the catalog rows, each kind of row <c>null</c> when its query failed (the matching words are then
    /// <c>unknown</c>). How the summary is decided:
    /// <list type="bullet">
    /// <item><description>read: <c>select</c> on every object (<c>all</c>), on some (<c>some</c>), on none (<c>none</c>), by <c>has_table_privilege</c> over the listed objects; with no objects it is <c>all</c> for a superuser and <c>unknown</c> otherwise.</description></item>
    /// <item><description>write: <c>all</c> when every object has insert, update and delete, <c>some</c> when any object has one of them, else <c>none</c>.</description></item>
    /// <item><description>ddl: <c>yes</c> for a superuser, with CREATE on the database, or with CREATE on any non-system schema; else <c>no</c>.</description></item>
    /// <item><description>admin: <c>yes</c> for a superuser or a role with CREATEROLE, REPLICATION or BYPASSRLS; else <c>no</c>.</description></item>
    /// </list>
    /// </summary>
    /// <param name="identity">The row of <see cref="AccessIdentitySql"/>.</param>
    /// <param name="roles">The rows of <see cref="AccessRolesSql"/>.</param>
    /// <param name="objects">The rows of <see cref="AccessObjectsSql"/>.</param>
    /// <param name="grants">The rows of <see cref="AccessGrantsSql"/>.</param>
    /// <param name="notes">The notes so far.</param>
    /// <param name="allowed">Whether <c>AllowedObjects</c> allows an object.</param>
    public static DataExplorerAccessResult AccessOf(CatalogRow? identity, IReadOnlyList<CatalogRow>? roles, IReadOnlyList<CatalogRow>? objects, IReadOnlyList<CatalogRow>? grants, List<string> notes, Func<string, string?, bool>? allowed = null)
    {
        var superuser = identity?.Flag("superuser");
        var listed = objects != null ? AccessObjectsOf(objects).Where(o => allowed?.Invoke(o.Object, o.Namespace) != false).ToList() : [];
        var (read, write) = objects != null
            ? DataExplorerAccessHelpers.AccessLevelsOf(listed, superuser == true ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown, superuser == true ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown)
            : (DataExplorerAccessLevel.Unknown, DataExplorerAccessLevel.Unknown);
        var ddl = identity == null ? DataExplorerAccessFlag.Unknown
            : superuser == true || identity.Flag("can_create_in_database") || identity.Flag("can_create_in_schema") ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        var admin = identity == null ? DataExplorerAccessFlag.Unknown
            : superuser == true || identity.Flag("create_role") || identity.Flag("replication") || identity.Flag("bypass_rls") ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount
            {
                Name = identity != null ? identity.Text("name") ?? string.Empty : "(unknown)",
                Database = identity?.Text("database"),
                Superuser = identity != null ? superuser == true : null,
            },
            Roles = roles?.Select(r => r.Text("role_name") ?? string.Empty).ToList(),
            Server = new DataExplorerAccessServer { Product = "PostgreSQL", Version = identity?.Text("version") ?? string.Empty },
            Summary = new DataExplorerAccessSummary { Read = read, Write = write, Ddl = ddl, Admin = admin },
            Objects = listed,
            Grants = grants != null ? GrantStatementsOf(grants) : null,
            Notes = notes,
        };
    }
}

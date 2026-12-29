using System.Text;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mysql;

/// <summary>One privilege statement, read from a line of <c>SHOW GRANTS</c>.</summary>
/// <param name="Privileges">Lower-case privileges; <c>all privileges</c> stays as it is; column lists are cut off.</param>
/// <param name="ColumnLevel">Whether any privilege names columns (<c>SELECT (a, b)</c>): it does not count for the table.</param>
/// <param name="Scope">What the grant is on.</param>
/// <param name="GrantOption">Whether the grant carries <c>WITH GRANT OPTION</c>.</param>
internal sealed record ParsedGrant(List<string> Privileges, bool ColumnLevel, GrantScope Scope, bool GrantOption);

/// <summary>What a grant is on: everything, a database (a pattern), a table or something else (a routine, a role).</summary>
internal sealed record GrantScope(string Kind, string? Database = null, string? Table = null)
{
    public static readonly GrantScope Global = new("global");
    public static readonly GrantScope Other = new("other");
}

/// <summary>
/// The relations and access reads of the MySQL provider: one catalog query per kind of thing (tables and columns, indexes,
/// foreign keys) about the current database, <c>SHOW GRANTS</c> parsed into per-object privileges, and the shaping of their rows.
/// </summary>
internal static class MysqlRelations
{
    // Relations: one query for the tables and columns, one for the indexes (primary and unique keys), one for the foreign keys.

    /// <summary>Tables, views and their columns of the current database.</summary>
    public const string ColumnsSql = @"SELECT t.TABLE_NAME AS table_name, t.TABLE_TYPE AS table_type, c.COLUMN_NAME AS column_name,
       c.COLUMN_TYPE AS column_type, c.IS_NULLABLE AS is_nullable
FROM information_schema.TABLES t
LEFT JOIN information_schema.COLUMNS c ON c.TABLE_SCHEMA = t.TABLE_SCHEMA AND c.TABLE_NAME = t.TABLE_NAME
WHERE t.TABLE_SCHEMA = DATABASE()
ORDER BY t.TABLE_NAME, c.ORDINAL_POSITION";

    /// <summary>The columns of every index of the current database in index order, to find the primary and the single-column unique keys.</summary>
    public const string KeysSql = @"SELECT TABLE_NAME AS table_name, INDEX_NAME AS index_name, NON_UNIQUE AS non_unique, COLUMN_NAME AS column_name
FROM information_schema.STATISTICS
WHERE TABLE_SCHEMA = DATABASE()
ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX";

    /// <summary>Foreign keys of the current database, one row per column pair in key order, with their ON DELETE and ON UPDATE rules.</summary>
    public const string ForeignKeysSql = @"SELECT k.TABLE_NAME AS table_name, k.CONSTRAINT_NAME AS name, k.COLUMN_NAME AS column_name,
       k.REFERENCED_TABLE_SCHEMA AS ref_schema, k.REFERENCED_TABLE_NAME AS ref_table, k.REFERENCED_COLUMN_NAME AS ref_column,
       (k.REFERENCED_TABLE_SCHEMA = DATABASE()) AS same_database, r.DELETE_RULE AS on_delete, r.UPDATE_RULE AS on_update
FROM information_schema.KEY_COLUMN_USAGE k
JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME
WHERE k.TABLE_SCHEMA = DATABASE() AND k.REFERENCED_TABLE_NAME IS NOT NULL
ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME, k.ORDINAL_POSITION";

    /// <summary>The name a foreign key target has in the listing: bare in the current database, <c>database.table</c> elsewhere.</summary>
    private static string TargetName(CatalogRow row) => row.Flag("same_database") ? row.Text("ref_table") ?? string.Empty : $"{row.Text("ref_schema")}.{row.Text("ref_table")}";

    /// <summary>Shapes the answers of the three relations queries. Composite keys keep their order.</summary>
    public static DataExplorerRelationsResult RelationsOf(IReadOnlyList<CatalogRow> columns, IReadOnlyList<CatalogRow> keys, IReadOnlyList<CatalogRow> foreignKeys)
    {
        var indexColumns = new Dictionary<string, (string Table, string Index, bool Unique, List<string> Columns)>(StringComparer.Ordinal);
        foreach (var row in keys)
        {
            var table = row.Text("table_name") ?? string.Empty;
            var index = row.Text("index_name") ?? string.Empty;
            var id = $"{table}\u0000{index}";
            if (!indexColumns.TryGetValue(id, out var entry)) indexColumns[id] = entry = (table, index, row.Number("non_unique") == 0, []);
            entry.Columns.Add(row.Text("column_name") ?? string.Empty);
        }
        var primary = new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in indexColumns.Values)
        {
            if (entry.Index == "PRIMARY") foreach (var c in entry.Columns) primary.Add($"{entry.Table}\u0000{c}");
            else if (entry.Unique && entry.Columns.Count == 1) unique.Add($"{entry.Table}\u0000{entry.Columns[0]}");
        }
        var grouped = new Dictionary<string, DataExplorerRelation>(StringComparer.Ordinal);
        var order = new List<string>();
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in foreignKeys)
        {
            var table = row.Text("table_name") ?? string.Empty;
            var id = $"{table}\u0000{row.Text("name")}";
            if (!grouped.TryGetValue(id, out var relation))
            {
                relation = new DataExplorerRelation
                {
                    Name = row.Text("name"),
                    From = new DataExplorerRelationEnd { Object = table },
                    To = new DataExplorerRelationEnd { Object = TargetName(row) },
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
            var name = row.Text("table_name") ?? string.Empty;
            if (!objects.TryGetValue(name, out var obj))
            {
                obj = new DataExplorerRelationObject { Name = name, Type = (row.Text("table_type") ?? string.Empty).Contains("VIEW", StringComparison.Ordinal) ? "view" : "table" };
                objects[name] = obj;
                objectOrder.Add(name);
            }
            if (row.Text("column_name") is not { } column) continue;
            var id = $"{name}\u0000{column}";
            var field = new DataExplorerRelationField { Name = column, Type = row.Text("column_type") ?? string.Empty, Nullable = row.Text("is_nullable") == "YES" && !primary.Contains(id) };
            if (primary.Contains(id)) field.Key = DataExplorerFieldKey.Primary;
            else if (foreign.Contains(id)) field.Key = DataExplorerFieldKey.Foreign;
            else if (unique.Contains(id)) field.Key = DataExplorerFieldKey.Unique;
            obj.Fields.Add(field);
        }
        return new DataExplorerRelationsResult { Objects = objectOrder.Select(n => objects[n]).ToList(), Relations = order.Select(i => grouped[i]).ToList() };
    }

    // Access

    /// <summary>Who the connection is: the account that matched (<c>user@host</c>), the database and the server's version.</summary>
    public const string AccessIdentitySql = "SELECT CURRENT_USER() AS account, DATABASE() AS db, VERSION() AS version";

    /// <summary>The statements that give the account its privileges (<c>SHOW GRANTS</c> of the current account).</summary>
    public const string AccessGrantsSql = "SHOW GRANTS";

    /// <summary>The privileges of the account with the roles it holds applied (MySQL 8); each role is a quoted <c>`role`@`host`</c> name.</summary>
    public static string GrantsUsingSql(IEnumerable<string> roles) => $"SHOW GRANTS FOR CURRENT_USER() USING {string.Join(", ", roles)}";

    /// <summary>The privileges MySQL has on a table or view. <c>ALL PRIVILEGES</c> stands for all of them.</summary>
    public static readonly string[] TablePrivileges = ["select", "insert", "update", "delete", "create", "drop", "alter", "index", "references", "trigger", "create view", "show view"];

    /// <summary>Privileges that make an account an administrator when granted on <c>*.*</c>.</summary>
    private static readonly HashSet<string> AdminPrivileges = ["super", "create user", "shutdown", "file", "process", "reload", "grant option", "replication slave", "replication client", "create role", "drop role"];

    /// <summary>Reads one backtick-quoted name from <paramref name="text"/> at <paramref name="at"/>: the name and the index after it, or <c>null</c>.</summary>
    private static (string Name, int End)? ReadQuoted(string text, int at)
    {
        if (at >= text.Length || text[at] != '`') return null;
        var name = new StringBuilder();
        var i = at + 1;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                if (i + 1 < text.Length && text[i + 1] == '`')
                {
                    name.Append('`');
                    i += 2;
                    continue;
                }
                return (name.ToString(), i + 1);
            }
            name.Append(text[i++]);
        }
        return null;
    }

    /// <summary>Reads <c>`a`.`b`</c>, <c>`a`.*</c> or <c>*.*</c> at <paramref name="at"/>: its parts (<c>*</c> or a name) and the index after it.</summary>
    private static (List<string> Parts, int End)? ReadScope(string text, int at)
    {
        var parts = new List<string>();
        var i = at;
        while (true)
        {
            if (i < text.Length && text[i] == '*')
            {
                parts.Add("*");
                i++;
            }
            else
            {
                var quoted = ReadQuoted(text, i);
                if (quoted == null) return null;
                parts.Add(quoted.Value.Name);
                i = quoted.Value.End;
            }
            if (i < text.Length && text[i] == '.')
            {
                i++;
                continue;
            }
            return (parts, i);
        }
    }

    /// <summary>Splits the privilege list at commas outside parentheses.</summary>
    private static List<string> SplitPrivileges(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var current = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch == '(') depth++;
            else if (ch == ')') depth--;
            if (ch == ',' && depth == 0)
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(ch);
        }
        if (current.ToString().Trim().Length > 0) parts.Add(current.ToString().Trim());
        return parts;
    }

    private static readonly Regex GrantHead = new(@"^GRANT\s+([\s\S]*?)\s+ON\s+(TABLE\s+|FUNCTION\s+|PROCEDURE\s+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WithGrantOption = new(@"\sWITH\s+GRANT\s+OPTION\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ColumnList = new(@"\s*\([\s\S]*\)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex ToAfterScope = new(@"^\s+TO\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads one line of <c>SHOW GRANTS</c>: <c>GRANT &lt;privileges&gt; ON &lt;scope&gt; TO &lt;account&gt; [WITH GRANT OPTION]</c>. A line that
    /// is not a privilege grant (a role granted to the account, a <c>PROXY</c> grant) is <c>null</c>; a routine grant has the scope
    /// <c>other</c>.
    /// </summary>
    public static ParsedGrant? ParseGrant(string line)
    {
        var match = GrantHead.Match(line);
        if (!match.Success) return null;
        var withOption = WithGrantOption.IsMatch(line);
        var privileges = new List<string>();
        var columnLevel = false;
        foreach (var raw in SplitPrivileges(match.Groups[1].Value))
        {
            if (raw.Contains('(')) columnLevel = true;
            var name = ColumnList.Replace(raw, string.Empty).Trim().ToLowerInvariant();
            if (name.Length > 0) privileges.Add(name == "all" ? "all privileges" : name);
        }
        var kind = match.Groups[2].Success ? match.Groups[2].Value : null;
        var isRoutine = kind != null && !kind.StartsWith("TABLE", StringComparison.OrdinalIgnoreCase);
        var read = isRoutine ? null : ReadScope(line, match.Length);
        var parts = read != null && ToAfterScope.IsMatch(line[read.Value.End..]) ? read.Value.Parts : null;
        var scope = GrantScope.Other;
        if (parts is { Count: 2 })
        {
            if (parts[0] == "*" && parts[1] == "*") scope = GrantScope.Global;
            else if (parts[1] == "*") scope = new GrantScope("database", parts[0]);
            else if (parts[0] != "*") scope = new GrantScope("table", parts[0], parts[1]);
        }
        return new ParsedGrant(privileges, columnLevel, scope, withOption || privileges.Contains("grant option"));
    }

    private static readonly Regex RoleGrantHead = new(@"^GRANT\s+([\s\S]*?)\s+TO\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OnWord = new(@"\sON\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ProxyHead = new(@"^\s*(PROXY)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The roles a <c>GRANT `r`@`%` TO `u`@`%`</c> line (a grant with no <c>ON</c>) gives the account, each as a label and a quoted name pair.</summary>
    public static List<(string Label, string Quoted)> RolesOfGrant(string line)
    {
        var found = new List<(string Label, string Quoted)>();
        var match = RoleGrantHead.Match(line);
        if (!match.Success || OnWord.IsMatch(match.Groups[1].Value) || ProxyHead.IsMatch(match.Groups[1].Value)) return found;
        var text = match.Groups[1].Value;
        var i = 0;
        while (i < text.Length)
        {
            var name = ReadQuoted(text, i);
            if (name == null)
            {
                i++;
                continue;
            }
            var host = "%";
            var end = name.Value.End;
            if (end < text.Length && text[end] == '@')
            {
                var hostPart = ReadQuoted(text, end + 1);
                if (hostPart != null)
                {
                    host = hostPart.Value.Name;
                    end = hostPart.Value.End;
                }
            }
            found.Add((host == "%" ? name.Value.Name : $"{name.Value.Name}@{host}", $"{MysqlCatalog.QuoteIdent(name.Value.Name)}@{MysqlCatalog.QuoteIdent(host)}"));
            i = end;
        }
        return found;
    }

    /// <summary>A database name of a grant as a pattern: <c>_</c> and <c>%</c> are wildcards unless escaped with a backslash.</summary>
    private static bool DatabaseMatches(string pattern, string database)
    {
        var source = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (ch == '\\' && i + 1 < pattern.Length) source.Append(Regex.Escape(pattern[++i].ToString()));
            else if (ch == '%') source.Append(".*");
            else if (ch == '_') source.Append('.');
            else source.Append(Regex.Escape(ch.ToString()));
        }
        return Regex.IsMatch(database, $"^{source}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>The table-level privileges a list of privileges stands for.</summary>
    private static IEnumerable<string> TableVerbs(List<string> privileges) =>
        privileges.Contains("all privileges") ? TablePrivileges : privileges.Where(p => TablePrivileges.Contains(p));

    /// <summary>
    /// The access answer from <c>SHOW GRANTS</c>. How the summary is decided: the grants are expanded per object, the effective
    /// privileges of a table being the union of the global (<c>*.*</c>), the database (<c>db.*</c>, a wildcard database name
    /// included) and the table grants that apply to it; a column-level grant counts for nothing.
    /// <list type="bullet">
    /// <item><description>read: <c>all</c> when the account holds <c>select</c> on <c>*.*</c> or on the whole database; <c>some</c> when it holds it only on tables (MySQL shows an account just the tables it may use, so a table grant cannot be called all); else <c>none</c>.</description></item>
    /// <item><description>write: <c>all</c> when <c>*.*</c> or the database grants insert, update and delete; <c>some</c> when any write privilege is granted anywhere (also on a table only); else <c>none</c>.</description></item>
    /// <item><description>ddl: <c>yes</c> when the applicable grants (global, this database, a table of it) include create, alter or drop.</description></item>
    /// <item><description>admin: <c>yes</c> for <c>ALL PRIVILEGES</c> or SUPER, CREATE USER, SHUTDOWN, FILE, PROCESS, RELOAD, GRANT OPTION, REPLICATION or any <c>..._ADMIN</c> privilege on <c>*.*</c>; else <c>no</c>.</description></item>
    /// <item><description>superuser: <c>ALL PRIVILEGES</c> on <c>*.*</c>, or (MySQL 8 spells it out next to dynamic privileges) select, insert, update, delete, create, drop, alter and SUPER with the grant option on <c>*.*</c>.</description></item>
    /// </list>
    /// A <c>WITH GRANT OPTION</c> shows as the verb <c>grant option</c> on the objects it covers.
    /// </summary>
    /// <param name="identity">The row of <see cref="AccessIdentitySql"/>.</param>
    /// <param name="grants">The lines of <c>SHOW GRANTS</c>, or <c>null</c> when reading them failed.</param>
    /// <param name="roles">The labels of the roles the account holds.</param>
    /// <param name="objects">The objects the source lists.</param>
    /// <param name="notes">The notes so far.</param>
    /// <param name="product">The product's name.</param>
    public static DataExplorerAccessResult AccessOf(CatalogRow? identity, IReadOnlyList<string>? grants, IReadOnlyList<string> roles, IReadOnlyList<DataExplorerObject> objects, List<string> notes, string? product = null)
    {
        var accountText = identity?.Text("account") ?? string.Empty;
        var at = accountText.LastIndexOf('@');
        var name = identity != null ? (at > 0 ? accountText[..at] : accountText) : "(unknown)";
        var host = identity != null && at > 0 ? accountText[(at + 1)..] : null;
        var database = identity?.Text("db");
        var parsed = (grants ?? []).Select(ParseGrant).Where(g => g != null && !g.ColumnLevel).Select(g => g!).ToList();
        var known = grants != null;
        var global = parsed.Where(g => g.Scope.Kind == "global").ToList();
        var forDatabase = parsed.Where(g => g.Scope.Kind == "database" && database != null && DatabaseMatches(g.Scope.Database!, database)).ToList();
        var tableGrants = parsed.Where(g => g.Scope.Kind == "table" && database != null && DatabaseMatches(g.Scope.Database!, database)).ToList();

        var accessObjects = objects.Select(o =>
        {
            var applicable = global.Concat(forDatabase).Concat(tableGrants.Where(g => string.Equals(g.Scope.Table, o.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            var verbs = applicable.SelectMany(g => TableVerbs(g.Privileges)).ToHashSet(StringComparer.Ordinal);
            var privileges = TablePrivileges.Where(verbs.Contains).ToList();
            if (applicable.Any(g => g.GrantOption)) privileges.Add("grant option");
            return new DataExplorerAccessObject { Object = o.Name, Privileges = privileges };
        }).ToList();
        var globalPrivileges = global.SelectMany(g => g.Privileges).ToHashSet(StringComparer.Ordinal);
        // MySQL 8 spells ALL PRIVILEGES out when the account also holds dynamic privileges: the static ones with SUPER and the grant option count as it
        var globalAll = globalPrivileges.Contains("all privileges")
            || (new[] { "select", "insert", "update", "delete", "create", "drop", "alter", "super" }.All(globalPrivileges.Contains) && global.Any(g => g.GrantOption));
        var broad = global.Concat(forDatabase).SelectMany(g => TableVerbs(g.Privileges)).ToList();
        var onTables = tableGrants.SelectMany(g => TableVerbs(g.Privileges)).ToList();
        string[] writeVerbs = ["insert", "update", "delete"];
        // MySQL shows an account only the tables it has a privilege on, so the summary reasons with the scope of the grants
        var read = !known ? DataExplorerAccessLevel.Unknown : broad.Contains("select") ? DataExplorerAccessLevel.All : onTables.Contains("select") ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None;
        var write = !known ? DataExplorerAccessLevel.Unknown
            : writeVerbs.All(broad.Contains) ? DataExplorerAccessLevel.All
            : writeVerbs.Any(v => broad.Contains(v) || onTables.Contains(v)) ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None;
        var applicableVerbs = broad.Concat(tableGrants.SelectMany(g => TableVerbs(g.Privileges))).ToHashSet(StringComparer.Ordinal);
        var ddl = !known ? DataExplorerAccessFlag.Unknown : new[] { "create", "alter", "drop" }.Any(applicableVerbs.Contains) ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        var admin = !known ? DataExplorerAccessFlag.Unknown
            : globalAll || global.Any(g => g.GrantOption) || globalPrivileges.Any(p => AdminPrivileges.Contains(p) || p.EndsWith("_admin", StringComparison.Ordinal) || p.EndsWith(" admin", StringComparison.Ordinal))
                ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = name, Host = string.IsNullOrEmpty(host) ? null : host, Database = string.IsNullOrEmpty(database) ? null : database, Superuser = known ? globalAll : null },
            Roles = known ? roles.ToList() : null,
            Server = new DataExplorerAccessServer { Product = product ?? "MySQL", Version = identity?.Text("version") ?? string.Empty },
            Summary = new DataExplorerAccessSummary { Read = read, Write = write, Ddl = ddl, Admin = admin },
            Objects = accessObjects,
            Grants = grants?.ToList(),
            Notes = notes,
        };
    }
}

using System.Text.Json.Nodes;
using MongoDB.Bson;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Mongo;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using MsRow = Qodalis.Server.Plugin.DataExplorer.Mssql.CatalogRow;
using MyRow = Qodalis.Server.Plugin.DataExplorer.Mysql.CatalogRow;
using PgRow = Qodalis.Server.Plugin.DataExplorer.Postgres.CatalogRow;

namespace Qodalis.Server.Tests;

/// <summary>
/// What each engine's catalog answers become: the relations (keys, composite keys, a self reference, the rules) and the access
/// words (read, write, ddl, admin) of PostgreSQL, MySQL, SQL Server and SQLite, and the access words of MongoDB, Redis and
/// Elasticsearch. Port of the engine parts of Node's workbench tests: the rows are the same ones the catalog queries answer.
/// </summary>
public class DataExplorerEngineAccessTests
{
    private static DataExplorerAccessLevel All => DataExplorerAccessLevel.All;
    private static DataExplorerAccessLevel Some => DataExplorerAccessLevel.Some;
    private static DataExplorerAccessLevel None => DataExplorerAccessLevel.None;
    private static DataExplorerAccessLevel Unknown => DataExplorerAccessLevel.Unknown;
    private static DataExplorerAccessFlag Yes => DataExplorerAccessFlag.Yes;
    private static DataExplorerAccessFlag No => DataExplorerAccessFlag.No;

    private static (DataExplorerAccessLevel, DataExplorerAccessLevel, DataExplorerAccessFlag, DataExplorerAccessFlag) Words(DataExplorerAccessResult r) =>
        (r.Summary.Read, r.Summary.Write, r.Summary.Ddl, r.Summary.Admin);

    private static DataExplorerFieldKey? KeyOf(DataExplorerRelationsResult r, string obj, string field) => r.Objects.Single(o => o.Name == obj).Fields.Single(f => f.Name == field).Key;

    // ── PostgreSQL ───────────────────────────────────────────────────────

    private static PgRow Pg(params (string, object?)[] values)
    {
        var row = new PgRow();
        foreach (var (k, v) in values) row[k] = v;
        return row;
    }

    private static PgRow PgColumn(string schema, string table, string kind, string column, string type, bool nullable) =>
        Pg(("schema_name", schema), ("table_name", table), ("kind", kind), ("column_name", column), ("data_type", type), ("nullable", nullable));

    [Fact]
    public void Postgres_MarksPrimaryUniqueSingleColumnOnlyAndForeignKeysKeepsCompositeKeysAndASelfReference()
    {
        var columns = new[]
        {
            PgColumn("public", "customers", "r", "id", "integer", false), PgColumn("public", "customers", "r", "email", "text", true),
            PgColumn("public", "order items", "r", "order_id", "bigint", false), PgColumn("public", "order items", "r", "line", "integer", false), PgColumn("public", "order items", "r", "sku", "text", true),
            PgColumn("sales", "orders", "r", "id", "bigint", false), PgColumn("sales", "orders", "r", "customer_id", "integer", true), PgColumn("sales", "orders", "r", "parent_id", "bigint", true),
            PgColumn("sales", "big_orders", "v", "id", "bigint", true),
        };
        var keys = new[]
        {
            Pg(("schema_name", "public"), ("table_name", "customers"), ("name", "customers_pkey"), ("kind", "p"), ("columns", new List<string> { "id" })),
            Pg(("schema_name", "public"), ("table_name", "customers"), ("name", "customers_email_key"), ("kind", "u"), ("columns", new List<string> { "email" })),
            Pg(("schema_name", "public"), ("table_name", "order items"), ("name", "oi_pkey"), ("kind", "p"), ("columns", new List<string> { "order_id", "line" })),
            Pg(("schema_name", "sales"), ("table_name", "orders"), ("name", "orders_pkey"), ("kind", "p"), ("columns", new List<string> { "id" })),
            Pg(("schema_name", "sales"), ("table_name", "orders"), ("name", "orders_pair_key"), ("kind", "u"), ("columns", new List<string> { "customer_id", "parent_id" })),
        };
        var foreignKeys = new[]
        {
            Pg(("schema_name", "public"), ("table_name", "order items"), ("name", "items_order_fk"), ("columns", new List<string> { "order_id" }), ("ref_schema", "sales"), ("ref_table", "orders"), ("ref_columns", new List<string> { "id" }), ("on_delete", "c"), ("on_update", "a")),
            Pg(("schema_name", "sales"), ("table_name", "orders"), ("name", "orders_customer_fk"), ("columns", new List<string> { "customer_id" }), ("ref_schema", "public"), ("ref_table", "customers"), ("ref_columns", new List<string> { "id" }), ("on_delete", "n"), ("on_update", "r")),
            Pg(("schema_name", "sales"), ("table_name", "orders"), ("name", "orders_parent_fk"), ("columns", new List<string> { "parent_id" }), ("ref_schema", "sales"), ("ref_table", "orders"), ("ref_columns", new List<string> { "id" }), ("on_delete", "d"), ("on_update", "a")),
        };
        var result = Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresRelations.RelationsOf(columns, keys, foreignKeys);
        Assert.Equal([("customers", "public", "table"), ("order items", "public", "table"), ("sales.orders", "sales", "table"), ("sales.big_orders", "sales", "view")],
            result.Objects.Select(o => (o.Name, o.Namespace!, o.Type)));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "customers", "id"));
        Assert.Equal(DataExplorerFieldKey.Unique, KeyOf(result, "customers", "email"));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "order items", "order_id"));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "order items", "line"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "sales.orders", "customer_id"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "sales.orders", "parent_id"));
        Assert.False(result.Objects.Single(o => o.Name == "order items").Fields[0].Nullable);
        Assert.Equal(
        [
            ("items_order_fk", "order items", "sales.orders", "cascade", "no action"),
            ("orders_customer_fk", "sales.orders", "customers", "set null", "restrict"),
            ("orders_parent_fk", "sales.orders", "sales.orders", "set default", "no action"),
        ], result.Relations.Select(r => (r.Name!, r.From.Object, r.To.Object, r.OnDelete!, r.OnUpdate!)));
    }

    [Fact]
    public void Postgres_KeepsTheFieldsOfACompositeForeignKeyInConstraintOrder()
    {
        var result = Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresRelations.RelationsOf(
            [PgColumn("public", "a", "r", "x", "integer", false)], [],
            [Pg(("schema_name", "public"), ("table_name", "a"), ("name", "fk"), ("columns", new List<string> { "y", "x" }), ("ref_schema", "public"), ("ref_table", "b"), ("ref_columns", new List<string> { "q", "p" }), ("on_delete", "a"), ("on_update", "a"))]);
        Assert.Equal(["y", "x"], result.Relations[0].From.Fields);
        Assert.Equal(["q", "p"], result.Relations[0].To.Fields);
    }

    private static PgRow PgIdentity(string name = "it_rel_ro", bool superuser = false, bool createRole = false, bool createDb = false, bool replication = false, bool bypassRls = false, bool inDatabase = false, bool inSchema = false) =>
        Pg(("name", name), ("superuser", superuser), ("create_role", createRole), ("create_db", createDb), ("replication", replication), ("bypass_rls", bypassRls),
            ("database", "shop"), ("version", "16.4"), ("can_create_in_database", inDatabase), ("can_create_in_schema", inSchema));

    private static PgRow PgPriv(string schema, string table, params string[] verbs)
    {
        var row = Pg(("schema_name", schema), ("table_name", table));
        foreach (var v in new[] { "select", "insert", "update", "delete", "truncate", "references", "trigger" }) row[$"can_{v}"] = verbs.Contains(v);
        return row;
    }

    private static DataExplorerAccessResult PgAccess(PgRow? identity, PgRow[]? objects, PgRow[]? roles = null, PgRow[]? grants = null, List<string>? notes = null, Func<string, string?, bool>? allowed = null) =>
        Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresRelations.AccessOf(identity, roles, objects, grants, notes ?? [], allowed);

    [Fact]
    public void Postgres_Access_ReadsTheRoleItsMembershipsThePrivilegesOfTheListedObjectsAndTheGrants()
    {
        var result = PgAccess(PgIdentity(), [PgPriv("public", "customers", "select"), PgPriv("sales", "orders", "select")],
            [Pg(("role_name", "readers"))],
            [Pg(("schema_name", "public"), ("table_name", "customers"), ("grantee", "it_rel_ro"), ("privileges", new List<string> { "SELECT" })),
             Pg(("schema_name", "sales"), ("table_name", "orders"), ("grantee", "PUBLIC"), ("privileges", new List<string> { "INSERT", "SELECT" }))]);
        Assert.Equal(("it_rel_ro", "shop", false), (result.Account.Name, result.Account.Database, result.Account.Superuser));
        Assert.Equal(["readers"], result.Roles);
        Assert.Equal(("PostgreSQL", "16.4"), (result.Server.Product, result.Server.Version));
        Assert.Equal([("customers", "public", "select"), ("sales.orders", "sales", "select")], result.Objects.Select(o => (o.Object, o.Namespace!, string.Join(",", o.Privileges))));
        Assert.Equal(All, result.Summary.Read);
        Assert.Equal(["GRANT SELECT ON \"public\".\"customers\" TO \"it_rel_ro\"", "GRANT INSERT, SELECT ON \"sales\".\"orders\" TO PUBLIC"], result.Grants);
        Assert.Empty(result.Notes);
    }

    [Fact]
    public void Postgres_Access_SaysReadSomeAndWriteNoneForAReadOnlyAccountWithMixedGrants_AndAllowedObjectsNarrowsTheSummary()
    {
        var objects = new[] { PgPriv("public", "customers", "select"), PgPriv("public", "orders"), PgPriv("sales", "orders") };
        var result = PgAccess(PgIdentity(), objects);
        Assert.Equal((Some, None, No, No), Words(result));
        Assert.Equal([("customers", "select"), ("orders", ""), ("sales.orders", "")], result.Objects.Select(o => (o.Object, string.Join(",", o.Privileges))));
        Assert.Equal((All, None), (PgAccess(PgIdentity(), objects, allowed: (n, _) => n == "customers").Summary.Read, PgAccess(PgIdentity(), objects, allowed: (n, _) => n == "customers").Summary.Write));
    }

    [Fact]
    public void Postgres_Access_SaysReadAllAndWriteSomeForAnAccountThatWritesOneTable_AndEverythingForASuperuser()
    {
        var writes = PgAccess(PgIdentity(), [PgPriv("public", "customers", "select", "insert", "update", "delete"), PgPriv("public", "orders", "select")]);
        Assert.Equal((All, Some), (writes.Summary.Read, writes.Summary.Write));
        var root = PgAccess(PgIdentity("postgres", superuser: true, inDatabase: true, inSchema: true), []);
        Assert.Equal((All, All, Yes, Yes), Words(root));
        Assert.True(root.Account.Superuser);
    }

    [Fact]
    public void Postgres_Access_DecidesDdlFromCreateOnTheDatabaseOrASchemaAndAdminFromCreateRoleReplicationOrBypassRls()
    {
        Assert.Equal((Yes, Yes), (PgAccess(PgIdentity(inSchema: true, createRole: true), []).Summary.Ddl, PgAccess(PgIdentity(inSchema: true, createRole: true), []).Summary.Admin));
        var db = PgAccess(PgIdentity(inDatabase: true, bypassRls: true), []);
        Assert.Equal((Yes, Yes), (db.Summary.Ddl, db.Summary.Admin));
        var plain = PgAccess(PgIdentity(createDb: true), []);
        Assert.Equal((Unknown, Unknown, No, No), Words(plain));
    }

    [Fact]
    public void Postgres_Access_DegradesAMissingCatalogAnswerToUnknown()
    {
        var noObjects = PgAccess(PgIdentity(), null, notes: ["Could not read the object privileges: permission denied"]);
        Assert.Equal((Unknown, Unknown, No, No), Words(noObjects));
        Assert.Empty(noObjects.Objects);
        var blind = PgAccess(null, null);
        Assert.Equal("(unknown)", blind.Account.Name);
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(blind));
    }

    // ── MySQL ────────────────────────────────────────────────────────────

    private static MyRow My(params (string, object?)[] values)
    {
        var row = new MyRow();
        foreach (var (k, v) in values) row[k] = v;
        return row;
    }

    private static MyRow MyColumn(string table, string type, string column, string columnType, string nullable) =>
        My(("table_name", table), ("table_type", type), ("column_name", column), ("column_type", columnType), ("is_nullable", nullable));

    [Fact]
    public void Mysql_MarksKeysKeepsCompositeKeysASelfReferenceAndTheRulesAndNamesAForeignDatabaseAsDatabaseTable()
    {
        var columns = new[]
        {
            MyColumn("customers", "BASE TABLE", "id", "int", "NO"), MyColumn("customers", "BASE TABLE", "email", "varchar(80)", "YES"),
            MyColumn("orders", "BASE TABLE", "id", "int", "NO"), MyColumn("orders", "BASE TABLE", "customer_id", "int", "YES"), MyColumn("orders", "BASE TABLE", "parent_id", "int", "YES"),
            MyColumn("order items", "BASE TABLE", "order_id", "int", "NO"), MyColumn("order items", "BASE TABLE", "line", "int", "NO"),
            MyColumn("big", "VIEW", "id", "int", "YES"),
        };
        var keys = new[]
        {
            My(("table_name", "customers"), ("index_name", "PRIMARY"), ("non_unique", 0), ("column_name", "id")),
            My(("table_name", "customers"), ("index_name", "email_uq"), ("non_unique", 0), ("column_name", "email")),
            My(("table_name", "orders"), ("index_name", "PRIMARY"), ("non_unique", 0), ("column_name", "id")),
            My(("table_name", "orders"), ("index_name", "pair_uq"), ("non_unique", 0), ("column_name", "customer_id")),
            My(("table_name", "orders"), ("index_name", "pair_uq"), ("non_unique", 0), ("column_name", "parent_id")),
            My(("table_name", "order items"), ("index_name", "PRIMARY"), ("non_unique", 0), ("column_name", "order_id")),
            My(("table_name", "order items"), ("index_name", "PRIMARY"), ("non_unique", 0), ("column_name", "line")),
        };
        MyRow Fk(string table, string name, string column, string refSchema, string refTable, string refColumn, int same, string onDelete, string onUpdate) =>
            My(("table_name", table), ("name", name), ("column_name", column), ("ref_schema", refSchema), ("ref_table", refTable), ("ref_column", refColumn), ("same_database", same), ("on_delete", onDelete), ("on_update", onUpdate));
        var foreignKeys = new[]
        {
            Fk("order items", "items_order_fk", "order_id", "shop", "orders", "id", 1, "CASCADE", "NO ACTION"),
            Fk("orders", "orders_customer_fk", "customer_id", "shop", "customers", "id", 1, "SET NULL", "RESTRICT"),
            Fk("orders", "orders_parent_fk", "parent_id", "shop", "orders", "id", 1, "SET DEFAULT", "NO ACTION"),
            Fk("orders", "orders_audit_fk", "customer_id", "audit", "log", "id", 0, "RESTRICT", "RESTRICT"),
        };
        var result = Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlRelations.RelationsOf(columns, keys, foreignKeys);
        Assert.Equal([("customers", "table"), ("orders", "table"), ("order items", "table"), ("big", "view")], result.Objects.Select(o => (o.Name, o.Type)));
        Assert.All(result.Objects, o => Assert.Null(o.Namespace));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "customers", "id"));
        Assert.Equal(DataExplorerFieldKey.Unique, KeyOf(result, "customers", "email"));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "order items", "line"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "orders", "parent_id"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "orders", "customer_id"));
        Assert.Equal(
        [
            ("items_order_fk", "order items", "orders", "cascade", "no action"),
            ("orders_customer_fk", "orders", "customers", "set null", "restrict"),
            ("orders_parent_fk", "orders", "orders", "set default", "no action"),
            ("orders_audit_fk", "orders", "audit.log", "restrict", "restrict"),
        ], result.Relations.Select(r => (r.Name!, r.From.Object, r.To.Object, r.OnDelete!, r.OnUpdate!)));
    }

    [Fact]
    public void Mysql_KeepsACompositeForeignKeyInKeyOrder()
    {
        var result = Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlRelations.RelationsOf(
            [MyColumn("a", "BASE TABLE", "x", "int", "NO")], [],
            [My(("table_name", "a"), ("name", "fk"), ("column_name", "y"), ("ref_schema", "shop"), ("ref_table", "b"), ("ref_column", "q"), ("same_database", 1), ("on_delete", "CASCADE"), ("on_update", "CASCADE")),
             My(("table_name", "a"), ("name", "fk"), ("column_name", "x"), ("ref_schema", "shop"), ("ref_table", "b"), ("ref_column", "p"), ("same_database", 1), ("on_delete", "CASCADE"), ("on_update", "CASCADE"))]);
        Assert.Single(result.Relations);
        Assert.Equal(["y", "x"], result.Relations[0].From.Fields);
        Assert.Equal(["q", "p"], result.Relations[0].To.Fields);
    }

    private static DataExplorerAccessResult MyAccess(string[]? grants, string[] objects, string account = "it_rel_ro@%", string version = "8.4.2", string[]? roles = null, List<string>? notes = null, string? product = null) =>
        Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlRelations.AccessOf(My(("account", account), ("db", "shop"), ("version", version)), grants, roles ?? [],
            objects.Select(n => new DataExplorerObject { Name = n, Label = n, Type = "table" }).ToList(), notes ?? [], product);

    [Fact]
    public void Mysql_Access_SplitsTheAccountIntoNameAndHostAndKeepsTheGrantLines()
    {
        var result = MyAccess(["GRANT USAGE ON *.* TO `it_rel_ro`@`%`", "GRANT SELECT ON `shop`.`customers` TO `it_rel_ro`@`%`"], ["customers", "orders"], "it_rel_ro@10.0.%");
        Assert.Equal(("it_rel_ro", "10.0.%", "shop", false), (result.Account.Name, result.Account.Host, result.Account.Database, result.Account.Superuser));
        Assert.Equal(("MySQL", "8.4.2"), (result.Server.Product, result.Server.Version));
        Assert.Equal(2, result.Grants!.Count);
    }

    [Fact]
    public void Mysql_Access_ReadsATableLevelGrantAsReadSomeWriteNone()
    {
        var result = MyAccess(["GRANT USAGE ON *.* TO `it_rel_ro`@`%`", "GRANT SELECT ON `shop`.`customers` TO `it_rel_ro`@`%`"], ["customers", "orders"]);
        Assert.Equal([("customers", "select"), ("orders", "")], result.Objects.Select(o => (o.Object, string.Join(",", o.Privileges))));
        Assert.Equal((Some, None, No, No), Words(result));
    }

    [Fact]
    public void Mysql_Access_ExpandsADatabaseLevelGrantToEveryObjectAndAGlobalOneToAll()
    {
        var db = MyAccess(["GRANT SELECT, INSERT, UPDATE, DELETE ON `shop`.* TO `app`@`%`", "GRANT SELECT ON `other`.* TO `app`@`%`"], ["customers", "orders"]);
        Assert.Equal(["select", "insert", "update", "delete"], db.Objects[0].Privileges);
        Assert.Equal((All, All, No, No), Words(db));
        var global = MyAccess(["GRANT SELECT ON *.* TO `app`@`%`"], ["customers", "orders"]);
        Assert.Equal((All, None), (global.Summary.Read, global.Summary.Write));
        Assert.Equal((All, None), (MyAccess(["GRANT SELECT ON *.* TO `app`@`%`"], []).Summary.Read, MyAccess(["GRANT SELECT ON *.* TO `app`@`%`"], []).Summary.Write));
        var tables = MyAccess(["GRANT SELECT, INSERT ON `shop`.`orders` TO `app`@`%`"], ["orders"]);
        Assert.Equal((Some, Some), (tables.Summary.Read, tables.Summary.Write));
    }

    [Fact]
    public void Mysql_Access_MixesGlobalDatabaseAndTableGrantsTheEffectivePrivilegesAreTheirUnion()
    {
        var result = MyAccess(
        [
            "GRANT SELECT ON *.* TO `app`@`%`", "GRANT INSERT ON `shop`.* TO `app`@`%`",
            "GRANT UPDATE, DELETE ON `shop`.`orders` TO `app`@`%`", "GRANT DELETE ON `elsewhere`.`orders` TO `app`@`%`",
        ], ["customers", "orders"]);
        Assert.Equal([("customers", "select,insert"), ("orders", "select,insert,update,delete")], result.Objects.Select(o => (o.Object, string.Join(",", o.Privileges))));
        Assert.Equal((All, Some), (result.Summary.Read, result.Summary.Write));
    }

    [Fact]
    public void Mysql_Access_TreatsAllPrivilegesWithGrantOptionOnGlobalAsASuperuserAndShowsGrantOptionAsAVerb()
    {
        var root = MyAccess(["GRANT ALL PRIVILEGES ON *.* TO `root`@`%` WITH GRANT OPTION"], ["customers"], "root@%");
        Assert.True(root.Account.Superuser);
        Assert.Equal((All, All, Yes, Yes), Words(root));
        Assert.Contains("grant option", root.Objects[0].Privileges);
        Assert.Contains("select", root.Objects[0].Privileges);
        var some = MyAccess(["GRANT SELECT ON `shop`.* TO `a`@`%` WITH GRANT OPTION"], ["customers"]);
        Assert.Equal(["select", "grant option"], some.Objects[0].Privileges);
        Assert.False(some.Account.Superuser);
        Assert.Equal(No, some.Summary.Admin);
    }

    [Fact]
    public void Mysql_Access_ReadsTheSpelledOutPrivilegesOfMysql8NextToDynamicOnesAsASuperuser()
    {
        var result = MyAccess(
        [
            "GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, DROP, RELOAD, SHUTDOWN, PROCESS, FILE, REFERENCES, INDEX, ALTER, SHOW DATABASES, SUPER, CREATE VIEW, CREATE USER, TRIGGER, CREATE ROLE, DROP ROLE ON *.* TO `root`@`%` WITH GRANT OPTION",
            "GRANT ALLOW_NONEXISTENT_DEFINER,APPLICATION_PASSWORD_ADMIN,AUDIT_ADMIN,ROLE_ADMIN,SYSTEM_USER ON *.* TO `root`@`%` WITH GRANT OPTION",
        ], ["customers"], "root@%");
        Assert.True(result.Account.Superuser);
        Assert.Equal((All, All, Yes, Yes), Words(result));
    }

    [Fact]
    public void Mysql_Access_MatchesWildcardDatabaseNamesWithAnEscapedUnderscoreLiteral()
    {
        Assert.Equal(["select"], MyAccess(["GRANT SELECT ON `sh%`.* TO `a`@`%`"], ["customers"]).Objects[0].Privileges);
        Assert.Equal(["select"], MyAccess(["GRANT SELECT ON `shop\\_x`.* TO `a`@`%`", "GRANT SELECT ON `sh_p`.* TO `a`@`%`"], ["customers"]).Objects[0].Privileges);
        Assert.Empty(MyAccess(["GRANT SELECT ON `shop\\_x`.* TO `a`@`%`"], ["customers"]).Objects[0].Privileges);
    }

    [Fact]
    public void Mysql_Access_IgnoresColumnLevelGrantsAndSaysDdlYesForCreateAlterOrDropAndAdminYesForAdministratorPrivileges()
    {
        var result = MyAccess(["GRANT SELECT (id, email), UPDATE (email) ON `shop`.`customers` TO `a`@`%`", "GRANT CREATE, DROP ON `shop`.* TO `a`@`%`", "GRANT PROCESS, SYSTEM_VARIABLES_ADMIN ON *.* TO `a`@`%`"], ["customers"]);
        Assert.Equal(["create", "drop"], result.Objects[0].Privileges);
        Assert.Equal((None, None, Yes, Yes), Words(result));
    }

    [Fact]
    public void Mysql_Access_ReadsTheRolesOfTheAccountAndQuotesEachPartOfARoleName()
    {
        var roles = Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlRelations.RolesOfGrant("GRANT `reporting`@`%`, `ro``x`@`h` TO `app`@`%`");
        Assert.Equal(["reporting", "ro`x@h"], roles.Select(r => r.Label));
        Assert.Equal("SHOW GRANTS FOR CURRENT_USER() USING `reporting`@`%`, `ro``x`@`h`", Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlRelations.GrantsUsingSql(roles.Select(r => r.Quoted)));
    }

    [Fact]
    public void Mysql_Access_DegradesFailingShowGrantsToUnknownAndNamesMariaDb()
    {
        var result = MyAccess(null, ["customers"], version: "11.4.2-MariaDB", notes: ["Could not read the grants: SELECT command denied"], product: "MariaDB");
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(result));
        Assert.Null(result.Grants);
        Assert.Equal("MariaDB", result.Server.Product);
    }

    // ── SQL Server ───────────────────────────────────────────────────────

    private static MsRow Ms(params (string, object?)[] values)
    {
        var row = new MsRow();
        foreach (var (k, v) in values) row[k] = v;
        return row;
    }

    private static MsRow MsColumn(string schema, string table, string kind, string column, string type, int maxLength, int precision, int scale, int nullable) =>
        Ms(("schema_name", schema), ("table_name", table), ("kind", kind), ("column_name", column), ("type_name", type), ("max_length", maxLength), ("precision", precision), ("scale", scale), ("is_nullable", nullable));

    [Fact]
    public void Mssql_NamesDefaultSchemaObjectsBareMarksTheKeysKeepsCompositeKeysAndASelfReferenceAndReadsTheRules()
    {
        var columns = new[]
        {
            MsColumn("dbo", "Customers", "U ", "Id", "int", 4, 10, 0, 0), MsColumn("dbo", "Customers", "U ", "Email", "nvarchar", 160, 0, 0, 1),
            MsColumn("sales", "Orders", "U ", "Id", "bigint", 8, 19, 0, 0), MsColumn("sales", "Orders", "U ", "CustomerId", "int", 4, 10, 0, 1), MsColumn("sales", "Orders", "U ", "ParentId", "bigint", 8, 19, 0, 1),
            MsColumn("sales", "Lines", "U ", "OrderId", "bigint", 8, 19, 0, 0), MsColumn("sales", "Lines", "U ", "Line", "int", 4, 10, 0, 0),
            MsColumn("sales", "V_Big", "V ", "Id", "bigint", 8, 19, 0, 1),
        };
        MsRow Key(string schema, string table, string index, int primary, string column) => Ms(("schema_name", schema), ("table_name", table), ("index_name", index), ("is_primary_key", primary), ("column_name", column));
        var keys = new[]
        {
            Key("dbo", "Customers", "PK_Customers", 1, "Id"), Key("dbo", "Customers", "UQ_Email", 0, "Email"),
            Key("sales", "Orders", "PK_Orders", 1, "Id"), Key("sales", "Orders", "UQ_Pair", 0, "CustomerId"), Key("sales", "Orders", "UQ_Pair", 0, "ParentId"),
            Key("sales", "Lines", "PK_Lines", 1, "OrderId"), Key("sales", "Lines", "PK_Lines", 1, "Line"),
        };
        MsRow Fk(string table, string name, string column, string refSchema, string refTable, string refColumn, string onDelete, string onUpdate) =>
            Ms(("schema_name", "sales"), ("table_name", table), ("name", name), ("column_name", column), ("ref_schema", refSchema), ("ref_table", refTable), ("ref_column", refColumn), ("on_delete", onDelete), ("on_update", onUpdate));
        var foreignKeys = new[]
        {
            Fk("Lines", "FK_Lines_Orders", "OrderId", "sales", "Orders", "Id", "CASCADE", "NO_ACTION"),
            Fk("Orders", "FK_Orders_Customers", "CustomerId", "dbo", "Customers", "Id", "SET_NULL", "NO_ACTION"),
            Fk("Orders", "FK_Orders_Parent", "ParentId", "sales", "Orders", "Id", "SET_DEFAULT", "CASCADE"),
        };
        var result = Qodalis.Server.Plugin.DataExplorer.Mssql.MssqlRelations.RelationsOf(columns, keys, foreignKeys);
        Assert.Equal([("Customers", "dbo", "table"), ("sales.Orders", "sales", "table"), ("sales.Lines", "sales", "table"), ("sales.V_Big", "sales", "view")], result.Objects.Select(o => (o.Name, o.Namespace!, o.Type)));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "Customers", "Id"));
        Assert.Equal(DataExplorerFieldKey.Unique, KeyOf(result, "Customers", "Email"));
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "sales.Lines", "Line"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "sales.Orders", "ParentId"));
        Assert.Equal(
        [
            ("FK_Lines_Orders", "sales.Lines", "sales.Orders", "cascade", "no action"),
            ("FK_Orders_Customers", "sales.Orders", "Customers", "set null", "no action"),
            ("FK_Orders_Parent", "sales.Orders", "sales.Orders", "set default", "cascade"),
        ], result.Relations.Select(r => (r.Name!, r.From.Object, r.To.Object, r.OnDelete!, r.OnUpdate!)));
    }

    private static MsRow MsIdentity(bool sysadmin = false, bool dbOwner = false, string login = "it_rel_ro", string user = "it_rel_ro") =>
        Ms(("login_name", login), ("user_name", user), ("db", "shop"), ("is_sysadmin", sysadmin ? 1 : 0), ("is_db_owner", dbOwner ? 1 : 0), ("version", "16.0.4135.4"));

    private static MsRow MsPerms(string schema, string table, params string[] verbs)
    {
        var row = Ms(("schema_name", schema), ("table_name", table));
        foreach (var v in new[] { "select", "insert", "update", "delete", "references", "alter", "control" }) row[$"can_{v}"] = verbs.Contains(v) ? 1 : 0;
        return row;
    }

    private static MsRow MsPermission(string name) => Ms(("permission_name", name));

    private static DataExplorerAccessResult MsAccess(MsRow? identity, string[]? permissions, MsRow[]? objects, string[]? roles = null, MsRow[]? grants = null, Func<string, string?, bool>? allowed = null) =>
        Qodalis.Server.Plugin.DataExplorer.Mssql.MssqlRelations.AccessOf(identity, permissions?.Select(MsPermission).ToList(), (roles ?? []).Select(r => Ms(("role_name", r))).ToList(), objects, grants, [], allowed);

    [Fact]
    public void Mssql_Access_ReadsTheLoginThePermissionsTheRolesAndThePermissionsPerTableAndReportsOnlyAllowedObjects()
    {
        var result = MsAccess(MsIdentity(), ["CONNECT", "SELECT"],
            [MsPerms("dbo", "Customers", "select", "references"), MsPerms("sales", "Orders", "select"), MsPerms("sales", "Hidden", "select")],
            ["db_datareader"],
            [Ms(("state", "GRANT"), ("permission", "SELECT"), ("class_desc", "DATABASE"), ("schema_name", null), ("object_name", null), ("grantee", "db_datareader")),
             Ms(("state", "DENY"), ("permission", "DELETE"), ("class_desc", "OBJECT_OR_COLUMN"), ("schema_name", "sales"), ("object_name", "Orders"), ("grantee", "it_rel_ro"))],
            (name, _) => name is "Customers" or "sales.Orders");
        Assert.Equal(("it_rel_ro", "shop", false), (result.Account.Name, result.Account.Database, result.Account.Superuser));
        Assert.Equal(("SQL Server", "16.0.4135.4"), (result.Server.Product, result.Server.Version));
        Assert.Equal(["db_datareader"], result.Roles);
        Assert.Equal([("Customers", "dbo", "select,references"), ("sales.Orders", "sales", "select")], result.Objects.Select(o => (o.Object, o.Namespace!, string.Join(",", o.Privileges))));
        Assert.Equal((All, None, No, No), Words(result));
        Assert.Equal(["GRANT SELECT TO [db_datareader]", "DENY DELETE ON [sales].[Orders] TO [it_rel_ro]"], result.Grants);
    }

    [Fact]
    public void Mssql_Access_SaysWriteSomeAndReadSomeForMixedPermissions_AndEverythingForASysadminOrDbOwner()
    {
        var mixed = MsAccess(MsIdentity(), [], [MsPerms("dbo", "Customers", "select", "insert"), MsPerms("dbo", "Orders")]);
        Assert.Equal((Some, Some), (mixed.Summary.Read, mixed.Summary.Write));
        var sa = MsAccess(MsIdentity(sysadmin: true, dbOwner: true, login: "sa", user: "dbo"), [], []);
        Assert.Equal((All, All, Yes, Yes), Words(sa));
        Assert.Equal(("sa", true), (sa.Account.Name, sa.Account.Superuser));
        Assert.Equal(["sysadmin"], sa.Roles);
    }

    [Fact]
    public void Mssql_Access_DecidesDdlAndAdminFromTheDatabasePermissionsAndFromAlterOrControlOnATable()
    {
        Assert.Equal((Yes, No), (MsAccess(MsIdentity(), ["CREATE TABLE", "CONNECT"], []).Summary.Ddl, MsAccess(MsIdentity(), ["CREATE TABLE", "CONNECT"], []).Summary.Admin));
        Assert.Equal((Yes, Yes), (MsAccess(MsIdentity(), ["CONTROL"], []).Summary.Ddl, MsAccess(MsIdentity(), ["CONTROL"], []).Summary.Admin));
        var alter = MsAccess(MsIdentity(), ["CONNECT"], [MsPerms("dbo", "Customers", "select", "alter")]);
        Assert.Equal((Yes, No), (alter.Summary.Ddl, alter.Summary.Admin));
        var none = MsAccess(MsIdentity(), ["CONNECT"], []);
        Assert.Equal((No, No), (none.Summary.Ddl, none.Summary.Admin));
    }

    [Fact]
    public void Mssql_Access_DegradesAMissingCatalogAnswerToUnknown()
    {
        var noObjects = MsAccess(MsIdentity(), [], null);
        Assert.Equal((Unknown, Unknown), (noObjects.Summary.Read, noObjects.Summary.Write));
        Assert.Empty(noObjects.Objects);
        var noPermissions = MsAccess(MsIdentity(), null, []);
        Assert.Equal((DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), (noPermissions.Summary.Ddl, noPermissions.Summary.Admin));
    }

    // ── SQLite ───────────────────────────────────────────────────────────

    [Fact]
    public void Sqlite_ReadsKeysCompositeForeignKeysASelfReferenceAndTheRulesFromTheCatalogRows()
    {
        var rows = new SqliteRelationRows(
        [
            new("customers", "table", "id", "INTEGER", 0, 1), new("customers", "table", "email", "TEXT", 0, 0), new("customers", "table", "name", "TEXT", 1, 0),
            new("orders", "table", "id", "INTEGER", 0, 1), new("orders", "table", "customer_id", "INTEGER", 0, 0),
            new("order items", "table", "order_id", "INTEGER", 1, 1), new("order items", "table", "line", "INTEGER", 1, 2), new("order items", "table", "sku", "TEXT", 0, 0),
            new("employees", "table", "id", "INTEGER", 0, 1), new("employees", "table", "manager_id", "INTEGER", 0, 0),
            new("big_orders", "view", "id", "INTEGER", 0, 0),
        ],
        [new("customers", "sqlite_autoindex_customers_1", "email")],
        [
            new("orders", 0, 0, "customers", "customer_id", "id", "SET NULL", "CASCADE"),
            new("employees", 0, 0, "employees", "manager_id", null, "NO ACTION", "NO ACTION"),
        ]);
        var result = SqlRelations.RelationsOf(rows);
        Assert.Equal("view", result.Objects.Single(o => o.Name == "big_orders").Type);
        Assert.Equal(DataExplorerFieldKey.Primary, KeyOf(result, "customers", "id"));
        Assert.Equal(DataExplorerFieldKey.Unique, KeyOf(result, "customers", "email"));
        Assert.Equal(DataExplorerFieldKey.Foreign, KeyOf(result, "orders", "customer_id"));
        Assert.Equal([DataExplorerFieldKey.Primary, DataExplorerFieldKey.Primary, null], result.Objects.Single(o => o.Name == "order items").Fields.Select(f => f.Key));
        var orders = result.Relations.Single(r => r.From.Object == "orders");
        Assert.Equal(("customers", "cascade", "set null"), (orders.To.Object, orders.OnDelete, orders.OnUpdate));
    }

    [Fact]
    public void Sqlite_Access_TheFileIsTheAccount()
    {
        var objects = new List<DataExplorerObject> { new() { Name = "t", Label = "t", Type = "table" }, new() { Name = "v", Label = "v", Type = "view" } };
        var writable = SqlRelations.AccessOf(new SqliteAccessFacts("shop.db", false, true, true, "3.46"), objects);
        Assert.Equal(("shop.db", "SQLite"), (writable.Account.Name, writable.Server.Product));
        Assert.Equal((All, All, Yes, No), Words(writable));
        Assert.Equal(["select", "insert", "update", "delete"], writable.Objects.Single(o => o.Object == "t").Privileges);
        Assert.Equal(["select"], writable.Objects.Single(o => o.Object == "v").Privileges);
        var readOnly = SqlRelations.AccessOf(new SqliteAccessFacts("shop.db", false, true, false, "3.46"), objects);
        Assert.Equal((All, None, No, No), Words(readOnly));
        Assert.Equal(":memory:", SqlRelations.AccessOf(new SqliteAccessFacts(":memory:", true, true, true, "3.46"), objects).Account.Name);
    }

    // ── MongoDB ──────────────────────────────────────────────────────────

    private static IReadOnlyList<DataExplorerObject> Collections(params string[] names) => names.Select(n => new DataExplorerObject { Name = n, Label = n, Type = "collection" }).ToList();

    private static BsonDocument MongoStatus(BsonArray privileges, BsonArray? roles = null, BsonArray? users = null) => new()
    {
        ["authInfo"] = new BsonDocument
        {
            ["authenticatedUsers"] = users ?? new BsonArray { new BsonDocument { ["user"] = "it_rel_ro", ["db"] = "app" } },
            ["authenticatedUserRoles"] = roles ?? new BsonArray { new BsonDocument { ["role"] = "read", ["db"] = "app" } },
            ["authenticatedUserPrivileges"] = privileges,
        },
        ["ok"] = 1,
    };

    private static BsonDocument Privilege(BsonDocument resource, params string[] actions) => new() { ["resource"] = resource, ["actions"] = new BsonArray(actions) };

    [Fact]
    public void Mongo_Access_WithoutAuthenticationNamesTheAccountAndAllowsEverything()
    {
        var result = MongoAccess.AccessOf(new BsonDocument { ["authInfo"] = new BsonDocument { ["authenticatedUsers"] = new BsonArray(), ["authenticatedUserRoles"] = new BsonArray(), ["authenticatedUserPrivileges"] = new BsonArray() }, ["ok"] = 1 },
            "7.0.14", "app", Collections("orders", "users"), []);
        Assert.Equal(("(no authentication)", "app", true), (result.Account.Name, result.Account.Database, result.Account.Superuser));
        Assert.Equal((All, All, Yes, Yes), Words(result));
        Assert.Equal(("MongoDB", "7.0.14"), (result.Server.Product, result.Server.Version));
        Assert.Contains(result.Notes, n => n.Contains("not authenticated"));
        Assert.Null(result.Grants);
    }

    [Fact]
    public void Mongo_Access_ReadsAReadOnlyAccountFindOnTheWholeDatabaseNoWrites()
    {
        var status = MongoStatus([Privilege(new BsonDocument { ["db"] = "app", ["collection"] = "" }, "find", "listCollections", "listIndexes")]);
        var result = MongoAccess.AccessOf(status, "7.0.14", "app", Collections("orders", "users"), []);
        Assert.Equal(("it_rel_ro", "app", false), (result.Account.Name, result.Account.Database, result.Account.Superuser));
        Assert.Equal(["read@app"], result.Roles);
        Assert.Equal((All, None, No, No), Words(result));
        Assert.Equal(["find", "listCollections", "listIndexes"], result.Objects[0].Privileges);
        Assert.Equal("{\"user\":\"it_rel_ro\",\"db\":\"app\"}", result.Grants![0]);
        Assert.Equal(2, result.Grants.Count);
    }

    [Fact]
    public void Mongo_Access_ReadsMixedPerCollectionPrivileges()
    {
        var status = MongoStatus(
        [
            Privilege(new BsonDocument { ["db"] = "app", ["collection"] = "orders" }, "find", "insert", "update", "remove"),
            Privilege(new BsonDocument { ["db"] = "app", ["collection"] = "users" }, "find"),
            Privilege(new BsonDocument { ["db"] = "other", ["collection"] = "orders" }, "remove"),
        ]);
        var result = MongoAccess.AccessOf(status, "7.0.14", "app", Collections("orders", "users", "audit"), []);
        Assert.Equal([("orders", "find,insert,update,remove"), ("users", "find"), ("audit", "")], result.Objects.Select(o => (o.Object, string.Join(",", o.Privileges))));
        Assert.Equal((Some, Some, No), (result.Summary.Read, result.Summary.Write, result.Summary.Ddl));
    }

    [Fact]
    public void Mongo_Access_SaysWriteAllDdlYesWithCreateIndexAndAdminYesWithClusterRights_AndTheRootRoleIsASuperuser()
    {
        var wide = MongoAccess.AccessOf(
            MongoStatus([Privilege(new BsonDocument { ["db"] = "", ["collection"] = "" }, "find", "insert", "update", "remove", "createIndex"), Privilege(new BsonDocument { ["cluster"] = true }, "createUser", "shutdown")],
                new BsonArray { new BsonDocument { ["role"] = "readWriteAnyDatabase", ["db"] = "admin" } }),
            "7.0.14", "app", Collections("orders"), []);
        Assert.Equal((All, All, Yes, Yes), Words(wide));
        Assert.False(wide.Account.Superuser);
        var root = MongoAccess.AccessOf(
            MongoStatus([Privilege(new BsonDocument { ["anyResource"] = true }, "anyAction")], new BsonArray { new BsonDocument { ["role"] = "root", ["db"] = "admin" } },
                new BsonArray { new BsonDocument { ["user"] = "admin", ["db"] = "admin" } }),
            "7.0.14", "app", Collections(), []);
        Assert.Equal(("admin", true), (root.Account.Name, root.Account.Superuser));
        Assert.Equal((All, All, Yes, Yes), Words(root));
    }

    [Fact]
    public void Mongo_Access_DegradesAFailingConnectionStatusToUnknown()
    {
        var result = MongoAccess.AccessOf(null, null, "app", Collections("orders"), ["Could not read the connection status: not authorized"]);
        Assert.Equal("(unknown)", result.Account.Name);
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(result));
        Assert.Equal(["Could not read the connection status: not authorized"], result.Notes);
    }

    // ── Redis ────────────────────────────────────────────────────────────

    private const string RedisInfo = "# Server\r\nredis_version:7.2.4\r\nredis_mode:standalone\r\n";

    private static RedisAclUser Acl(string[]? flags = null, string commands = "+@all", string keys = "~*", string channels = "&*", object[]? selectors = null) =>
        RedisAccess.AclUserOf(new List<object?> { "flags", (flags ?? ["on"]).Cast<object?>().ToList(), "passwords", new List<object?> { "<hash>" }, "commands", commands, "keys", keys, "channels", channels, "selectors", (selectors ?? []).Cast<object?>().ToList() });

    private static DataExplorerAccessResult RedisAccessOf(string name, RedisAclUser user, string info = RedisInfo, List<string>? notes = null) =>
        RedisAccess.AclAccessOf(name, user, info, notes ?? []);

    [Fact]
    public void Redis_Access_SaysEverythingForAUserWithAllCommandsOnEveryKeyASuperuser()
    {
        var result = RedisAccessOf("default", Acl(["on", "nopass", "allkeys", "allchannels", "allcommands"]));
        Assert.Equal(("default", true), (result.Account.Name, result.Account.Superuser));
        Assert.Equal((All, All, No, Yes), Words(result));
        Assert.Equal(("Redis", "7.2.4"), (result.Server.Product, result.Server.Version));
        Assert.Empty(result.Objects);
        Assert.Equal(["flags: on nopass allkeys allchannels allcommands", "keys: ~*", "channels: &*", "commands: +@all"], result.Grants);
    }

    [Fact]
    public void Redis_Access_SaysReadSomeAndWriteNoneForReadCommandsOnAKeyPattern()
    {
        var result = RedisAccessOf("it_rel_ro", Acl(commands: "-@all +@read", keys: "~user:*"));
        Assert.Equal((Some, None, No, No), Words(result));
        Assert.False(result.Account.Superuser);
    }

    [Fact]
    public void Redis_Access_SaysReadAllWhenTheReadCommandsRunOnEveryKeyAndWriteWithWriteCommands()
    {
        Assert.Equal((All, All, No), (RedisAccessOf("a", Acl(commands: "-@all +@read +@write")).Summary.Read, RedisAccessOf("a", Acl(commands: "-@all +@read +@write")).Summary.Write, RedisAccessOf("a", Acl(commands: "-@all +@read +@write")).Summary.Admin));
        var noWrite = RedisAccessOf("a", Acl(commands: "+@all -@write"));
        Assert.Equal((All, None), (noWrite.Summary.Read, noWrite.Summary.Write));
    }

    [Fact]
    public void Redis_Access_EvaluatesTheRulesInOrderAllMinusDangerousIsNotAdminMinusAllPlusDangerousIs()
    {
        var withoutDangerous = RedisAccessOf("a", Acl(commands: "+@all -@dangerous"));
        Assert.Equal(No, withoutDangerous.Summary.Admin);
        Assert.False(withoutDangerous.Account.Superuser);
        var onlyDangerous = RedisAccessOf("a", Acl(commands: "-@all +@dangerous"));
        Assert.Equal((None, None, Yes), (onlyDangerous.Summary.Read, onlyDangerous.Summary.Write, onlyDangerous.Summary.Admin));
        Assert.Equal(Yes, RedisAccessOf("a", Acl(commands: "-@all +@admin")).Summary.Admin);
    }

    [Fact]
    public void Redis_Access_CountsSingleCommandsSwitchedOnOneByOneAsSome()
    {
        var result = RedisAccessOf("a", Acl(commands: "-@all +get +set"));
        Assert.Equal((Some, Some), (result.Summary.Read, result.Summary.Write));
    }

    [Fact]
    public void Redis_Access_KeepsReadPatternsForReadsAndWritePatternsForWritesAndNoneWithoutKeys()
    {
        var split = RedisAccessOf("a", Acl(commands: "+@all", keys: "%R~cache:* %W~out:*"));
        Assert.Equal((Some, Some), (split.Summary.Read, split.Summary.Write));
        var readAll = RedisAccessOf("a", Acl(commands: "+@read", keys: "%R~*"));
        Assert.Equal((All, None), (readAll.Summary.Read, readAll.Summary.Write));
        var nothing = RedisAccessOf("a", Acl(commands: "+@all", keys: ""));
        Assert.Equal((None, None), (nothing.Summary.Read, nothing.Summary.Write));
    }

    [Fact]
    public void Redis_Access_ReadsAnOlderReplyWhereKeysComeAsAListAndNotesSelectorsAndADisabledUser()
    {
        var user = RedisAccess.AclUserOf(new List<object?>
        {
            "flags", new List<object?> { "off" }, "commands", "+@all", "keys", new List<object?> { "user:*", "cache:*" }, "channels", "&*",
            "selectors", new List<object?> { new List<object?> { "commands", "+get", "keys", "~x" } },
        });
        var result = RedisAccessOf("a", user);
        Assert.Contains("keys: ~user:* ~cache:*", result.Grants!);
        Assert.Contains(result.Notes, n => n.Contains("selectors"));
        Assert.Contains("The user is disabled (flag off).", result.Notes);
    }

    [Fact]
    public void Redis_Access_FallsBackToUnknownOnAServerWithoutAclWithANote()
    {
        var result = RedisAccess.AclAccessOf("default", null, RedisInfo, [], unsupported: true);
        Assert.Equal("default", result.Account.Name);
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(result));
        Assert.Contains(result.Notes, n => n.Contains("no ACL support"));
        Assert.Null(result.Grants);
    }

    [Fact]
    public void Redis_Access_DegradesAMissingVersionToAnEmptyOneAndSaysThereIsNoPerObjectList()
    {
        var result = RedisAccess.AclAccessOf("app", Acl(), null, ["Could not read the server version: NOPERM"]);
        Assert.Equal("", result.Server.Version);
        Assert.Equal("Could not read the server version: NOPERM", result.Notes[0]);
        Assert.Contains(result.Notes, n => n.Contains("Redis has no per-object list"));
    }

    // ── Elasticsearch ────────────────────────────────────────────────────

    private static JsonObject EsPrivileges(Dictionary<string, string[]> indices, Dictionary<string, bool>? cluster = null)
    {
        string[] all = ["read", "write", "create_index", "delete_index", "manage"];
        var index = new JsonObject();
        foreach (var (name, granted) in indices)
        {
            var entry = new JsonObject();
            foreach (var p in all) entry[p] = granted.Contains(p);
            index[name] = entry;
        }
        var clusterNode = new JsonObject();
        foreach (var (k, v) in cluster ?? []) clusterNode[k] = v;
        return new JsonObject { ["index"] = index, ["cluster"] = clusterNode };
    }

    [Fact]
    public void Elasticsearch_Access_ReadsTheUserAndThePrivilegesOfTheListedIndices()
    {
        var user = new JsonObject { ["username"] = "it_rel_ro", ["roles"] = new JsonArray("readers"), ["enabled"] = true };
        var result = ElasticsearchAccess.AccessOf(user, false, "8.15.3", EsPrivileges(new() { ["logs"] = ["read"], ["we ird"] = ["read"] }), ["logs", "we ird"], []);
        Assert.Equal(("it_rel_ro", false), (result.Account.Name, result.Account.Superuser));
        Assert.Equal(["readers"], result.Roles);
        Assert.Equal(("Elasticsearch", "8.15.3"), (result.Server.Product, result.Server.Version));
        Assert.Equal([("logs", "read"), ("we ird", "read")], result.Objects.Select(o => (o.Object, string.Join(",", o.Privileges))));
        Assert.Equal((All, None, No, No), Words(result));
        Assert.Contains("\"username\":\"it_rel_ro\"", result.Grants![0]);
    }

    [Fact]
    public void Elasticsearch_Access_SaysReadSomeWriteSomeForMixedIndexPrivilegesAndDdlYesForManageOnAnIndex()
    {
        var user = new JsonObject { ["username"] = "app", ["roles"] = new JsonArray() };
        var result = ElasticsearchAccess.AccessOf(user, false, "8.15.3", EsPrivileges(new() { ["logs"] = ["read", "write"], ["audit"] = [], ["orders"] = ["read", "manage"] }), ["logs", "audit", "orders"], []);
        Assert.Equal((Some, Some, Yes, No), Words(result));
    }

    [Fact]
    public void Elasticsearch_Access_SaysEverythingForTheSuperuserRoleOrTheAllClusterPrivilege()
    {
        var user = new JsonObject { ["username"] = "elastic", ["roles"] = new JsonArray("superuser") };
        var result = ElasticsearchAccess.AccessOf(user, false, "8.15.3", EsPrivileges([], new() { ["all"] = true, ["manage"] = true, ["manage_security"] = true, ["monitor"] = true }), [], []);
        Assert.Equal(("elastic", true), (result.Account.Name, result.Account.Superuser));
        Assert.Equal((All, All, Yes, Yes), Words(result));
    }

    [Fact]
    public void Elasticsearch_Access_WithSecurityDisabledNamesTheAccountAndAllowsEverything()
    {
        var result = ElasticsearchAccess.AccessOf(null, true, "8.15.3", null, ["logs"], []);
        Assert.Equal(("(security disabled)", true), (result.Account.Name, result.Account.Superuser));
        Assert.Equal((All, All, Yes, Yes), Words(result));
        Assert.Equal("logs", result.Objects[0].Object);
        Assert.Equal(["Security is not enabled on this cluster: every request is allowed."], result.Notes);
        // found against a real 8.15: a cluster without security answers 405 to _security/_authenticate
        Assert.All(new int?[] { 400, 404, 405 }, s => Assert.True(ElasticsearchAccess.SecurityDisabledStatus(s)));
        Assert.False(ElasticsearchAccess.SecurityDisabledStatus(401));
    }

    [Fact]
    public void Elasticsearch_Access_DegradesAFailureToUnknownAndANote()
    {
        var unauthenticated = ElasticsearchAccess.AccessOf(null, false, "8.15.3", null, ["logs"], ["Could not read the account: Elasticsearch answered 401"]);
        Assert.Equal("(unknown)", unauthenticated.Account.Name);
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(unauthenticated));
        var noPrivileges = ElasticsearchAccess.AccessOf(new JsonObject { ["username"] = "app", ["roles"] = new JsonArray("r") }, false, "8.15.3", null, ["logs"], ["Could not read the privileges: denied"]);
        Assert.Equal("app", noPrivileges.Account.Name);
        Assert.Equal((Unknown, Unknown, DataExplorerAccessFlag.Unknown, DataExplorerAccessFlag.Unknown), Words(noPrivileges));
    }
}

using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/*
 * The honest limit of every list below. These checks are best effort over query text: they read the words of a
 * statement and refuse the ones known to run SQL text, name objects as strings or reach outside the database.
 * A denylist misses what extensions and later versions add. The database account's own permissions are the
 * real boundary: a source that must keep data hidden or must never write should use an account that cannot
 * read or write it, and treat ReadOnly, AllowedObjects, MaskColumns and DropColumns as a second layer.
 */

/// <summary>Every keyword and function list the SQL checks use, as data. Words are upper-case; function and procedure names lower-case.</summary>
internal static class SqlLists
{
    private static HashSet<string> Set(params string[] words) => new(words, StringComparer.Ordinal);

    private static string[] Concat(params IEnumerable<string>[] sets) => sets.SelectMany(s => s).ToArray();

    private static HashSet<string> Set(IEnumerable<string> first, params string[] more) => new(first.Concat(more), StringComparer.Ordinal);

    private static HashSet<string> LowerSet(params string[][] lists) =>
        new(lists.SelectMany(l => l).Select(JsText.ToLower), StringComparer.Ordinal);

    /// <summary>The words a read-only SQL statement may start with (<c>SELECT</c>, <c>WITH</c>, <c>EXPLAIN</c>, <c>SHOW</c>, <c>DESCRIBE</c>, <c>VALUES</c>, <c>TABLE</c>): every other first word writes, changes the session or is not told, and is refused.</summary>
    internal static readonly HashSet<string> SqlReadStarts = Set("SELECT", "WITH", "EXPLAIN", "SHOW", "DESCRIBE", "DESC", "VALUES", "TABLE");

    /// <summary>
    /// The words a read of SQL Server may start with. T-SQL knows <c>SELECT</c> and <c>WITH</c> only: <c>SHOW</c>, <c>DESCRIBE</c> and <c>EXPLAIN</c> start
    /// a procedure call (<c>EXEC SHOW</c>, a procedure of that name runs, verified on SQL Server: "Could not find stored procedure 'SHOW'"), <c>TABLE</c> and
    /// <c>VALUES</c> are syntax errors.
    /// </summary>
    internal static readonly HashSet<string> SqlReadStartsMssql = Set("SELECT", "WITH");

    /// <summary>Words a read-only SQL text may not hold anywhere. <c>COPY</c>, <c>CALL</c>, <c>EXEC</c> and <c>EXECUTE</c> are not in the list: a text that starts with one is refused as not starting with a read, and <c>EXEC</c>/<c>EXECUTE</c> elsewhere is judged by what follows it (see <c>isExecCall</c>), so a column or alias called <c>copy</c>, <c>call</c> or <c>execute</c> stays usable.</summary>
    internal static readonly HashSet<string> SqlWriteWords = Set("INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "REPLACE", "CREATE", "ALTER", "DROP", "TRUNCATE", "GRANT", "REVOKE", "DENY", "INTO", "LOCK", "VACUUM", "ATTACH", "DETACH", "PRAGMA", "SET", "COMMIT", "ROLLBACK");

    /// <summary>Write keywords that are also read-only functions when a <c>(</c> follows (<c>REPLACE(name, 'a', 'b')</c>).</summary>
    internal static readonly HashSet<string> SqlFunctionWords = Set("REPLACE", "INSERT");

    internal static readonly string[] SqlQueryTextFunctionsPostgres = ["query_to_xml", "query_to_xml_and_xmlschema", "query_to_xmlschema", "table_to_xml", "table_to_xmlschema", "table_to_xml_and_xmlschema", "schema_to_xml", "schema_to_xmlschema", "schema_to_xml_and_xmlschema", "database_to_xml", "database_to_xmlschema", "database_to_xml_and_xmlschema", "cursor_to_xml", "cursor_to_xmlschema", "pg_get_viewdef", "pg_get_functiondef", "ts_stat", "ts_rewrite", "crosstab", "crosstab2", "crosstab3", "crosstab4", "connectby", "xpath_table", "get_raw_page", "heap_page_items", "heap_page_item_attrs", "bt_page_items", "bt_page_stats", "hash_page_items", "gist_page_items", "gin_leafpage_items", "brin_page_items", "page_header", "tuple_data_split", "pg_logical_slot_get_changes", "pg_logical_slot_peek_changes", "pg_logical_slot_get_binary_changes", "pg_logical_slot_peek_binary_changes",
        // They take an object name or reveal other sessions (attack 5, minors): sizes and files of a hidden table, its definition, its comments, privileges on it, the text of other sessions' queries
        "pg_relation_size", "pg_total_relation_size", "pg_table_size", "pg_indexes_size", "pg_database_size", "pg_tablespace_size", "pg_relation_filepath",
        "pg_relation_filenode", "pg_filenode_relation", "obj_description", "col_description", "shobj_description", "pg_describe_object", "pg_identify_object",
        "pg_identify_object_as_address", "pg_table_is_visible", "pg_type_is_visible", "pg_function_is_visible", "pg_partition_tree", "pg_partition_ancestors",
        "pg_partition_root", "pg_blocking_pids", "pg_safe_snapshot_blocking_pids", "pg_stat_activity", "pg_current_logfile", "format_type",
        // MySQL: other sessions
        "ps_thread_id", "ps_current_thread_id",
        // SQL Server: an object by name or id
        "object_id", "object_name", "object_schema_name", "object_definition", "objectproperty", "objectpropertyex", "col_name", "col_length", "columnproperty",
        "schema_id", "index_col", "indexproperty", "type_id", "type_name",
        // SQL Server: other functions that tell the name, seed or settings of an object, schema, file or database (attack 6)
        "ident_current", "ident_seed", "ident_incr", "schema_name", "file_name", "file_id", "filegroup_name", "fileproperty", "filegroupproperty", "databasepropertyex",
        "fulltextcatalogproperty", "fulltextserviceproperty", "typeproperty", "original_db_name",
        // PostgreSQL: settings and configuration values of the server
        "current_setting", "pg_settings_get"];

    /// <summary>The PostgreSQL <c>dblink</c> family: it runs query text on another connection, outside the transaction and the checks of this one. Refused on a source with <c>allowedObjects</c>, <c>maskColumns</c> or <c>dropColumns</c>, and (every function starting with <c>dblink</c>) on a read-only source.</summary>
    internal static readonly string[] SqlDblinkFunctions = ["dblink", "dblink_exec", "dblink_open", "dblink_fetch", "dblink_send_query", "dblink_get_result", "dblink_connect", "dblink_connect_u", "dblink_disconnect", "dblink_close", "dblink_cancel_query"];

    /// <summary>SQL Server functions that run query text on a linked server, an OLE DB source or an XML handle, and the table-valued functions that return values from statistics, the log and the audit files by object id (<c>sys.dm_db_stats_histogram(OBJECT_ID('users'), 2)</c> returns up to 200 values of an indexed column). Refused on a source with <c>allowedObjects</c>, <c>maskColumns</c> or <c>dropColumns</c> (every function starting with <c>dm_</c> too: the <c>sys.dm_db_*</c> and <c>sys.dm_exec_*</c> functions).</summary>
    internal static readonly string[] SqlQueryTextFunctionsMssql = ["openquery", "openrowset", "opendatasource", "openxml", "dm_db_stats_histogram", "dm_db_stats_properties", "fn_dblog", "fn_dump_dblog", "fn_trace_gettable", "fn_get_audit_file", "fn_xe_file_target_read_file", "fn_virtualfilestats"];

    /// <summary>The SQL Server procedures that run a string or a cursor over a string, and the OLE automation ones. Matched as a name, with no <c>(</c> needed, since they are called as <c>EXEC sp_executesql N'...'</c> (every name starting with <c>xp_</c>, the extended procedures such as <c>xp_cmdshell</c>, and with <c>sp_oa</c>, the OLE automation ones, is refused the same way). Refused on a source with <c>allowedObjects</c>, <c>maskColumns</c> or <c>dropColumns</c>, and on a read-only source.</summary>
    internal static readonly string[] SqlQueryTextProceduresMssql = ["sp_executesql", "sp_prepexec", "sp_prepexecrpc", "sp_prepare", "sp_execute", "sp_unprepare", "sp_cursoropen", "sp_cursorprepare", "sp_cursorprepexec", "sp_cursorexecute", "sp_execute_external_script", "sp_msforeachtable", "sp_msforeachdb", "sp_oacreate", "sp_oamethod", "sp_oagetproperty", "sp_oasetproperty", "sp_oadestroy", "sp_oastop", "sp_oageterrorinfo"];

    /// <summary>PostgreSQL functions that read or write files, large objects and the server itself, and hold a connection (<c>pg_sleep</c>). A read-only transaction does not stop them. Refused on every read-only source (also every function starting with <c>lo_</c>, <c>pg_ls_</c>, <c>pg_sleep</c>, <c>pg_advisory_</c>, <c>pg_try_advisory_</c> or <c>pg_background_</c>).</summary>
    internal static readonly string[] SqlOutsideFunctionsPostgres = ["pg_read_file", "pg_read_binary_file", "pg_ls_dir", "pg_stat_file", "lo_import", "lo_export", "lo_get", "pg_file_write", "pg_file_rename", "pg_file_unlink", "pg_logdir_ls", "pg_ls_logdir", "pg_ls_waldir", "pg_ls_archive_statusdir", "pg_ls_tmpdir", "pg_ls_logicalsnapdir", "pg_ls_logicalmapdir", "pg_ls_replslotdir", "lo_put", "lo_from_bytea", "lo_open", "lo_close", "lo_truncate", "lo_truncate64", "lo_lseek", "lo_lseek64", "lo_tell", "lo_tell64", "loread", "lowrite", "pg_reload_conf", "pg_rotate_logfile", "pg_switch_wal", "pg_create_restore_point", "pg_logical_emit_message", "pg_promote", "pg_wal_replay_pause", "pg_wal_replay_resume", "pg_backup_start", "pg_backup_stop", "pg_start_backup", "pg_stop_backup", "pg_create_physical_replication_slot", "pg_create_logical_replication_slot", "pg_drop_replication_slot", "pg_stat_reset", "pg_stat_reset_shared", "pg_stat_statements_reset", "pg_sleep", "pg_sleep_for", "pg_sleep_until", "pg_background_launch", "pg_background_result", "pg_background_detach",
        // Not transactional (they take effect inside BEGIN READ ONLY, verified on PostgreSQL 17 as a superuser): statistics resets, WAL records, index maintenance, collation import, replication slots, notifications, snapshots.
        // This list is a DENY-LIST and cannot be complete: the read-only transaction and the database account (no superuser, SELECT only) are the real protection.
        "pg_stat_reset_single_table_counters", "pg_stat_reset_single_function_counters", "pg_stat_reset_slru", "pg_stat_reset_replication_slot", "pg_stat_reset_subscription_stats", "pg_stat_reset_backend_stats", "pg_log_backend_memory_contexts", "pg_log_standby_snapshot", "brin_summarize_new_values", "brin_summarize_range", "brin_desummarize_range", "gin_clean_pending_list", "pg_import_system_collations", "pg_replication_slot_advance", "pg_copy_logical_replication_slot", "pg_copy_physical_replication_slot", "pg_notify", "pg_export_snapshot", "txid_current", "pg_current_xact_id", "pg_replication_origin_create", "pg_replication_origin_drop", "pg_replication_origin_advance", "pg_replication_origin_session_setup", "pg_replication_origin_xact_setup", "pg_wal_replay_wakeup", "pg_drop_replication_slot"];

    /// <summary>MySQL functions that read a file of the database host, run a command of the host (the <c>lib_mysqludf_sys</c> UDFs), or hold a connection (<c>SLEEP</c>, <c>BENCHMARK</c>). Refused on every read-only source (<c>INTO OUTFILE</c> and <c>INTO DUMPFILE</c> are refused by the <c>INTO</c> rule).</summary>
    internal static readonly string[] SqlOutsideFunctionsMysql = ["load_file", "sys_exec", "sys_eval", "sleep", "benchmark"];

    /// <summary>SQLite functions that load code or read and write files and directories of the host (and <c>ATTACH</c>, refused as a write word). Refused on every read-only source.</summary>
    internal static readonly string[] SqlOutsideFunctionsSqlite = ["load_extension", "readfile", "writefile", "edit", "fsdir", "zipfile"];

    /// <summary>Functions with a side effect that is not a table write: they change a sequence, a session setting, a lock, a backend, a large object or another connection, or run text elsewhere. A statement calling one is never a plain read (<c>statementKind</c> says <c>other-write</c>), and a read-only source refuses them (they act outside the read-only transaction: <c>dblink_exec</c> and <c>OPENQUERY</c> on another connection or server, <c>set_config</c> with <c>is_local = false</c> on a pooled connection).</summary>
    internal static readonly string[] SqlSideEffectFunctions = ["nextval", "setval", "set_config", "pg_terminate_backend", "pg_cancel_backend", "pg_advisory_lock", "pg_advisory_lock_shared", "pg_advisory_xact_lock", "pg_advisory_xact_lock_shared", "pg_try_advisory_lock", "pg_try_advisory_lock_shared", "pg_try_advisory_xact_lock", "pg_try_advisory_xact_lock_shared", "pg_advisory_unlock", "pg_advisory_unlock_shared", "pg_advisory_unlock_all", "lo_create", "lo_creat", "lo_unlink", "get_lock", "release_lock", "release_all_locks", "is_free_lock", "is_used_lock", ..SqlDblinkFunctions, "openquery", "openrowset", "opendatasource", "openxml"];

    /// <summary>The lists of functions that run query text, lower-cased (a name is matched in any case): refused because the text they run names objects the checks cannot read.</summary>
    internal static readonly HashSet<string> SqlQueryTextFunctionSet = LowerSet(SqlQueryTextFunctionsPostgres, SqlDblinkFunctions, SqlQueryTextFunctionsMssql);

    /// <summary>Name prefixes of the query text functions (<c>crosstab2</c>, <c>pg_logical_slot_*</c>, <c>dm_*</c>, <c>pragma_*</c>, <c>xp_*</c>): refused for the same reason, whatever follows the prefix.</summary>
    internal static readonly string[] SqlQueryTextFunctionPrefixes =
    [
        "crosstab", "pg_logical_slot_", "pg_get_wal_", "pragma_", "dm_", "dblink", "xp_",
        // `pg_stat_get_activity`, `pg_get_viewdef`, `pg_get_serial_sequence`, ..., `has_table_privilege` and its kin, `to_regclass`, `to_regproc`, ...; SQL Server `sp_*`, `fn_*` (`fn_cdc_get_all_changes_*`, `fn_dblog`)
        "pg_stat_get_", "pg_get_", "has_", "to_reg", "sp_", "fn_",
    ];

    /// <summary>The SQL Server procedures that run text or reach the host, lower-cased: refused as a name, since they are called as <c>EXEC name 'text'</c> with no <c>(</c>.</summary>
    internal static readonly HashSet<string> SqlBareProcedureSet = LowerSet(SqlQueryTextProceduresMssql);

    /// <summary>Every function that reaches outside the database or the transaction (files, the server, another connection, locks, sequences, sleeping), lower-cased: refused on a read-only source.</summary>
    internal static readonly HashSet<string> SqlOutsideFunctionSet = LowerSet(SqlOutsideFunctionsPostgres, SqlOutsideFunctionsMysql, SqlOutsideFunctionsSqlite, SqlSideEffectFunctions);

    /// <summary>Name prefixes of the outside functions (<c>dblink*</c>, <c>lo_*</c>, <c>pg_advisory_*</c>, <c>pg_ls_*</c>, <c>pg_sleep*</c>, <c>pg_background_*</c>, <c>xp_*</c>): refused on a read-only source.</summary>
    internal static readonly string[] SqlOutsideFunctionPrefixes = ["dblink", "lo_", "pg_advisory_", "pg_try_advisory_", "pg_ls_", "pg_sleep", "pg_background_", "xp_", "pg_stat_reset", "brin_", "gin_clean", "pg_log_", "pg_replication_slot_", "pg_replication_origin_", "pg_copy_"];

    /// <summary>The words MySQL has of them: <c>USE db</c> and <c>KILL</c> (<c>USE INDEX (...)</c> after a table is an index hint, no statement).</summary>
    internal static readonly HashSet<string> SqlServerWordsMysql = Set("USE", "KILL");

    /// <summary>The server words of a dialect that has none (PostgreSQL, SQLite): nothing is refused for being a SQL Server statement.</summary>
    internal static readonly HashSet<string> NoWords = Set();

    /*
     * T-SQL, from the Microsoft list of reserved keywords and checked on a live SQL Server (Azure SQL Edge 15.0, 2026-12-27): a RESERVED word is never
     * accepted as an unquoted name (`SELECT 1 AS delete` and `SELECT t.delete` are syntax errors; a name that must be one is written `[delete]`, which the
     * lexer reads as a quoted name that never matches a keyword), and after a complete select item or table reference a reserved statement word starts the
     * next statement with no `;` (`SELECT 1 x COMMIT`, `SELECT 1 KILL 53`, `SELECT 1 SHUTDOWN`, `SELECT 1 DELETE ..t`, `SELECT 1 x USE master` all ran). So on
     * SQL Server (and when the dialect is not known) there is no name heuristic for these words: one at the top level after the first token makes the text a write.
     */

    /// <summary>Every reserved word of T-SQL (the Microsoft list), minus <c>DISK</c>, <c>DUMP</c> and <c>LOAD</c> (on the list, but a live SQL Server takes them as an alias).</summary>
    internal static readonly HashSet<string> SqlTsqlReservedWords = Set("ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AUTHORIZATION", "BACKUP", "BEGIN", "BETWEEN", "BREAK", "BROWSE", "BULK", "BY", "CASCADE", "CASE", "CHECK", "CHECKPOINT", "CLOSE", "CLUSTERED", "COALESCE", "COLLATE", "COLUMN", "COMMIT", "COMPUTE", "CONSTRAINT", "CONTAINS", "CONTAINSTABLE", "CONTINUE", "CONVERT", "CREATE", "CROSS", "CURRENT", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER", "CURSOR", "DATABASE", "DBCC", "DEALLOCATE", "DECLARE", "DEFAULT", "DELETE", "DENY", "DESC", "DISTINCT", "DISTRIBUTED", "DOUBLE", "DROP", "ELSE", "END", "ERRLVL", "ESCAPE", "EXCEPT", "EXEC", "EXECUTE", "EXISTS", "EXIT", "EXTERNAL", "FETCH", "FILE", "FILLFACTOR", "FOR", "FOREIGN", "FREETEXT", "FREETEXTTABLE", "FROM", "FULL", "FUNCTION", "GOTO", "GRANT", "GROUP", "HAVING", "HOLDLOCK", "IDENTITY", "IDENTITY_INSERT", "IDENTITYCOL", "IF", "IN", "INDEX", "INNER", "INSERT", "INTERSECT", "INTO", "IS", "JOIN", "KEY", "KILL", "LEFT", "LIKE", "LINENO", "MERGE", "NATIONAL", "NOCHECK", "NONCLUSTERED", "NOT", "NULL", "NULLIF", "OF", "OFF", "OFFSETS", "ON", "OPEN", "OPENDATASOURCE", "OPENQUERY", "OPENROWSET", "OPENXML", "OPTION", "OR", "ORDER", "OUTER", "OVER", "PERCENT", "PIVOT", "PLAN", "PRECISION", "PRIMARY", "PRINT", "PROC", "PROCEDURE", "PUBLIC", "RAISERROR", "READ", "READTEXT", "RECONFIGURE", "REFERENCES", "REPLICATION", "RESTORE", "RESTRICT", "RETURN", "REVERT", "REVOKE", "RIGHT", "ROLLBACK", "ROWCOUNT", "ROWGUIDCOL", "RULE", "SAVE", "SCHEMA", "SECURITYAUDIT", "SELECT", "SESSION_USER", "SET", "SETUSER", "SHUTDOWN", "SOME", "STATISTICS", "SYSTEM_USER", "TABLE", "TABLESAMPLE", "TEXTSIZE", "THEN", "TO", "TOP", "TRAN", "TRANSACTION", "TRIGGER", "TRUNCATE", "TRY_CONVERT", "TSEQUAL", "UNION", "UNIQUE", "UNPIVOT", "UPDATE", "UPDATETEXT", "USE", "USER", "VALUES", "VARYING", "VIEW", "WAITFOR", "WHEN", "WHERE", "WHILE", "WITH", "WRITETEXT");

    /// <summary>Reserved T-SQL words that write, change state or end a transaction: refused at ANY parenthesis depth after the first token (but see <c>TsqlReservedHit</c> for the hints and paging that use some of them).</summary>
    internal static readonly HashSet<string> SqlTsqlWriteWords = Set("INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "CREATE", "ALTER", "TRUNCATE", "GRANT", "REVOKE", "DENY", "SET", "INTO", "COMMIT", "ROLLBACK");

    /// <summary>Reserved T-SQL words that start a statement that is no write of data (<c>EXEC</c>, <c>KILL</c>, <c>SHUTDOWN</c>, <c>USE</c>, <c>WAITFOR</c>, <c>DBCC</c>, <c>BACKUP</c>, ...): refused at the top level after the first token.</summary>
    internal static readonly HashSet<string> SqlTsqlStatementStarts = Set("ADD", "BACKUP", "BULK", "CHECKPOINT", "CLOSE", "DBCC", "DEALLOCATE", "DECLARE", "EXEC", "EXECUTE", "KILL", "OPEN", "PRINT", "RAISERROR", "READTEXT", "RECONFIGURE", "RESTORE", "REVERT", "SAVE", "SETUSER", "SHUTDOWN", "UPDATETEXT", "USE", "WAITFOR", "WRITETEXT");

    /// <summary>Reserved T-SQL control-flow words: structure inside a block (<c>IF ... BEGIN ... END</c>), but a statement of its own after a read, so refused there at the top level (<c>FETCH</c> and <c>END</c> have their own grammar: see <c>TsqlReservedHit</c>).</summary>
    internal static readonly HashSet<string> SqlTsqlFlowReserved = Set("BEGIN", "BREAK", "CONTINUE", "ELSE", "END", "FETCH", "GOTO", "IF", "RETURN", "WHILE");

    /// <summary>The reserved statement words with no argument that matter on a read-only SQL Server: they do not run in a transaction or switch the session.</summary>
    internal static readonly HashSet<string> SqlTsqlServerStarts = Set("SHUTDOWN", "KILL", "DBCC", "RECONFIGURE", "BACKUP", "RESTORE", "USE", "WAITFOR", "CHECKPOINT", "REVERT", "SETUSER", "EXEC", "EXECUTE");

    /// <summary>
    /// T-SQL statement words that are NOT reserved (verified: <c>SELECT 1 AS disable</c> is a valid alias) and that begin a statement (Service Broker, triggers, errors;
    /// <c>COPY</c> and <c>RENAME</c> on Azure Synapse). SQL Server does not take them as the start of a statement after another without a <c>;</c> (verified in 17 positions),
    /// but a word the server may one day accept is not left to that: they stay a name only where the tokens around them cannot begin that statement
    /// (<c>StatementWordIsName</c>), else the text is a write.
    /// </summary>
    internal static readonly HashSet<string> SqlTsqlContextualWords = Set("DISABLE", "ENABLE", "RECEIVE", "SEND", "GET", "MOVE", "THROW", "COPY", "RENAME");

    /// <summary>Words after <c>EXEC</c> that show it is no procedure call (<c>SELECT execute FROM t</c>, <c>WHERE execute IN (...)</c>).</summary>
    internal static readonly HashSet<string> SqlNotACallNext = Set("FROM", "AS", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "UNION", "EXCEPT", "INTERSECT", "JOIN", "ON", "AND", "OR", "NOT", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "END", "WHEN", "THEN", "ELSE", "ASC", "DESC", "OFFSET", "FETCH", "FOR", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NULL", "USING", "OUTER", "NATURAL", "WINDOW", "RETURNING", "INTO", "VALUES", "SELECT", "SET", "OVER", "FILTER", "COLLATE", "ESCAPE", "REGEXP", "RLIKE", "SIMILAR", "ALL", "ANY", "SOME", "DISTINCT");

    /// <summary>The words before which a reserved word can only be an operand, never the start of a statement: an expression is waiting for its operand there (<c>SELECT use</c>, <c>ORDER BY kill</c>, <c>WHERE a AND lock = 1</c>, <c>FROM backup</c>). <c>ELSE</c> and <c>THEN</c> are not here: T-SQL runs a statement after them. A number or a string before the word (<c>SELECT 1 KILL 53</c>) cancels the rule.</summary>
    internal static readonly HashSet<string> SqlNameAfterWords = Set("SELECT", "DISTINCT", "ALL", "BY", "WHERE", "AND", "OR", "NOT", "ON", "HAVING", "WHEN", "CASE", "BETWEEN", "LIKE", "ILIKE", "IS", "FROM", "JOIN");

    /// <summary>The punctuation that, right before a word, makes it an operand: <c>a, backup</c>, <c>x = kill</c>, <c>[use]</c> read without brackets. (<c>(</c>, <c>;</c> and <c>*</c> are not here: a statement can start after the first two, and <c>*</c> may be a select list star.)</summary>
    internal static readonly HashSet<string> SqlNameAfterPunctuation = Set(",", "=", "<", ">", "+", "-", "/", "%", "|", "&", "^", "~", "!", "[");

    /// <summary>The punctuation after a word that shows it is an operand: <c>backup,</c>, <c>use)</c>, <c>kill = 1</c>, <c>lock.id</c>, <c>x::text</c>. (<c>;</c>, <c>(</c>, <c>*</c>, <c>@</c> and <c>#</c> are not here.)</summary>
    internal static readonly HashSet<string> SqlNameBeforePunctuation = Set(",", ")", "]", "}", "=", "<", ">", "+", "-", "/", "%", "|", "&", "^", "~", "!", ".", ":", "?");

    /// <summary>The words after a word that show it is an operand or an alias (<c>kill AS k</c>, <c>backup ASC</c>, <c>use AND</c>); <c>FROM</c> too, but not after <c>DELETE</c>.</summary>
    internal static readonly HashSet<string> SqlNameBeforeWords = Set("AS", "AND", "OR", "IS", "LIKE", "ILIKE", "BETWEEN", "ASC", "DESC", "THEN", "WHEN");

    /// <summary>
    /// The same lists for SQL Server (and an unknown dialect): <c>ILIKE</c> is a PostgreSQL operator, in T-SQL it is a plain name, so <c>SELECT 1 ilike DROP TABLE t</c>
    /// has an alias <c>ilike</c> and a <c>DROP</c> that starts a statement (verified). A word is an operator or an operand-before word here only when it is one in T-SQL.
    /// </summary>
    internal static readonly HashSet<string> SqlNameAfterWordsTsql = Set(SqlNameAfterWords.Where(w => w != "ILIKE"));

    internal static readonly HashSet<string> SqlNameBeforeWordsTsql = Set(SqlNameBeforeWords.Where(w => w != "ILIKE"));

    /// <summary><see cref="SqlNameBeforePunctuation"/> for SQL Server: <c>::</c> (a PostgreSQL cast) and <c>?</c> (a PostgreSQL operator, a MySQL placeholder) are no T-SQL operators.</summary>
    internal static readonly HashSet<string> SqlNameBeforePunctuationTsql = Set(SqlNameBeforePunctuation.Where(c => c != ":" && c != "?"));

    /// <summary>What follows a column called <c>execute</c>: an operator, a comma, a closing parenthesis, a dot, a semicolon.</summary>
    internal static readonly HashSet<string> SqlNotACallPunctuation = Set(",", ")", "]", "}", ";", ".", "=", "<", ">", "+", "-", "*", "/", "%", "|", "&", "^", "~", "!", ":", "?");

    /// <summary>Statements that run code or text the object checks cannot read: refused at the start of a statement on a restricted source.</summary>
    internal static readonly HashSet<string> SqlTextStatementWords = Set("DO", "CALL", "PREPARE", "DEALLOCATE");

    /// <summary>Functions whose arguments use FROM without naming a table (<c>EXTRACT(YEAR FROM day)</c>).</summary>
    internal static readonly HashSet<string> SqlFromFunctions = Set("EXTRACT", "SUBSTRING", "SUBSTR", "TRIM", "POSITION", "OVERLAY");

    /// <summary>Parts of a dotted name that are read (<c>server.database.schema.table</c> is four).</summary>
    internal const int MaxNameParts = 16;

    /// <summary>The words after which a table is named (<c>FROM</c>, <c>JOIN</c>, <c>STRAIGHT_JOIN</c>, <c>CROSS|OUTER APPLY</c>, <c>INTO</c>, <c>TABLE</c>): the object check reads the name that follows.</summary>
    internal static readonly HashSet<string> SqlObjectKeywords = Set("FROM", "JOIN", "STRAIGHT_JOIN", "APPLY", "INTO", "UPDATE", "TABLE");

    /// <summary>How deep parenthesised table lists nest (<c>FROM ((((a))))</c>) before the walk gives up and the object check refuses the query.</summary>
    internal const int MaxTableListLevels = 32;

    /// <summary>The word a parenthesis starts with when it holds a query, not a list of tables: <c>FROM (SELECT ...)</c>, <c>JOIN (VALUES ...)</c>.</summary>
    internal static readonly HashSet<string> SqlSubqueryStarts = Set("SELECT", "WITH", "VALUES", "TABLE");

    /// <summary>The statements whose <c>CASCADE</c> reaches objects they do not name (<c>TRUNCATE a CASCADE</c>, <c>DROP TABLE a CASCADE</c>, <c>ALTER TABLE a DROP COLUMN c CASCADE</c>).</summary>
    internal static readonly HashSet<string> SqlCascadeStatements = Set("TRUNCATE", "DROP", "ALTER", "REVOKE", "DENY");

    /// <summary>The words before a <c>CASCADE</c> that make it a foreign key action (<c>ON DELETE CASCADE</c>), which names no other table.</summary>
    internal static readonly HashSet<string> SqlActionBeforeCascade = Set("DELETE", "UPDATE");

    /// <summary>The words between <c>SELECT</c> and the select list that are modifiers, not names (<c>SELECT STRAIGHT_JOIN a</c>, MySQL).</summary>
    internal static readonly HashSet<string> SqlSelectModifiers = Set("SELECT", "DISTINCT", "ALL", "DISTINCTROW", "HIGH_PRIORITY", "SQL_CALC_FOUND_ROWS", "SQL_NO_CACHE", "SQL_CACHE", "SQL_SMALL_RESULT", "SQL_BIG_RESULT", "SQL_BUFFER_RESULT");

    /// <summary>Words after a table that are no alias: MySQL partition and index hints (<c>FROM t PARTITION (p0)</c>, <c>USE INDEX (i)</c>).</summary>
    internal static readonly HashSet<string> SqlAliasStopWords = Set("PARTITION", "USE", "FORCE", "IGNORE");

    /// <summary>Words that end a FROM or USING list at its own depth.</summary>
    internal static readonly HashSet<string> SqlListEndWords = Set("WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT", "WINDOW", "FETCH", "FOR", "RETURNING", "SELECT", "FROM", "QUALIFY", "OPTION", "INTO", "SET", "VALUES", "USING");

    /// <summary>Words after a leading EXPLAIN, DESCRIBE or DESC that do not name a table (<c>EXPLAIN ANALYZE SELECT …</c>).</summary>
    internal static readonly HashSet<string> SqlExplainWords = Set("SELECT", "WITH", "ANALYZE", "VERBOSE", "FORMAT", "EXTENDED", "PARTITIONS", "QUERY", "TABLE", "VALUES", "FOR", "INSERT", "UPDATE", "DELETE", "REPLACE", "MERGE");

    /// <summary>First words of a statement whose objects the walker models or that name none (transaction control, <c>SET</c>, control flow). Any other first word names a target nobody can tell.</summary>
    internal static readonly HashSet<string> SqlKnownStatementWords = Set("SELECT", "WITH", "VALUES", "TABLE", "EXPLAIN", "DESCRIBE", "DESC", "SHOW", "INSERT", "UPDATE", "DELETE", "MERGE", "REPLACE", "TRUNCATE", "COPY", "LOCK", "HANDLER", "VACUUM", "ANALYZE", "CLUSTER", "REINDEX", "GRANT", "REVOKE", "DENY", "DROP", "ALTER", "CREATE", "RENAME", "COMMENT", "BEGIN", "START", "COMMIT", "ROLLBACK", "END", "SAVEPOINT", "RELEASE", "ABORT", "SET", "DECLARE", "IF", "WHILE", "PRINT", "RETURN");

    /// <summary>Words that are no table name where a target stands (<c>DELETE FROM WHERE</c>, <c>COPY t TO</c>).</summary>
    internal static readonly HashSet<string> SqlNotATarget = Set("FROM", "WHERE", "SET", "VALUES", "SELECT", "USING", "JOIN", "ON", "TO", "AS", "WITH", "INTO", "OUTPUT", "DEFAULT", "CASCADE", "RESTRICT", "RESTART", "CONTINUE", "IDENTITY", "READ", "WRITE", "LOCAL", "LOW_PRIORITY");

    /// <summary>Verbs that start a statement: never read as a table name, so a list of targets ends at one (<c>DROP TABLE a, DROP TABLE b</c>).</summary>
    internal static readonly HashSet<string> SqlStatementVerbs = Set("SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "CREATE", "ALTER", "TRUNCATE", "GRANT", "REVOKE", "DENY", "EXEC", "EXECUTE", "CALL", "WITH", "VALUES", "SET", "USE", "DECLARE", "BEGIN", "COMMIT", "ROLLBACK", "COPY", "LOCK", "VACUUM");

    /// <summary>Words skipped between a write keyword and its table (<c>INSERT OR REPLACE INTO</c>, <c>DELETE FROM</c>, <c>TRUNCATE TABLE ONLY</c>).</summary>
    internal static readonly HashSet<string> SqlTargetModifiers = Set("FROM", "INTO", "TABLE", "TABLES", "ONLY", "OR", "REPLACE", "IGNORE", "ROLLBACK", "ABORT", "FAIL", "LOW_PRIORITY", "DELAYED", "HIGH_PRIORITY", "QUICK", "PERCENT", "IF", "NOT", "EXISTS");

    /// <summary>What <c>CREATE</c>/<c>ALTER</c>/<c>DROP</c> can be followed by: the kind of object. Only tables, views and indexes have a target the policy can check.</summary>
    internal static readonly HashSet<string> SqlDdlTypes = Set("TABLE", "VIEW", "INDEX", "SCHEMA", "DATABASE", "SEQUENCE", "FUNCTION", "PROCEDURE", "PROC", "TRIGGER", "EVENT", "RULE", "TYPE", "ROLE", "USER", "LOGIN", "EXTENSION", "DOMAIN", "TABLESPACE", "SERVER", "STATISTICS", "COLLATION", "SYNONYM", "ASSEMBLY", "CERTIFICATE", "LANGUAGE", "OPERATOR", "PACKAGE", "AGGREGATE", "POLICY", "PUBLICATION", "SUBSCRIPTION", "CAST");

    /// <summary>Words between <c>VACUUM</c>, <c>ANALYZE</c>, <c>CLUSTER</c> or <c>REINDEX</c> and the table they work on.</summary>
    internal static readonly HashSet<string> SqlMaintenanceOptions = Set("FULL", "FREEZE", "VERBOSE", "ANALYZE", "ANALYSE", "CONCURRENTLY", "TABLE", "ONLY");

    /// <summary>What can follow <c>GRANT</c>/<c>REVOKE</c>/<c>DENY</c>, so a column called <c>grant</c> is no statement.</summary>
    internal static readonly HashSet<string> SqlPrivilegeWords = Set("SELECT", "INSERT", "UPDATE", "DELETE", "ALL", "EXECUTE", "REFERENCES", "CONTROL", "ALTER", "CREATE", "USAGE", "TRUNCATE", "TRIGGER", "CONNECT", "TEMPORARY", "TEMP", "VIEW", "TAKE", "IMPERSONATE", "DROP", "INDEX", "GRANT", "FILE", "PROCESS", "RELOAD", "SHUTDOWN", "SUPER", "USER");

    /// <summary>What can follow <c>ON</c> of a grant without it being a table.</summary>
    internal static readonly HashSet<string> SqlGrantNotTable = Set("ALL", "SCHEMA", "DATABASE", "FUNCTION", "PROCEDURE", "SEQUENCE", "TYPE", "DOMAIN", "LANGUAGE", "FOREIGN", "LARGE", "TABLESPACE", "ROUTINE", "OBJECT", "ANY", "ASSEMBLY", "ROLE", "USER", "LOGIN", "SERVER", "CERTIFICATE");

    /// <summary>Words before a <c>UPDATE</c>/<c>DELETE</c> that show it is no statement (<c>FOR UPDATE</c>, <c>ON DELETE CASCADE</c>, <c>DO UPDATE SET</c>).</summary>
    internal static readonly HashSet<string> SqlActionBefore = Set("ON", "FOR", "DO", "KEY", "NO", "THEN");

    /// <summary>Clause words that end a table name and its alias (<c>WHERE</c>, <c>JOIN</c>, <c>ON</c>, <c>GROUP</c>, <c>WITH</c>, ...): never read as an alias or a table, and never taken for a column name by the mask scan.</summary>
    internal static readonly HashSet<string> SqlClauseWords = Set("WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "ON", "USING", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT", "WINDOW", "FETCH", "FOR", "NATURAL", "SET", "VALUES", "SELECT", "RETURNING", "TABLESAMPLE", "WITH");

    /// <summary>Words never taken for column names when checking masked columns.</summary>
    internal static readonly HashSet<string> SqlKeywords = Set(Concat(SqlReadStarts, SqlWriteWords, SqlObjectKeywords, SqlClauseWords), "COPY", "CALL", "EXEC", "EXECUTE", "AS", "DISTINCT", "ALL", "TOP", "BY", "AND", "OR", "NOT", "NULL", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "CASE", "WHEN", "THEN", "ELSE", "END", "ASC", "EXISTS", "ANY", "SOME", "TRUE", "FALSE", "ONLY", "LATERAL");

    /*
     * The clause, list-end and keyword lists above hold the words of every dialect. On SQL Server only a RESERVED word is never a name, so a word of these lists that
     * SQL Server does not reserve (`LIMIT`, `OFFSET`, `WINDOW`, `QUALIFY`, `RETURNING`, `USING`, `NATURAL`, `LOCK`, `COPY`, `SHOW`, `REPLACE`, `ILIKE`, `APPLY`, ...) IS a
     * name there, and treating it as a clause word hides what follows it: `FROM allowed limit, secret` is the table `allowed` with the alias `limit` and the table `secret`
     * (verified on SQL Server), `FROM limit` reads the table `limit`, and a masked column called `offset` is a column. The walkers read the tokens of the SQL Server reading
     * with these lists: the shared ones cut down to the reserved words.
     */
    private static HashSet<string> ReservedOnly(HashSet<string> words) => Set(words.Where(SqlTsqlReservedWords.Contains));

    /// <summary><see cref="SqlClauseWords"/> for SQL Server: the reserved ones.</summary>
    internal static readonly HashSet<string> SqlClauseWordsTsql = ReservedOnly(SqlClauseWords);

    /// <summary><see cref="SqlListEndWords"/> for SQL Server: the reserved ones.</summary>
    internal static readonly HashSet<string> SqlListEndWordsTsql = ReservedOnly(SqlListEndWords);

    /// <summary><see cref="SqlKeywords"/> (never taken for a column name by the mask scan) for SQL Server: the reserved words.</summary>
    internal static readonly HashSet<string> SqlKeywordsTsql = Set(SqlTsqlReservedWords.Concat(["TOP", "N"]));

    /// <summary><see cref="SqlNotATarget"/> for SQL Server: the reserved ones (a table may be called <c>output</c>, <c>restart</c>, <c>local</c>, <c>write</c>, <c>using</c>).</summary>
    internal static readonly HashSet<string> SqlNotATargetTsql = ReservedOnly(SqlNotATarget);

    /// <summary>The words after which <c>TABLE t</c> is a query (<c>SELECT * FROM t</c>) and not <c>CREATE TABLE</c>: a set operation's.</summary>
    internal static readonly HashSet<string> SqlStarAfterWords = Set("UNION", "INTERSECT", "EXCEPT", "MINUS", "ALL", "DISTINCT");

    /// <summary>What may come right before a masked column in the select list.</summary>
    internal static readonly HashSet<string> SelectItemBefore = Set("SELECT", "DISTINCT", "ALL", "TOP", ",");

    /// <summary>The set operations: a masked column in any branch is no plain select item, and a <c>*</c> in any branch is refused on a masked source.</summary>
    internal static readonly HashSet<string> SetOperations = Set("UNION", "EXCEPT", "INTERSECT", "MINUS");

    /// <summary>Statistics catalogs hold values of the columns they describe (the most common values and histogram bounds of a column), so a source that masks or drops a column refuses to read them: PostgreSQL <c>pg_stats</c>, <c>pg_statistic</c>, <c>pg_stats_ext</c>, <c>pg_stats_ext_exprs</c>, <c>pg_statistic_ext_data</c>; MySQL <c>information_schema.COLUMN_STATISTICS</c>; SQLite <c>sqlite_stat1</c> to <c>sqlite_stat4</c>; SQL Server <c>DBCC SHOW_STATISTICS</c> (the function <c>sys.dm_db_stats_histogram</c> is in <c>SQL_QUERY_TEXT_FUNCTIONS_MSSQL</c>).</summary>
    internal static readonly HashSet<string> SqlStatisticsCatalogs = Set("pg_stats", "pg_statistic", "pg_stats_ext", "pg_stats_ext_exprs", "pg_statistic_ext_data", "column_statistics", "sqlite_stat1", "sqlite_stat2", "sqlite_stat3", "sqlite_stat4");

    /// <summary>Words that, after <c>CREATE</c> or <c>ALTER</c> and their modifiers, make a statement a routine whose body runs to the end of the text.</summary>
    internal static readonly HashSet<string> SqlRoutineWords = Set("PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "EVENT", "PACKAGE", "RULE");

    /// <summary>Words after <c>CREATE</c> or <c>ALTER</c> that name something with no body of statements (the scan for a routine word stops there).</summary>
    internal static readonly HashSet<string> SqlNotRoutineWords = Set("TABLE", "VIEW", "INDEX", "DATABASE", "SCHEMA", "SEQUENCE", "TYPE", "ROLE", "USER", "LOGIN", "EXTENSION", "DOMAIN", "TABLESPACE", "SERVER", "STATISTICS", "COLLATION", "SYNONYM", "ASSEMBLY", "CERTIFICATE", "KEY", "LANGUAGE", "OPERATOR");

    /// <summary>What can follow <c>BEGIN</c> without it opening a block: a transaction start.</summary>
    internal static readonly HashSet<string> SqlBeginTransactionWords = Set("TRANSACTION", "TRAN", "WORK", "DEFERRED", "IMMEDIATE", "EXCLUSIVE", "ISOLATION", "READ", "DISTRIBUTED", "DEFERRABLE", "DIALOG", "CONVERSATION");

    /// <summary>Tokens read at the start of a statement to tell a routine (a modifier list is short).</summary>
    internal const int RoutineHeadTokens = 16;

    /// <summary>First words of a SQL Server statement that holds others (<c>IF c BEGIN a; b END</c>, <c>WHILE</c>, <c>DECLARE ...; ...</c>): its <c>;</c> do not end it.</summary>
    internal static readonly HashSet<string> SqlControlFlowWords = Set("IF", "WHILE", "DECLARE", "TRY");

    /// <summary>Words that make a statement an <c>other-write</c> wherever they stand in a piece that holds several statements (<c>COPY</c> and <c>CALL</c> only at the start of one).</summary>
    internal static readonly HashSet<string> SqlOtherWriteWords = Set("GRANT", "REVOKE", "DENY", "LOCK", "VACUUM", "ATTACH", "DETACH", "PRAGMA");

    /// <summary>Words that make a statement an <c>other-write</c> when they start one (<c>COPY</c>, <c>CALL</c>, <c>DO</c>, <c>PREPARE</c>): they run code or move data in ways no kind of write describes.</summary>
    internal static readonly HashSet<string> SqlOtherWriteStartWords = Set("COPY", "CALL", "DO", "PREPARE");

    /// <summary>Words at the top level that make the rows a write touches differ from <c>SELECT COUNT(*) ... WHERE</c>, or that end the statement before its text does (<c>WAITFOR</c>, a second query: <c>UNION</c>, <c>FETCH</c>, <c>FOR UPDATE</c>).</summary>
    internal static readonly HashSet<string> SqlEstimateRefused = Set("JOIN", "USING", "RETURNING", "OUTPUT", "LIMIT", "TOP", "OPTION", "UNION", "EXCEPT", "INTERSECT", "FOR", "FETCH", "WAITFOR");

    /// <summary>Words that start a statement. SQL Server runs a statement that follows another without a <c>;</c>, so one of these at the top level after the table (<c>DELETE FROM t WHERE id = 1 DROP TABLE u</c>) is a second statement.</summary>
    internal static readonly HashSet<string> SqlStatementStartWords = Set("SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "CREATE", "ALTER", "TRUNCATE", "EXEC", "EXECUTE", "CALL", "GRANT", "REVOKE", "USE", "SET", "DECLARE", "BEGIN", "COMMIT", "ROLLBACK", "GO", "WITH", "IF", "WHILE", "PRINT", "RETURN", "SHUTDOWN", "KILL", "DBCC", "RECONFIGURE", "BACKUP", "RESTORE", "THROW", "RAISERROR", "WAITFOR", "GOTO", "CHECKPOINT", "DENY", "OPEN", "CLOSE", "FETCH", "DEALLOCATE", "PREPARE", "HANDLER", "LOCK", "UNLOCK", "VACUUM", "ANALYZE", "REINDEX", "CLUSTER", "LISTEN", "NOTIFY", "COPY", "LOAD", "ATTACH", "DETACH", "PRAGMA", "SHOW", "DESCRIBE", "EXPLAIN", "SEND", "RECEIVE");

    /// <summary>The words that, right after a select item or a table reference, show that the word before them was its alias (<c>SELECT 1 open FROM t</c>, <c>FROM t move WHERE ...</c>): the clause or list that goes on after an alias.</summary>
    internal static readonly HashSet<string> SqlAfterAliasWords = Set("FROM", "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "ON", "OPTION", "FOR", "WINDOW", "OFFSET", "INTO", "AND", "OR", "WITH");

    /// <summary><see cref="SqlAfterAliasWords"/> for T-SQL: <c>OFFSET</c> and <c>WINDOW</c> are no reserved words there (<c>EXEC offset 5</c> calls a procedure), so they show nothing.</summary>
    internal static readonly HashSet<string> SqlAfterAliasWordsTsql = Set(SqlAfterAliasWords.Where(w => w != "OFFSET" && w != "WINDOW"));

    /// <summary>T-SQL statements that need no argument: after a read they are the statement, never an alias (<c>SELECT 1 SHUTDOWN</c>).</summary>
    internal static readonly HashSet<string> SqlCompleteAloneWords = Set("SHUTDOWN", "RECONFIGURE", "CHECKPOINT", "REVERT");

    /// <summary>Control-flow words a statement may start with: no write by themselves, the statements inside are judged by their own words.</summary>
    internal static readonly HashSet<string> SqlTsqlFlowWords = Set("IF", "ELSE", "WHILE", "BEGIN", "END", "TRY", "CATCH", "DECLARE", "SET", "BREAK", "CONTINUE", "RETURN", "GOTO");

    // ── Restricted sources: what the walker and the mask scan must account for ──

    /// <summary>
    /// The words of the clause and list-end lists that a dialect takes as a BARE table alias (<c>FROM t option</c>), verified on live servers (PostgreSQL 17, MySQL 8.4, SQLite 3, SQL Server / Azure SQL Edge 15, 2026-12-27)
    /// with <c>SELECT 1 FROM t &lt;word&gt;</c>: every other word of those lists is reserved there (a syntax error as an alias). The walker reads the tokens of each reading with the words of ITS dialect, so
    /// <c>FROM allowed option, secret</c> is two tables on PostgreSQL and SQLite. A word here ends a list only when what follows it is no <c>,</c>, <c>)</c>, <c>;</c>, end of text or clause.
    /// PostgreSQL: SET, VALUES, OPTION, QUALIFY. MySQL: FULL, OFFSET, RETURNING. SQLite: OFFSET, WINDOW, FETCH, FOR, TABLESAMPLE, WITH, QUALIFY, OPTION. SQL Server keeps its own reserved-only lists.
    /// </summary>
    internal static readonly Dictionary<DataExplorerDialect, HashSet<string>> SqlBareAliasWords = new()
    {
        [DataExplorerDialect.Postgres] = Set("SET", "VALUES", "OPTION", "QUALIFY"),
        [DataExplorerDialect.Mysql] = Set("FULL", "OFFSET", "RETURNING"),
        [DataExplorerDialect.Sqlite] = Set("OFFSET", "WINDOW", "FETCH", "FOR", "TABLESAMPLE", "WITH", "QUALIFY", "OPTION"),
    };

    /// <summary>The union of <see cref="SqlBareAliasWords"/>: a reading with no dialect of its own (the standard one) takes any of them as an alias where one fits.</summary>
    internal static readonly HashSet<string> SqlBareAliasWordsAny = Set(SqlBareAliasWords.Values.SelectMany(v => v));

    /// <summary>The clause words that may stand right after a table's alias (<c>FROM a option JOIN b</c>, <c>FROM a option WHERE ...</c>): with <c>,</c>, <c>)</c>, <c>;</c> and the end of the text they are what shows that the word before them was an alias.</summary>
    internal static readonly HashSet<string> SqlTableAliasFollowers = Set("JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "STRAIGHT_JOIN", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT", "WINDOW", "FETCH", "FOR", "ON", "USING");

    /// <summary>
    /// PostgreSQL functional notation: <c>&lt;row&gt;.&lt;name&gt;</c> is <c>&lt;name&gt;(&lt;row&gt;)</c> when <c>&lt;name&gt;</c> is no column of the row. These are the names of the functions of PostgreSQL 17 core (<c>pg_proc</c>: first argument
    /// <c>record</c>, <c>anyelement</c>, <c>"any"</c>, <c>anycompatible</c>, <c>anynonarray</c>, callable with one argument) that turn a whole row into text, JSON, an array or an aggregate. A DENY-LIST: user-defined and extension functions with a row
    /// argument are unknown (the README's "functions run code the checks cannot read" limit); a caller that is given the schema checks the name against the columns instead (see <c>knownColumns</c> of <c>MaskedColumnError</c>).
    /// </summary>
    internal static readonly HashSet<string> SqlRowFunctionsPostgres = Set("any_out", "any_value", "anycompatible_out", "anycompatiblenonarray_out", "anyelement_out", "anynonarray_out", "array_agg", "concat", "count", "cume_dist", "dense_rank", "hash_record", "json_agg", "json_agg_strict", "json_build_array", "json_build_object", "jsonb_agg", "jsonb_agg_strict", "jsonb_build_array", "jsonb_build_object", "mode", "num_nonnulls", "num_nulls", "percent_rank", "pg_collation_for", "pg_column_compression", "pg_column_size", "pg_column_toast_chunk_id", "pg_typeof", "quote_literal", "quote_nullable", "rank", "record_out", "record_send", "row_to_json", "to_json", "to_jsonb",
        // The hstore extension: `hstore(record)`
        "hstore");

    /// <summary>Table-valued functions that take a TABLE as an argument (the first one is a table name, not a value): the walker does not read their argument as a table, so on a source that restricts what may be read they are refused ("the checks cannot follow ..."): SQL Server full-text and change tracking.</summary>
    internal static readonly HashSet<string> SqlTableReferencingFunctions = Set("containstable", "freetexttable", "changetable", "semantickeyphrasetable", "semanticsimilaritytable", "semanticsimilaritydetailstable");

    /// <summary>Words after <c>IN</c> that are no table (SQLite's <c>x IN name</c> reads a table; MySQL <c>IN BOOLEAN MODE</c>, <c>IN NATURAL LANGUAGE MODE</c>, PostgreSQL <c>IN SHARE MODE</c>, <c>IN SCHEMA</c>, <c>IN ROLLUP</c>).</summary>
    internal static readonly HashSet<string> SqlInNotATable = Set("BOOLEAN", "NATURAL", "SHARE", "EXCLUSIVE", "ROW", "ACCESS", "SCHEMA", "ALL", "GROUP", "ROLLUP", "CUBE", "SELECT", "VALUES", "WITH", "TABLE", "ARRAY", "ANY", "SOME", "NULL", "TRUE", "FALSE", "NOT", "CASE", "EXISTS");

    /// <summary>The kind of write a statement's first word is (<c>MERGE</c> is told by its actions instead); anything else that is no read is other-write.</summary>
    internal static readonly Dictionary<string, DataExplorerStatementKind> SqlKindByWord = new(StringComparer.Ordinal)
    {
        ["INSERT"] = DataExplorerStatementKind.Insert,
        ["REPLACE"] = DataExplorerStatementKind.Insert,
        ["MERGE"] = DataExplorerStatementKind.Insert,
        ["UPSERT"] = DataExplorerStatementKind.Insert,
        ["UPDATE"] = DataExplorerStatementKind.Update,
        ["DELETE"] = DataExplorerStatementKind.Delete,
        ["TRUNCATE"] = DataExplorerStatementKind.Delete,
        ["CREATE"] = DataExplorerStatementKind.Ddl,
        ["ALTER"] = DataExplorerStatementKind.Ddl,
        ["DROP"] = DataExplorerStatementKind.Ddl,
        ["RENAME"] = DataExplorerStatementKind.Ddl,
    };
}

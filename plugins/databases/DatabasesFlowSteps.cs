using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Flows;

namespace Qodalis.Cli.Plugin.Databases;

/// <summary>
/// The flow step <c>databases.query</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the databases plugin does not reference flows): runs one statement on
/// a database of the plugin (its connection) with named parameters (<c>@name</c>, bound, never spliced into the text). One statement per call. Reads need
/// <c>databases:query</c> and run in a read-only transaction where the database has one (<see cref="RunReadOnlyAsync"/>); <c>write: true</c> needs <c>databases:migrate</c> besides.
/// </summary>
public sealed partial class DatabasesFlowSteps(Func<CliDatabases> databases) : IFlowStepProvider
{
    public const int DefaultMaxRows = 100;
    public const int MaxRows = 1000;

    [GeneratedRegex(@"^(select|with|show|describe|explain|values)\b", RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex ReadStart();

    [GeneratedRegex(@"\b(insert|update|delete|merge|drop|alter|create|truncate|grant|revoke|exec|execute|call|attach|detach|replace|vacuum|copy|lock|set|into)\b", RegexOptions.IgnoreCase | RegexOptions.ECMAScript)]
    private static partial Regex WriteWords();

    public string PluginId => "databases";

    public IEnumerable<FlowStepType> Steps => [Query];

    private FlowStepType Query => new()
    {
        Type = "databases.query",
        Title = "Query a database",
        Group = "Databases",
        Icon = "🗄️",
        Description = "Runs one SQL statement on a database of the databases plugin. Parameters are written @name in the SQL and bound from `parameters`. Read-only (a single SELECT-like statement, in a read-only transaction where the database has one) unless `write` is on.",
        Ports = ["out"],
        RequiredPermissions = [DatabasesPermissions.Query],
        Secrets = true,
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["connection"] = new JsonObject { ["type"] = "string", ["title"] = "Database", ["description"] = "The database (its name)", ["format"] = "database-connection" },
                ["sql"] = new JsonObject { ["type"] = "string", ["title"] = "SQL", ["format"] = "multiline", ["verbatim"] = true, ["description"] = "One statement; @name marks a parameter. Not a template: values go in `parameters`, never into the text" },
                ["parameters"] = new JsonObject { ["type"] = "object", ["title"] = "Parameters", ["description"] = "Values by name, bound to @name (templates are rendered first)" },
                ["maxRows"] = new JsonObject { ["type"] = "integer", ["title"] = "Most rows", ["description"] = $"Rows kept (default {DefaultMaxRows}, at most {MaxRows})", ["default"] = DefaultMaxRows },
                ["write"] = new JsonObject { ["type"] = "boolean", ["title"] = "Allow writing", ["description"] = "Run a statement that changes data; needs databases:migrate", ["default"] = false },
            },
            ["required"] = new JsonArray("connection", "sql"),
        },
        OutputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["rows"] = new JsonObject { ["type"] = "array" }, ["rowCount"] = new JsonObject { ["type"] = "integer" }, ["truncated"] = new JsonObject { ["type"] = "boolean" } },
        },
        Execute = ExecuteAsync,
    };

    /// <summary>The statement without comments and quoted text (their contents cannot hide a keyword or a second statement).</summary>
    private static string Bare(string sql)
    {
        var output = new StringBuilder();
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                output.Append(' ');
            }
            else if (c == '/' && next == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 1;
                output.Append(' ');
            }
            else if (c is '\'' or '"' or '`' or '[')
            {
                var close = c == '[' ? ']' : c;
                var j = i + 1;
                while (j < sql.Length && !(sql[j] == close && !(j + 1 < sql.Length && sql[j + 1] == close))) j += sql[j] == close ? 2 : 1;
                i = j;
                output.Append("''");
            }
            else output.Append(c);
        }
        return output.ToString();
    }

    private static string WithoutTrailingSemicolon(string text) => Regex.Replace(text.Trim(), @";\s*$", "");

    /// <summary>Why a statement is not a plain read, or null. A single SELECT-like statement only: no second statement, no writing keyword.</summary>
    public static string? NotReadOnly(string sql, string dialect) => NotReadOnly(sql);

    public static string? NotReadOnly(string sql)
    {
        var text = WithoutTrailingSemicolon(Bare(sql));
        if (text == "") return "the statement is empty";
        if (text.Contains(';')) return "only one statement is allowed";
        if (!ReadStart().IsMatch(text)) return "a read-only query starts with SELECT, WITH, SHOW, DESCRIBE, EXPLAIN or VALUES (set write: true for anything else)";
        // SET and INTO are the only words a read can contain by accident; they are refused all the same (SELECT ... INTO writes)
        var word = WriteWords().Match(text);
        return word.Success ? $"{word.Groups[1].Value.ToUpperInvariant()} is not allowed in a read-only query (set write: true)" : null;
    }

    /// <summary>The statement without a trailing <c>;</c>, or why it is more than one statement (a <c>;</c> outside quotes and comments).</summary>
    public static string? NotOneStatement(string sql)
    {
        var text = WithoutTrailingSemicolon(Bare(sql));
        if (text == "") return "the statement is empty";
        return text.Contains(';') ? "only one statement is allowed" : null;
    }

    /// <summary>
    /// Runs a read where the database itself refuses to write, as a second guard behind the keyword check: a read-only transaction on PostgreSQL (<c>BEGIN READ ONLY</c>) and
    /// MySQL (<c>START TRANSACTION READ ONLY</c>), <c>PRAGMA query_only</c> on SQLite (restored afterwards). SQL Server has no such mode: there the keyword check is the only
    /// guard (give the connection a login that can only read).
    /// </summary>
    public static async Task<List<Dictionary<string, object?>>> RunReadOnlyAsync(CliSqlSession session, string sql, object?[] values)
    {
        switch (session.Dialect)
        {
            case CliSqlDialects.Postgres:
            case CliSqlDialects.MySql:
                await session.ExecuteAsync(session.Dialect == CliSqlDialects.Postgres ? "BEGIN READ ONLY" : "START TRANSACTION READ ONLY");
                try
                {
                    return await session.QueryAsync(sql, values);
                }
                finally
                {
                    try
                    {
                        await session.ExecuteAsync("ROLLBACK");
                    }
                    catch (Exception)
                    {
                        // the connection is closed after the step either way
                    }
                }
            case CliSqlDialects.Sqlite:
            {
                var before = (await session.QueryAsync("PRAGMA query_only")).FirstOrDefault()?["query_only"];
                await session.ExecuteAsync("PRAGMA query_only = 1");
                try
                {
                    return await session.QueryAsync(sql, values);
                }
                finally
                {
                    try
                    {
                        await session.ExecuteAsync($"PRAGMA query_only = {(before != null && Convert.ToInt64(before, CultureInfo.InvariantCulture) != 0 ? 1 : 0)}");
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            default:
                return await session.QueryAsync(sql, values);
        }
    }

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b,
        byte or sbyte or short or ushort or int or uint or long => JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        ulong u => JsonValue.Create((double)u),
        float or double or decimal => JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        DateTime d => (d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime()).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToBase64String(bytes),
        Guid g => g.ToString(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var c = ctx.Config;
        var name = Text(c["connection"]);
        var db = databases().Database(name) ?? throw new FlowStepException("config_error", $"unknown database: {name}");
        var write = c["write"] is JsonValue w && w.TryGetValue<bool>(out var on) && on;
        if (write && !ctx.Caller.Can(DatabasesPermissions.Migrate)) throw new FlowStepException("permission_denied", $"writing needs {DatabasesPermissions.Migrate}");
        if (!ctx.Caller.Can(DatabasesPermissions.Query)) throw new FlowStepException("permission_denied", $"querying needs {DatabasesPermissions.Query}");
        var sql = Text(c["sql"]);
        var problem = write ? NotOneStatement(sql) : NotReadOnly(sql);
        if (problem != null) throw new FlowStepException("config_error", problem);
        var limit = DefaultMaxRows;
        if (c["maxRows"] != null)
        {
            if (!Qodalis.Cli.Expressions.FlowExpression.IsNumber(c["maxRows"], out var n) && !double.TryParse(Text(c["maxRows"]), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) n = double.NaN;
            if (double.IsNaN(n) || n != Math.Floor(n) || n < 1 || n > MaxRows) throw new FlowStepException("config_error", $"maxRows is from 1 to {MaxRows}");
            limit = (int)n;
        }
        var text = sql;
        var values = Array.Empty<object?>();
        if (c["parameters"] is JsonObject given && given.Count > 0)
        {
            var parameters = given.ToDictionary(p => p.Key, p => p.Value == null ? null : (object?)JsonSerializer.SerializeToElement(p.Value));
            try
            {
                var bound = DataExplorerParameterBinder.Bind(sql, parameters, SqlParameterStyle.Question);
                text = bound.Sql;
                values = [.. bound.Values];
            }
            catch (MissingParameterException ex)
            {
                throw new FlowStepException("config_error", ex.Message);
            }
        }
        try
        {
            var rows = await db.WithSessionAsync(session => write ? session.QueryAsync(text, values) : RunReadOnlyAsync(session, text, values), ct);
            var truncated = rows.Count > limit;
            var kept = new JsonArray();
            foreach (var row in truncated ? rows.Take(limit) : rows)
            {
                var item = new JsonObject();
                foreach (var (key, value) in row) item[key] = ToJson(value);
                kept.Add(item);
            }
            return FlowStepResult.Next("out", new JsonObject { ["rows"] = kept, ["rowCount"] = rows.Count, ["truncated"] = truncated });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
    }
}

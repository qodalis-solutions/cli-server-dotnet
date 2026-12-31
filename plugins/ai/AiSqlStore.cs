using System.Globalization;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The AI data in a database (PostgreSQL, MySQL, SQL Server, SQLite) through the databases plugin's connection: the tables <c>QdAiConversations</c>, <c>QdAiMessages</c>,
/// <c>QdAiApprovals</c>, <c>QdAiEvents</c> and <c>QdAiUsage</c>, created by the migration source <c>qd-ai</c>. The same tables, columns and JSON as the Node and Python
/// servers', so every server reads the others' rows. Dates are ISO 8601 UTC text, documents JSON text.
/// </summary>
public sealed class AiSqlStore : IAiStore
{
    /// <summary>The migration source of the ai tables.</summary>
    public const string MigrationSourceName = "qd-ai";

    /// <summary>Base names of the tables: the full name is the prefix (default <c>Qd</c>) + <c>Ai</c> + this.</summary>
    public static readonly string[] TableBases = ["Conversations", "Messages", "Approvals", "Events", "Usage"];

    private const int InsertAttempts = 5;
    private static readonly string[] Live = AiMemoryStore.Live;

    private readonly QdMigrationRunner _runner;
    private readonly QdTableNameOptions _tableOptions;
    private readonly SemaphoreSlim _readyLock = new(1, 1);
    private bool _ready;

    public AiSqlStore(QdMigrationRunner runner, QdTableNameOptions? tableOptions = null)
    {
        _runner = runner;
        _tableOptions = tableOptions ?? new QdTableNameOptions();
        Names = TableNames(_tableOptions);
        Schema = _tableOptions.Schema;
        MigrationSource = new QdCodeMigrationSource(MigrationSourceName, Migrations(Names, Schema));
        Conversations = new ConversationsImpl(this);
        Messages = new MessagesImpl(this);
        Approvals = new ApprovalsImpl(this);
        Events = new EventsImpl(this);
        Usage = new UsageImpl(this);
    }

    public string Kind => "sql";
    public IAiConversationStore Conversations { get; }
    public IAiMessageStore Messages { get; }
    public IAiApprovalStore Approvals { get; }
    public IAiEventStore Events { get; }
    public IAiUsageStore Usage { get; }

    public IReadOnlyDictionary<string, string> Names { get; }
    public string? Schema { get; }
    public IQdMigrationSource MigrationSource { get; }

    public static Dictionary<string, string> TableNames(QdTableNameOptions options) =>
        TableBases.ToDictionary(b => b, b => QdTableNames.Resolve("Ai" + b, options), StringComparer.Ordinal);

    // ---- the schema ---------------------------------------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, Dictionary<string, string>> Types = new()
    {
        ["postgres"] = new() { ["key"] = "varchar(64)", ["short"] = "varchar(64)", ["name"] = "varchar(200)", ["title"] = "varchar(1200)", ["long"] = "text", ["time"] = "varchar(30)", ["int"] = "integer", ["big"] = "bigint", ["float"] = "double precision" },
        ["mysql"] = new() { ["key"] = "varchar(64)", ["short"] = "varchar(64)", ["name"] = "varchar(200)", ["title"] = "varchar(1200)", ["long"] = "longtext", ["time"] = "varchar(30)", ["int"] = "int", ["big"] = "bigint", ["float"] = "double" },
        ["mssql"] = new() { ["key"] = "nvarchar(64)", ["short"] = "nvarchar(64)", ["name"] = "nvarchar(200)", ["title"] = "nvarchar(1200)", ["long"] = "nvarchar(max)", ["time"] = "varchar(30)", ["int"] = "int", ["big"] = "bigint", ["float"] = "float" },
        ["sqlite"] = new() { ["key"] = "TEXT", ["short"] = "TEXT", ["name"] = "TEXT", ["title"] = "TEXT", ["long"] = "TEXT", ["time"] = "TEXT", ["int"] = "INTEGER", ["big"] = "INTEGER", ["float"] = "REAL" },
    };

    private static IReadOnlyList<QdMigration> Migrations(IReadOnlyDictionary<string, string> names, string? schema) =>
    [
        new QdMigration
        {
            Id = "1",
            Name = "ai tables",
            Up = QdMigrationStep.FromCode(db => CreateTablesAsync(db, names, schema)),
            Down = QdMigrationStep.FromCode(async db =>
            {
                foreach (var b in TableBases.Reverse())
                    if (await QdSqlSchema.TableExistsAsync(db, names[b], schema))
                        await db.ExecuteAsync($"DROP TABLE {QdSqlSchema.QuoteTable(db.Dialect, names[b], schema)}");
            }),
        },
    ];

    private static async Task CreateTablesAsync(QdSqlSession db, IReadOnlyDictionary<string, string> names, string? schema)
    {
        var d = db.Dialect;
        var t = Types[d];
        string Q(string n) => QdSqlSchema.QuoteIdent(d, n);
        string Col(string name, string kind, bool nullable = false) => $"{Q(name)} {t[kind]} {(nullable ? "NULL" : "NOT NULL")}";

        // A table and its indexes one by one: a run that stopped halfway is completed by the next
        async Task Create(string baseName, string[] columns, string[] primaryKey, params (string Name, string[] On)[] indexes)
        {
            var table = names[baseName];
            if (!await QdSqlSchema.TableExistsAsync(db, table, schema))
            {
                var pk = $"CONSTRAINT {Q("PK_" + table)} PRIMARY KEY ({string.Join(", ", primaryKey.Select(Q))})";
                await db.ExecuteAsync($"CREATE TABLE {QdSqlSchema.QuoteTable(d, table, schema)} ({string.Join(", ", columns.Append(pk))})");
            }
            foreach (var (name, on) in indexes)
            {
                var index = $"IX_{table}_{name}";
                if (!await QdSqlSchema.IndexExistsAsync(db, table, index, schema))
                    await db.ExecuteAsync($"CREATE INDEX {Q(index)} ON {QdSqlSchema.QuoteTable(d, table, schema)} ({string.Join(", ", on.Select(Q))})");
            }
        }

        await Create("Conversations",
        [
            Col("Id", "key"), Col("UserId", "key"), Col("UserName", "name"), Col("Title", "title"), Col("Status", "short"), Col("Auth", "long"), Col("OwnerId", "key", true), Col("LeaseUntil", "time", true),
            Col("ProviderType", "short"), Col("Model", "name"), Col("Grants", "long"), Col("LoadedTools", "long"), Col("Summary", "long", true), Col("SummaryUpTo", "int", true), Col("LastSeq", "int"),
            Col("InputTokens", "big"), Col("OutputTokens", "big"), Col("CacheReadTokens", "big"), Col("CacheWriteTokens", "big"), Col("CreatedAt", "time"), Col("UpdatedAt", "time"),
        ], ["Id"], ("UserId_UpdatedAt", ["UserId", "UpdatedAt"]), ("Status_LeaseUntil", ["Status", "LeaseUntil"]), ("UpdatedAt", ["UpdatedAt"]));
        await Create("Messages",
        [
            Col("ConversationId", "key"), Col("Position", "int"), Col("Id", "key"), Col("Role", "short"), Col("Parts", "long"), Col("Result", "long", true), Col("ProviderData", "long", true),
            Col("Context", "long", true), Col("CreatedAt", "time"),
        ], ["ConversationId", "Position"], ("Id", ["Id"]));
        await Create("Approvals",
        [
            Col("Id", "key"), Col("ConversationId", "key"), Col("CallId", "name"), Col("Tool", "name"), Col("Args", "long"), Col("ArgsHash", "short"), Col("Class", "short"), Col("Preview", "long", true),
            Col("Status", "short"), Col("Scope", "short", true), Col("Reason", "long", true), Col("DecidedBy", "key", true), Col("DecidedAt", "time", true), Col("CreatedAt", "time"),
        ], ["Id"], ("ConversationId_Status", ["ConversationId", "Status"]));
        await Create("Events",
            [Col("ConversationId", "key"), Col("Seq", "int"), Col("Type", "short"), Col("Data", "long"), Col("At", "time")], ["ConversationId", "Seq"], ("At", ["At"]));
        await Create("Usage",
        [
            Col("Id", "key"), Col("UserId", "key"), Col("ConversationId", "key", true), Col("Purpose", "short"), Col("ProviderType", "short"), Col("Model", "name"), Col("Input", "big"), Col("Output", "big"),
            Col("CacheRead", "big"), Col("CacheWrite", "big"), Col("Billable", "big"), Col("Cost", "float", true), Col("Day", "short"), Col("At", "time"),
        ], ["Id"], ("UserId_At", ["UserId", "At"]), ("At", ["At"]));
    }

    /// <summary>Applies the migration source <c>qd-ai</c> (the databases plugin may have applied it already).</summary>
    public async Task ReadyAsync()
    {
        if (_ready) return;
        await _readyLock.WaitAsync();
        try
        {
            if (_ready) return;
            _runner.AddSource(MigrationSource);
            for (var attempt = 1; ; attempt++)
            {
                var run = await _runner.UpAsync(new QdMigrationRunOptions { Trigger = "startup", Wait = true });
                if (run.Status != "failed")
                {
                    _ready = true;
                    return;
                }
                // SQL Server may pick one of several starting copies as the victim of a deadlock; the steps are idempotent, so the run is repeated
                if (attempt >= InsertAttempts || !(run.Error ?? "").Contains("deadlock", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"ai schema: {run.Error}");
                await Task.Delay(200 * attempt);
            }
        }
        finally
        {
            _readyLock.Release();
        }
    }

    // ---- running statements -------------------------------------------------------------------------------------------------------------------------

    private sealed class Ctx(QdSqlSession db, IReadOnlyDictionary<string, string> names, string? schema)
    {
        public QdSqlSession Db { get; } = db;
        public string T(string baseName) => QdSqlSchema.QuoteTable(Db.Dialect, names[baseName], schema);
        public string Q(string name) => QdSqlSchema.QuoteIdent(Db.Dialect, name);
    }

    private async Task<TResult> SessionAsync<TResult>(Func<Ctx, Task<TResult>> work)
    {
        await ReadyAsync();
        return await _runner.WithSessionAsync(db => work(new Ctx(db, Names, Schema)));
    }

    private static string Begin(string dialect) => dialect switch { "sqlite" => "BEGIN IMMEDIATE", "mysql" => "START TRANSACTION", "mssql" => "BEGIN TRANSACTION", _ => "BEGIN" };

    private Task<TResult> TxAsync<TResult>(Func<Ctx, Task<TResult>> work) =>
        SessionAsync(async c =>
        {
            await c.Db.ExecuteAsync(Begin(c.Db.Dialect));
            try
            {
                var result = await work(c);
                await c.Db.ExecuteAsync("COMMIT");
                return result;
            }
            catch
            {
                try { await c.Db.ExecuteAsync("ROLLBACK"); }
                catch { /* the original error wins */ }
                throw;
            }
        });

    /// <summary>A write that takes the next number of a sequence: two writers that took the same one meet in the key, and the loser takes the next.</summary>
    private async Task<TResult> NumberedAsync<TResult>(Func<Ctx, Task<TResult>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TxAsync(work);
            }
            catch (Exception e) when (attempt < InsertAttempts && AiDbErrors.IsUniqueViolation(e))
            {
            }
        }
    }

    private static string? S(object? v) => v is null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
    private static long N(object? v) => v is null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    private static string? Text(JsonNode? v) => v is null ? null : AiJson.Text(v);
    private static string Marks(int n) => string.Join(", ", Enumerable.Repeat("?", n));

    private static string LikeEscape(string value) => string.Concat(value.Select(c => c is '!' or '%' or '_' or '[' ? "!" + c : c.ToString()));

    private static (string Sql, object?[] Params) Paging(string dialect, QdPageRequest paging) =>
        dialect == "mssql" ? (" OFFSET ? ROWS FETCH NEXT ? ROWS ONLY", [paging.Skip, paging.Take]) : (" LIMIT ? OFFSET ?", [paging.Take, paging.Skip]);

    /// <summary>A row lock for a statement that reads before it writes (SQLite serializes writers): the hint and the suffix.</summary>
    private static (string Hint, string Suffix) Lock(string dialect) =>
        (dialect == "mssql" ? " WITH (UPDLOCK, HOLDLOCK)" : "", dialect is "postgres" or "mysql" ? " FOR UPDATE" : "");

    private static IEnumerable<List<string>> Chunks(IReadOnlyList<string> items, int size = 400)
    {
        for (var i = 0; i < items.Count; i += size) yield return [.. items.Skip(i).Take(size)];
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    // ---- conversations ------------------------------------------------------------------------------------------------------------------------------

    private static AiConversation ToConversation(Dictionary<string, object?> r) => new()
    {
        Id = S(r["Id"])!,
        UserId = S(r["UserId"])!,
        UserName = S(r["UserName"])!,
        Title = S(r["Title"])!,
        Status = S(r["Status"])!,
        Auth = AiJson.Parse(S(r["Auth"]), new JsonObject()) as JsonObject ?? [],
        OwnerId = S(r["OwnerId"]),
        LeaseUntil = S(r["LeaseUntil"]),
        ProviderType = S(r["ProviderType"])!,
        Model = S(r["Model"])!,
        Grants = AiJson.Parse<List<string>>(S(r["Grants"])) ?? [],
        LoadedTools = AiJson.Parse<List<string>>(S(r["LoadedTools"])) ?? [],
        Summary = S(r["Summary"]),
        SummaryUpTo = r["SummaryUpTo"] is null ? null : (int)N(r["SummaryUpTo"]),
        LastSeq = (int)N(r["LastSeq"]),
        Tokens = new AiUsage { Input = N(r["InputTokens"]), Output = N(r["OutputTokens"]), CacheRead = N(r["CacheReadTokens"]), CacheWrite = N(r["CacheWriteTokens"]) },
        CreatedAt = S(r["CreatedAt"])!,
        UpdatedAt = S(r["UpdatedAt"])!,
    };

    private static List<(string Column, object? Value)> PatchFields(AiConversationPatch p)
    {
        var f = new List<(string, object?)>();
        if (p.UserName.IsSet) f.Add(("UserName", p.UserName.Value));
        if (p.Title.IsSet) f.Add(("Title", p.Title.Value));
        if (p.Status.IsSet) f.Add(("Status", p.Status.Value));
        if (p.Auth.IsSet) f.Add(("Auth", Text(p.Auth.Value)));
        if (p.OwnerId.IsSet) f.Add(("OwnerId", p.OwnerId.Value));
        if (p.LeaseUntil.IsSet) f.Add(("LeaseUntil", p.LeaseUntil.Value));
        if (p.ProviderType.IsSet) f.Add(("ProviderType", p.ProviderType.Value));
        if (p.Model.IsSet) f.Add(("Model", p.Model.Value));
        if (p.Grants.IsSet) f.Add(("Grants", AiJson.Serialize(p.Grants.Value)));
        if (p.LoadedTools.IsSet) f.Add(("LoadedTools", AiJson.Serialize(p.LoadedTools.Value)));
        if (p.Summary.IsSet) f.Add(("Summary", p.Summary.Value));
        if (p.SummaryUpTo.IsSet) f.Add(("SummaryUpTo", p.SummaryUpTo.Value));
        if (p.Tokens.IsSet)
        {
            f.Add(("InputTokens", p.Tokens.Value.Input));
            f.Add(("OutputTokens", p.Tokens.Value.Output));
            f.Add(("CacheReadTokens", p.Tokens.Value.CacheRead));
            f.Add(("CacheWriteTokens", p.Tokens.Value.CacheWrite));
        }
        if (p.UpdatedAt.IsSet) f.Add(("UpdatedAt", p.UpdatedAt.Value));
        return f;
    }

    private static async Task RemoveConversationsAsync(Ctx c, IReadOnlyList<string> ids)
    {
        foreach (var part in Chunks(ids))
        {
            foreach (var b in new[] { "Messages", "Approvals", "Events" })
                await c.Db.ExecuteAsync($"DELETE FROM {c.T(b)} WHERE {c.Q("ConversationId")} IN ({Marks(part.Count)})", [.. part]);
            await c.Db.ExecuteAsync($"DELETE FROM {c.T("Conversations")} WHERE {c.Q("Id")} IN ({Marks(part.Count)})", [.. part]);
        }
    }

    private sealed class ConversationsImpl(AiSqlStore s) : IAiConversationStore
    {
        public Task CreateAsync(AiConversation c) =>
            s.TxAsync<int>(async x =>
            {
                var fields = new List<(string Column, object? Value)>
                {
                    ("Id", c.Id), ("UserId", c.UserId), ("UserName", c.UserName), ("Title", c.Title), ("Status", c.Status), ("Auth", AiJson.Text(c.Auth)), ("OwnerId", c.OwnerId), ("LeaseUntil", c.LeaseUntil),
                    ("ProviderType", c.ProviderType), ("Model", c.Model), ("Grants", AiJson.Serialize(c.Grants)), ("LoadedTools", AiJson.Serialize(c.LoadedTools)), ("Summary", c.Summary),
                    ("SummaryUpTo", c.SummaryUpTo), ("LastSeq", c.LastSeq), ("InputTokens", c.Tokens.Input), ("OutputTokens", c.Tokens.Output), ("CacheReadTokens", c.Tokens.CacheRead),
                    ("CacheWriteTokens", c.Tokens.CacheWrite), ("CreatedAt", c.CreatedAt), ("UpdatedAt", c.UpdatedAt),
                };
                return await x.Db.ExecuteAsync($"INSERT INTO {x.T("Conversations")} ({string.Join(", ", fields.Select(f => x.Q(f.Column)))}) VALUES ({Marks(fields.Count)})", [.. fields.Select(f => f.Value)]);
            });

        public Task<AiConversation?> GetAsync(string id) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Conversations")} WHERE {c.Q("Id")} = ?", id);
                return rows.Count > 0 ? ToConversation(rows[0]) : null;
            });

        public Task<bool> UpdateAsync(string id, AiConversationPatch patch, AiExpect? expect = null) =>
            s.TxAsync(async c =>
            {
                var (hint, suffix) = Lock(c.Db.Dialect);
                // Read under a lock with the expectation: a status or an owner changed meanwhile writes nothing
                var rows = await c.Db.QueryAsync($"SELECT {c.Q("Status")}, {c.Q("OwnerId")} FROM {c.T("Conversations")}{hint} WHERE {c.Q("Id")} = ?{suffix}", id);
                if (rows.Count == 0) return false;
                if (expect?.Status is not null && S(rows[0]["Status"]) != expect.Status) return false;
                if (expect is not null && expect.OwnerId.IsSet && S(rows[0]["OwnerId"]) != expect.OwnerId.Value) return false;
                var fields = PatchFields(patch);
                if (fields.Count > 0)
                    await c.Db.ExecuteAsync($"UPDATE {c.T("Conversations")} SET {string.Join(", ", fields.Select(f => $"{c.Q(f.Column)} = ?"))} WHERE {c.Q("Id")} = ?", [.. fields.Select(f => f.Value), id]);
                return true;
            });

        public Task<AiPage<AiConversation>> ListAsync(string userId, QdPageRequest paging, string? q = null) =>
            s.SessionAsync(async c =>
            {
                var needle = (q ?? "").Trim().ToLowerInvariant();
                var where = $"{c.Q("UserId")} = ?" + (needle.Length > 0 ? $" AND LOWER({c.Q("Title")}) LIKE ? ESCAPE '!'" : "");
                object?[] args = needle.Length > 0 ? [userId, $"%{LikeEscape(needle)}%"] : [userId];
                var total = N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM {c.T("Conversations")} WHERE {where}", args))[0]["n"]);
                var (pageSql, pageArgs) = Paging(c.Db.Dialect, paging);
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Conversations")} WHERE {where} ORDER BY {c.Q("UpdatedAt")} DESC, {c.Q("Id")} DESC{pageSql}", [.. args, .. pageArgs]);
                return new AiPage<AiConversation>([.. rows.Select(ToConversation)], (int)total);
            });

        public Task<bool> DeleteAsync(string id) =>
            s.TxAsync(async c =>
            {
                var exists = (await c.Db.QueryAsync($"SELECT {c.Q("Id")} FROM {c.T("Conversations")} WHERE {c.Q("Id")} = ?", id)).Count > 0;
                if (exists) await RemoveConversationsAsync(c, [id]);
                return exists;
            });

        public Task<IReadOnlyList<AiConversation>> TakeOverCandidatesAsync(string now) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync(
                    $"SELECT * FROM {c.T("Conversations")} WHERE {c.Q("Status")} IN ('running', 'restarting') AND {c.Q("LeaseUntil")} < ? ORDER BY {c.Q("LeaseUntil")}, {c.Q("Id")}", now);
                return (IReadOnlyList<AiConversation>)[.. rows.Select(ToConversation)];
            });

        public Task<int> DeleteOlderThanAsync(string before) =>
            s.TxAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT {c.Q("Id")} FROM {c.T("Conversations")} WHERE {c.Q("Status")} NOT IN ({Marks(Live.Length)}) AND {c.Q("UpdatedAt")} < ?", [.. Live, before]);
                var ids = rows.Select(r => S(r["Id"])!).ToList();
                await RemoveConversationsAsync(c, ids);
                return ids.Count;
            });

        public Task<IReadOnlyDictionary<string, string>> LatestUserNamesAsync(IReadOnlyList<string> userIds) =>
            s.SessionAsync(async c =>
            {
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                if (userIds.Count == 0) return (IReadOnlyDictionary<string, string>)names;
                var rows = await c.Db.QueryAsync(
                    $"SELECT {c.Q("UserId")}, {c.Q("UserName")} FROM {c.T("Conversations")} WHERE {c.Q("UserId")} IN ({Marks(userIds.Count)}) ORDER BY {c.Q("UpdatedAt")} DESC, {c.Q("Id")} DESC", [.. userIds]);
                foreach (var r in rows)
                {
                    var id = S(r["UserId"])!;
                    if (!names.ContainsKey(id) && S(r["UserName"]) is { Length: > 0 } name) names[id] = name;
                }
                return names;
            });

        public Task<int> DeleteForUserAsync(string userId) =>
            s.TxAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT {c.Q("Id")} FROM {c.T("Conversations")} WHERE {c.Q("UserId")} = ?", userId);
                var ids = rows.Select(r => S(r["Id"])!).ToList();
                await RemoveConversationsAsync(c, ids);
                return ids.Count;
            });
    }

    // ---- messages -----------------------------------------------------------------------------------------------------------------------------------

    private static AiStoredMessage ToMessage(Dictionary<string, object?> r) => new()
    {
        Id = S(r["Id"])!,
        ConversationId = S(r["ConversationId"])!,
        Index = (int)N(r["Position"]),
        Role = S(r["Role"])!,
        Parts = (AiJson.Parse(S(r["Parts"]), new JsonArray()) as JsonArray ?? []).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList(),
        Result = AiJson.Parse<AiToolResult>(S(r["Result"])),
        ProviderData = AiJson.Parse<AiProviderData>(S(r["ProviderData"])),
        Context = AiJson.Parse(S(r["Context"])),
        CreatedAt = S(r["CreatedAt"])!,
    };

    private sealed class MessagesImpl(AiSqlStore s) : IAiMessageStore
    {
        public Task<AiStoredMessage> AppendAsync(AiStoredMessage message) =>
            s.NumberedAsync(async c =>
            {
                var top = (await c.Db.QueryAsync($"SELECT MAX({c.Q("Position")}) AS p FROM {c.T("Messages")} WHERE {c.Q("ConversationId")} = ?", message.ConversationId))[0]["p"];
                var index = top is null ? 0 : (int)N(top) + 1;
                string[] columns = ["ConversationId", "Position", "Id", "Role", "Parts", "Result", "ProviderData", "Context", "CreatedAt"];
                await c.Db.ExecuteAsync($"INSERT INTO {c.T("Messages")} ({string.Join(", ", columns.Select(c.Q))}) VALUES ({Marks(9)})",
                    message.ConversationId, index, message.Id, message.Role, AiJson.Serialize(message.Parts), message.Result is null ? null : AiJson.Serialize(message.Result),
                    message.ProviderData is null ? null : AiJson.Serialize(message.ProviderData), Text(message.Context), message.CreatedAt);
                var stored = AiJson.Clone(message);
                stored.Index = index;
                return stored;
            });

        public Task<AiPage<AiStoredMessage>> ListAsync(string conversationId, QdPageRequest paging) =>
            s.SessionAsync(async c =>
            {
                var total = N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM {c.T("Messages")} WHERE {c.Q("ConversationId")} = ?", conversationId))[0]["n"]);
                var (pageSql, pageArgs) = Paging(c.Db.Dialect, paging);
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Messages")} WHERE {c.Q("ConversationId")} = ? ORDER BY {c.Q("Position")}{pageSql}", [conversationId, .. pageArgs]);
                return new AiPage<AiStoredMessage>([.. rows.Select(ToMessage)], (int)total);
            });

        public Task<IReadOnlyList<AiStoredMessage>> AllAsync(string conversationId) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Messages")} WHERE {c.Q("ConversationId")} = ? ORDER BY {c.Q("Position")}", conversationId);
                return (IReadOnlyList<AiStoredMessage>)[.. rows.Select(ToMessage)];
            });
    }

    // ---- approvals ----------------------------------------------------------------------------------------------------------------------------------

    private static AiApproval ToApproval(Dictionary<string, object?> r) => new()
    {
        Id = S(r["Id"])!,
        ConversationId = S(r["ConversationId"])!,
        CallId = S(r["CallId"])!,
        Tool = S(r["Tool"])!,
        Args = AiJson.Parse(S(r["Args"]), new JsonObject()) as JsonObject ?? [],
        ArgsHash = S(r["ArgsHash"])!,
        Class = S(r["Class"])!,
        Preview = AiJson.Parse(S(r["Preview"])),
        Status = S(r["Status"])!,
        Scope = S(r["Scope"]),
        Reason = S(r["Reason"]),
        DecidedBy = S(r["DecidedBy"]),
        DecidedAt = S(r["DecidedAt"]),
    };

    private sealed class ApprovalsImpl(AiSqlStore s) : IAiApprovalStore
    {
        public Task CreateAsync(AiApproval a) =>
            s.TxAsync(async c =>
            {
                string[] columns = ["Id", "ConversationId", "CallId", "Tool", "Args", "ArgsHash", "Class", "Preview", "Status", "Scope", "Reason", "DecidedBy", "DecidedAt", "CreatedAt"];
                return await c.Db.ExecuteAsync($"INSERT INTO {c.T("Approvals")} ({string.Join(", ", columns.Select(c.Q))}) VALUES ({Marks(columns.Length)})",
                    a.Id, a.ConversationId, a.CallId, a.Tool, AiJson.Text(a.Args), a.ArgsHash, a.Class, Text(a.Preview), a.Status, a.Scope, a.Reason, a.DecidedBy, a.DecidedAt, Now());
            });

        public Task<AiApproval?> GetAsync(string id) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Approvals")} WHERE {c.Q("Id")} = ?", id);
                return rows.Count > 0 ? ToApproval(rows[0]) : null;
            });

        public Task<bool> DecideAsync(string id, AiDecision d) =>
            s.TxAsync(async c =>
            {
                var (hint, suffix) = Lock(c.Db.Dialect);
                // Read under a lock with the condition: of two decisions only the first finds the approval pending
                var rows = await c.Db.QueryAsync($"SELECT {c.Q("Id")} FROM {c.T("Approvals")}{hint} WHERE {c.Q("Id")} = ? AND {c.Q("Status")} = 'pending'{suffix}", id);
                if (rows.Count == 0) return false;
                var fields = new List<(string, object?)> { ("Status", d.Status), ("DecidedBy", d.DecidedBy), ("DecidedAt", d.DecidedAt) };
                if (d.Scope is not null) fields.Add(("Scope", d.Scope));
                if (d.Reason is not null) fields.Add(("Reason", d.Reason));
                if (d.Args is not null) fields.Add(("Args", AiJson.Text(d.Args)));
                if (d.ArgsHash is not null) fields.Add(("ArgsHash", d.ArgsHash));
                if (d.Class is not null) fields.Add(("Class", d.Class));
                await c.Db.ExecuteAsync($"UPDATE {c.T("Approvals")} SET {string.Join(", ", fields.Select(f => $"{c.Q(f.Item1)} = ?"))} WHERE {c.Q("Id")} = ? AND {c.Q("Status")} = 'pending'", [.. fields.Select(f => f.Item2), id]);
                return true;
            });

        public Task<IReadOnlyList<AiApproval>> PendingAsync(string conversationId) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Approvals")} WHERE {c.Q("ConversationId")} = ? AND {c.Q("Status")} = 'pending' ORDER BY {c.Q("CreatedAt")}, {c.Q("Id")}", conversationId);
                return (IReadOnlyList<AiApproval>)[.. rows.Select(ToApproval)];
            });

        public Task<IReadOnlyList<AiApproval>> ListAsync(string conversationId) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Approvals")} WHERE {c.Q("ConversationId")} = ? ORDER BY {c.Q("CreatedAt")}, {c.Q("Id")}", conversationId);
                return (IReadOnlyList<AiApproval>)[.. rows.Select(ToApproval)];
            });

        public Task<int> ExpireApprovedAsync(string conversationId, IReadOnlyList<string> callIds) =>
            callIds.Count == 0 ? Task.FromResult(0) : s.TxAsync(async c =>
            {
                var where = $"{c.Q("ConversationId")} = ? AND {c.Q("Status")} = 'approved' AND {c.Q("CallId")} IN ({Marks(callIds.Count)})";
                object?[] args = [conversationId, .. callIds];
                var count = (int)N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM {c.T("Approvals")} WHERE {where}", args))[0]["n"]);
                if (count > 0) await c.Db.ExecuteAsync($"UPDATE {c.T("Approvals")} SET {c.Q("Status")} = 'expired' WHERE {where}", args);
                return count;
            });

        public Task<int> ExpireAsync(string conversationId) =>
            s.TxAsync(async c =>
            {
                var where = $"{c.Q("ConversationId")} = ? AND {c.Q("Status")} = 'pending'";
                var count = (int)N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM {c.T("Approvals")} WHERE {where}", conversationId))[0]["n"]);
                if (count > 0) await c.Db.ExecuteAsync($"UPDATE {c.T("Approvals")} SET {c.Q("Status")} = 'expired' WHERE {where}", conversationId);
                return count;
            });
    }

    // ---- events -------------------------------------------------------------------------------------------------------------------------------------

    private sealed class EventsImpl(AiSqlStore s) : IAiEventStore
    {
        public Task<int> AppendAsync(string conversationId, string type, JsonNode? data) =>
            s.NumberedAsync(async c =>
            {
                var (hint, suffix) = Lock(c.Db.Dialect);
                // The conversation's row is the lock the writers of its events queue on; without one the key settles it
                var conv = await c.Db.QueryAsync($"SELECT {c.Q("LastSeq")} FROM {c.T("Conversations")}{hint} WHERE {c.Q("Id")} = ?{suffix}", conversationId);
                var top = (await c.Db.QueryAsync($"SELECT MAX({c.Q("Seq")}) AS s FROM {c.T("Events")} WHERE {c.Q("ConversationId")} = ?", conversationId))[0]["s"];
                var seq = (int)Math.Max(N(top), conv.Count > 0 ? N(conv[0]["LastSeq"]) : 0) + 1;
                string[] columns = ["ConversationId", "Seq", "Type", "Data", "At"];
                await c.Db.ExecuteAsync($"INSERT INTO {c.T("Events")} ({string.Join(", ", columns.Select(c.Q))}) VALUES ({Marks(5)})", conversationId, seq, type, AiJson.Text(data), Now());
                if (conv.Count > 0)
                    await c.Db.ExecuteAsync($"UPDATE {c.T("Conversations")} SET {c.Q("LastSeq")} = ? WHERE {c.Q("Id")} = ? AND {c.Q("LastSeq")} < ?", seq, conversationId, seq);
                return seq;
            });

        public Task<IReadOnlyList<AiEvent>> AfterAsync(string conversationId, int seq, int limit) =>
            s.SessionAsync(async c =>
            {
                var (pageSql, pageArgs) = Paging(c.Db.Dialect, new QdPageRequest(0, limit));
                var rows = await c.Db.QueryAsync($"SELECT * FROM {c.T("Events")} WHERE {c.Q("ConversationId")} = ? AND {c.Q("Seq")} > ? ORDER BY {c.Q("Seq")}{pageSql}", [conversationId, seq, .. pageArgs]);
                return (IReadOnlyList<AiEvent>)[.. rows.Select(r => new AiEvent
                {
                    ConversationId = S(r["ConversationId"])!, Seq = (int)N(r["Seq"]), Type = S(r["Type"])!, Data = AiJson.Parse(S(r["Data"])), At = S(r["At"])!,
                })];
            });

        public Task<int> PruneAsync(string before) =>
            s.TxAsync(async c =>
            {
                var where = $"{c.Q("At")} < ? AND {c.Q("ConversationId")} NOT IN (SELECT {c.Q("Id")} FROM {c.T("Conversations")} WHERE {c.Q("Status")} IN ({Marks(Live.Length)}))";
                object?[] args = [before, .. Live];
                var count = (int)N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM {c.T("Events")} WHERE {where}", args))[0]["n"]);
                if (count > 0) await c.Db.ExecuteAsync($"DELETE FROM {c.T("Events")} WHERE {where}", args);
                return count;
            });
    }

    // ---- usage --------------------------------------------------------------------------------------------------------------------------------------

    private static void Fill(AiUsageTotals t, Dictionary<string, object?> r)
    {
        t.Input = N(r["Input"]);
        t.Output = N(r["Output"]);
        t.CacheRead = N(r["CacheRead"]);
        t.CacheWrite = N(r["CacheWrite"]);
        t.Billable = N(r["Billable"]);
        t.Cost = r["Cost"] is null or DBNull ? null : Convert.ToDouble(r["Cost"], CultureInfo.InvariantCulture);
    }

    private static string Sums(Ctx c) => string.Join(", ", new[] { "Input", "Output", "CacheRead", "CacheWrite", "Billable", "Cost" }.Select(n => $"SUM({c.Q(n)}) AS {c.Q(n)}"));

    private sealed class UsageImpl(AiSqlStore s) : IAiUsageStore
    {
        public Task AddAsync(AiUsageRow row) =>
            s.TxAsync(async c =>
            {
                string[] columns = ["Id", "UserId", "ConversationId", "Purpose", "ProviderType", "Model", "Input", "Output", "CacheRead", "CacheWrite", "Billable", "Cost", "Day", "At"];
                return await c.Db.ExecuteAsync($"INSERT INTO {c.T("Usage")} ({string.Join(", ", columns.Select(c.Q))}) VALUES ({Marks(columns.Length)})",
                    Guid.NewGuid().ToString(), row.UserId, row.ConversationId, row.Purpose, row.ProviderType, row.Model, row.Input, row.Output, row.CacheRead, row.CacheWrite, row.Billable(), row.Cost, row.At[..10], row.At);
            });

        public Task<long> SumBillableAsync(string? userId, string from, string to) =>
            s.SessionAsync(async c =>
            {
                var who = userId is null ? "" : $"{c.Q("UserId")} = ? AND ";
                object?[] args = userId is null ? [from, to] : [userId, from, to];
                var rows = await c.Db.QueryAsync($"SELECT SUM({c.Q("Billable")}) AS n FROM {c.T("Usage")} WHERE {who}{c.Q("At")} >= ? AND {c.Q("At")} < ?", args);
                return rows.Count > 0 ? N(rows[0]["n"]) : 0;
            });

        public Task<IReadOnlyList<AiUsageDay>> ByDayAsync(string userId, string from, string to) =>
            s.SessionAsync(async c =>
            {
                var rows = await c.Db.QueryAsync(
                    $"SELECT {c.Q("Day")}, {Sums(c)} FROM {c.T("Usage")} WHERE {c.Q("UserId")} = ? AND {c.Q("At")} >= ? AND {c.Q("At")} < ? GROUP BY {c.Q("Day")} ORDER BY {c.Q("Day")}", userId, from, to);
                return (IReadOnlyList<AiUsageDay>)[.. rows.Select(r => { var t = new AiUsageDay { Day = S(r["Day"])! }; Fill(t, r); return t; })];
            });

        public Task<IReadOnlyList<AiUsageDayModel>> ByDayModelAsync(string? userId, string from, string to) =>
            s.SessionAsync(async c =>
            {
                var who = userId is null ? "" : $"{c.Q("UserId")} = ? AND ";
                object?[] args = userId is null ? [from, to] : [userId, from, to];
                var rows = await c.Db.QueryAsync(
                    $"SELECT {c.Q("Day")}, {c.Q("Model")}, {Sums(c)} FROM {c.T("Usage")} WHERE {who}{c.Q("At")} >= ? AND {c.Q("At")} < ? GROUP BY {c.Q("Day")}, {c.Q("Model")} ORDER BY {c.Q("Day")}, {c.Q("Model")}", args);
                return (IReadOnlyList<AiUsageDayModel>)[.. rows.Select(r => { var t = new AiUsageDayModel { Day = S(r["Day"])!, Model = S(r["Model"])! }; Fill(t, r); return t; })];
            });

        public Task<AiPage<AiUsageUser>> ByUserAsync(string from, string to, QdPageRequest paging) =>
            s.SessionAsync(async c =>
            {
                var where = $"{c.Q("At")} >= ? AND {c.Q("At")} < ?";
                var total = N((await c.Db.QueryAsync($"SELECT COUNT(*) AS n FROM (SELECT {c.Q("UserId")} FROM {c.T("Usage")} WHERE {where} GROUP BY {c.Q("UserId")}) AS u", from, to))[0]["n"]);
                var (pageSql, pageArgs) = Paging(c.Db.Dialect, paging);
                var rows = await c.Db.QueryAsync(
                    $"SELECT {c.Q("UserId")}, {Sums(c)} FROM {c.T("Usage")} WHERE {where} GROUP BY {c.Q("UserId")} ORDER BY SUM({c.Q("Billable")}) DESC, {c.Q("UserId")}{pageSql}", [from, to, .. pageArgs]);
                return new AiPage<AiUsageUser>([.. rows.Select(r => { var t = new AiUsageUser { UserId = S(r["UserId"])! }; Fill(t, r); return t; })], (int)total);
            });
    }
}

/// <summary>What the databases' drivers raise for the failure a store handles itself: a key that is taken.</summary>
internal static class AiDbErrors
{
    public static bool IsUniqueViolation(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException!)
        {
            var type = x.GetType();
            var codes = new[] { "SqlState", "Number", "SqliteExtendedErrorCode", "SqliteErrorCode", "ErrorCode" }
                .Select(n => type.GetProperty(n)?.GetValue(x)?.ToString()).Where(v => v is not null).ToList();
            if (codes.Any(c => c is "23505" or "1062" or "2627" or "2601" or "1555" or "2067")) return true;
            var text = x.Message;
            if (text.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) || text.Contains("Violation of PRIMARY KEY", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Violation of UNIQUE KEY", StringComparison.OrdinalIgnoreCase))
                return true;
            if (x.InnerException is null) break;
        }
        return false;
    }
}

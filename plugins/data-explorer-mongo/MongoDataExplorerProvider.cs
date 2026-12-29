using System.Diagnostics;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mongo;

/// <summary>
/// Data explorer provider for MongoDB using the official MongoDB .NET driver. Queries use the shell-like grammar
/// <c>db.&lt;collection&gt;.&lt;operation&gt;(...)</c> (read as data by the shared parser, never evaluated) plus <c>show collections</c> and
/// <c>show dbs</c>; the workbench operations list collections, describe them from sampled documents, browse by page, count and explain.
/// Every driver call carries <c>maxTime</c> (the source's timeout) and a <c>comment</c> unique to the call; when the call is cancelled the
/// operation is killed on the server by that comment (<c>$currentOp</c> and <c>killOp</c>, best effort).
/// </summary>
public class MongoDataExplorerProvider : IDataExplorerProvider
{
    /// <summary>Documents sampled to infer the fields of a collection.</summary>
    private const int SampleSize = 20;

    /// <summary>Documents handed to the receiver at a time by an export.</summary>
    private const int ExportChunk = 500;

    /// <summary>Time the kill of a cancelled operation may take before the cancellation is reported anyway.</summary>
    private const int KillWaitMs = 2000;

    /// <summary>Time the row estimate of one listed collection may take.</summary>
    private const int RowEstimateMs = 1000;

    private const int DefaultTimeoutMs = 30000;
    private const int DefaultMaxRows = 1000;

    private readonly string _connectionString;
    private readonly string _database;
    private readonly Lazy<MongoClient> _client;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The MongoDB connection string.</param>
    /// <param name="database">The name of the database to operate on.</param>
    public MongoDataExplorerProvider(string connectionString, string database)
    {
        _connectionString = connectionString;
        _database = database;
        _client = new Lazy<MongoClient>(() => new MongoClient(_connectionString));
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        // a running operation is stopped on the database (killOp); one operation per request
        Cancel = DataExplorerCancelMode.Database,
        Parameters = false,
    };

    /// <summary>What every driver call of one provider operation carries: the time bound and the comment <c>killOp</c> finds it by.</summary>
    private sealed record Scope(IMongoDatabase Db, TimeSpan MaxTime, string Comment, int MaxTimeMs)
    {
        public BsonValue CommentValue => Comment;
    }

    private static int TimeoutOf(DataExplorerProviderOptions options) => options.Timeout > 0 ? options.Timeout : DefaultTimeoutMs;

    /// <summary>
    /// Runs <paramref name="work"/> with the time bound and comment of this call. When the token fires, the operation is killed by
    /// its comment on the server (failures are swallowed: the account may lack <c>killop</c>, and the time bound still stops the work)
    /// and the cancellation is reported. A server-side time limit that expired is a <c>timeout</c>.
    /// </summary>
    private async Task<T> ScopedAsync<T>(DataExplorerProviderOptions options, CancellationToken cancellationToken, Func<Scope, Task<T>> work)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comment = $"qd-data-explorer-{Guid.NewGuid()}";
        var timeout = TimeoutOf(options);
        var scope = new Scope(_client.Value.GetDatabase(_database), TimeSpan.FromMilliseconds(timeout), comment, timeout);
        try
        {
            return await work(scope);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await KillAsync(comment);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (MongoExecutionTimeoutException)
        {
            throw new DataExplorerException($"Query timed out after {timeout}ms", DataExplorerErrorCodes.Timeout);
        }
    }

    /// <summary>Kills the operation that carries <paramref name="comment"/>. Best effort: never throws.</summary>
    private async Task KillAsync(string comment)
    {
        using var limit = new CancellationTokenSource(KillWaitMs);
        try
        {
            var admin = _client.Value.GetDatabase("admin");
            var current = new BsonDocument
            {
                { "aggregate", 1 },
                {
                    "pipeline", new BsonArray
                    {
                        new BsonDocument("$currentOp", new BsonDocument()),
                        new BsonDocument("$match", new BsonDocument("$or", new BsonArray
                        {
                            new BsonDocument("command.comment", comment),
                            new BsonDocument("originatingCommand.comment", comment),
                        })),
                    }
                },
                { "cursor", new BsonDocument() },
            };
            var answer = await admin.RunCommandAsync<BsonDocument>(current, cancellationToken: limit.Token);
            foreach (var operation in answer["cursor"]["firstBatch"].AsBsonArray.Select(o => o.AsBsonDocument))
            {
                await admin.RunCommandAsync<BsonDocument>(new BsonDocument { { "killOp", 1 }, { "op", operation["opid"] } }, cancellationToken: limit.Token);
            }
        }
        catch (Exception)
        {
            // Best effort: the time bound still ends the work
        }
    }

    private static T Limits<T>(T options, Scope scope) where T : class
    {
        switch (options)
        {
            case FindOptions<BsonDocument> find:
                find.MaxTime = scope.MaxTime;
                find.Comment = scope.CommentValue;
                break;
            case AggregateOptions aggregate:
                aggregate.MaxTime = scope.MaxTime;
                aggregate.Comment = scope.CommentValue;
                break;
            case CountOptions count:
                count.MaxTime = scope.MaxTime;
                count.Comment = scope.CommentValue;
                break;
            case EstimatedDocumentCountOptions estimated:
                estimated.MaxTime = scope.MaxTime;
                estimated.Comment = scope.CommentValue;
                break;
            case DistinctOptions distinct:
                distinct.MaxTime = scope.MaxTime;
                distinct.Comment = scope.CommentValue;
                break;
        }
        return options;
    }

    // ── Reading ─────────────────────────────────────────────────────

    /// <summary>Reads at most <paramref name="max"/> documents from a cursor, batch by batch, so nothing past the bound is pulled; the cursor is then closed.</summary>
    private static async Task<List<BsonDocument>> ReadUpToAsync(IAsyncCursor<BsonDocument> cursor, long max, CancellationToken cancellationToken)
    {
        var docs = new List<BsonDocument>();
        using (cursor)
        {
            while (docs.Count < max && await cursor.MoveNextAsync(cancellationToken))
            {
                foreach (var doc in cursor.Current)
                {
                    if (docs.Count >= max) break;
                    docs.Add(doc);
                }
            }
        }
        return docs;
    }

    private static BsonDocument DocumentArg(IReadOnlyList<JsonNode?> args, int index)
    {
        if (index >= args.Count) return new BsonDocument();
        var value = args[index];
        if (value is not JsonObject) throw new InvalidOperationException($"Argument {index + 1} must be a document");
        return MongoSupport.ToDriverValue(value).AsBsonDocument;
    }

    private static List<BsonDocument> ArrayArg(IReadOnlyList<JsonNode?> args, int index, string message)
    {
        if (index >= args.Count || args[index] is not JsonArray) throw new InvalidOperationException(message);
        return MongoSupport.ToDriverValue(args[index]).AsBsonArray.Select(v => v.IsBsonDocument ? v.AsBsonDocument : throw new InvalidOperationException(message)).ToList();
    }

    /// <summary>The pipeline of an <c>aggregate</c> call (a missing one is empty).</summary>
    private static List<BsonDocument> PipelineOf(IReadOnlyList<JsonNode?> args) => args.Count == 0 ? [] : ArrayArg(args, 0, "aggregate takes an array of stages");

    private static string ParseMessage(string error) =>
        $"{error}. Arguments are data, not code: use JSON, ObjectId(\"...\"), ISODate(\"...\"), NumberLong(...) or NumberDecimal(\"...\")";

    private static MongoQuery Parse(string text)
    {
        var parsed = MongoQueryParser.Parse(text.Trim());
        if (parsed.IsError) throw new InvalidOperationException(ParseMessage(parsed.Error!));
        return parsed.Query!;
    }

    /// <summary><c>find(filter, projection)</c> with the parsed <c>sort</c>, <c>skip</c> and <c>limit</c>, the read bound to <paramref name="cap"/> documents.</summary>
    private static FindOptions<BsonDocument> FindOptionsOf(Scope scope, MongoCallQuery parsed, IReadOnlyList<JsonNode?> args, long? cap, int? batchSize = null)
    {
        var options = Limits(new FindOptions<BsonDocument>(), scope);
        if (args.Count > 1 && args[1] != null) options.Projection = DocumentArg(args, 1);
        if (parsed.Sort != null) options.Sort = MongoSupport.ToDriverValue(parsed.Sort).AsBsonDocument;
        if (parsed.Skip is > 0) options.Skip = (int)parsed.Skip.Value;
        long? limit = parsed.Limit is > 0 ? (cap is { } c ? Math.Min((long)parsed.Limit.Value, c) : (long)parsed.Limit.Value) : cap;
        if (limit != null) options.Limit = (int)Math.Min(limit.Value, int.MaxValue);
        if (batchSize != null) options.BatchSize = batchSize;
        return options;
    }

    // ── Schema, execute ─────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(options, cancellationToken, async scope =>
        {
            var collections = await ListCollectionsAsync(scope, null, cancellationToken);
            var tables = new List<DataExplorerSchemaTable>();
            foreach (var collection in collections)
            {
                var docs = await SampleAsync(scope, collection["name"].AsString, cancellationToken);
                tables.Add(new DataExplorerSchemaTable
                {
                    Name = collection["name"].AsString,
                    Type = TypeOf(collection),
                    Columns = MongoSupport.InferFields(docs).Select(f => new DataExplorerSchemaColumn { Name = f.Name, Type = f.Type, Nullable = f.Nullable ?? true, PrimaryKey = f.Key == DataExplorerFieldKey.Primary }).ToList(),
                });
            }
            return new DataExplorerSchemaResult { Source = options.Name, Tables = tables };
        });
    }

    private static string TypeOf(BsonDocument collection) => collection.TryGetValue("type", out var type) && type.IsString ? type.AsString : "collection";

    private static async Task<List<BsonDocument>> ListCollectionsAsync(Scope scope, string? name, CancellationToken cancellationToken)
    {
        var options = new ListCollectionsOptions { Comment = scope.CommentValue };
        if (name != null) options.Filter = new BsonDocument("name", name);
        using var cursor = await scope.Db.ListCollectionsAsync(options, cancellationToken);
        return await cursor.ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        var parsed = Parse(context.Query);
        return await ScopedAsync(context.Options, cancellationToken, scope => RunAsync(scope, context, started, parsed, cancellationToken));
    }

    private async Task<DataExplorerResult> RunAsync(Scope scope, DataExplorerExecutionContext context, Stopwatch started, MongoQuery parsed, CancellationToken cancellationToken)
    {
        var maxRows = context.MaxRows > 0 ? context.MaxRows : context.Options.MaxRows > 0 ? context.Options.MaxRows : DefaultMaxRows;
        if (parsed is MongoShowQuery show)
        {
            if (show.What == "collections")
            {
                var rows = (await ListCollectionsAsync(scope, null, cancellationToken))
                    .Select(c => (object)new OrderedDictionary<string, object?> { ["name"] = c["name"].AsString, ["type"] = TypeOf(c) }).ToList();
                return Success(context, started, null, rows);
            }
            var answer = await _client.Value.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                new BsonDocument { { "listDatabases", 1 }, { "maxTimeMS", scope.MaxTimeMs }, { "comment", scope.Comment } }, cancellationToken: cancellationToken);
            var databases = answer["databases"].AsBsonArray.Select(d => d.AsBsonDocument)
                .Select(d => (object)new OrderedDictionary<string, object?> { ["name"] = MongoSupport.ToPlainValue(d["name"]), ["sizeOnDisk"] = MongoSupport.ToPlainValue(d["sizeOnDisk"]), ["empty"] = MongoSupport.ToPlainValue(d["empty"]) }).ToList();
            return Success(context, started, null, databases);
        }

        var call = (MongoCallQuery)parsed;
        var args = call.Args;
        var collection = scope.Db.GetCollection<BsonDocument>(call.Collection);
        switch (call.Operation)
        {
            case "find":
            {
                var cap = (long)maxRows + 1;
                var options = FindOptionsOf(scope, call, args, cap);
                var cursor = await collection.FindAsync(DocumentArg(args, 0), options, cancellationToken);
                var limit = call.Limit is > 0 ? Math.Min((long)call.Limit.Value, cap) : cap;
                return Documents(context, started, await ReadUpToAsync(cursor, limit, cancellationToken), maxRows);
            }
            case "findOne":
            {
                var options = Limits(new FindOptions<BsonDocument> { Limit = 1 }, scope);
                if (args.Count > 1 && args[1] != null) options.Projection = DocumentArg(args, 1);
                var docs = await ReadUpToAsync(await collection.FindAsync(DocumentArg(args, 0), options, cancellationToken), 1, cancellationToken);
                return Success(context, started, null, docs.Select(d => (object)MongoSupport.DocumentRow(d)).ToList());
            }
            case "aggregate":
            {
                var options = Limits(new AggregateOptions { BatchSize = (int)Math.Min(maxRows + 1L, 1000) }, scope);
                var cursor = await collection.AggregateAsync<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(PipelineOf(args)), options, cancellationToken);
                return Documents(context, started, await ReadUpToAsync(cursor, (long)maxRows + 1, cancellationToken), maxRows);
            }
            case "countDocuments":
                return Success(context, started, ["count"], [new object?[] { await collection.CountDocumentsAsync(DocumentArg(args, 0), Limits(new CountOptions(), scope), cancellationToken) }]);
            case "estimatedDocumentCount":
                return Success(context, started, ["count"], [new object?[] { await collection.EstimatedDocumentCountAsync(Limits(new EstimatedDocumentCountOptions(), scope), cancellationToken) }]);
            case "distinct":
            {
                if (args.Count == 0 || args[0] is not JsonValue field || !field.TryGetValue<string>(out var fieldName))
                    throw new InvalidOperationException("distinct takes the field name as its first argument");
                using var cursor = await collection.DistinctAsync<BsonValue>(fieldName, DocumentArg(args, 1), Limits(new DistinctOptions(), scope), cancellationToken);
                var values = await cursor.ToListAsync(cancellationToken);
                var cut = values.Take(maxRows + 1).Select(v => (object)new OrderedDictionary<string, object?> { ["value"] = MongoSupport.ToPlainValue(v) }).ToList();
                return Documents(context, started, cut, maxRows);
            }
            // A write is a command of its own so that it carries maxTimeMS, the source's timeout as a time limit on the server
            // (the driver's write options have none), and the comment a cancel finds it by
            case "insertOne":
            {
                var document = DocumentArg(args, 0);
                if (!document.Contains("_id")) document.InsertAt(0, new BsonElement("_id", ObjectId.GenerateNewId()));
                await WriteCommandAsync(scope, new BsonDocument { { "insert", call.Collection }, { "documents", new BsonArray { document } } }, cancellationToken);
                return Write(context, started, 1, $"Inserted 1 document (id {document["_id"]})");
            }
            case "insertMany":
            {
                var documents = ArrayArg(args, 0, "insertMany takes an array of documents");
                foreach (var document in documents.Where(d => !d.Contains("_id"))) document.InsertAt(0, new BsonElement("_id", ObjectId.GenerateNewId()));
                var answer = await WriteCommandAsync(scope, new BsonDocument { { "insert", call.Collection }, { "documents", new BsonArray(documents) } }, cancellationToken);
                var inserted = answer["n"].ToInt64();
                return Write(context, started, inserted, $"Inserted {inserted} documents");
            }
            case "updateOne":
            case "updateMany":
            {
                var update = UpdateValueOf(args);
                var statement = new BsonDocument { { "q", DocumentArg(args, 0) }, { "u", update }, { "multi", call.Operation == "updateMany" } };
                var answer = await WriteCommandAsync(scope, new BsonDocument { { "update", call.Collection }, { "updates", new BsonArray { statement } } }, cancellationToken);
                var matched = answer["n"].ToInt64();
                var modified = answer.GetValue("nModified", 0).ToInt64();
                return Write(context, started, modified, $"Matched {matched}, modified {modified}");
            }
            case "deleteOne":
            case "deleteMany":
            {
                var statement = new BsonDocument { { "q", DocumentArg(args, 0) }, { "limit", call.Operation == "deleteOne" ? 1 : 0 } };
                var answer = await WriteCommandAsync(scope, new BsonDocument { { "delete", call.Collection }, { "deletes", new BsonArray { statement } } }, cancellationToken);
                var deleted = answer["n"].ToInt64();
                return Write(context, started, deleted, $"Deleted {deleted}");
            }
            default:
                throw new InvalidOperationException($"Unsupported operation: {call.Operation}");
        }
    }

    /// <summary>An update: a document of operators, or a pipeline (an array of stages); any other non-null value is refused.</summary>
    private static BsonValue UpdateValueOf(IReadOnlyList<JsonNode?> args)
    {
        if (args.Count < 2 || args[1] is null) return new BsonDocument();
        var value = MongoSupport.ToDriverValue(args[1]);
        if (value.IsBsonArray || value.IsBsonDocument) return value;
        throw new InvalidOperationException("Argument 2 must be a document");
    }

    /// <summary>
    /// Runs a write command (<c>insert</c>, <c>update</c>, <c>delete</c>) with the source's timeout as <c>maxTimeMS</c> and the call's comment,
    /// and answers its reply; the first write error is thrown with the server's own message.
    /// </summary>
    private static async Task<BsonDocument> WriteCommandAsync(Scope scope, BsonDocument command, CancellationToken cancellationToken)
    {
        command["maxTimeMS"] = scope.MaxTimeMs;
        command["comment"] = scope.CommentValue;
        var answer = await scope.Db.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken);
        if (answer.TryGetValue("writeErrors", out var errors) && errors.IsBsonArray && errors.AsBsonArray.Count > 0)
            throw new InvalidOperationException(errors.AsBsonArray[0].AsBsonDocument.GetValue("errmsg", "The write failed").AsString);
        return answer;
    }

    private static DataExplorerResult Documents(DataExplorerExecutionContext context, Stopwatch started, IReadOnlyList<BsonDocument> docs, int maxRows) =>
        Documents(context, started, docs.Select(d => (object)MongoSupport.DocumentRow(d)).ToList(), maxRows);

    private static DataExplorerResult Documents(DataExplorerExecutionContext context, Stopwatch started, List<object> rows, int maxRows)
    {
        var truncated = rows.Count > maxRows;
        return Success(context, started, null, truncated ? rows.Take(maxRows).ToList() : rows, truncated);
    }

    private static DataExplorerResult Write(DataExplorerExecutionContext context, Stopwatch started, long affected, string message)
    {
        var result = Success(context, started, null, []);
        result.AffectedRows = affected;
        result.Messages = [message];
        return result;
    }

    private static DataExplorerResult Success(DataExplorerExecutionContext context, Stopwatch started, List<string>? columns, List<object> rows, bool truncated = false) => new()
    {
        Success = true,
        Source = context.Options.Name,
        Language = context.Options.Language,
        DefaultOutputFormat = context.Options.DefaultOutputFormat,
        ExecutionTime = started.ElapsedMilliseconds,
        Columns = columns,
        Rows = rows,
        RowCount = rows.Count,
        Truncated = truncated,
    };

    // ── Workbench: objects ──────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var q = request.Q?.Trim().ToLowerInvariant();
            var all = (await ListCollectionsAsync(scope, null, cancellationToken))
                .Where(c => !c["name"].AsString.StartsWith("system.", StringComparison.Ordinal) && (string.IsNullOrEmpty(q) || c["name"].AsString.ToLowerInvariant().Contains(q)))
                .OrderBy(c => c["name"].AsString, StringComparer.Ordinal)
                .ToList();
            var size = Math.Max(1, request.Size ?? 50);
            var page = Math.Max(1, request.Page ?? 1);
            var items = await Task.WhenAll(all.Skip((page - 1) * size).Take(size).Select(async c =>
            {
                var name = c["name"].AsString;
                var obj = new DataExplorerObject { Name = name, Label = name, Type = TypeOf(c) };
                if (obj.Type != "view")
                {
                    try
                    {
                        var options = new EstimatedDocumentCountOptions { MaxTime = TimeSpan.FromMilliseconds(RowEstimateMs), Comment = scope.CommentValue };
                        obj.Rows = await scope.Db.GetCollection<BsonDocument>(name).EstimatedDocumentCountAsync(options, cancellationToken);
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        // the estimate is a courtesy: left out when it fails
                    }
                }
                return obj;
            }));
            return new DataExplorerObjectListing { Items = items.ToList(), Total = all.Count };
        });
    }

    /// <summary>
    /// The account: <c>connectionStatus</c> with <c>showPrivileges: true</c> (the authenticated users, their roles and the privileges
    /// per resource), and the server version from <c>buildInfo</c>. A connection with no authenticated user is reported as
    /// <c>(no authentication)</c> with every right. A call that fails becomes <c>unknown</c> and a note.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var objects = await request.Objects();
        var notes = new List<string>();
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var status = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the connection status", cancellationToken,
                () => scope.Db.RunCommandAsync<BsonDocument>(new BsonDocument { ["connectionStatus"] = 1, ["showPrivileges"] = true, ["maxTimeMS"] = scope.MaxTimeMs }, cancellationToken: cancellationToken));
            var build = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the server version", cancellationToken,
                () => scope.Db.RunCommandAsync<BsonDocument>(new BsonDocument { ["buildInfo"] = 1, ["maxTimeMS"] = scope.MaxTimeMs }, cancellationToken: cancellationToken));
            var version = build != null && build.TryGetValue("version", out var v) && v.IsString ? v.AsString : null;
            return MongoAccess.AccessOf(status, version, _database, objects, notes);
        });
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectLookup?> ResolveObjectAsync(string name, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        if (name.StartsWith("system.", StringComparison.Ordinal)) return new DataExplorerObjectLookup(null);
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var found = (await ListCollectionsAsync(scope, name, cancellationToken)).FirstOrDefault(c => c["name"].AsString == name);
            return new DataExplorerObjectLookup(found == null ? null : new DataExplorerObject { Name = name, Label = name, Type = TypeOf(found) });
        });
    }

    /// <summary>Up to <see cref="SampleSize"/> documents (the driver keeps integers, longs and doubles apart in a <see cref="BsonDocument"/>).</summary>
    private static async Task<List<BsonDocument>> SampleAsync(Scope scope, string name, CancellationToken cancellationToken)
    {
        var collection = scope.Db.GetCollection<BsonDocument>(name);
        try
        {
            var options = Limits(new AggregateOptions(), scope);
            var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(new[] { new BsonDocument("$sample", new BsonDocument("size", SampleSize)) });
            using var cursor = await collection.AggregateAsync<BsonDocument>(pipeline, options, cancellationToken);
            return await cursor.ToListAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // a view or a restricted account may refuse $sample
            return await ReadUpToAsync(await collection.FindAsync(new BsonDocument(), Limits(new FindOptions<BsonDocument> { Limit = SampleSize }, scope), cancellationToken), SampleSize, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var isView = obj.Type == "view";
            var fields = MongoSupport.InferFields(await SampleAsync(scope, obj.Name, cancellationToken));
            var indexes = new List<DataExplorerIndex>();
            try
            {
                using var cursor = await scope.Db.GetCollection<BsonDocument>(obj.Name).Indexes.ListAsync(new ListIndexesOptions { Comment = scope.CommentValue }, cancellationToken);
                indexes = (await cursor.ToListAsync(cancellationToken)).Select(MongoSupport.DescribeIndex).ToList();
            }
            catch (Exception) when (isView && !cancellationToken.IsCancellationRequested)
            {
                // a view has no indexes (the server refuses to list them)
            }
            var properties = isView ? await ViewPropertiesAsync(scope, obj.Name, cancellationToken) : await StoragePropertiesAsync(scope, obj.Name, cancellationToken);
            return new DataExplorerObjectDescription { Fields = fields, Indexes = indexes, References = [], Properties = properties };
        });
    }

    private static async Task<List<DataExplorerProperty>> StoragePropertiesAsync(Scope scope, string name, CancellationToken cancellationToken)
    {
        BsonDocument? stats;
        try
        {
            var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(new[] { new BsonDocument("$collStats", new BsonDocument("storageStats", new BsonDocument())) });
            using var cursor = await scope.Db.GetCollection<BsonDocument>(name).AggregateAsync<BsonDocument>(pipeline, Limits(new AggregateOptions(), scope), cancellationToken);
            stats = (await cursor.ToListAsync(cancellationToken)).FirstOrDefault()?.GetValue("storageStats", BsonNull.Value) as BsonDocument;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                stats = await scope.Db.RunCommandAsync<BsonDocument>(new BsonDocument { { "collStats", name }, { "maxTimeMS", scope.MaxTimeMs }, { "comment", scope.Comment } }, cancellationToken: cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return [];
            }
        }
        if (stats == null) return [];
        var properties = new List<DataExplorerProperty>();
        void Add(string label, string key)
        {
            if (stats.TryGetValue(key, out var value) && !value.IsBsonNull) properties.Add(new DataExplorerProperty { Name = label, Value = PropertyText(value) });
        }
        Add("Documents", "count");
        Add("Size (bytes)", "size");
        Add("Storage size (bytes)", "storageSize");
        Add("Average document size (bytes)", "avgObjSize");
        Add("Total index size (bytes)", "totalIndexSize");
        Add("Capped", "capped");
        return properties;
    }

    /// <summary>The value as JavaScript would write it with <c>String(value)</c> (numbers without an exponent, booleans lower case).</summary>
    private static string PropertyText(BsonValue value) => value.BsonType switch
    {
        BsonType.Boolean => value.AsBoolean ? "true" : "false",
        BsonType.Double => value.AsDouble.ToString("0.###############", System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static async Task<List<DataExplorerProperty>> ViewPropertiesAsync(Scope scope, string name, CancellationToken cancellationToken)
    {
        try
        {
            var info = (await ListCollectionsAsync(scope, name, cancellationToken)).FirstOrDefault();
            var properties = new List<DataExplorerProperty>();
            if (info != null && info.TryGetValue("options", out var options) && options.IsBsonDocument)
            {
                if (options.AsBsonDocument.TryGetValue("viewOn", out var viewOn)) properties.Add(new DataExplorerProperty { Name = "View on", Value = viewOn.ToString()! });
                if (options.AsBsonDocument.TryGetValue("pipeline", out var pipeline))
                    properties.Add(new DataExplorerProperty { Name = "Pipeline", Value = pipeline.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson }) });
            }
            return properties;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var collection = scope.Db.GetCollection<BsonDocument>(obj.Name);
            var size = Math.Max(1, request.Size ?? 50);
            var page = Math.Max(1, request.Page ?? 1);
            var options = Limits(new FindOptions<BsonDocument>(), scope);
            options.Sort = request.Sort != null ? new BsonDocument(request.Sort.Field, request.Sort.Descending == true ? -1 : 1) : new BsonDocument("_id", 1);
            options.Skip = (page - 1) * size;
            options.Limit = size;
            if (fields != null)
            {
                options.Projection = MongoSupport.ProjectionOf(fields);
            }
            var docs = await ReadUpToAsync(await collection.FindAsync(new BsonDocument(), options, cancellationToken), size, cancellationToken);
            var total = obj.Type == "view"
                ? await collection.CountDocumentsAsync(new BsonDocument(), Limits(new CountOptions(), scope), cancellationToken)
                : await collection.EstimatedDocumentCountAsync(Limits(new EstimatedDocumentCountOptions(), scope), cancellationToken);
            return new DataExplorerBrowseResult
            {
                Columns = null,
                Rows = docs.Select(d => (object)MongoSupport.DocumentRow(d)).ToList(),
                RowCount = docs.Count,
                Truncated = false,
                ExecutionTime = Math.Max(0, Environment.TickCount64 - started),
                Page = page,
                Size = size,
                Total = total,
            };
        });
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var collection = scope.Db.GetCollection<BsonDocument>(obj.Name);
            if (obj.Type == "view") return new DataExplorerObjectCount(await collection.CountDocumentsAsync(new BsonDocument(), Limits(new CountOptions(), scope), cancellationToken), false);
            return new DataExplorerObjectCount(await collection.EstimatedDocumentCountAsync(Limits(new EstimatedDocumentCountOptions(), scope), cancellationToken), true);
        });
    }

    /// <inheritdoc />
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var parsed = Parse(context.Query);
        if (parsed is not MongoCallQuery { Operation: "find" or "aggregate" } call) throw new InvalidOperationException("Explain is not supported for this operation: use find or aggregate");
        var args = call.Args;
        return await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            BsonDocument inner;
            if (call.Operation == "find")
            {
                inner = new BsonDocument { { "find", call.Collection }, { "filter", DocumentArg(args, 0) } };
                if (args.Count > 1 && args[1] != null) inner["projection"] = DocumentArg(args, 1);
                if (call.Sort != null) inner["sort"] = MongoSupport.ToDriverValue(call.Sort);
                if (call.Skip is > 0) inner["skip"] = (int)call.Skip.Value;
                if (call.Limit is > 0) inner["limit"] = (int)call.Limit.Value;
            }
            else
            {
                inner = new BsonDocument { { "aggregate", call.Collection }, { "pipeline", new BsonArray(PipelineOf(args)) }, { "cursor", new BsonDocument() } };
            }
            var command = new BsonDocument { { "explain", inner }, { "verbosity", "queryPlanner" }, { "maxTimeMS", scope.MaxTimeMs }, { "comment", scope.Comment } };
            var raw = await scope.Db.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken);
            raw.Remove("ok");
            return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Tree, Plan = MongoSupport.PlanOf(raw), Raw = MongoSupport.ToPlainValue(raw) };
        });
    }

    /// <summary>Streams the documents of a <c>find</c> or <c>aggregate</c> in chunks of 500 (any other operation: one execute), waiting for the receiver.</summary>
    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        var parsed = Parse(context.Query);
        if (parsed is not MongoCallQuery { Operation: "find" or "aggregate" } call)
        {
            var result = await ExecuteAsync(context, cancellationToken);
            if (!result.Success) throw new InvalidOperationException(result.Error ?? "The query failed");
            await onRows(result.Columns, result.Rows ?? []);
            return true;
        }
        var args = call.Args;
        var max = context.MaxRows > 0 ? (long)context.MaxRows + 1 : long.MaxValue;
        await ScopedAsync(context.Options, cancellationToken, async scope =>
        {
            var collection = scope.Db.GetCollection<BsonDocument>(call.Collection);
            IAsyncCursor<BsonDocument> cursor = call.Operation == "find"
                ? await collection.FindAsync(DocumentArg(args, 0), FindOptionsOf(scope, call, args, max == long.MaxValue ? null : max, ExportChunk), cancellationToken)
                : await collection.AggregateAsync<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(PipelineOf(args)), Limits(new AggregateOptions { BatchSize = ExportChunk }, scope), cancellationToken);
            using (cursor)
            {
                long sent = 0;
                var chunk = new List<object>();
                while (sent < max && await cursor.MoveNextAsync(cancellationToken))
                {
                    foreach (var doc in cursor.Current)
                    {
                        if (sent + chunk.Count >= max) break;
                        chunk.Add(MongoSupport.DocumentRow(doc));
                        if (chunk.Count >= ExportChunk)
                        {
                            sent += chunk.Count;
                            await onRows(null, chunk);
                            chunk = [];
                        }
                    }
                }
                if (chunk.Count > 0) await onRows(null, chunk);
            }
            return true;
        });
        return true;
    }
}

using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Mongo;
using Qodalis.Server.Plugin.DataExplorer.Mssql;
using Qodalis.Server.Plugin.DataExplorer.Mysql;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using Qodalis.Server.Services;
using MssqlCatalogRow = Qodalis.Server.Plugin.DataExplorer.Mssql.CatalogRow;
using MysqlCatalogRow = Qodalis.Server.Plugin.DataExplorer.Mysql.CatalogRow;
using PostgresCatalogRow = Qodalis.Server.Plugin.DataExplorer.Postgres.CatalogRow;

namespace Qodalis.Server.Tests;

/// <summary>The pure parts of the PostgreSQL provider: the catalog shaping, the plan reader, the cursor rule and the error mapping.</summary>
public class DataExplorerPostgresSupportTests
{
    [Fact]
    public void QuotesEveryPartOfAName()
    {
        Assert.Equal("\"a\"\"b\"", PostgresCatalog.QuoteIdent("a\"b"));
        Assert.Equal("\"public\".\"it's\"", PostgresCatalog.QualifiedName(new PostgresObjectRef("public", "it's")));
    }

    [Fact]
    public void ObjectsOfTheDefaultSchemaAreBareAndOthersAreQualified()
    {
        Assert.Equal("users", PostgresCatalog.ObjectNameOf("public", "users"));
        Assert.Equal("audit.log", PostgresCatalog.ObjectNameOf("audit", "log"));
        var other = PostgresCatalog.ObjectRefOf(new DataExplorerObject { Name = "audit.log", Namespace = "audit", Label = "audit.log", Type = "table" });
        Assert.Equal(new PostgresObjectRef("audit", "log"), other);
    }

    [Fact]
    public void ShapesTheSchemaRowsIntoTablesWithColumnsInOrder()
    {
        var rows = new[]
        {
            new PostgresCatalogRow { ["schema_name"] = "public", ["table_name"] = "t", ["kind"] = "r", ["column_name"] = "id", ["data_type"] = "integer", ["nullable"] = false, ["is_primary"] = true },
            new PostgresCatalogRow { ["schema_name"] = "public", ["table_name"] = "t", ["kind"] = "r", ["column_name"] = "name", ["data_type"] = "text", ["nullable"] = true, ["is_primary"] = false },
            new PostgresCatalogRow { ["schema_name"] = "audit", ["table_name"] = "v", ["kind"] = "v", ["column_name"] = null },
        };
        var tables = PostgresCatalog.SchemaTablesOf(rows);
        Assert.Equal(["t", "audit.v"], tables.Select(t => t.Name));
        Assert.Equal(["table", "view"], tables.Select(t => t.Type));
        Assert.Equal(["id", "name"], tables[0].Columns.Select(c => c.Name));
        Assert.True(tables[0].Columns[0].PrimaryKey);
        Assert.False(tables[0].Columns[0].Nullable);
        Assert.Empty(tables[1].Columns);
        Assert.Equal("audit", tables[1].Namespace);
    }

    [Fact]
    public void DescribesKeysIdentityIndexesAndReferences()
    {
        var columns = new[]
        {
            new PostgresCatalogRow { ["name"] = "id", ["type"] = "integer", ["nullable"] = true, ["identity"] = "a" },
            new PostgresCatalogRow { ["name"] = "owner_id", ["type"] = "integer", ["nullable"] = true },
            new PostgresCatalogRow { ["name"] = "email", ["type"] = "text", ["nullable"] = false, ["default_value"] = "''::text" },
        };
        var constraints = new[]
        {
            new PostgresCatalogRow { ["kind"] = "p", ["columns"] = new[] { "id" } },
            new PostgresCatalogRow { ["kind"] = "f", ["name"] = "fk_owner", ["columns"] = new[] { "owner_id" }, ["ref_schema"] = "public", ["ref_table"] = "users", ["ref_columns"] = new[] { "id" } },
            new PostgresCatalogRow { ["kind"] = "u", ["columns"] = new[] { "email" } },
        };
        var indexes = new[] { new PostgresCatalogRow { ["name"] = "t_pkey", ["columns"] = new[] { "id" }, ["is_unique"] = true, ["is_primary"] = true, ["method"] = "btree" } };
        var info = new PostgresCatalogRow { ["estimated_rows"] = 41.6, ["total_size"] = "16 kB", ["comment"] = "the table" };
        var description = PostgresCatalog.DescribeParts(columns, constraints, indexes, info);
        Assert.Equal("integer (identity always)", description.Fields[0].Type);
        Assert.Equal(DataExplorerFieldKey.Primary, description.Fields[0].Key);
        Assert.False(description.Fields[0].Nullable);
        Assert.Equal(DataExplorerFieldKey.Foreign, description.Fields[1].Key);
        Assert.Equal("users", description.Fields[1].References!.Object);
        Assert.Equal(DataExplorerFieldKey.Unique, description.Fields[2].Key);
        Assert.Equal("''::text", description.Fields[2].Default);
        Assert.Equal("fk_owner", description.References[0].Name);
        Assert.Equal("btree", description.Indexes[0].Type);
        Assert.Equal(["estimated rows=42", "total size=16 kB", "comment=the table"], description.Properties.Select(p => $"{p.Name}={p.Value}"));
    }

    [Fact]
    public void ReadsTheJsonPlanAsATree()
    {
        const string answer = """[{"Plan":{"Node Type":"Nested Loop","Total Cost":12.5,"Plan Rows":3,"Plans":[{"Node Type":"Index Scan","Index Name":"t_pkey","Relation Name":"t","Index Cond":"(id = 1)","Total Cost":1,"Plan Rows":1}]}}]""";
        var tree = PostgresPlan.TreeOf(answer)!;
        Assert.Equal("Nested Loop", tree.Label);
        Assert.Equal(12.5, tree.Cost);
        Assert.Equal("Index Scan using t_pkey on t", tree.Children[0].Label);
        Assert.Equal("Index Cond: (id = 1)", tree.Children[0].Detail);
        Assert.Null(PostgresPlan.TreeOf("not json"));
        Assert.Null(PostgresPlan.TreeOf("[{\"nothing\":1}]"));
    }

    [Theory]
    [InlineData("SELECT 1", true, true)]
    [InlineData("  -- note\n select * from t", true, true)]
    [InlineData("WITH x AS (select 1) select * from x", true, true)]
    [InlineData("WITH x AS (delete from t returning *) select * from x", false, false)]
    [InlineData("SELECT * INTO copy FROM t", false, false)]
    [InlineData("INSERT INTO t VALUES (1)", false, false)]
    [InlineData("(select 1)", false, true)]
    public void OnlyAQueryGoesBehindACursor(string text, bool readOnly, bool expected) =>
        Assert.Equal(expected, PostgresDataExplorerProvider.Cursorable(text, readOnly));

    [Fact]
    public void AStatementTimeoutOfTheDatabaseIsATimeoutNotAFailure()
    {
        var options = new DataExplorerProviderOptions { Name = "x", Description = "x", Timeout = 500 };
        var timeout = PostgresDataExplorerProvider.Translate(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014"), CancellationToken.None, options);
        Assert.Equal(DataExplorerErrorCodes.Timeout, Assert.IsType<DataExplorerException>(timeout).Code);
        var other = new InvalidOperationException("x");
        Assert.Same(other, PostgresDataExplorerProvider.Translate(other, CancellationToken.None, options));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.IsType<OperationCanceledException>(PostgresDataExplorerProvider.Translate(other, cts.Token, options));
    }
}

/// <summary>The pure parts of the MySQL provider.</summary>
public class DataExplorerMysqlSupportTests
{
    [Fact]
    public void QuotesWithBackticks() => Assert.Equal("`a``b`", MysqlCatalog.QuoteIdent("a`b"));

    [Fact]
    public void ShapesTablesViewsAndKeys()
    {
        var rows = new[]
        {
            new MysqlCatalogRow { ["table_name"] = "t", ["table_type"] = "BASE TABLE", ["column_name"] = "id", ["column_type"] = "int unsigned", ["is_nullable"] = "NO", ["column_key"] = "PRI" },
            new MysqlCatalogRow { ["table_name"] = "t", ["table_type"] = "BASE TABLE", ["column_name"] = "note", ["column_type"] = "text", ["is_nullable"] = "YES", ["column_key"] = "" },
            new MysqlCatalogRow { ["table_name"] = "v", ["table_type"] = "VIEW", ["column_name"] = null },
        };
        var tables = MysqlCatalog.SchemaTablesOf(rows);
        Assert.Equal(["table", "view"], tables.Select(t => t.Type));
        Assert.True(tables[0].Columns[0].PrimaryKey);
        Assert.False(tables[0].Columns[0].Nullable);
        Assert.True(tables[0].Columns[1].Nullable);
    }

    [Fact]
    public void WritesSizesLikeTheNodeServer()
    {
        Assert.Equal("0 bytes", MysqlCatalog.SizeText(0));
        Assert.Equal("16 kB", MysqlCatalog.SizeText(16384));
        Assert.Equal("1.5 MB", MysqlCatalog.SizeText(1.5 * 1024 * 1024));
        Assert.Null(MysqlCatalog.SizeText(null));
        Assert.Null(MysqlCatalog.SizeText(-1));
    }

    [Fact]
    public void DescribesAutoIncrementForeignKeysAndIndexes()
    {
        var columns = new[]
        {
            new MysqlCatalogRow { ["name"] = "id", ["type"] = "int", ["nullable"] = "NO", ["column_key"] = "PRI", ["extra"] = "auto_increment" },
            new MysqlCatalogRow { ["name"] = "shop_id", ["type"] = "int", ["nullable"] = "YES", ["column_key"] = "MUL", ["extra"] = "" },
        };
        var foreignKeys = new[] { new MysqlCatalogRow { ["name"] = "fk_shop", ["column_name"] = "shop_id", ["ref_table"] = "shops", ["ref_column"] = "id", ["same_database"] = 1 } };
        var indexes = new[]
        {
            new MysqlCatalogRow { ["name"] = "PRIMARY", ["column_name"] = "id", ["non_unique"] = 0, ["index_type"] = "BTREE" },
            new MysqlCatalogRow { ["name"] = "shop", ["column_name"] = "shop_id", ["non_unique"] = 1, ["index_type"] = "BTREE" },
        };
        var info = new MysqlCatalogRow { ["table_type"] = "BASE TABLE", ["engine"] = "InnoDB", ["table_rows"] = 12, ["data_length"] = 16384 };
        var description = MysqlCatalog.DescribeParts(columns, foreignKeys, indexes, info, null);
        Assert.Equal("int (auto_increment)", description.Fields[0].Type);
        Assert.Equal(DataExplorerFieldKey.Primary, description.Fields[0].Key);
        Assert.Equal(DataExplorerFieldKey.Foreign, description.Fields[1].Key);
        Assert.Equal("shops", description.Fields[1].References!.Object);
        Assert.True(description.Indexes[0].Primary);
        Assert.Equal("btree", description.Indexes[0].Type);
        Assert.Contains(description.Properties, p => p is { Name: "engine", Value: "InnoDB" });
        Assert.Contains(description.Properties, p => p is { Name: "data size", Value: "16 kB" });
    }

    [Fact]
    public void ReadsTheJsonPlan()
    {
        const string answer = """{"query_block":{"select_id":1,"cost_info":{"query_cost":"1.10"},"table":{"table_name":"t","access_type":"ref","key":"idx","rows_examined_per_scan":2,"cost_info":{"prefix_cost":"1.10"}}}}""";
        var tree = MysqlPlan.TreeOf(answer)!;
        Assert.NotNull(tree);
        var all = new List<DataExplorerPlanNode>();
        void Walk(DataExplorerPlanNode n) { all.Add(n); n.Children.ForEach(Walk); }
        Walk(tree);
        Assert.Contains(all, n => n.Label == "ref on t using idx" && n.Rows == 2);
        Assert.Null(MysqlPlan.TreeOf("not json"));
    }

    [Fact]
    public void TypeNamesAreLowerCase()
    {
        Assert.Equal("bigint unsigned", MysqlDataExplorerProvider.TypeNameOf("BIGINT UNSIGNED"));
        Assert.Null(MysqlDataExplorerProvider.TypeNameOf(null));
    }

    [Theory]
    [InlineData("BIGINT", typeof(ulong), "bigint unsigned")]
    [InlineData("BIGINT", typeof(long), "bigint")]
    [InlineData("INT", typeof(uint), "int unsigned")]
    [InlineData("MEDIUMINT", typeof(uint), "mediumint unsigned")]
    [InlineData("TINYINT", typeof(byte), "tinyint unsigned")]
    [InlineData("TINYINT", typeof(sbyte), "tinyint")]
    [InlineData("DECIMAL", typeof(decimal), "decimal")]
    [InlineData("VARCHAR", typeof(string), "varchar")]
    public void AnUnsignedIntegerKeepsItsFlagInTheTypeName(string driver, Type fieldType, string expected) =>
        Assert.Equal(expected, MysqlDataExplorerProvider.TypeNameOf(driver, fieldType));

    [Theory]
    [InlineData("03:04:05", "03:04:05")]
    [InlineData("-01:02:03", "-01:02:03")]
    [InlineData("34.22:59:59", "838:59:59")]
    [InlineData("-34.22:59:59", "-838:59:59")]
    [InlineData("00:00:01.5", "00:00:01.5")]
    public void ATimeIsWrittenAsMySqlWritesIt(string value, string expected) =>
        Assert.Equal(expected, MysqlDataExplorerProvider.TimeText(TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void AMySqlOrMariaDbTimeLimitIsATimeoutCode()
    {
        var options = new DataExplorerProviderOptions { Name = "x", Description = "x", Timeout = 250 };
        foreach (var number in new[] { 3024, 1969 })
        {
            var driverError = (MySqlConnector.MySqlException)Activator.CreateInstance(typeof(MySqlConnector.MySqlException), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, new object?[] { (MySqlConnector.MySqlErrorCode)number, null, "limit" }, null)!;
            var error = MysqlDataExplorerProvider.Translate(driverError, CancellationToken.None, options);
            Assert.Equal(DataExplorerErrorCodes.Timeout, Assert.IsType<DataExplorerException>(error).Code);
        }
    }
}

/// <summary>The pure parts of the MongoDB provider: values the driver read, inferred fields and the plan.</summary>
public class DataExplorerMongoSupportTests
{
    [Fact]
    public void ReadsDriverValuesAsPlainValues()
    {
        var id = ObjectId.GenerateNewId();
        Assert.Equal(id.ToString(), MongoSupport.ToPlainValue(id));
        Assert.Equal(9007199254740993L, MongoSupport.ToPlainValue(new BsonInt64(9007199254740993L)));
        Assert.Equal("123.456789012345678901234567890123", MongoSupport.ToPlainValue(Decimal128.Parse("123.456789012345678901234567890123")));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), MongoSupport.ToPlainValue(new BsonDateTime(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))));
        Assert.Equal(new byte[] { 1, 2, 3 }, MongoSupport.ToPlainValue(new BsonBinaryData(new byte[] { 1, 2, 3 })));
        Assert.Null(MongoSupport.ToPlainValue(BsonNull.Value));
        var uuid = new Guid("11111111-2222-4333-8444-555555555555");
        Assert.Equal("11111111-2222-4333-8444-555555555555", MongoSupport.ToPlainValue(new BsonBinaryData(uuid, GuidRepresentation.Standard)));
    }

    [Fact]
    public void ReadsSpecialValuesAsExtendedJsonLikeObjects()
    {
        var timestamp = (OrderedDictionary<string, object?>)MongoSupport.ToPlainValue(new BsonTimestamp(5, 7))!;
        var inner = (OrderedDictionary<string, object?>)timestamp["$timestamp"]!;
        Assert.Equal(5L, inner["t"]);
        Assert.Equal(7L, inner["i"]);
        var regex = (OrderedDictionary<string, object?>)MongoSupport.ToPlainValue(new BsonRegularExpression("^a", "i"))!;
        Assert.Equal("^a", regex["$regex"]);
        Assert.Equal("i", regex["$options"]);
        Assert.Equal(1L, ((OrderedDictionary<string, object?>)MongoSupport.ToPlainValue(BsonMinKey.Value)!)["$minKey"]);
        Assert.Equal(1L, ((OrderedDictionary<string, object?>)MongoSupport.ToPlainValue(BsonMaxKey.Value)!)["$maxKey"]);
    }

    [Fact]
    public void ADocumentRowKeepsTheKeyOrderAndNestsObjects()
    {
        var row = MongoSupport.DocumentRow(new BsonDocument { { "_id", 1 }, { "b", new BsonDocument("x", new BsonArray { 1, 2 }) }, { "a", "z" } });
        Assert.Equal(["_id", "b", "a"], row.Keys);
        Assert.Equal([1, 2], (List<object?>)((OrderedDictionary<string, object?>)row["b"]!)["x"]!);
    }

    [Fact]
    public void InfersFieldsWithTypesNullabilityAndOneLevelOfNesting()
    {
        var docs = new[]
        {
            BsonDocument.Parse("{\"_id\":1,\"name\":\"a\",\"address\":{\"city\":\"x\"},\"n\":1}"),
            BsonDocument.Parse("{\"_id\":2,\"name\":null,\"address\":{\"city\":\"y\"},\"n\":2.5}"),
        };
        var fields = MongoSupport.InferFields(docs).ToDictionary(f => f.Name);
        Assert.Equal(DataExplorerFieldKey.Primary, fields["_id"].Key);
        Assert.True(fields["name"].Nullable);
        Assert.Equal("double|int", fields["n"].Type);
        Assert.False(fields["n"].Nullable);
        Assert.Equal("string", fields["address.city"].Type);
        Assert.Equal("object", fields["address"].Type);
    }

    [Fact]
    public void ReadsTheWinningPlanAsATree()
    {
        var raw = BsonDocument.Parse("{\"queryPlanner\":{\"winningPlan\":{\"stage\":\"FETCH\",\"inputStage\":{\"stage\":\"IXSCAN\",\"indexName\":\"a_1\"}}}}");
        var plan = MongoSupport.PlanOf(raw);
        Assert.Equal("FETCH", plan.Label);
        Assert.Equal("IXSCAN", plan.Children[0].Label);
        Assert.Equal("a_1", plan.Children[0].Detail);
        Assert.Equal("PLAN", MongoSupport.PlanOf(new BsonDocument()).Label);
    }

    [Fact]
    public void ExtendedJsonWrappersBecomeDriverValues()
    {
        var value = MongoSupport.ToDriverValue(JsonNode.Parse("{\"_id\":{\"$oid\":\"507f1f77bcf86cd799439011\"},\"n\":{\"$numberLong\":\"9007199254740993\"}}"));
        Assert.Equal(BsonType.ObjectId, value["_id"].BsonType);
        Assert.Equal(9007199254740993L, value["n"].AsInt64);
        Assert.Throws<InvalidOperationException>(() => MongoSupport.ToDriverValue(JsonNode.Parse("{\"$oid\":\"nope\"}")));
    }
}

/// <summary>The pure parts of the Redis provider.</summary>
public class DataExplorerRedisSupportTests
{
    [Fact]
    public void ReadsQuotedArgumentsAndAnyWhitespace()
    {
        Assert.Equal(["SET", "a b", "c d"], RedisSupport.ParseCommandArgs("SET 'a b'\t\"c d\""));
        Assert.Equal(["GET", "x"], RedisSupport.ParseCommandArgs("  GET   x \n"));
        Assert.Empty(RedisSupport.ParseCommandArgs("   "));
    }

    [Theory]
    [InlineData("FLUSHALL", "acts on the whole server")]
    [InlineData("EVAL", "acts on the whole server")]
    [InlineData("CONFIG", "acts on the whole server")]
    [InlineData("NOPE", "Allowed commands")]
    public void RefusesCommandsThatActOnTheServerOrAreUnknown(string command, string reason) =>
        Assert.Contains(reason, RedisSupport.CommandRefusal(command, [])!);

    [Fact]
    public void AllowsTheWritesTheDotnetProviderAllowedBeforeAndRefusesSelect()
    {
        foreach (var command in new[] { "HMSET", "LPOP", "RPOP", "SREM", "ZREM", "APPEND", "INCRBY", "DECRBY" })
            Assert.Null(RedisSupport.CommandRefusal(command, ["k"]));
        Assert.Contains("'SELECT' is not allowed", RedisSupport.CommandRefusal("SELECT", ["1"]));
    }

    [Fact]
    public void ClassifiesTheNewlyAllowedWritesAsWritesForAReadOnlySource()
    {
        foreach (var query in new[] { "HMSET h f v", "LPOP l", "RPOP l", "SREM s a", "ZREM z a", "APPEND k v", "INCRBY n 5", "DECRBY n 5" })
            Assert.StartsWith("Read-only source", DataExplorerPolicy.ReadOnlyError(DataExplorerLanguage.Redis, query));
    }

    [Fact]
    public void ObjectAndMemoryNeedAReadingSubcommand()
    {
        Assert.Null(RedisSupport.CommandRefusal("OBJECT", ["encoding", "k"]));
        Assert.Contains("OBJECT FREQUENCY", RedisSupport.CommandRefusal("OBJECT", ["frequency", "k"])!);
        Assert.Null(RedisSupport.CommandRefusal("MEMORY", ["USAGE", "k"]));
        Assert.NotNull(RedisSupport.CommandRefusal("MEMORY", ["PURGE"]));
        Assert.Equal("Command 'KEYS' needs a pattern argument", RedisSupport.CommandRefusal("KEYS", []));
        Assert.Null(RedisSupport.CommandRefusal("GET", ["k"]));
    }

    [Fact]
    public void ListPatternEscapesPlainTextAndKeepsGlobs()
    {
        Assert.Equal("*", RedisSupport.ListPattern(null));
        Assert.Equal("*", RedisSupport.ListPattern("  "));
        Assert.Equal("*user*", RedisSupport.ListPattern("user"));
        Assert.Equal("user:*", RedisSupport.ListPattern("user:*"));
        Assert.Equal("*a\\]b*", RedisSupport.ListPattern("a]b"));
        Assert.Equal("a[bc]", RedisSupport.ListPattern("a[bc]"));
    }

    [Fact]
    public void ScoresAreNumbersWhenTheyReadBackTheSame()
    {
        Assert.Equal(7.5, RedisSupport.ScoreOf("7.5"));
        Assert.Equal(10d, RedisSupport.ScoreOf("10"));
        Assert.Equal("inf", RedisSupport.ScoreOf("inf"));
        Assert.Equal("0.30000000000000004000", RedisSupport.ScoreOf("0.30000000000000004000"));
    }

    [Fact]
    public void NextStreamIdIncrementsTheSequence()
    {
        Assert.Equal("1700000000000-6", RedisSupport.NextStreamId("1700000000000-5"));
        Assert.Equal("17-1", RedisSupport.NextStreamId("17"));
    }

    [Fact]
    public void BytesThatAreNotTextStayBytes()
    {
        Assert.Equal("zażółć 日本語", RedisSupport.DecodeBytes(Encoding.UTF8.GetBytes("zażółć 日本語")));
        Assert.Equal(new byte[] { 0xde, 0xad, 0xbe, 0xef }, RedisSupport.DecodeBytes([0xde, 0xad, 0xbe, 0xef]));
    }

    [Fact]
    public void NormalizesRepliesByCommand()
    {
        var (cols, rows) = RedisSupport.NormalizeResult("HGETALL", ["h"], new List<object?> { "a", "1", "b", "2" });
        Assert.Equal(["field", "value"], cols);
        Assert.Equal(2, rows.Count);
        (cols, rows) = RedisSupport.NormalizeResult("ZRANGE", ["z", "0", "-1", "WITHSCORES"], new List<object?> { "m", "1.5", "n", "2" });
        Assert.Equal(["member", "score"], cols);
        Assert.Equal(1.5, rows[0][1]);
        Assert.Equal(2d, rows[1][1]);
        (cols, rows) = RedisSupport.NormalizeResult("SCAN", ["0"], new List<object?> { "17", new List<object?> { "k1", "k2" } });
        Assert.Equal(["cursor", "key"], cols);
        Assert.Equal(["17", ""], rows[0]);
        Assert.Equal(["", "k2"], rows[2]);
        (cols, rows) = RedisSupport.NormalizeResult("LRANGE", ["l", "0", "-1"], new List<object?> { "x", "y" });
        Assert.Equal([1L, "y"], rows[1]);
        (cols, rows) = RedisSupport.NormalizeResult("GET", ["k"], null);
        Assert.Equal(["k", null], rows[0]);
        (cols, rows) = RedisSupport.NormalizeResult("INFO", [], "# Server\r\nredis_version:7.2\r\n\r\nrole:master\r\n");
        Assert.Equal(["redis_version", "7.2"], rows[0]);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void StreamEntriesBecomeOneRowPerField()
    {
        var entries = new List<object?> { new List<object?> { "1-0", new List<object?> { "a", "1", "b", "2" } }, new List<object?> { "2-0", new List<object?>() } };
        var rows = RedisSupport.StreamRows(entries);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["1-0", "b", "2"], rows[1]);
        Assert.Equal(["2-0", null, null], rows[2]);
    }

    [Fact]
    public void ReadsRedisUrisAndConnectionStrings()
    {
        var uri = RedisDataExplorerProvider.OptionsOf("redis://user:p%40ss@10.0.0.5:6380/2", 1000);
        Assert.Equal("user", uri.User);
        Assert.Equal("p@ss", uri.Password);
        Assert.Equal(2, uri.DefaultDatabase);
        Assert.False(uri.Ssl);
        Assert.True(RedisDataExplorerProvider.OptionsOf("rediss://h:6379", 1000).Ssl);
        Assert.Equal("secret", RedisDataExplorerProvider.OptionsOf("localhost:6379,password=secret", 1000).Password);
    }
}

/// <summary>The Elasticsearch provider's request reader, row shaping, big integers and, over a fake cluster, its requests.</summary>
public class DataExplorerElasticsearchSupportTests
{
    [Fact]
    public void ReadsAVerbAPathAQueryStringAndABody()
    {
        var request = ElasticsearchSupport.ParseRequest("POST products/_search?size=5&x=a%20b\n{\"query\":{\"match_all\":{}}}");
        Assert.Equal("POST", request.Method);
        Assert.Equal("/products/_search", request.Path);
        Assert.Equal("5", request.Querystring["size"]);
        Assert.Equal("a b", request.Querystring["x"]);
        Assert.NotNull(request.Body!["query"]);
        var bare = ElasticsearchSupport.ParseRequest("_cat/indices");
        Assert.Equal(("GET", "/_cat/indices"), (bare.Method, bare.Path));
        Assert.Throws<InvalidOperationException>(() => ElasticsearchSupport.ParseRequest("PATCH /x"));
        Assert.Throws<InvalidOperationException>(() => ElasticsearchSupport.ParseRequest("nonsense"));
    }

    [Fact]
    public void ClassifiesPaths()
    {
        Assert.True(ElasticsearchSupport.IsPlainSearchPath("/a,b/_search"));
        Assert.True(ElasticsearchSupport.IsPlainSearchPath("/_search"));
        Assert.False(ElasticsearchSupport.IsPlainSearchPath("/a/_msearch"));
        Assert.False(ElasticsearchSupport.IsPlainSearchPath("/_cat/_search"));
        Assert.True(ElasticsearchSupport.IsSearchPath("/_search/scroll"));
        Assert.True(ElasticsearchSupport.IsCatPath("/_cat/indices"));
        Assert.Equal("/a,b", ElasticsearchSupport.IndexPartOf("/a,b/_search"));
        Assert.Equal(string.Empty, ElasticsearchSupport.IndexPartOf("/_search"));
    }

    [Fact]
    public void BigIntegersBecomeTextAndEverythingElseStays()
    {
        var node = ElasticsearchSupport.ParseJsonKeepingBigIntegers("{\"a\":9007199254740993,\"b\":9007199254740991,\"c\":-9007199254740993,\"d\":1.5e300,\"s\":\"9007199254740993\",\"l\":[12345678901234567890]}")!;
        Assert.Equal("9007199254740993", node["a"]!.GetValue<string>());
        Assert.Equal(9007199254740991L, node["b"]!.GetValue<long>());
        Assert.Equal("-9007199254740993", node["c"]!.GetValue<string>());
        Assert.Equal(1.5e300, node["d"]!.GetValue<double>());
        Assert.Equal("9007199254740993", node["s"]!.GetValue<string>());
        Assert.Equal("12345678901234567890", node["l"]![0]!.GetValue<string>());
    }

    [Fact]
    public void FlattensObjectsAndMultiFields()
    {
        var mapping = JsonNode.Parse("{\"name\":{\"type\":\"text\",\"fields\":{\"keyword\":{\"type\":\"keyword\"}}},\"contact\":{\"properties\":{\"email\":{\"type\":\"keyword\"}}}}")!.AsObject();
        Assert.Equal(["name:text", "name.keyword:keyword", "contact.email:keyword"], ElasticsearchSupport.FlattenMapping(mapping).Select(f => $"{f.Name}:{f.Type}"));
    }

    [Fact]
    public void HitsBecomeIdIndexScoreThenSourceKeys()
    {
        var hits = new[]
        {
            JsonNode.Parse("{\"_id\":\"1\",\"_index\":\"i\",\"_score\":1.5,\"_source\":{\"a\":1,\"b\":{\"x\":1}},\"sort\":[1]}")!.AsObject(),
            JsonNode.Parse("{\"_id\":\"2\",\"_index\":\"i\",\"_score\":null,\"_source\":{\"c\":\"z\"},\"sort\":[2]}")!.AsObject(),
        };
        var (columns, rows) = ElasticsearchSupport.HitsToTable(hits);
        Assert.Equal(["_id", "_index", "_score", "a", "b", "c", "sort"], columns);
        Assert.Null(rows[1][2]);
        Assert.Null(rows[1][3]);
        Assert.IsType<OrderedDictionary<string, object?>>(rows[0][4]);
        Assert.Equal(["_id", "_index", "_score", "a", "b", "c"], ElasticsearchSupport.HitsToTable(hits, null, includeSort: false).Columns);
        var later = ElasticsearchSupport.HitsToTable([hits[1]], columns);
        Assert.Equal("z", later.Rows[0][5]);
    }

    [Fact]
    public void SaysWhatTheEngineAnswered()
    {
        var body = JsonNode.Parse("{\"error\":{\"type\":\"parsing_exception\",\"reason\":\"unknown query [nope]\"},\"status\":400}");
        Assert.Equal("Elasticsearch answered 400: unknown query [nope] (parsing_exception)", ElasticsearchSupport.EngineMessage(400, body, "x"));
        Assert.Equal("Elasticsearch answered 401: Unauthorized", ElasticsearchSupport.EngineMessage(401, JsonNode.Parse("{\"error\":\"Unauthorized\"}"), "x"));
        Assert.Equal("Elasticsearch answered 500: request failed", ElasticsearchSupport.EngineMessage(500, null, "request failed"));
    }

    [Fact]
    public void ASortOnATextFieldUsesItsKeywordSibling()
    {
        var fields = new List<DataExplorerField>
        {
            new() { Name = "name", Type = "text" }, new() { Name = "name.keyword", Type = "keyword" }, new() { Name = "bio", Type = "text" }, new() { Name = "price", Type = "float" },
        };
        Assert.Equal("{\"name.keyword\":{\"order\":\"desc\"}}", ElasticsearchDataExplorerProvider.SortClause(fields, "name", true).ToJsonString());
        Assert.Equal("{\"price\":{\"order\":\"asc\"}}", ElasticsearchDataExplorerProvider.SortClause(fields, "price", false).ToJsonString());
        Assert.Contains("keyword sub-field", Assert.Throws<InvalidOperationException>(() => ElasticsearchDataExplorerProvider.SortClause(fields, "bio", false)).Message);
        Assert.Throws<InvalidOperationException>(() => ElasticsearchDataExplorerProvider.SortClause(fields, "_id", false));
        Assert.Throws<InvalidOperationException>(() => ElasticsearchDataExplorerProvider.SortClause(fields, "nope", false));
    }

    // ── Over a fake cluster ──────────────────────────────────────────

    private sealed class FakeCluster(Func<HttpRequestMessage, string?, (int Status, string Body)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body)> Calls { get; } = [];
        public List<string?> Authorization { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.Method, request.RequestUri!.ToString(), body));
            Authorization.Add(request.Headers.Authorization?.ToString());
            var (status, text) = answer(request, body);
            return new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static DataExplorerExecutionContext Context(string query, int maxRows = 1000) => new()
    {
        Query = query,
        MaxRows = maxRows,
        Options = new DataExplorerProviderOptions { Name = "es", Description = "es", Language = DataExplorerLanguage.Elasticsearch, Timeout = 5000, MaxRows = maxRows },
    };

    private static string HitsJson(int from, int count, int total) =>
        "{\"hits\":{\"total\":{\"value\":" + total + ",\"relation\":\"eq\"},\"hits\":[" +
        string.Join(",", Enumerable.Range(from, count).Select(n => $"{{\"_id\":\"{n}\",\"_index\":\"i\",\"_score\":null,\"_source\":{{\"n\":{n}}},\"sort\":[{n},{n}]}}")) + "]}}";

    [Fact]
    public async Task APostSearchGetsTheRowCapAndTheTimeoutPushedDown()
    {
        var cluster = new FakeCluster((_, _) => (200, HitsJson(1, 3, 3)));
        var provider = new ElasticsearchDataExplorerProvider("http://es:9200", cluster);
        var result = await provider.ExecuteAsync(Context("GET /i/_search\n{\"query\":{\"match_all\":{}}}", 10));
        Assert.True(result.Success);
        var sent = JsonNode.Parse(cluster.Calls[0].Body!)!;
        Assert.Equal(11, sent["size"]!.GetValue<int>());
        Assert.Equal("5000ms", sent["timeout"]!.GetValue<string>());
        // a hit that carries sort values answers them as a column, as in the Node server
        Assert.Equal(["_id", "_index", "_score", "n", "sort"], result.Columns);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task AResponseThatIsNoTable_IsTheTextTheEngineSent_NumbersAsItWroteThem()
    {
        const string text = "{\"_id\":\"1\",\"_source\":{\"price\":1.0,\"big\":9007199254740993,\"exp\":1.0E21}}";
        var cluster = new FakeCluster((_, _) => (200, text));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /i/_doc/1"));
        Assert.Equal(["response"], result.Columns);
        Assert.Equal(text, Assert.Single((object?[])result.Rows![0]!));
    }

    [Fact]
    public async Task ABigIntegerOfAHitIsABigInteger_AndItsSortValueGoesBackAsDigitsInAString()
    {
        var cluster = new FakeCluster((_, _) => (200, "{\"hits\":{\"total\":{\"value\":1,\"relation\":\"eq\"},\"hits\":[{\"_id\":\"1\",\"_source\":{\"n\":9007199254740993},\"sort\":[9007199254740993]}]}}"));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /i/_search"));
        var row = (object?[])result.Rows![0];
        Assert.Equal(System.Numerics.BigInteger.Parse("9007199254740993"), Assert.IsType<System.Numerics.BigInteger>(row[3]));
        Assert.Equal("bigint", DataExplorerValues.Normalize(row[3]).Type);
    }

    [Fact]
    public async Task ASearchCutAtTheCapSaysItWasTruncated()
    {
        var cluster = new FakeCluster((_, _) => (200, HitsJson(1, 6, 100)));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /i/_search", 5));
        Assert.Equal(5, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task HitsAndAggregationsAreTwoSets()
    {
        var cluster = new FakeCluster((_, _) => (200, "{\"hits\":{\"total\":{\"value\":1,\"relation\":\"eq\"},\"hits\":[{\"_id\":\"1\",\"_index\":\"i\",\"_score\":1,\"_source\":{\"a\":1}}]},\"aggregations\":{\"c\":{\"buckets\":[{\"key\":\"books\",\"doc_count\":100}]}}}"));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /i/_search\n{\"aggs\":{}}"));
        Assert.Equal(["hits", "aggregations"], result.Results!.Select(r => r.Statement));
        Assert.Equal(["aggregation", "value"], result.Results![1].Columns);
    }

    [Fact]
    public async Task AnEngineErrorIsAnErrorWithTheEnginesReason()
    {
        var cluster = new FakeCluster((_, _) => (404, "{\"error\":{\"type\":\"index_not_found_exception\",\"reason\":\"no such index [x]\"},\"status\":404}"));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /x/_search"));
        Assert.False(result.Success);
        Assert.Equal("Elasticsearch answered 404: no such index [x] (index_not_found_exception)", result.Error);
    }

    [Fact]
    public async Task ACatRequestAsksForJsonAndKeepsTheColumnsOfTheFirstRecord()
    {
        var cluster = new FakeCluster((_, _) => (200, "[{\"index\":\"a\",\"docs.count\":\"3\"},{\"index\":\"b\",\"docs.count\":\"4\"}]"));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET _cat/indices"));
        Assert.Contains("format=json", cluster.Calls[0].Url);
        Assert.Equal(["index", "docs.count"], result.Columns);
        Assert.Equal(2, result.RowCount);
    }

    [Fact]
    public async Task ALongAboveTwoToThe53ReachesTheClientAsItsDigits()
    {
        var cluster = new FakeCluster((_, _) => (200, "{\"hits\":{\"total\":{\"value\":1,\"relation\":\"eq\"},\"hits\":[{\"_id\":\"1\",\"_index\":\"i\",\"_score\":1,\"_source\":{\"big\":9007199254740993}}]}}"));
        var result = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(Context("GET /i/_search"));
        Assert.Equal("9007199254740993", DataExplorerValues.Normalize(((object?[])result.Rows![0])[3]).Value);
    }

    [Fact]
    public async Task AnExportReadsSeveralChunksWithSearchAfterOnAPointInTime()
    {
        // Regression: the user's sort nodes were attached to the first chunk's body and failed the second ("The node already has a parent")
        var searches = 0;
        var cluster = new FakeCluster((request, body) =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("_pit") && request.Method == HttpMethod.Post) return (200, "{\"id\":\"pit-1\"}");
            if (url.Contains("_pit") && request.Method == HttpMethod.Delete) return (200, "{\"succeeded\":true}");
            searches++;
            var sent = JsonNode.Parse(body!)!;
            Assert.Equal("pit-1", sent["pit"]!["id"]!.GetValue<string>());
            Assert.Equal(2, sent["sort"]!.AsArray().Count);
            if (searches == 2) Assert.Equal(500, sent["search_after"]!.AsArray()[0]!.GetValue<int>());
            return searches switch { 1 => (200, HitsJson(1, 500, 700)), 2 => (200, HitsJson(501, 200, 700)), _ => (200, HitsJson(1, 0, 700)) };
        });
        var provider = new ElasticsearchDataExplorerProvider("http://es:9200", cluster);
        var chunks = new List<int>();
        List<string>? firstColumns = null;
        var done = await provider.ExportRowsAsync(Context("GET /i/_search\n{\"query\":{\"match_all\":{}},\"sort\":[{\"n\":\"asc\"}]}", 100000), (columns, rows) =>
        {
            firstColumns ??= columns;
            Assert.Equal(firstColumns, columns);
            chunks.Add(rows.Count);
            return Task.CompletedTask;
        });
        Assert.True(done);
        Assert.Equal([500, 200], chunks);
        Assert.Equal(2, searches);
        Assert.Contains(cluster.Calls, c => c.Method == HttpMethod.Delete && c.Url.Contains("_pit"));
        Assert.Contains("sort", firstColumns!);
    }

    [Fact]
    public async Task AnExportWithoutAPointInTimeFallsBackToFromAndSize()
    {
        var cluster = new FakeCluster((request, body) =>
        {
            if (request.RequestUri!.ToString().Contains("_pit")) return (400, "{\"error\":{\"type\":\"x\",\"reason\":\"no pit\"}}");
            var sent = JsonNode.Parse(body!)!;
            var from = sent["from"]!.GetValue<int>();
            return (200, HitsJson(from + 1, from == 0 ? 500 : 20, 520));
        });
        var rows = 0;
        await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExportRowsAsync(Context("GET /i/_search", 100000), (_, chunk) =>
        {
            rows += chunk.Count;
            return Task.CompletedTask;
        });
        Assert.Equal(520, rows);
    }

    [Fact]
    public async Task ExplainAsksTheClusterToValidateAndRewriteTheQuery()
    {
        var cluster = new FakeCluster((_, _) => (200, "{\"valid\":true,\"explanations\":[{\"index\":\"i\",\"valid\":true,\"explanation\":\"category:books\"}]}"));
        var plan = await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExplainAsync(Context("GET /i/_search\n{\"query\":{\"term\":{\"category\":\"books\"}}}"));
        Assert.Equal(DataExplorerPlanFormat.Text, plan!.Format);
        Assert.Equal("i: category:books", plan.Text);
        Assert.Contains("_validate/query", cluster.Calls[0].Url);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExplainAsync(Context("POST /i/_delete_by_query\n{}")));
    }

    [Fact]
    public async Task BrowseRefusesAPagePast10000Documents()
    {
        var provider = new ElasticsearchDataExplorerProvider("http://es:9200", new FakeCluster((_, _) => (200, HitsJson(1, 1, 1))));
        var obj = new DataExplorerObject { Name = "i", Label = "i", Type = "index" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.BrowseObjectAsync(obj, new DataExplorerBrowseRequest { Object = "i", Page = 101, Size = 100 }, null, new DataExplorerOperationContext { Options = Context("x").Options }));
        Assert.Contains("10,000", error.Message);
    }

    [Fact]
    public async Task ASlowClusterEndsAsTheSourcesTimeout()
    {
        var slow = new SlowHandler();
        var context = Context("GET /i/_search");
        context.Options.Timeout = 100;
        var error = await Assert.ThrowsAsync<DataExplorerException>(() => new ElasticsearchDataExplorerProvider("http://es:9200", slow).ExecuteAsync(context));
        Assert.Equal(DataExplorerErrorCodes.Timeout, error.Code);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task UserInfoOfTheNodeUrlBecomesBasicAuthentication()
    {
        var cluster = new FakeCluster((_, _) => (200, "{}"));
        var provider = new ElasticsearchDataExplorerProvider("https://elastic:p%40ss@es:9200", cluster);
        await provider.ExecuteAsync(Context("GET /_cluster/health"));
        Assert.Equal("https://es:9200/_cluster/health", cluster.Calls[0].Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("elastic:p@ss")), cluster.Authorization[0]);
    }
}

/// <summary>The pure parts of the SQL Server provider. The real server is covered by DataExplorerRealMssqlTests (Azure SQL Edge).</summary>
public class DataExplorerMssqlSupportTests
{
    [Theory]
    [InlineData("03:04:05.1234567", "03:04:05.1234567")]
    [InlineData("03:04:05.5000000", "03:04:05.5")]
    [InlineData("03:04:05", "03:04:05")]
    [InlineData("03:04:05.0100000", "03:04:05.01")]
    [InlineData("23:59:59.9999999", "23:59:59.9999999")]
    [InlineData("00:00:00", "00:00:00")]
    public void ATimeIsWrittenAsSqlServerWritesIt(string value, string expected) =>
        Assert.Equal(expected, MssqlDataExplorerProvider.TimeText(TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void AUniqueidentifierIsLowerCaseWithDashes() =>
        Assert.Equal("6f9619ff-8b86-d011-b42d-00c04fc964ff", MssqlDataExplorerProvider.GuidText(Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF")));

    [Fact]
    public void QuotesWithBrackets()
    {
        Assert.Equal("[a]]b]", MssqlCatalog.QuoteIdent("a]b"));
        Assert.Equal("[dbo].[o]]rders]", MssqlCatalog.QualifiedName(new MssqlObjectRef("dbo", "o]rders")));
    }

    [Fact]
    public void TheDefaultSchemaIsBareAndOthersAreQualified()
    {
        Assert.Equal("Orders", MssqlCatalog.ObjectNameOf("dbo", "Orders"));
        Assert.Equal("sales.Orders", MssqlCatalog.ObjectNameOf("sales", "Orders"));
        var reference = MssqlCatalog.ObjectRefOf(new DataExplorerObject { Name = "sales.Orders", Namespace = "sales", Label = "sales.Orders", Type = "table" });
        Assert.Equal(new MssqlObjectRef("sales", "Orders"), reference);
        Assert.Equal(new MssqlObjectRef("dbo", "t"), MssqlCatalog.ObjectRefOf(new DataExplorerObject { Name = "t", Label = "t", Type = "table" }));
    }

    [Theory]
    [InlineData("varchar", 120, 0, 0, "varchar(120)")]
    [InlineData("varchar", -1, 0, 0, "varchar(max)")]
    [InlineData("nvarchar", 240, 0, 0, "nvarchar(120)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varbinary", 16, 0, 0, "varbinary(16)")]
    [InlineData("numeric", 9, 10, 2, "numeric(10,2)")]
    [InlineData("datetime2", 8, 27, 3, "datetime2(3)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void WritesCatalogTypesAsSqlServerDoes(string name, int maxLength, int precision, int scale, string expected) =>
        Assert.Equal(expected, MssqlCatalog.TypeText(new MssqlCatalogRow { ["type_name"] = name, ["max_length"] = maxLength, ["precision"] = precision, ["scale"] = scale }));

    [Theory]
    [InlineData("NVARCHAR", 50, null, null, "nvarchar(50)")]
    [InlineData("nvarchar", int.MaxValue, null, null, "nvarchar(max)")]
    [InlineData("varbinary", 8000, null, null, "varbinary(8000)")]
    [InlineData("decimal", 9, 10, 2, "decimal(10,2)")]
    [InlineData("datetimeoffset", 10, 34, 7, "datetimeoffset(7)")]
    [InlineData("Int", 4, 10, 0, "int")]
    [InlineData("sys.hierarchyid", null, null, null, "hierarchyid")]
    public void WritesResultColumnTypesFromTheDriver(string name, int? size, int? precision, int? scale, string expected) =>
        Assert.Equal(expected, MssqlCatalog.ColumnTypeName(name, size, precision, scale));

    [Fact]
    public void ShapesTablesAndViewsOfEverySchema()
    {
        var rows = new[]
        {
            new MssqlCatalogRow { ["schema_name"] = "dbo", ["table_name"] = "Orders", ["kind"] = "U ", ["column_name"] = "Id", ["type_name"] = "int", ["max_length"] = 4, ["is_nullable"] = false, ["is_primary"] = 1 },
            new MssqlCatalogRow { ["schema_name"] = "dbo", ["table_name"] = "Orders", ["kind"] = "U ", ["column_name"] = "Note", ["type_name"] = "nvarchar", ["max_length"] = 200, ["is_nullable"] = true, ["is_primary"] = 0 },
            new MssqlCatalogRow { ["schema_name"] = "sales", ["table_name"] = "Totals", ["kind"] = "V ", ["column_name"] = null },
        };
        var tables = MssqlCatalog.SchemaTablesOf(rows);
        Assert.Equal(["Orders", "sales.Totals"], tables.Select(t => t.Name));
        Assert.Equal(["table", "view"], tables.Select(t => t.Type));
        Assert.Equal("sales", tables[1].Namespace);
        Assert.Equal(["int", "nvarchar(100)"], tables[0].Columns.Select(c => c.Type));
        Assert.True(tables[0].Columns[0].PrimaryKey);
        Assert.True(tables[0].Columns[1].Nullable);
        Assert.Empty(tables[1].Columns);
    }

    [Fact]
    public void DescribesIdentityComputedKeysIndexesAndStatistics()
    {
        var columns = new[]
        {
            new MssqlCatalogRow { ["name"] = "Id", ["type_name"] = "int", ["max_length"] = 4, ["is_nullable"] = false, ["is_identity"] = true },
            new MssqlCatalogRow { ["name"] = "CustomerId", ["type_name"] = "int", ["max_length"] = 4, ["is_nullable"] = true },
            new MssqlCatalogRow { ["name"] = "Total", ["type_name"] = "money", ["max_length"] = 8, ["is_nullable"] = true, ["is_computed"] = true, ["is_persisted"] = true, ["default_value"] = "((0))" },
            new MssqlCatalogRow { ["name"] = "Code", ["type_name"] = "varchar", ["max_length"] = 10, ["is_nullable"] = true },
        };
        var indexes = new[]
        {
            new MssqlCatalogRow { ["index_name"] = "PK_Orders", ["is_unique"] = true, ["is_primary_key"] = true, ["type_desc"] = "CLUSTERED", ["column_name"] = "Id" },
            new MssqlCatalogRow { ["index_name"] = "UX_Code", ["is_unique"] = true, ["is_primary_key"] = false, ["type_desc"] = "NONCLUSTERED", ["column_name"] = "Code" },
        };
        var foreignKeys = new[] { new MssqlCatalogRow { ["name"] = "FK_Customer", ["column_name"] = "CustomerId", ["ref_schema"] = "sales", ["ref_table"] = "Customers", ["ref_column"] = "Id" } };
        var info = new MssqlCatalogRow { ["kind"] = "U ", ["comment"] = "orders" };
        var stats = new MssqlCatalogRow { ["row_count"] = 1200L, ["data_pages"] = 2L, ["used_pages"] = 4L };
        var description = MssqlCatalog.DescribeParts(columns, indexes, foreignKeys, info, stats);
        Assert.Equal("int (identity)", description.Fields[0].Type);
        Assert.Equal(DataExplorerFieldKey.Primary, description.Fields[0].Key);
        Assert.False(description.Fields[0].Nullable);
        Assert.Equal(DataExplorerFieldKey.Foreign, description.Fields[1].Key);
        Assert.Equal("sales.Customers", description.Fields[1].References!.Object);
        Assert.Equal("money (computed, persisted)", description.Fields[2].Type);
        Assert.Equal("((0))", description.Fields[2].Default);
        Assert.Equal(DataExplorerFieldKey.Unique, description.Fields[3].Key);
        Assert.Equal("nonclustered", description.Indexes[1].Type);
        Assert.Equal("FK_Customer", description.References[0].Name);
        Assert.Equal(["type=table", "estimated rows=1200", "data size=16 kB", "index size=16 kB", "comment=orders"], description.Properties.Select(p => $"{p.Name}={p.Value}"));
    }

    [Fact]
    public void ABrowsePageIsOrderedByTheSortThenTheKeyAndQuotedPerPart()
    {
        var columns = new[]
        {
            new MssqlCatalogRow { ["name"] = "a", ["pk_position"] = 2 },
            new MssqlCatalogRow { ["name"] = "b]", ["pk_position"] = 1 },
            new MssqlCatalogRow { ["name"] = "c", ["pk_position"] = 0 },
        };
        var text = MssqlDataExplorerProvider.BrowseText(new MssqlObjectRef("sales", "t"), columns, ["a", "c"], new DataExplorerBrowseSort { Field = "c", Descending = true });
        Assert.Equal("SELECT [a], [c] FROM [sales].[t] ORDER BY [c] DESC, [b]]] ASC, [a] ASC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY", text);
        var keyless = MssqlDataExplorerProvider.BrowseText(new MssqlObjectRef("dbo", "t"), [new MssqlCatalogRow { ["name"] = "x", ["pk_position"] = 0 }], null, null);
        Assert.Equal("SELECT * FROM [dbo].[t] ORDER BY [x] ASC OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY", keyless);
    }

    [Fact]
    public void ReadsTheShowplanXmlAsATree()
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements><StmtSimple>
            <QueryPlan><RelOp PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="3" EstimatedTotalSubtreeCost="0.5" EstimateIO="0" Parallel="0">
              <NestedLoops><RelOp PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="10" EstimatedTotalSubtreeCost="0.1">
                <IndexScan><Object Database="[d]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan></RelOp>
              <RelOp PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1" EstimatedTotalSubtreeCost="0.2"><IndexScan><Object Schema="[dbo]" Table="[Customers]" /></IndexScan></RelOp></NestedLoops>
            </RelOp></QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
            """;
        var tree = MssqlPlan.TreeOf(xml)!;
        Assert.Equal("Nested Loops (Inner Join)", tree.Label);
        Assert.Equal(0.5, tree.Cost);
        Assert.Equal(3, tree.Rows);
        Assert.Contains(tree.Properties!, p => p is { Name: "EstimateIO", Value: "0" });
        Assert.Equal(["Clustered Index Scan", "Index Seek"], tree.Children.Select(c => c.Label));
        Assert.Equal("dbo.Orders (PK_Orders)", tree.Children[0].Detail);
        Assert.Equal("dbo.Customers", tree.Children[1].Detail);
        Assert.Null(MssqlPlan.TreeOf("<ShowPlanXML />"));
    }

    [Fact]
    public void SeveralTopOperatorsAreHeldByAQueryPlanNode()
    {
        var tree = MssqlPlan.TreeOf("<a><RelOp PhysicalOp=\"A\"/><RelOp PhysicalOp=\"B\"></RelOp></a>")!;
        Assert.Equal("Query plan", tree.Label);
        Assert.Equal(["A", "B"], tree.Children.Select(c => c.Label));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(500, 1)]
    [InlineData(1000, 1)]
    [InlineData(1001, 2)]
    [InlineData(30000, 30)]
    public void TheCommandTimeoutIsTheSourcesTimeoutRoundedUpToASecond(int ms, int seconds) =>
        Assert.Equal(seconds, MssqlDataExplorerProvider.CommandTimeoutOf(ms));

    [Fact]
    public void TheRowCapReadsOneRowMore()
    {
        var context = new DataExplorerExecutionContext { Query = "x", MaxRows = 1000, Options = new DataExplorerProviderOptions { Name = "x", Description = "x" } };
        Assert.Equal(1001, MssqlDataExplorerProvider.LimitOf(context));
        context.MaxRows = 0;
        context.Options.MaxRows = 0;
        Assert.Equal(0, MssqlDataExplorerProvider.LimitOf(context));
    }

    [Fact]
    public void TheCommandTimeoutOfTheDriverIsATimeoutCode()
    {
        var options = new DataExplorerProviderOptions { Name = "x", Description = "x", Timeout = 500 };
        var other = new InvalidOperationException("x");
        Assert.Same(other, MssqlDataExplorerProvider.Translate(other, CancellationToken.None, options));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.IsType<OperationCanceledException>(MssqlDataExplorerProvider.Translate(other, cts.Token, options));
    }

    [Fact]
    public void ValuesTheDriverGivesStayJsonSafe()
    {
        Assert.Null(MssqlDataExplorerProvider.Plain(DBNull.Value));
        Assert.Equal(5L, MssqlDataExplorerProvider.Plain(5L));
        Assert.Equal("1.5", MssqlDataExplorerProvider.Plain(new System.Data.SqlTypes.SqlDouble(1.5)));
        Assert.Equal(new byte[] { 1 }, MssqlDataExplorerProvider.Plain(new byte[] { 1 }));
    }
}

/// <summary>Regression: a document row (an ordered dictionary, which is also a list) was read as a row of cells, so an export wrote its keys and values as two cells.</summary>
public class DataExplorerDocumentRowExportTests
{
    private static OrderedDictionary<string, object?> Document(int id, string name) => new() { ["_id"] = id, ["name"] = name };

    [Fact]
    public async Task ADocumentRowIsExportedUnderItsKeys()
    {
        using var csv = new MemoryStream();
        var writer = new DataExplorerExportWriter(DataExplorerExportFormat.Csv, csv);
        await writer.OnRowsAsync(null, [Document(1, "a"), Document(2, "b")]);
        await writer.EndAsync();
        Assert.Equal("_id,name\r\n1,a\r\n2,b\r\n", Encoding.UTF8.GetString(csv.ToArray()).TrimStart('﻿'));

        using var json = new MemoryStream();
        var jsonWriter = new DataExplorerExportWriter(DataExplorerExportFormat.Json, json);
        await jsonWriter.OnRowsAsync(null, [Document(1, "a")]);
        await jsonWriter.EndAsync();
        using var parsed = JsonDocument.Parse(json.ToArray());
        Assert.Equal("a", parsed.RootElement[0].GetProperty("name").GetString());
    }

    [Fact]
    public void ADocumentRowStaysADocumentWhenAResultSetIsFinished()
    {
        var set = new DataExplorerResultSet { Columns = null, Rows = [Document(1, "a"), new object?[] { 1 }.Length == 1 ? Document(2, "b") : null!] };
        var options = new DataExplorerProviderOptions { Name = "x", Description = "x" };
        Assert.Null(DataExplorerSets.FinishSet(set, options, new DataExplorerSets.FinishOptions(100)));
        Assert.All(set.Rows, row => Assert.IsNotType<object[]>(row));
        Assert.Equal("{\"_id\":1,\"name\":\"a\"}", JsonSerializer.Serialize(set.Rows[0]));
    }
}

/// <summary>Values PostgreSQL writes in its own text that the driver turns into .NET types (found by comparing with the Node server on a real database).</summary>
public class DataExplorerPostgresValueTests
{
    [Theory]
    [InlineData("7FFFFFFF", 4, "infinity")]
    [InlineData("80000000", 4, "-infinity")]
    [InlineData("002C95D3", 4, null)] // 9999-12-31 is a date, not infinity
    [InlineData("7FFFFFFFFFFFFFFF", 8, "infinity")]
    [InlineData("8000000000000000", 8, "-infinity")]
    [InlineData("00000000000F4240", 8, null)]
    public void InfinityIsReadFromTheBinaryFormAndNotFromTheDriversLimit(string hex, int size, string? expected) =>
        Assert.Equal(expected, PostgresDataExplorerProvider.InfinityOf(Convert.FromHexString(hex), size));

    [Theory]
    // The binary forms are what a real PostgreSQL 17 sent (numeric_send)
    [InlineData("000B00070000000C000C0D801ED204D2162E23340D801ED204D2162E2334", "123456789012345678901234567890.123456789012")]
    [InlineData("00000000C0000000", "NaN")]
    [InlineData("00000000D0000000", "Infinity")]
    [InlineData("00000000F0000000", "-Infinity")]
    [InlineData("0002000000000002000C1388", "12.50")]
    [InlineData("0001FFFF0000000403E8", "0.1000")]
    [InlineData("0001FFFE0000000803E8", "0.00001000")]
    [InlineData("0001FFFF000000040001", "0.0001")]
    [InlineData("000200000000000404D2162E", "1234.5678")]
    [InlineData("0000000000000002", "0.00")]
    [InlineData("0000000000000000", "0")]
    [InlineData("00010002400000000001", "-100000000")]
    [InlineData("00010005000000000001", "100000000000000000000")]
    public void ANumericIsWrittenAsPostgreSqlWritesIt(string hex, string expected) =>
        Assert.Equal(expected, PostgresDataExplorerProvider.NumericText(Convert.FromHexString(hex)));

    [Theory]
    [InlineData("03:04:05+02:00", "03:04:05+02")]
    [InlineData("03:04:05-05:30", "03:04:05-05:30")]
    [InlineData("03:04:05.500+00:00", "03:04:05.5+00")]
    public void ATimeWithAZoneIsWrittenAsPostgreSqlWritesIt(string value, string expected) =>
        Assert.Equal(expected, PostgresDataExplorerProvider.TimeTzText(DateTimeOffset.Parse("0001-01-01T" + value, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(0, 1, 7_200_000_000L, "1 day 02:00:00")]
    [InlineData(14, 0, 0L, "1 year 2 mons")]
    [InlineData(0, 0, 0L, "00:00:00")]
    [InlineData(1, -3, 1_500_000L, "1 mon -3 days +00:00:01.5")]
    [InlineData(0, 0, -3_661_000_000L, "-01:01:01")]
    [InlineData(24, 2, 0L, "2 years 2 days")]
    public void AnIntervalIsWrittenInPostgreSqlsDefaultStyle(int months, int days, long micro, string expected) =>
        Assert.Equal(expected, PostgresDataExplorerProvider.IntervalText(new NpgsqlTypes.NpgsqlInterval(months, days, micro)));
}

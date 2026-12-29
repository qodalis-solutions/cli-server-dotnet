using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// A provider with a relations answer of its own and an access answer that asks the server for the objects (port of the fake
/// provider of Node's <c>data-explorer-relations-access.test.ts</c>).
/// </summary>
internal sealed class RelationsFakeProvider : IDataExplorerProvider
{
    public static DataExplorerRelationObject Obj(string name, (string Name, DataExplorerFieldKey? Key)[] fields, string? ns = null) => new()
    {
        Name = name,
        Namespace = ns,
        Type = "table",
        Fields = fields.Select(f => new DataExplorerRelationField { Name = f.Name, Type = "int", Key = f.Key }).ToList(),
    };

    public static (string, DataExplorerFieldKey?) F(string name, DataExplorerFieldKey? key = null) => (name, key);

    public static DataExplorerRelation Fk(string from, string[] fromFields, string to, string[] toFields, string? onDelete = null, string? onUpdate = null) => new()
    {
        Name = $"fk_{from}_{to}",
        From = new DataExplorerRelationEnd { Object = from, Fields = [.. fromFields] },
        To = new DataExplorerRelationEnd { Object = to, Fields = [.. toFields] },
        OnDelete = onDelete,
        OnUpdate = onUpdate,
    };

    public static DataExplorerRelationsResult Standard() => new()
    {
        Objects =
        [
            Obj("customers", [F("id", DataExplorerFieldKey.Primary), F("email"), F("ssn")]),
            Obj("sales.orders", [F("id", DataExplorerFieldKey.Primary), F("customer_id", DataExplorerFieldKey.Foreign)], "sales"),
            Obj("order items", [F("order_id", DataExplorerFieldKey.Foreign), F("line", DataExplorerFieldKey.Primary), F("sku")]),
            Obj("audit", [F("id", DataExplorerFieldKey.Primary)]),
            Obj("employees", [F("id", DataExplorerFieldKey.Primary), F("manager_id", DataExplorerFieldKey.Foreign)]),
        ],
        Relations =
        [
            Fk("sales.orders", ["customer_id"], "customers", ["id"], "cascade", "no action"),
            Fk("order items", ["order_id", "line"], "sales.orders", ["id", "customer_id"]),
            Fk("employees", ["manager_id"], "employees", ["id"]),
            Fk("audit", ["id"], "customers", ["id"]),
        ],
    };

    private readonly bool _withMembers;
    private readonly DataExplorerRelationsResult _relations;

    public RelationsFakeProvider(bool withMembers = true, DataExplorerRelationsResult? relations = null)
    {
        _withMembers = withMembers;
        _relations = relations ?? Standard();
    }

    public List<DataExplorerRelationsRequest> RelationCalls { get; } = [];
    public int AccessCalls { get; set; }
    public Func<DataExplorerAccessRequest, Task<DataExplorerAccessResult>>? Access { get; set; }
    public Func<DataExplorerRelationsRequest, CancellationToken, Task<DataExplorerRelationsResult?>>? Relations { get; set; }
    public int ObjectListings { get; private set; }

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(FullDataExplorerProvider.Ok(context.Options.Name));

    public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        ObjectListings++;
        var all = _relations.Objects.Select(o => new DataExplorerObject { Name = o.Name, Namespace = o.Namespace, Label = o.Namespace != null ? o.Name.Split('.').Last() : o.Name, Type = o.Type }).ToList();
        var size = request.Size ?? 50;
        var page = request.Page ?? 1;
        return Task.FromResult<DataExplorerObjectListing?>(new() { Items = all.Skip((page - 1) * size).Take(size).ToList(), Total = all.Count });
    }

    public Task<DataExplorerRelationsResult?> ListRelationsAsync(DataExplorerRelationsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        if (!_withMembers) return Task.FromResult<DataExplorerRelationsResult?>(null);
        RelationCalls.Add(request);
        if (Relations != null) return Relations(request, cancellationToken);
        return Task.FromResult<DataExplorerRelationsResult?>(Clone(_relations));
    }

    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        if (!_withMembers) return null;
        if (Access != null) return await Access(request);
        AccessCalls++;
        var listed = await request.Objects();
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = "app_ro", Host = "10.0.0.1", Database = "shop", Superuser = false },
            Roles = ["readers"],
            Server = new DataExplorerAccessServer { Product = "Fake", Version = "1.0" },
            Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.Some, Write = DataExplorerAccessLevel.None, Ddl = DataExplorerAccessFlag.No, Admin = DataExplorerAccessFlag.No },
            Objects =
            [
                .. listed.Select(o => new DataExplorerAccessObject { Object = o.Name, Namespace = o.Namespace, Privileges = ["select"] }),
                new DataExplorerAccessObject { Object = "hidden_by_provider_mistake", Privileges = ["select"] },
            ],
            Grants = ["GRANT SELECT ON shop.* TO app_ro"],
            Notes = ["from the provider"],
        };
    }

    private static DataExplorerRelationsResult Clone(DataExplorerRelationsResult source) =>
        JsonSerializer.Deserialize<DataExplorerRelationsResult>(JsonSerializer.Serialize(source))!;
}

/// <summary>The relations and access operations of the executor over a fake provider (port of Node's relations-access executor tests).</summary>
[Collection(DataExplorerTimingCollection.Name)]
public class DataExplorerRelationsAccessTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = p => p == "data:query" };
    private static readonly DataExplorerCaller Manager = new() { UserId = "mary", UserName = "Mary", HasPermission = p => p is "data:query" or "data:manage" };

    private static (DataExplorerExecutorService Executor, DataExplorerRegistry Registry, ListAuditStore Audit) Harness(
        IDataExplorerProvider provider, Action<DataExplorerProviderOptions>? configure = null, TimeProvider? time = null)
    {
        var options = new DataExplorerProviderOptions { Name = "db", Description = "Test db" };
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        var audit = new ListAuditStore();
        var services = new ServiceCollection().AddSingleton<IAuditStore>(audit).BuildServiceProvider();
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, services, null, time), registry, audit);
    }

    private static DataExplorerRelations Ok(DataExplorerOperationResult<DataExplorerRelations> r)
    {
        Assert.True(r.Success, r.Error);
        return r.Value!;
    }

    private static DataExplorerAccess Ok(DataExplorerOperationResult<DataExplorerAccess> r)
    {
        Assert.True(r.Success, r.Error);
        return r.Value!;
    }

    // ── relations ────────────────────────────────────────────────────────

    [Fact]
    public async Task Relations_ListObjectsNamedAsObjectsNamesThemWithKeysAndTheRelationsAmongThem()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider());
        var result = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        Assert.False(result.Truncated);
        Assert.Equal(["audit", "customers", "employees", "order items", "sales.orders"], result.Objects.Select(o => o.Name));
        var orders = result.Objects.Single(o => o.Name == "sales.orders");
        Assert.Equal(("sales", "orders", "table"), (orders.Namespace, orders.Label, orders.Type));
        Assert.Equal(4, result.Relations.Count);
        var composite = result.Relations.Single(r => r.From.Object == "order items");
        Assert.Equal(["order_id", "line"], composite.From.Fields);
        Assert.Equal("sales.orders", composite.To.Object);
        Assert.Equal(["id", "customer_id"], composite.To.Fields);
        Assert.Equal("employees", result.Relations.Single(r => r.From.Object == "employees").To.Object);
        var withRules = result.Relations.Single(r => r.From.Object == "sales.orders");
        Assert.Equal(("cascade", "no action"), (withRules.OnDelete, withRules.OnUpdate));
    }

    [Fact]
    public async Task Relations_LeaveOutObjectsAllowedObjectsDoesNotAllowAndTheRelationsWithAnEndAmongThem()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider(), o => o.AllowedObjects = ["customers", "sales.*", "order items", "employees"]);
        var result = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        Assert.Equal(["customers", "employees", "order items", "sales.orders"], result.Objects.Select(o => o.Name));
        Assert.Equal(["sales.orders", "order items", "employees"], result.Relations.Select(r => r.From.Object));
    }

    [Fact]
    public async Task Relations_LeaveMaskedAndDroppedColumnsOutOfFieldsAndARelationOverOneOutOfTheRelations()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider(), o => { o.DropColumns = ["customer_id"]; o.MaskColumns = ["ssn"]; });
        var result = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        string[] FieldsOf(string name) => result.Objects.Single(o => o.Name == name).Fields.Select(f => f.Name).ToArray();
        Assert.Equal(["id", "email"], FieldsOf("customers"));
        Assert.Equal(["id"], FieldsOf("sales.orders"));
        Assert.Equal(["employees", "audit"], result.Relations.Select(r => r.From.Object));
    }

    private static DataExplorerRelationsResult Wide(int count) => new()
    {
        Objects = Enumerable.Range(0, count).Select(i => RelationsFakeProvider.Obj($"t{i}", [])).ToList(),
    };

    [Fact]
    public async Task Relations_ListAtMostLimitObjectsSayTruncatedAndDropTheRelationsToTheOnesLeftOut()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider());
        var result = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Limit = 2 }, Alice));
        Assert.Equal(["audit", "customers"], result.Objects.Select(o => o.Name));
        Assert.True(result.Truncated);
        Assert.Equal(["audit"], result.Relations.Select(r => r.From.Object));
        Assert.False(Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Limit = 5 }, Alice)).Truncated);

        var (big, _, _) = Harness(new RelationsFakeProvider(relations: Wide(600)));
        Assert.Equal(200, Ok(await big.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice)).Objects.Count);
        var max = Ok(await big.ListRelationsAsync("db", new DataExplorerRelationsCall { Limit = 9999 }, Alice));
        Assert.Equal(500, max.Objects.Count);
        Assert.True(max.Truncated);
    }

    [Fact]
    public async Task Relations_AnswerTotalTheObjectsThatMatchedBeforeTheLimitCutTheList()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider());
        var all = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        Assert.Equal((5, 5), (all.Total, all.Objects.Count));
        var cut = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Limit = 2 }, Alice));
        Assert.Equal((5, 2, true), (cut.Total, cut.Objects.Count, cut.Truncated));
        var filtered = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Q = "order", Limit = 1 }, Alice));
        Assert.Equal((2, 1), (filtered.Total, filtered.Objects.Count));
        Assert.Equal(0, Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Q = "zzz" }, Alice)).Total);
        var (big, _, _) = Harness(new RelationsFakeProvider(relations: Wide(600)));
        var capped = Ok(await big.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        Assert.Equal((600, 200), (capped.Total, capped.Objects.Count));
    }

    [Fact]
    public async Task Relations_CapTheFieldsOfAnObjectAt60KeepItsKeyFieldsAndCountTheRestInMoreFields()
    {
        var fields = Enumerable.Range(0, 70).Select(i => RelationsFakeProvider.F($"f{i}", i == 65 ? DataExplorerFieldKey.Primary : i == 66 ? DataExplorerFieldKey.Foreign : null)).ToArray();
        var relations = new DataExplorerRelationsResult { Objects = [RelationsFakeProvider.Obj("wide", fields), RelationsFakeProvider.Obj("narrow", [RelationsFakeProvider.F("id")])] };
        var (executor, _, _) = Harness(new RelationsFakeProvider(relations: relations));
        var result = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice));
        var narrow = result.Objects[0];
        var wide = result.Objects[1];
        Assert.Equal(60, wide.Fields.Count);
        Assert.Equal(10, wide.MoreFields);
        Assert.Contains(wide.Fields, f => f.Name == "f65");
        Assert.Contains(wide.Fields, f => f.Name == "f66");
        Assert.Equal("f0", wide.Fields[0].Name);
        Assert.Null(narrow.MoreFields);
    }

    [Fact]
    public async Task Relations_NarrowByNamespaceAndByQ()
    {
        var provider = new RelationsFakeProvider();
        var (executor, _, _) = Harness(provider);
        var bySchema = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Namespace = "sales" }, Alice));
        Assert.Equal(["sales.orders"], bySchema.Objects.Select(o => o.Name));
        Assert.Equal("sales", provider.RelationCalls[0].Namespace);
        Assert.Null(provider.RelationCalls[0].Q);
        var byText = Ok(await executor.ListRelationsAsync("db", new DataExplorerRelationsCall { Q = "ORDER" }, Alice));
        Assert.Equal(["order items", "sales.orders"], byText.Objects.Select(o => o.Name));
        Assert.Single(byText.Relations);
    }

    [Fact]
    public async Task Relations_AnswerNotSupportedWithoutTheMemberAndWhenTheSourceSwitchesItOff()
    {
        var bare = Harness(new BareRelationsProvider());
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await bare.Executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice)).ErrorCode);
        var bareCaps = bare.Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.False(bareCaps.Relations || bareCaps.Access);

        var provider = new RelationsFakeProvider();
        var off = Harness(provider, o => { o.Relations = false; o.Access = false; });
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await off.Executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await off.Executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice)).ErrorCode);
        var offCaps = off.Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.False(offCaps.Relations || offCaps.Access);
        var on = Harness(new RelationsFakeProvider()).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.True(on.Relations && on.Access);
        Assert.Empty(provider.RelationCalls);
    }

    /// <summary>A provider without the two members.</summary>
    private sealed class BareRelationsProvider : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(FullDataExplorerProvider.Ok(context.Options.Name));
    }

    [Fact]
    public async Task Relations_ApplyTheUnknownSourceThePermissionsTheAuditAndAFailingProvider()
    {
        var guarded = Harness(new RelationsFakeProvider(), o => o.RequiredPermissions = ["data:billing"]);
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, (await guarded.Executor.ListRelationsAsync("zzz", new DataExplorerRelationsCall(), Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.Forbidden, (await guarded.Executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice)).ErrorCode);
        var failing = Harness(new RelationsFakeProvider { Relations = (_, _) => Task.FromException<DataExplorerRelationsResult?>(new InvalidOperationException("catalog down")) });
        var failed = await failing.Executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice);
        Assert.False(failed.Success);
        Assert.Equal("catalog down", failed.Error);
        var ok = Harness(new RelationsFakeProvider());
        await ok.Executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice);
        await Task.Delay(20);
        var entry = Assert.Single(ok.Audit.Entries);
        Assert.Equal("data_relations", entry.Event);
        Assert.Equal("db", entry.Properties!["source"]?.ToString());
        Assert.Equal(5, Convert.ToInt32(entry.Properties["rowCount"]));
        // refusals are audited too
        Assert.Single(guarded.Audit.Entries.Where(e => e.Event == "data_relations" && e.Properties!["source"]?.ToString() == "db"));
    }

    [Fact]
    public async Task Relations_StopAtTheSourceTimeout()
    {
        var slow = new RelationsFakeProvider
        {
            Relations = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
        };
        var (executor, _, _) = Harness(slow, o => o.Timeout = 50);
        var result = await executor.ListRelationsAsync("db", new DataExplorerRelationsCall(), Alice);
        Assert.False(result.Success);
        Assert.Equal(DataExplorerErrorCodes.Timeout, result.ErrorCode);
    }

    // ── access ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Access_ReportTheAccountHideGrantsAndRolesFromACallerWithoutDataManageAndShowThemToOneWithIt()
    {
        var (executor, _, _) = Harness(new RelationsFakeProvider(), o => o.ReadOnly = true);
        var plain = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Equal(("app_ro", "10.0.0.1", "shop", false), (plain.Account.Name, plain.Account.Host, plain.Account.Database, plain.Account.Superuser));
        Assert.Equal("Fake", plain.Server.Product);
        Assert.True(plain.ReadOnlySource);
        Assert.Equal((DataExplorerAccessLevel.Some, DataExplorerAccessLevel.None, DataExplorerAccessFlag.No, DataExplorerAccessFlag.No), (plain.Summary.Read, plain.Summary.Write, plain.Summary.Ddl, plain.Summary.Admin));
        Assert.Null(plain.Grants);
        Assert.Null(plain.Roles);
        var manager = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Manager));
        Assert.Equal(["GRANT SELECT ON shop.* TO app_ro"], manager.Grants);
        Assert.Equal(["readers"], manager.Roles);
        // the caller without data:manage can tell "hidden" from "none"
        Assert.True(plain.GrantsHidden);
        Assert.Null(manager.GrantsHidden);
        // a trusted in-process caller (none) and an open server (no permission checks) get everything
        var trusted = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), null));
        Assert.NotNull(trusted.Grants);
        Assert.Null(trusted.GrantsHidden);
        Assert.Equal(["readers"], Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), new DataExplorerCaller { UserId = "x" })).Roles);
    }

    [Fact]
    public async Task Access_AddNoGrantsHiddenWhenThereIsNothingToHide()
    {
        var provider = new RelationsFakeProvider
        {
            Access = _ => Task.FromResult(new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "file.db" },
                Server = new DataExplorerAccessServer { Product = "SQLite", Version = "3" },
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.All, Ddl = DataExplorerAccessFlag.Yes, Admin = DataExplorerAccessFlag.No },
            }),
        };
        var (executor, _, _) = Harness(provider);
        var plain = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Null(plain.GrantsHidden);
        Assert.Null(plain.Grants);
        Assert.DoesNotContain("grantsHidden", JsonSerializer.Serialize(plain, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task Access_ListOnlyTheObjectsAllowedObjectsAllowsPagedAndSearchable()
    {
        var provider = new RelationsFakeProvider();
        var seen = new List<string[]>();
        provider.Access = async request =>
        {
            var wrapped = new DataExplorerAccessRequest
            {
                Allowed = request.Allowed,
                Objects = async () =>
                {
                    var list = await request.Objects();
                    seen.Add(list.Select(o => o.Name).ToArray());
                    return list;
                },
            };
            var all = await request.Objects();
            seen.Add(all.Select(o => o.Name).ToArray());
            _ = wrapped;
            return new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "a" },
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.Some, Write = DataExplorerAccessLevel.None, Ddl = DataExplorerAccessFlag.No, Admin = DataExplorerAccessFlag.No },
                Objects =
                [
                    .. all.Select(o => new DataExplorerAccessObject { Object = o.Name, Namespace = o.Namespace, Privileges = ["select"] }),
                    new DataExplorerAccessObject { Object = "audit", Privileges = ["select"] },
                ],
            };
        };
        var (executor, _, _) = Harness(provider, o => o.AllowedObjects = ["customers", "sales.*", "order items"]);
        var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Equal([["customers", "sales.orders", "order items"]], seen.ToArray());
        // the provider's own mistake (an object outside the list) is filtered by the server as well
        Assert.Equal(["customers", "sales.orders", "order items"], result.Objects.Items.Select(o => o.Object));
        Assert.Equal(3, result.Objects.Total);
        var page = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall { Page = 2, Size = 2 }, Alice));
        Assert.Equal(["order items"], page.Objects.Items.Select(o => o.Object));
        Assert.Equal(3, page.Objects.Total);
        var search = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall { Q = "ORD" }, Alice));
        Assert.Equal(["sales.orders", "order items"], search.Objects.Items.Select(o => o.Object));
        // the summary is about all objects, not about the search
        Assert.Equal(DataExplorerAccessLevel.Some, search.Summary.Read);
    }

    [Fact]
    public async Task Access_KeepTheAnswer60SecondsPerSourceAndReadAgainOnRefresh()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));
        var provider = new RelationsFakeProvider();
        var (executor, _, _) = Harness(provider, time: time);
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice);
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall { Page = 1 }, Manager);
        Assert.Equal(1, provider.AccessCalls);
        time.Advance(DataExplorerOperations.AccessCache - TimeSpan.FromMilliseconds(1));
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice);
        Assert.Equal(1, provider.AccessCalls);
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall { Refresh = true }, Alice);
        Assert.Equal(2, provider.AccessCalls);
        time.Advance(DataExplorerOperations.AccessCache);
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice);
        Assert.Equal(3, provider.AccessCalls);
        // the cache holds one answer for every caller: the grants are still hidden from the one without data:manage
        Assert.Null(Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice)).Grants);
    }

    [Fact]
    public async Task Access_DoNotKeepAFailedAnswerAndSayTheSourceIsReadOnlyAlthoughTheAccountMayWrite()
    {
        var fail = true;
        var provider = new RelationsFakeProvider
        {
            Access = _ => fail
                ? Task.FromException<DataExplorerAccessResult>(new InvalidOperationException("connection refused"))
                : Task.FromResult(new DataExplorerAccessResult
                {
                    Account = new DataExplorerAccessAccount { Name = "root" },
                    Server = new DataExplorerAccessServer { Product = "Fake", Version = "2" },
                    Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.All, Ddl = DataExplorerAccessFlag.Yes, Admin = DataExplorerAccessFlag.Yes },
                }),
        };
        var (executor, _, _) = Harness(provider, o => o.ReadOnly = true);
        var failed = await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice);
        Assert.False(failed.Success);
        Assert.Equal("connection refused", failed.Error);
        fail = false;
        var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.True(result.ReadOnlySource);
        Assert.Contains("The source is read-only here although the account may write.", result.Notes);
        var (writable, _, _) = Harness(provider, o => o.ReadOnly = false);
        Assert.Empty(Ok(await writable.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice)).Notes);
    }

    [Fact]
    public async Task Access_DoNotListTheObjectsWhenTheProviderDoesNotAskForThem()
    {
        var provider = new RelationsFakeProvider
        {
            Access = _ => Task.FromResult(new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "default" },
                Server = new DataExplorerAccessServer { Product = "Redis", Version = "7" },
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.All, Ddl = DataExplorerAccessFlag.No, Admin = DataExplorerAccessFlag.Yes },
            }),
        };
        var (executor, _, _) = Harness(provider);
        var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Equal((0, 0), (result.Objects.Items.Count, result.Objects.Total));
        Assert.Equal(0, provider.ObjectListings);
    }

    [Fact]
    public async Task Access_ApplyUnknownSourcePermissionsAndTheAudit()
    {
        var (executor, _, audit) = Harness(new RelationsFakeProvider());
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, (await executor.DescribeAccessAsync("zzz", new DataExplorerAccessCall(), Alice)).ErrorCode);
        await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice);
        await Task.Delay(20);
        Assert.Contains(audit.Entries, e => e.Event == "data_access");
        var hidden = Harness(new RelationsFakeProvider(), o => o.RequiredPermissions = ["data:billing"]);
        Assert.Equal(DataExplorerErrorCodes.Forbidden, (await hidden.Executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice)).ErrorCode);
    }

    [Fact]
    public async Task Access_LeaveOutOfThePerObjectListTheObjectsTheAccountHasNoPrivilegeOn()
    {
        var provider = new RelationsFakeProvider
        {
            Access = _ => Task.FromResult(new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "a" },
                Server = new DataExplorerAccessServer { Product = "Fake", Version = "1" },
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.Some, Write = DataExplorerAccessLevel.None, Ddl = DataExplorerAccessFlag.No, Admin = DataExplorerAccessFlag.No },
                Objects = [new DataExplorerAccessObject { Object = "customers", Privileges = ["select"] }, new DataExplorerAccessObject { Object = "audit", Privileges = [] }],
            }),
        };
        var (executor, _, _) = Harness(provider);
        var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Equal(["customers"], result.Objects.Items.Select(o => o.Object));
        Assert.Equal(1, result.Objects.Total);
    }

    // ── SQLite on a temp file ────────────────────────────────────────────

    [Fact]
    public async Task Sqlite_ReportsWriteNoneAndDdlNoForAReadOnlyFile()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-dx-ro-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={file}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY); CREATE VIEW v AS SELECT * FROM t;";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var (executor, _, _) = Harness(new SqlDataExplorerProvider($"Data Source={file}"), o => { o.Dialect = DataExplorerDialect.Sqlite; o.ReadOnly = false; });
            var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
            // a privileged user can write to a 0444 file: only assert what holds for the user running the tests
            var writable = CanWrite(file);
            Assert.Equal((DataExplorerAccessLevel.All, writable ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.None, writable ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No, DataExplorerAccessFlag.No),
                (result.Summary.Read, result.Summary.Write, result.Summary.Ddl, result.Summary.Admin));
            Assert.Equal(writable ? ["select", "insert", "update", "delete"] : ["select"], result.Objects.Items.Single(o => o.Object == "t").Privileges);
            Assert.Equal(Path.GetFileName(file), result.Account.Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(file);
        }
    }

    private static bool CanWrite(string file)
    {
        try
        {
            using var _ = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public async Task Sqlite_ReportsAMemoryDatabaseAsWritable()
    {
        var (executor, _, _) = Harness(new SqlDataExplorerProvider("Data Source=:memory:"), o => o.Dialect = DataExplorerDialect.Sqlite);
        var result = Ok(await executor.DescribeAccessAsync("db", new DataExplorerAccessCall(), Alice));
        Assert.Equal(":memory:", result.Account.Name);
        Assert.Equal(DataExplorerAccessLevel.All, result.Summary.Write);
    }

    [Fact]
    public void Engines_ListRelationsOfTheSqlEnginesOnlyAndDescribeTheAccountOfEveryEngine()
    {
        IDataExplorerProvider[] sql =
        [
            new SqlDataExplorerProvider("Data Source=:memory:"),
            new Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresDataExplorerProvider("Host=localhost;Database=x"),
            new Qodalis.Server.Plugin.DataExplorer.Mysql.MysqlDataExplorerProvider("Server=localhost;Database=x"),
            new Qodalis.Server.Plugin.DataExplorer.Mssql.MssqlDataExplorerProvider("Server=localhost;Database=x"),
        ];
        IDataExplorerProvider[] other =
        [
            new Qodalis.Server.Plugin.DataExplorer.Mongo.MongoDataExplorerProvider("mongodb://localhost", "x"),
            new Qodalis.Server.Plugin.DataExplorer.Redis.RedisDataExplorerProvider("localhost"),
            new Qodalis.Server.Plugin.DataExplorer.Elasticsearch.ElasticsearchDataExplorerProvider("http://localhost:9200"),
        ];
        foreach (var p in sql) Assert.True(DataExplorerProviderMembers.ListRelations(p), p.GetType().Name);
        foreach (var p in other) Assert.False(DataExplorerProviderMembers.ListRelations(p), p.GetType().Name);
        foreach (var p in sql.Concat(other)) Assert.True(DataExplorerProviderMembers.DescribeAccess(p), p.GetType().Name);
    }
}

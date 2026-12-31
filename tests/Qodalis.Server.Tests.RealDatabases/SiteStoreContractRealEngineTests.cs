using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>Gives the site contract tests of <c>Qodalis.Server.Tests</c> a throwaway database of a real engine per test host (<see cref="SiteRealDb"/>).</summary>
internal sealed class SiteRealStores : ISiteRealStores
{
    [ModuleInitializer]
    internal static void Register() => SiteTestHost.RealStores = new SiteRealStores();

    private static SiteEngine Engine(SiteStoreKind kind) => kind switch
    {
        SiteStoreKind.Postgres => SiteEngine.Postgres,
        SiteStoreKind.MySql => SiteEngine.MySql,
        SiteStoreKind.SqlServer => SiteEngine.SqlServer,
        _ => throw new ArgumentException($"{kind} is not a real engine"),
    };

    public bool Available(SiteStoreKind kind) => SiteRealDb.Admin(Engine(kind)) != null;

    public async Task<(Action<DbContextOptionsBuilder> Use, Func<Task> Drop)> NewAsync(SiteStoreKind kind)
    {
        var engine = Engine(kind);
        var (connection, drop) = await SiteRealDb.NewDatabaseAsync(engine);
        // a test fires 300 submissions at once: the pool (default 100) must stay under the server's max_connections (100 on a stock PostgreSQL), so the requests queue for a connection instead of failing
        if (engine == SiteEngine.Postgres) connection = new Npgsql.NpgsqlConnectionStringBuilder(connection) { MaxPoolSize = 20 }.ConnectionString;
        return (SiteRealDb.Use(engine, connection), drop);
    }
}

// The store-heavy contract classes on each engine: ordering, paging, unique names, concurrency, transactions (theme apply), revisions, publish.
// They are skipped unless QD_TEST_POSTGRES, QD_TEST_MYSQL or QD_TEST_MSSQL is set.

public sealed class SiteContractPostgresTests() : SiteContractTests(SiteStoreKind.Postgres);
public sealed class SitePhase4ContractPostgresTests() : SitePhase4ContractTests(SiteStoreKind.Postgres);
public sealed class SiteThemeApplyPostgresTests() : SiteThemeApplyTests(SiteStoreKind.Postgres);
public sealed class SitePublishPostgresTests() : SitePublishTests(SiteStoreKind.Postgres);
public sealed class SiteFormsPostgresTests() : SiteFormsTests(SiteStoreKind.Postgres);
public sealed class SiteVersionRevisionPostgresTests() : SiteVersionRevisionTests(SiteStoreKind.Postgres);

public sealed class SiteContractMySqlTests() : SiteContractTests(SiteStoreKind.MySql);
public sealed class SitePhase4ContractMySqlTests() : SitePhase4ContractTests(SiteStoreKind.MySql);
public sealed class SiteThemeApplyMySqlTests() : SiteThemeApplyTests(SiteStoreKind.MySql);
public sealed class SitePublishMySqlTests() : SitePublishTests(SiteStoreKind.MySql);
public sealed class SiteFormsMySqlTests() : SiteFormsTests(SiteStoreKind.MySql);
public sealed class SiteVersionRevisionMySqlTests() : SiteVersionRevisionTests(SiteStoreKind.MySql);

public sealed class SiteContractSqlServerTests() : SiteContractTests(SiteStoreKind.SqlServer);
public sealed class SitePhase4ContractSqlServerTests() : SitePhase4ContractTests(SiteStoreKind.SqlServer);
public sealed class SiteThemeApplySqlServerTests() : SiteThemeApplyTests(SiteStoreKind.SqlServer);
public sealed class SitePublishSqlServerTests() : SitePublishTests(SiteStoreKind.SqlServer);
public sealed class SiteFormsSqlServerTests() : SiteFormsTests(SiteStoreKind.SqlServer);
public sealed class SiteVersionRevisionSqlServerTests() : SiteVersionRevisionTests(SiteStoreKind.SqlServer);

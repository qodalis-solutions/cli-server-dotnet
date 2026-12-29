using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Health;

/// <summary>What the health entries <c>events</c> and <c>cache</c> say about the transport and the store in use (contract 37); the same words on the .NET, Node and Python servers.</summary>
public static class QdHealthDescriptions
{
    /// <summary>The transport's own words (<see cref="IQdEventTransport.Describe"/>), else from its name: <c>memory</c>, <c>database</c>, <c>RabbitMQ</c>, any other the name itself.</summary>
    public static string EventTransport(IQdEventTransport transport) =>
        transport.Describe() is { Length: > 0 } own ? own : transport.Name switch
        {
            "memory" => "memory",
            "database" => "database",
            "rabbitmq" => "RabbitMQ",
            var other => other,
        };

    /// <summary>The store's own words (<see cref="IQdCacheStore.Describe"/>), else from its name: <c>memory</c>, <c>Redis</c>, <c>hybrid (memory and Redis)</c>, <c>distributed</c>, any other the name itself.</summary>
    public static string CacheStore(IQdCacheStore store) =>
        store.Describe() is { Length: > 0 } own ? own : store.Name switch
        {
            "memory" => "memory",
            "redis" => "Redis",
            "hybrid" => "hybrid (memory and Redis)",
            "distributed" => "distributed",
            var other => other,
        };

    /// <summary>The label of an EF Core provider for the database event transport: <c>PostgreSQL</c>, <c>MySQL</c>, <c>SQL Server</c>, <c>SQLite</c>; null for any other.</summary>
    public static string? DatabaseDialect(string? efProviderName) => efProviderName switch
    {
        null => null,
        var p when p.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) => "PostgreSQL",
        var p when p.Contains("MySql", StringComparison.OrdinalIgnoreCase) || p.Contains("MariaDb", StringComparison.OrdinalIgnoreCase) => "MySQL",
        var p when p.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "SQL Server",
        var p when p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) => "SQLite",
        _ => null,
    };
}

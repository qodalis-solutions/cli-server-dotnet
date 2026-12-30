using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Databases;

namespace Qodalis.Server.Tests;

/// <summary>What the tests of the ai plugin share: the stores, records and the connection of the scripted provider.</summary>
internal static class AiTestHelpers
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    public static string At(double seconds) => T0.AddSeconds(seconds).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    public static QdResolvedConnection Connection(string type = "ai-test", string name = "main") => new() { Name = name, Type = type, Kind = "ai", Settings = new JsonObject() };

    public static AiCapabilities Caps(Action<AiCapabilities>? change = null)
    {
        var c = new AiCapabilities { Tools = true, ParallelTools = true, Streaming = true, Images = true, Files = true, Reasoning = true, StructuredOutput = true, PromptCaching = true, ContextWindow = 1000, MaxOutput = 100 };
        change?.Invoke(c);
        return c;
    }

    public sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    /// <summary>A store of the kind (<c>memory</c>, or <c>sql</c> on a SQLite file) and what to remove afterwards.</summary>
    public sealed class Rig : IDisposable
    {
        private readonly string? _file;

        public Rig(string kind)
        {
            if (kind == "memory")
            {
                Store = new AiMemoryStore();
                return;
            }
            _file = Path.Combine(Path.GetTempPath(), $"qd-ai-{Guid.NewGuid():N}.db");
            var options = new QdMigrationDatabaseOptions { Connection = _ => new SqliteConnection($"Data Source={_file}") };
            Runner = new QdMigrationRunner("ai", options, new NoServices());
            Options = options;
            Store = new AiSqlStore(Runner, options);
        }

        public IAiStore Store { get; }
        public QdMigrationRunner? Runner { get; }
        public QdMigrationDatabaseOptions? Options { get; }

        public static async Task<Rig> MakeAsync(string kind)
        {
            var rig = new Rig(kind);
            await rig.Store.ReadyAsync();
            return rig;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (_file is not null) try { File.Delete(_file); } catch (IOException) { }
        }
    }

    public static AiConversation Conversation(Action<AiConversation>? change = null)
    {
        var c = new AiConversation
        {
            Id = Guid.NewGuid().ToString(), UserId = "u1", UserName = "Ana", Title = "Hello", Status = "idle", Auth = new JsonObject { ["userId"] = "u1" }, ProviderType = "test", Model = "test-model",
            CreatedAt = At(0), UpdatedAt = At(0),
        };
        change?.Invoke(c);
        return c;
    }

    public static AiStoredMessage Message(string conversationId, Action<AiStoredMessage>? change = null)
    {
        var m = new AiStoredMessage
        {
            Id = Guid.NewGuid().ToString(), ConversationId = conversationId, Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = "hi" }], CreatedAt = At(1),
        };
        change?.Invoke(m);
        return m;
    }

    public static AiApproval Approval(string conversationId, Action<AiApproval>? change = null)
    {
        var a = new AiApproval
        {
            Id = Guid.NewGuid().ToString(), ConversationId = conversationId, CallId = "c1", Tool = "files_write", Args = new JsonObject { ["path"] = "/a" }, ArgsHash = "h", Class = "change",
        };
        change?.Invoke(a);
        return a;
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>A temporary folder, removed on dispose.</summary>
public sealed class SecretsTempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "qd-secrets-" + Guid.NewGuid().ToString("N")[..10]);

    public SecretsTempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}

/// <summary>A logger that keeps its lines.</summary>
public sealed class SecretsTestLogger : ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IReadOnlyList<string> Warnings => [.. Lines];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue(formatter(state, exception) + (exception != null ? " " + exception.Message : ""));
}

public static class SecretsFixtures
{
    private static readonly Lazy<JsonElement> Doc = new(() =>
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", "2026-12-28-connections-and-secrets-vectors.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    });

    public static JsonElement Section(string name) => Doc.Value.GetProperty(name);

    /// <summary>A random source that hands out the given hex chunks in order.</summary>
    public static Func<int, byte[]> Fixed(params string[] chunks)
    {
        var queue = new Queue<byte[]>(chunks.Select(Convert.FromHexString));
        return n =>
        {
            if (!queue.TryDequeue(out var next) || next.Length != n) throw new InvalidOperationException($"unexpected random request of {n} bytes");
            return next;
        };
    }

    public static QdSecretKeys KeysOf(byte value) =>
        QdSecretKeyLoader.Load(Env(("QD_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat(value, 32).ToArray()))), System.IO.Path.GetTempPath(), null, false);

    public static IReadOnlyDictionary<string, string?> Env(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => (string?)p.Value);
}

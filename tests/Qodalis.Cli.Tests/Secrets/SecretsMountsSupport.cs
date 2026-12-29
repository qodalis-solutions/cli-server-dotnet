using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>A backend whose content and failures a test sets (the Node <c>FakeBackend</c> of secrets-mounts.test.ts).</summary>
public sealed class FakeBackend : ICliSecretBackend
{
    public string Id { get; set; } = "fake";
    public string Title => "Fake vault";
    public IReadOnlyList<CliConfigSettingDefinition> Settings { get; init; } =
    [
        new() { Key = "address", Label = "Address", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Required = true } },
        new() { Key = "token", Label = "Token", Type = CliConfigEntryTypes.Secret, Validation = new CliConfigValidation { Required = true } },
    ];
    public CliSecretBackendCapabilities Capabilities { get; set; } = new(true, true, true);
    public ConcurrentDictionary<string, CliSecretBackendItem> Items { get; } = new();
    public string? Fail { get; set; }
    public ConcurrentQueue<string> Calls { get; } = new();
    public List<Dictionary<string, JsonNode?>> Connects { get; } = [];
    public bool Hang { get; set; }

    public ICliSecretBackendClient Connect(IReadOnlyDictionary<string, JsonNode?> settings, CliSecretBackendContext context)
    {
        Connects.Add(settings.ToDictionary(p => p.Key, p => p.Value?.DeepClone()));
        return new Client(this, settings.TryGetValue("token", out var t) ? t?.GetValue<string>() : null);
    }

    public void Set(string name, string type = "text", string? value = null, JsonObject? fields = null, long version = 1, string? expiresAt = null) =>
        Items[name] = new CliSecretBackendItem { Name = name, Type = type, Value = value, Fields = fields, Version = version, UpdatedAt = "2026-12-28T09:00:00.000Z", ExpiresAt = expiresAt };

    private sealed class Client(FakeBackend b, string? token) : ICliSecretBackendClient
    {
        private void Guard(string what)
        {
            b.Calls.Enqueue(what);
            if (b.Fail != null) throw new InvalidOperationException($"{b.Fail} (token {token})");
        }

        public Task<CliSecretBackendHealth> HealthAsync(CancellationToken ct = default)
        {
            Guard("health");
            return Task.FromResult(new CliSecretBackendHealth(true, null, "1.2.3"));
        }

        public async Task<IReadOnlyList<CliSecretBackendItem>> ListAsync(string prefix, CancellationToken ct = default)
        {
            Guard("list");
            if (b.Hang) await Task.Delay(Timeout.Infinite, ct);
            return [.. b.Items.Values.Select(i => i.Clone())];
        }

        public Task<CliSecretBackendItem?> GetAsync(string name, CancellationToken ct = default)
        {
            Guard($"get {name}");
            return Task.FromResult(b.Items.TryGetValue(name, out var i) ? i.Clone() : null);
        }

        public Task PutAsync(string name, CliSecretBackendItem item, CancellationToken ct = default)
        {
            Guard($"put {name}");
            b.Items.TryGetValue(name, out var before);
            b.Items[name] = new CliSecretBackendItem { Name = name, Type = item.Type, Value = item.Value, Fields = item.Fields?.DeepClone() as JsonObject, Version = (before?.Version ?? 0) + 1, UpdatedAt = "2026-12-29T10:00:00.000Z" };
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string name, CancellationToken ct = default)
        {
            Guard($"delete {name}");
            return Task.FromResult(b.Items.TryRemove(name, out _));
        }

        public Task<IReadOnlyList<CliSecretBackendVersion>> VersionsAsync(string name, CancellationToken ct = default)
        {
            Guard($"versions {name}");
            var v = b.Items.TryGetValue(name, out var i) ? i.Version ?? 0 : 0;
            return Task.FromResult<IReadOnlyList<CliSecretBackendVersion>>([.. Enumerable.Range(0, (int)v).Select(n => new CliSecretBackendVersion(v - n, "2026-12-29T10:00:00.000Z", null, n == 0))]);
        }

        public Task<CliSecretBackendItem?> GetVersionAsync(string name, long version, CancellationToken ct = default)
        {
            Guard($"getVersion {name}");
            if (!b.Items.TryGetValue(name, out var i) || version > (i.Version ?? 1)) return Task.FromResult<CliSecretBackendItem?>(null);
            var copy = i.Clone();
            copy.Version = version;
            return Task.FromResult<CliSecretBackendItem?>(copy);
        }
    }
}

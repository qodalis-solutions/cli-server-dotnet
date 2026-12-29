namespace Qodalis.Server.Upgrade;

/// <summary>
/// The environment variables a 3.0.0 server read (spec 2026-12-29-qd-rename-design, "What a server does at its first start"): a 3.1.0
/// server refuses to start while one is set, so it never falls back to a default behind a variable that is no longer read. A fixed
/// list, not a prefix: the variables the server sets for its child processes (<c>QD_SHELL_ID</c>, <c>QD_SHELL_TOKEN</c>), the test
/// variables and an unrelated <c>QCLI_URL</c> exported for an old mcp-cli do not stop the server. The same list, byte for byte, as
/// <c>fixtures/upgrade/old-variables.json</c> of the three server repositories (a test compares them).
/// </summary>
public static class OldVariables
{
    /// <summary>Old name, new name.</summary>
    public static IReadOnlyList<(string Old, string New)> All { get; } =
    [
        ("QCLI_ADMIN_USERNAME", "QD_ADMIN_USERNAME"),
        ("QCLI_ADMIN_PASSWORD", "QD_ADMIN_PASSWORD"),
        ("QCLI_ADMIN_JWT_SECRET", "QD_ADMIN_JWT_SECRET"),
        ("QCLI_ALLOWED_HOSTS", "QD_ALLOWED_HOSTS"),
        ("QCLI_ALLOWED_ORIGINS", "QD_ALLOWED_ORIGINS"),
        ("QCLI_APP_VERSION", "QD_APP_VERSION"),
        ("QCLI_APP_BUILT_AT", "QD_APP_BUILT_AT"),
        ("QCLI_CACHE_BACKEND", "QD_CACHE_BACKEND"),
        ("QCLI_CACHE_REDIS_URL", "QD_CACHE_REDIS_URL"),
        ("QCLI_CACHE_MAX_ENTRIES", "QD_CACHE_MAX_ENTRIES"),
        ("QCLI_CACHE_MAX_BYTES", "QD_CACHE_MAX_BYTES"),
        ("QCLI_CACHE_DEFAULT_TTL", "QD_CACHE_DEFAULT_TTL"),
        ("QCLI_CONNECTIONS_FILE", "QD_CONNECTIONS_FILE"),
        ("QCLI_DATA_DIR", "QD_DATA_DIR"),
        ("QCLI_DEPLOYMENT_ID", "QD_DEPLOYMENT_ID"),
        ("QCLI_ENVIRONMENT", "QD_ENVIRONMENT"),
        ("QCLI_ENV", "QD_ENV"),
        ("QCLI_INSTANCE_ID", "QD_INSTANCE_ID"),
        ("QCLI_READ_ONLY", "QD_READ_ONLY"),
        ("QCLI_DOCKER_ENDPOINT", "QD_DOCKER_ENDPOINT"),
        ("QCLI_DOCKER_ALLOW_UNPROTECTED", "QD_DOCKER_ALLOW_UNPROTECTED"),
        ("QCLI_DOCKER_COMPOSE_ROOTS", "QD_DOCKER_COMPOSE_ROOTS"),
        ("QCLI_EVENT_STATS", "QD_EVENT_STATS"),
        ("QCLI_EVENTS_SECRET", "QD_EVENTS_SECRET"),
        ("QCLI_EVENTS_TRANSPORT", "QD_EVENTS_TRANSPORT"),
        ("QCLI_RABBITMQ_URL", "QD_RABBITMQ_URL"),
        ("QCLI_IDENTITY_PUBLIC_URL", "QD_IDENTITY_PUBLIC_URL"),
        ("QCLI_IDENTITY_SECRET", "QD_IDENTITY_SECRET"),
        ("QCLI_IDENTITY_RETURN_ORIGINS", "QD_IDENTITY_RETURN_ORIGINS"),
        ("QCLI_SECRETS_KEY", "QD_SECRETS_KEY"),
        ("QCLI_SECRETS_KEY_PREVIOUS", "QD_SECRETS_KEY_PREVIOUS"),
        ("QCLI_SECRETS_KEY_FILE", "QD_SECRETS_KEY_FILE"),
        ("QCLI_SECRETS_FILE", "QD_SECRETS_FILE"),
        ("QCLI_CONTENT_SALT", "QD_CONTENT_SALT"),
    ];

    /// <summary>Old prefix, new prefix: <c>QCLI_FLOW_SECRET_&lt;NAME&gt;</c> is a family of variables.</summary>
    public static IReadOnlyList<(string Old, string New)> Prefixes { get; } =
    [
        ("QCLI_FLOW_SECRET_", "QD_FLOW_SECRET_"),
    ];

    /// <summary>The old variables that are set in <paramref name="environment"/> (name → value), in the list's order: each with its new name.</summary>
    public static IReadOnlyList<(string Old, string New)> SetIn(IReadOnlyDictionary<string, string?> environment)
    {
        var found = new List<(string, string)>();
        foreach (var (old, @new) in All)
            if (environment.ContainsKey(old)) found.Add((old, @new));
        foreach (var (old, @new) in Prefixes)
            foreach (var name in environment.Keys.Where(k => k.StartsWith(old, StringComparison.Ordinal) && k.Length > old.Length).Order(StringComparer.Ordinal))
                found.Add((name, @new + name[old.Length..]));
        return found;
    }
}

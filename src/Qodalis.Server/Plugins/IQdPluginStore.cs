using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugins;

/// <summary>Why a call of the Plugin store client failed (the message never carries what the other side answered).</summary>
public enum QdPluginStoreFailure
{
    /// <summary>The store or the registry did not answer, answered with an error, or with something that is not JSON.</summary>
    Unreachable,

    /// <summary>The address is not one a download may go to (host, scheme, credentials, IP literal, private address, redirects, proxy).</summary>
    Refused,

    /// <summary>The answer is larger than the cap.</summary>
    TooLarge,

    /// <summary>The download did not finish.</summary>
    Failed,
}

public sealed class QdPluginStoreException(QdPluginStoreFailure failure, string message) : Exception(message)
{
    public QdPluginStoreFailure Failure { get; } = failure;
}

/// <summary>
/// What other plugins use of the Plugin store client of the admin plugin (shared as the plugin service <see cref="Name"/>; the site plugin reads it when it needs it, and there is no
/// service when the admin plugin or its store is off). The same four operations as the Node server's <c>PluginStoreApi</c>: <see cref="JsonAsync"/>, <see cref="DownloadAsync"/>,
/// <see cref="Integrity"/> and <see cref="Unpack"/>. There is no second client: the address, the handler, the timeouts and the host list are the admin plugin's.
/// </summary>
public interface IQdPluginStore
{
    /// <summary>The service name.</summary>
    public const string Name = "plugin-store";

    /// <summary>The store's address (no trailing slash).</summary>
    string Url { get; }

    /// <summary><c>GET &lt;store&gt;/api/v1/qd/marketplace&lt;path&gt;</c>: the JSON; null for a 404; a redirect, another status or something that is not JSON throws <see cref="QdPluginStoreFailure.Unreachable"/>.</summary>
    Task<JsonNode?> JsonAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>The bytes at an address: only from an allowed host (the store's, the npm registry's, the configured ones and <paramref name="extraHosts"/>), at most <paramref name="maxBytes"/>.</summary>
    Task<byte[]> DownloadAsync(string url, long maxBytes, IReadOnlyCollection<string>? extraHosts = null, CancellationToken cancellationToken = default);

    /// <summary><c>sha512-&lt;base64&gt;</c> of the bytes, as npm and the store write an integrity.</summary>
    string Integrity(ReadOnlySpan<byte> bytes);

    /// <summary>The files of an npm tarball below <c>package/</c> by the one strict reader (<see cref="NpmTarball"/>), at most <paramref name="maxInflatedBytes"/> unpacked.</summary>
    NpmTarballResult Unpack(byte[] bytes, long maxInflatedBytes);
}

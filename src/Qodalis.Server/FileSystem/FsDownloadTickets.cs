using System.Security.Cryptography;
using System.Text;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Security;

namespace Qodalis.Server.FileSystem;

/// <summary>
/// Short-lived tickets that let <c>&lt;img&gt;</c>, <c>&lt;video&gt;</c>, <c>&lt;audio&gt;</c> and PDF viewers load <c>GET /fs/download?path&amp;inline=1&amp;ticket=</c> with a plain
/// URL. A ticket is 256 random bits, kept only as its SHA-256 in a private cache namespace (<c>fs-download-tickets</c>; the shared store when several copies
/// run), valid <see cref="TtlSeconds"/> for the user it was issued to and reusable within that time. On every use the identity is re-validated by the sign-in
/// provider (an ended session or a disabled user ends the ticket); the permissions are read afresh from the re-validated identity. Never logged.
/// </summary>
public sealed class FsDownloadTickets(IQdCache cache, IQdAuthBridge? bridge, Func<long>? now = null)
{
    /// <summary>How long a ticket lives, in seconds.</summary>
    public const int TtlSeconds = 300;

    private readonly IQdCache _store = cache.Namespace("fs-download-tickets", new QdCacheNamespaceOptions { Private = true });
    private readonly Func<long> _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>What is stored with a ticket: who it was issued to.</summary>
    public sealed record Entry(long ExpiresAt, string UserId, string UserName, string? SessionId, string? TokenId);

    private static string Key(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket))).ToLowerInvariant();

    /// <summary>Issues a ticket for the caller (null principal, an unprotected server: the ticket is returned and nothing is stored).</summary>
    public async Task<(string Ticket, int ExpiresIn)> IssueAsync(QdPrincipal? principal, CancellationToken ct = default)
    {
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        if (principal != null)
        {
            var entry = new Entry(_now() + TtlSeconds * 1000L, principal.UserId, principal.UserName, principal.SessionId, principal.TokenId);
            await _store.SetAsync(Key(ticket), entry, new QdCacheOptions { Ttl = TtlSeconds }, ct);
        }
        return (ticket, TtlSeconds);
    }

    /// <summary>The live identity behind a ticket, or null when it is wrong, malformed, expired, or its session or user ended.</summary>
    public async Task<QdPrincipal?> ResolveAsync(string? ticket, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 256) return null;
        var found = await _store.GetAsync<Entry>(Key(ticket), ct);
        if (!found.Found || found.Value == null || _now() > found.Value.ExpiresAt) return null;
        var entry = found.Value;
        var stored = new QdPrincipal(entry.UserId, entry.UserName, [], entry.SessionId, entry.TokenId);
        if (bridge == null) return stored;
        try
        {
            return await bridge.RevalidateAsync(stored, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}

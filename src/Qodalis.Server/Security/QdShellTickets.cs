using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Qodalis.Server.Security;

/// <summary>
/// Single-use WebSocket tickets for the shell in <c>token</c> mode (no users plugin): the browser terminal cannot
/// put the shell token in a socket URL, so it trades it for a ticket (<c>POST /api/v1/qd/sessions/ws-ticket</c>) and
/// connects with <c>?ticket=</c>. Kept in memory, by the SHA-256 of the ticket (never the ticket itself), valid for
/// <see cref="LifetimeSeconds"/> seconds and for one presentation only. Valid for the shell socket of this process only.
/// </summary>
public sealed class QdShellTickets
{
    /// <summary>Lifetime of a ticket, in seconds.</summary>
    public const int LifetimeSeconds = 30;

    /// <summary>Default for <see cref="MaxOutstanding"/>.</summary>
    public const int DefaultMaxOutstanding = 10_000;

    private readonly ConcurrentDictionary<string, long> _tickets = new();
    private readonly TimeProvider _time;

    public QdShellTickets(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>At most this many unexpired tickets; <see cref="Issue"/> returns null when still full after the sweep.</summary>
    public int MaxOutstanding { get; set; } = DefaultMaxOutstanding;

    /// <summary>A new ticket (64 lowercase hex characters from 32 random bytes), or null when too many are outstanding.</summary>
    public string? Issue()
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var entry in _tickets)
            if (entry.Value <= now) _tickets.TryRemove(entry.Key, out _);
        if (_tickets.Count >= MaxOutstanding) return null;

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _tickets[Hash(ticket)] = now + LifetimeSeconds * 1000L;
        return ticket;
    }

    /// <summary>Whether <paramref name="ticket"/> is valid. The ticket is removed first, so a second presentation fails.</summary>
    public bool Consume(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return false;
        if (!_tickets.TryRemove(Hash(ticket), out var expires)) return false;
        return expires > _time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private static string Hash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));
}

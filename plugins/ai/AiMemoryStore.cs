using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The AI data in memory (lost on a restart): the store of a plugin without a database. Every record that goes in or out is a copy.</summary>
public sealed class AiMemoryStore : IAiStore
{
    internal static readonly string[] Live = ["running", "waiting_approval", "restarting"];

    private readonly object _lock = new();
    private readonly Dictionary<string, AiConversation> _conversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AiStoredMessage>> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AiApproval> _approvals = new(StringComparer.Ordinal);
    private readonly List<string> _approvalOrder = [];
    private readonly Dictionary<string, List<AiEvent>> _events = new(StringComparer.Ordinal);

    /// <summary>The last number given per conversation: it never goes back, whatever is pruned.</summary>
    private readonly Dictionary<string, int> _seqs = new(StringComparer.Ordinal);

    private readonly List<AiUsageRow> _rows = [];

    public AiMemoryStore()
    {
        Conversations = new ConversationsImpl(this);
        Messages = new MessagesImpl(this);
        Approvals = new ApprovalsImpl(this);
        Events = new EventsImpl(this);
        Usage = new UsageImpl(this);
    }

    public string Kind => "memory";
    public IAiConversationStore Conversations { get; }
    public IAiMessageStore Messages { get; }
    public IAiApprovalStore Approvals { get; }
    public IAiEventStore Events { get; }
    public IAiUsageStore Usage { get; }

    /// <summary>The usage rows (the tests read them).</summary>
    public IReadOnlyList<AiUsageRow> Rows
    {
        get
        {
            lock (_lock) return [.. _rows.Select(AiJson.Clone)];
        }
    }

    public Task ReadyAsync() => Task.CompletedTask;

    private void RemoveAll(string id)
    {
        _conversations.Remove(id);
        _messages.Remove(id);
        _events.Remove(id);
        _seqs.Remove(id);
        foreach (var key in _approvals.Where(a => a.Value.ConversationId == id).Select(a => a.Key).ToList())
        {
            _approvals.Remove(key);
            _approvalOrder.Remove(key);
        }
    }

    private static AiPage<T> Page<T>(List<T> items, QdPageRequest paging) =>
        new([.. items.Skip(paging.Skip).Take(paging.Take).Select(AiJson.Clone)], items.Count);

    private sealed class ConversationsImpl(AiMemoryStore s) : IAiConversationStore
    {
        public Task CreateAsync(AiConversation conversation)
        {
            lock (s._lock)
            {
                if (s._conversations.ContainsKey(conversation.Id)) throw new InvalidOperationException($"conversation {conversation.Id} exists");
                s._conversations[conversation.Id] = AiJson.Clone(conversation);
            }
            return Task.CompletedTask;
        }

        public Task<AiConversation?> GetAsync(string id)
        {
            lock (s._lock) return Task.FromResult(s._conversations.TryGetValue(id, out var c) ? AiJson.Clone(c) : null);
        }

        public Task<bool> UpdateAsync(string id, AiConversationPatch patch, AiExpect? expect = null)
        {
            lock (s._lock)
            {
                if (!s._conversations.TryGetValue(id, out var c)) return Task.FromResult(false);
                if (expect is not null)
                {
                    if (expect.Status is not null && c.Status != expect.Status) return Task.FromResult(false);
                    if (expect.OwnerId.IsSet && c.OwnerId != expect.OwnerId.Value) return Task.FromResult(false);
                }
                if (patch.UserName.IsSet) c.UserName = patch.UserName.Value;
                if (patch.Title.IsSet) c.Title = patch.Title.Value;
                if (patch.Status.IsSet) c.Status = patch.Status.Value;
                if (patch.Auth.IsSet) c.Auth = (JsonObject)patch.Auth.Value.DeepClone();
                if (patch.OwnerId.IsSet) c.OwnerId = patch.OwnerId.Value;
                if (patch.LeaseUntil.IsSet) c.LeaseUntil = patch.LeaseUntil.Value;
                if (patch.ProviderType.IsSet) c.ProviderType = patch.ProviderType.Value;
                if (patch.Model.IsSet) c.Model = patch.Model.Value;
                if (patch.Grants.IsSet) c.Grants = [.. patch.Grants.Value];
                if (patch.LoadedTools.IsSet) c.LoadedTools = [.. patch.LoadedTools.Value];
                if (patch.Summary.IsSet) c.Summary = patch.Summary.Value;
                if (patch.SummaryUpTo.IsSet) c.SummaryUpTo = patch.SummaryUpTo.Value;
                if (patch.Tokens.IsSet) c.Tokens = AiJson.Clone(patch.Tokens.Value);
                if (patch.UpdatedAt.IsSet) c.UpdatedAt = patch.UpdatedAt.Value;
                return Task.FromResult(true);
            }
        }

        public Task<AiPage<AiConversation>> ListAsync(string userId, QdPageRequest paging, string? q = null)
        {
            var needle = (q ?? "").Trim().ToLowerInvariant();
            lock (s._lock)
            {
                var mine = s._conversations.Values
                    .Where(c => c.UserId == userId && (needle.Length == 0 || c.Title.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)))
                    .OrderByDescending(c => c.UpdatedAt, StringComparer.Ordinal).ThenByDescending(c => c.Id, StringComparer.Ordinal).ToList();
                return Task.FromResult(Page(mine, paging));
            }
        }

        public Task<bool> DeleteAsync(string id)
        {
            lock (s._lock)
            {
                var had = s._conversations.ContainsKey(id);
                s.RemoveAll(id);
                return Task.FromResult(had);
            }
        }

        public Task<IReadOnlyList<AiConversation>> TakeOverCandidatesAsync(string now)
        {
            lock (s._lock)
                return Task.FromResult<IReadOnlyList<AiConversation>>([.. s._conversations.Values
                    .Where(c => c.Status is "running" or "restarting" && c.LeaseUntil is not null && string.CompareOrdinal(c.LeaseUntil, now) < 0).Select(AiJson.Clone)]);
        }

        public Task<int> DeleteOlderThanAsync(string before)
        {
            lock (s._lock)
            {
                var old = s._conversations.Values.Where(c => !Live.Contains(c.Status) && string.CompareOrdinal(c.UpdatedAt, before) < 0).Select(c => c.Id).ToList();
                foreach (var id in old) s.RemoveAll(id);
                return Task.FromResult(old.Count);
            }
        }

        public Task<IReadOnlyDictionary<string, string>> LatestUserNamesAsync(IReadOnlyList<string> userIds)
        {
            lock (s._lock)
            {
                var latest = new Dictionary<string, (string At, string Name)>(StringComparer.Ordinal);
                foreach (var c in s._conversations.Values)
                {
                    if (!userIds.Contains(c.UserId) || string.IsNullOrEmpty(c.UserName)) continue;
                    if (!latest.TryGetValue(c.UserId, out var had) || string.CompareOrdinal(c.UpdatedAt, had.At) > 0) latest[c.UserId] = (c.UpdatedAt, c.UserName);
                }
                return Task.FromResult<IReadOnlyDictionary<string, string>>(latest.ToDictionary(p => p.Key, p => p.Value.Name));
            }
        }

        public Task<int> DeleteForUserAsync(string userId)
        {
            lock (s._lock)
            {
                var mine = s._conversations.Values.Where(c => c.UserId == userId).Select(c => c.Id).ToList();
                foreach (var id in mine) s.RemoveAll(id);
                return Task.FromResult(mine.Count);
            }
        }
    }

    private sealed class MessagesImpl(AiMemoryStore s) : IAiMessageStore
    {
        public Task<AiStoredMessage> AppendAsync(AiStoredMessage message)
        {
            lock (s._lock)
            {
                if (!s._messages.TryGetValue(message.ConversationId, out var items)) s._messages[message.ConversationId] = items = [];
                var stored = AiJson.Clone(message);
                stored.Index = items.Count;
                items.Add(stored);
                return Task.FromResult(AiJson.Clone(stored));
            }
        }

        public Task<AiPage<AiStoredMessage>> ListAsync(string conversationId, QdPageRequest paging)
        {
            lock (s._lock) return Task.FromResult(Page(s._messages.TryGetValue(conversationId, out var items) ? items : [], paging));
        }

        public Task<IReadOnlyList<AiStoredMessage>> AllAsync(string conversationId)
        {
            lock (s._lock) return Task.FromResult<IReadOnlyList<AiStoredMessage>>([.. (s._messages.TryGetValue(conversationId, out var items) ? items : []).Select(AiJson.Clone)]);
        }
    }

    private sealed class ApprovalsImpl(AiMemoryStore s) : IAiApprovalStore
    {
        public Task CreateAsync(AiApproval approval)
        {
            lock (s._lock)
            {
                if (s._approvals.ContainsKey(approval.Id)) throw new InvalidOperationException($"approval {approval.Id} exists");
                s._approvals[approval.Id] = AiJson.Clone(approval);
                s._approvalOrder.Add(approval.Id);
            }
            return Task.CompletedTask;
        }

        public Task<AiApproval?> GetAsync(string id)
        {
            lock (s._lock) return Task.FromResult(s._approvals.TryGetValue(id, out var a) ? AiJson.Clone(a) : null);
        }

        public Task<bool> DecideAsync(string id, AiDecision d)
        {
            lock (s._lock)
            {
                if (!s._approvals.TryGetValue(id, out var a) || a.Status != "pending") return Task.FromResult(false);
                a.Status = d.Status;
                if (d.Scope is not null) a.Scope = d.Scope;
                if (d.Reason is not null) a.Reason = d.Reason;
                if (d.Args is not null) a.Args = (JsonObject)d.Args.DeepClone();
                if (d.ArgsHash is not null) a.ArgsHash = d.ArgsHash;
                if (d.Class is not null) a.Class = d.Class;
                a.DecidedBy = d.DecidedBy;
                a.DecidedAt = d.DecidedAt;
                return Task.FromResult(true);
            }
        }

        private List<AiApproval> Of(string conversationId) => [.. s._approvalOrder.Select(i => s._approvals[i]).Where(a => a.ConversationId == conversationId)];

        public Task<IReadOnlyList<AiApproval>> PendingAsync(string conversationId)
        {
            lock (s._lock) return Task.FromResult<IReadOnlyList<AiApproval>>([.. Of(conversationId).Where(a => a.Status == "pending").Select(AiJson.Clone)]);
        }

        public Task<IReadOnlyList<AiApproval>> ListAsync(string conversationId)
        {
            lock (s._lock) return Task.FromResult<IReadOnlyList<AiApproval>>([.. Of(conversationId).Select(AiJson.Clone)]);
        }

        public Task<int> ExpireAsync(string conversationId)
        {
            lock (s._lock)
            {
                var n = 0;
                foreach (var a in Of(conversationId).Where(a => a.Status == "pending")) { a.Status = "expired"; n++; }
                return Task.FromResult(n);
            }
        }

        public Task<int> ExpireApprovedAsync(string conversationId, IReadOnlyList<string> callIds)
        {
            lock (s._lock)
            {
                var n = 0;
                foreach (var a in Of(conversationId).Where(a => a.Status == "approved" && callIds.Contains(a.CallId))) { a.Status = "expired"; n++; }
                return Task.FromResult(n);
            }
        }
    }

    private sealed class EventsImpl(AiMemoryStore s) : IAiEventStore
    {
        public Task<int> AppendAsync(string conversationId, string type, JsonNode? data)
        {
            lock (s._lock)
            {
                var seq = s._seqs.GetValueOrDefault(conversationId) + 1;
                s._seqs[conversationId] = seq;
                if (s._conversations.TryGetValue(conversationId, out var c)) c.LastSeq = seq;
                if (!s._events.TryGetValue(conversationId, out var list)) s._events[conversationId] = list = [];
                list.Add(new AiEvent { ConversationId = conversationId, Seq = seq, Type = type, Data = data?.DeepClone(), At = Now() });
                return Task.FromResult(seq);
            }
        }

        public Task<IReadOnlyList<AiEvent>> AfterAsync(string conversationId, int seq, int limit)
        {
            lock (s._lock)
                return Task.FromResult<IReadOnlyList<AiEvent>>([.. (s._events.TryGetValue(conversationId, out var l) ? l : []).Where(e => e.Seq > seq).Take(limit).Select(Copy)]);
        }

        private static AiEvent Copy(AiEvent e) => new() { ConversationId = e.ConversationId, Seq = e.Seq, Type = e.Type, Data = e.Data?.DeepClone(), At = e.At };

        public Task<int> PruneAsync(string before)
        {
            lock (s._lock)
            {
                var n = 0;
                foreach (var (id, list) in s._events)
                {
                    if (s._conversations.TryGetValue(id, out var c) && Live.Contains(c.Status)) continue;
                    n += list.RemoveAll(e => string.CompareOrdinal(e.At, before) < 0);
                }
                return Task.FromResult(n);
            }
        }

        private static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class UsageImpl(AiMemoryStore s) : IAiUsageStore
    {
        public Task AddAsync(AiUsageRow row)
        {
            lock (s._lock) s._rows.Add(AiJson.Clone(row));
            return Task.CompletedTask;
        }

        private List<AiUsageRow> Range(string? userId, string from, string to) =>
            [.. s._rows.Where(r => (userId is null || r.UserId == userId) && string.CompareOrdinal(r.At, from) >= 0 && string.CompareOrdinal(r.At, to) < 0)];

        private static void Add(AiUsageTotals t, AiUsageRow r)
        {
            t.Input += r.Input;
            t.Output += r.Output;
            t.CacheRead += r.CacheRead;
            t.CacheWrite += r.CacheWrite;
            t.Billable += r.Billable();
            if (r.Cost is { } cost) t.Cost = (t.Cost ?? 0) + cost;
        }

        public Task<long> SumBillableAsync(string? userId, string from, string to)
        {
            lock (s._lock) return Task.FromResult(Range(userId, from, to).Sum(r => r.Billable()));
        }

        public Task<IReadOnlyList<AiUsageDay>> ByDayAsync(string userId, string from, string to)
        {
            lock (s._lock)
            {
                var days = new SortedDictionary<string, AiUsageDay>(StringComparer.Ordinal);
                foreach (var r in Range(userId, from, to))
                {
                    var key = r.At[..10];
                    if (!days.TryGetValue(key, out var t)) days[key] = t = new AiUsageDay { Day = key };
                    Add(t, r);
                }
                return Task.FromResult<IReadOnlyList<AiUsageDay>>([.. days.Values]);
            }
        }

        public Task<IReadOnlyList<AiUsageDayModel>> ByDayModelAsync(string? userId, string from, string to)
        {
            lock (s._lock)
            {
                var rows = new SortedDictionary<(string, string), AiUsageDayModel>(Comparer<(string, string)>.Create((a, b) =>
                    a.Item1 != b.Item1 ? string.CompareOrdinal(a.Item1, b.Item1) : string.CompareOrdinal(a.Item2, b.Item2)));
                foreach (var r in Range(userId, from, to))
                {
                    var key = (r.At[..10], r.Model);
                    if (!rows.TryGetValue(key, out var t)) rows[key] = t = new AiUsageDayModel { Day = key.Item1, Model = r.Model };
                    Add(t, r);
                }
                return Task.FromResult<IReadOnlyList<AiUsageDayModel>>([.. rows.Values]);
            }
        }

        public Task<AiPage<AiUsageUser>> ByUserAsync(string from, string to, QdPageRequest paging)
        {
            lock (s._lock)
            {
                var users = new Dictionary<string, AiUsageUser>(StringComparer.Ordinal);
                foreach (var r in Range(null, from, to))
                {
                    if (!users.TryGetValue(r.UserId, out var t)) users[r.UserId] = t = new AiUsageUser { UserId = r.UserId };
                    Add(t, r);
                }
                var all = users.Values.OrderByDescending(u => u.Billable).ThenBy(u => u.UserId, StringComparer.Ordinal).ToList();
                return Task.FromResult(new AiPage<AiUsageUser>([.. all.Skip(paging.Skip).Take(paging.Take)], all.Count));
            }
        }
    }
}

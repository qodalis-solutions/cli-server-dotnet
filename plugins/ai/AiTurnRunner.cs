using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>An entry of the audit the assistant writes for an approval.</summary>
public sealed record AiAuditEntry(string Action, string ConversationId, string Tool, string ArgsHash, string Class, string UserId, string UserName);

/// <summary>The shell commands a conversation started (the <c>shell_start</c> tool): stopped when its identity ends.</summary>
public interface IAiShell
{
    Task StopStartedByAsync(QdToolOrigin origin);
}

/// <summary>What the runner needs.</summary>
public sealed class AiTurnDeps
{
    public required IAiStore Store { get; init; }
    public required IQdTools Tools { get; init; }
    public required AiProviders Providers { get; init; }
    public required Func<AiSettings> Settings { get; init; }
    public required Func<QdResolvedConnection?> Connection { get; init; }
    public Func<DateTimeOffset>? Now { get; init; }
    public int? IdleTimeoutMs { get; init; }
    public Func<int, AiProviderError, long>? RetryDelayMs { get; init; }
    public IReadOnlyList<AiGuideTopic>? Guide { get; init; }
    public Func<AiInstructionsInput, string>? Instructions { get; init; }
    public Func<AiCaller, Task<AiServerInfo?>>? ServerInfo { get; init; }
    public Action<string, string>? OnEvent { get; init; }
    public Action<AiAuditEntry>? Audit { get; init; }
    public ILogger? Logger { get; init; }
    public AiIdentity? Identity { get; init; }
    public IAiLease? Lease { get; init; }
    public IQdEventBus? Bus { get; init; }
    public IAiShell? Shell { get; init; }
    public int? ShutdownGraceMs { get; init; }
    public int? ForceMs { get; init; }

    /// <summary>The model calls without tools the turn makes itself: the title and the summary of a long history. Without it there is neither.</summary>
    public AiCompletion? Completion { get; init; }
}

/// <summary>One turn of one conversation on this copy of the server.</summary>
public sealed class AiRun
{
    public AiRun(string conversationId, AiCaller caller)
    {
        ConversationId = conversationId;
        UserId = caller.UserId;
        Caller = caller;
    }

    public string ConversationId { get; }
    public string UserId { get; }
    public string TurnId { get; } = Guid.NewGuid().ToString();

    /// <summary>The person's identity for this turn: the stored one, read again before every call.</summary>
    public AiCaller Caller { get; set; }

    /// <summary>Cancelled to stop the turn.</summary>
    public CancellationTokenSource Stop { get; } = new();

    /// <summary>Cancelled when a graceful shutdown began: no new provider call or tool call starts, the turn is left <c>restarting</c>.</summary>
    public CancellationTokenSource Halt { get; } = new();

    public Task? Task { get; set; }

    /// <summary>Model calls made by this run.</summary>
    public int Steps { get; set; }

    /// <summary>An empty answer was met once in this turn: the next one is not asked again.</summary>
    public bool Nudged { get; set; }

    /// <summary>The next model call is the one after an empty answer: its request ends with the note that asks for the answer.</summary>
    public bool Nudging { get; set; }

    /// <summary>The names of the tools the last model call was given (built-ins included): a call of any other tool is answered with <c>ToolLoaded</c>.</summary>
    public HashSet<string>? Listed { get; set; }

    /// <summary>The calls of this turn that returned an error (tool name and canonical JSON of the arguments) with the first 500 characters of the error.</summary>
    public Dictionary<string, string> Failed { get; } = new(StringComparer.Ordinal);

    /// <summary>The shutdown grace ran out on a tool call: its outcome is not stored (the next copy says it is unknown).</summary>
    public volatile bool Abandoned;

    /// <summary>Another copy owns the conversation now: nothing is written.</summary>
    public volatile bool Lost;

    public Action? ReleaseLease { get; set; }
}

/// <summary>What the person sends.</summary>
public sealed class AiSendMessage
{
    public string? Text { get; init; }
    public IReadOnlyList<JsonObject>? Attachments { get; init; }
    public JsonObject? Context { get; init; }
    public string? Language { get; init; }
}

/// <summary>A decision on an approval: <c>approve</c> or <c>deny</c>, the scope, edited arguments (<see cref="HasArgs"/> says they were sent, even as null) and a reason.</summary>
public sealed class AiDecideRequest
{
    public required string Decision { get; init; }
    public string? Scope { get; init; }
    public bool HasArgs { get; init; }
    public JsonNode? Args { get; init; }
    public string? Reason { get; init; }
}

public sealed record AiTurnStart(string TurnId, int Seq);

/// <summary>
/// The conversation turn of the AI assistant (spec sections 4.3 and 5): calls the model provider, runs the server's tools in process through the tool service, asks the person before a
/// change, and writes one ordered event stream per conversation. A turn runs as the identity the conversation stores, asked again before every model call and tool call; it is owned by one copy
/// of the server through a lease; a graceful shutdown leaves it <c>restarting</c> and a crash leaves it <c>running</c> with a dead lease, for another copy to take over.
/// </summary>
public sealed partial class AiTurnRunner : IAiLeaseHandlers
{
    /// <summary>The most turns one person may have running at once.</summary>
    public const int MaxTurnsPerUser = 2;

    public const int MaxContextBytes = 2048;
    public const int DefaultIdleTimeoutMs = 120_000;
    public const int ModelTries = 3;
    public const int MaxOutputTokens = 16_384;

    /// <summary>The longest a shutdown waits for the turns it told to stop (they stop at once; this is for a tool that ignores its signal).</summary>
    public const int HaltForceMs = 10_000;

    private static readonly string[] Retryable = ["rate_limited", "overloaded", "unavailable"];

    private readonly object _sync = new();
    private readonly Dictionary<string, AiRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LockEntry> _locks = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _background = [];
    private readonly CancellationTokenSource _backgroundAbort = new();
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _halting;

    private sealed class LockEntry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Count;
    }

    public AiTurnRunner(AiTurnDeps deps)
    {
        Deps = deps;
        Now = deps.Now ?? (() => DateTimeOffset.UtcNow);
        IdleTimeoutMs = deps.IdleTimeoutMs ?? DefaultIdleTimeoutMs;
        Guide = deps.Guide ?? AiBuiltinTools.BundledGuide;
        Identity = deps.Identity ?? new AiIdentity(() => new AiCaller { UserId = "anonymous", UserName = "Anonymous", Permissions = ["*"] }, Now);
        deps.Lease?.Bind(this);
        if (deps.Bus is not null)
        {
            _subscriptions.Add(deps.Bus.Subscribe(AiEvents.Stop, OnStopEvent));
            _subscriptions.Add(deps.Bus.Subscribe(AiEvents.Decided, OnDecidedEvent));
        }
    }

    public AiTurnDeps Deps { get; }
    public Func<DateTimeOffset> Now { get; }
    public int IdleTimeoutMs { get; }
    public IReadOnlyList<AiGuideTopic> Guide { get; }
    public AiIdentity Identity { get; }

    // ---- small helpers -----------------------------------------------------------------------------------------------------------------------------

    public string Stamp() => AiBudget.Iso(Now());

    public IReadOnlyList<string> Running()
    {
        lock (_sync) return [.. _runs.Keys];
    }

    private AiRun? RunOf(string conversationId)
    {
        lock (_sync) return _runs.GetValueOrDefault(conversationId);
    }

    private bool ShuttingDown => _halting || (Deps.Lease?.Closing ?? false);

    private AiExpect? Owner() => Deps.Lease is { } l ? new AiExpect { OwnerId = l.OwnerId } : null;

    private void LeaseFields(AiConversationPatch patch)
    {
        if (Deps.Lease is not { } l) return;
        patch.OwnerId = l.OwnerId;
        patch.LeaseUntil = l.LeaseUntil();
    }

    private void LetGo(AiConversationPatch patch)
    {
        if (Deps.Lease is null) return;
        patch.OwnerId = (string?)null;
        patch.LeaseUntil = (string?)null;
    }

    private static bool Halted(AiRun run) => run.Halt.IsCancellationRequested;

    public async Task<int> EmitAsync(string conversationId, string type, JsonNode? data)
    {
        var seq = await Deps.Store.Events.AppendAsync(conversationId, type, AiJson.Sanitize(data));
        try
        {
            Deps.OnEvent?.Invoke(conversationId, type);
        }
        catch (Exception e)
        {
            Debug($"ai: an event listener failed: {e.Message}");
        }
        return seq;
    }

    private void Debug(string message) => Deps.Logger?.LogDebug("{Message}", message);

    private void Error(string message) => Deps.Logger?.LogError("{Message}", message);

    private void Audit(AiAuditEntry entry)
    {
        try
        {
            Deps.Audit?.Invoke(entry);
        }
        catch (Exception e)
        {
            Error($"ai: the audit of {entry.Action} failed: {e.Message}");
        }
    }

    /// <summary>Runs <paramref name="fn"/> after the earlier work on the conversation: the end of a batch and a decision on its approvals never interleave.</summary>
    public async Task<T> LockedAsync<T>(string conversationId, Func<Task<T>> fn)
    {
        LockEntry entry;
        lock (_sync)
        {
            if (!_locks.TryGetValue(conversationId, out entry!)) _locks[conversationId] = entry = new LockEntry();
            entry.Count++;
        }
        try
        {
            await entry.Gate.WaitAsync();
            try
            {
                return await fn();
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            lock (_sync)
            {
                if (--entry.Count == 0 && _locks.GetValueOrDefault(conversationId) == entry) _locks.Remove(conversationId);
            }
        }
    }

    public Task LockedAsync(string conversationId, Func<Task> fn) => LockedAsync<bool>(conversationId, async () =>
    {
        await fn();
        return true;
    });

    private async Task WaitLockAsync(string conversationId)
    {
        bool held;
        lock (_sync) held = _locks.ContainsKey(conversationId);
        if (held) await LockedAsync(conversationId, () => Task.CompletedTask);
    }

    private static async Task FinishedAsync(AiRun run)
    {
        if (run.Task is { } t) await Task.WhenAny(t);
    }

    /// <summary>Starts a background job nobody waits for (<see cref="IdleAsync"/> and <see cref="DisposeAsync"/> do); a failure of it is dropped.</summary>
    private void Track(Func<Task> work)
    {
        Task task = Task.CompletedTask;
        task = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception)
            {
                // a background job must never take the process down
            }
        });
        lock (_sync) _background.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_sync) _background.Remove(t);
        }, TaskScheduler.Default);
    }

    // ---- the entry points --------------------------------------------------------------------------------------------------------------------------

    /// <summary>Step 1: checks, stores the person's message and starts the turn, which goes on without the request. <c>Seq</c> is the number of the <c>turn</c> event.</summary>
    public async Task<AiTurnStart> SendAsync(string conversationId, AiCaller caller, AiSendMessage message)
    {
        var conversation = await OwnedConversationAsync(conversationId, caller);
        var settings = Deps.Settings();
        var model = await ResolveModelAsync(settings);
        var attachments = message.Attachments ?? [];
        var text = message.Text ?? "";
        var context = message.Context;
        if (text.Trim().Length == 0 && attachments.Count == 0) throw new AiError("bad_request", "The message is empty.", 400);
        if (context is not null && System.Text.Encoding.UTF8.GetByteCount(AiJson.Text(context)) > MaxContextBytes) throw new AiError("bad_request", "The page context is over 2 KiB.", 400);
        // A restarting turn belongs to the copy that takes it over: a message now would leave its call without a result
        if (conversation.Status is "running" or "restarting") throw new AiError("turn_running", "The conversation is already running a turn.", 409);
        var run = Claim(conversationId, caller);
        try
        {
            if (await BudgetProblemAsync(caller.UserId) is { } blocked) throw new AiError(blocked.Code, blocked.Message, 429);
            await LockedAsync(conversationId, async () =>
            {
                var current = await Deps.Store.Conversations.GetAsync(conversationId) ?? throw new AiError("not_found", "Conversation not found.", 404);
                if (current.Status == "restarting") throw new AiError("turn_running", "The conversation is already running a turn.", 409);
                var patch = new AiConversationPatch { Status = "running", ProviderType = model.Provider.Type, Model = settings.Model, Auth = StoredAuth(caller), UpdatedAt = Stamp() };
                LeaseFields(patch);
                var expect = new AiExpect { Status = current.Status };
                if (!await Deps.Store.Conversations.UpdateAsync(conversationId, patch, expect)) throw new AiError("turn_running", "The conversation is already running a turn.", 409);
                if (current.Status is "waiting_approval" or "interrupted")
                {
                    // A call decided but not run yet gets its own sentence and its approval a truthful end: it never ran
                    await AiResults.CloseOpenCallsAsync(this, conversationId, SupersededText, expireApproved: true);
                    await Deps.Store.Approvals.ExpireAsync(conversationId);
                }
                var parts = new List<JsonObject> { new() { ["kind"] = "text", ["text"] = text } };
                parts.AddRange(attachments.Select(a => (JsonObject)a.DeepClone()));
                JsonNode? stored = null;
                if (context is not null || !string.IsNullOrEmpty(message.Language))
                {
                    var merged = context is null ? new JsonObject() : (JsonObject)context.DeepClone();
                    if (!string.IsNullOrEmpty(message.Language)) merged["language"] = message.Language;
                    stored = merged;
                }
                await Deps.Store.Messages.AppendAsync(new AiStoredMessage { Id = Guid.NewGuid().ToString(), ConversationId = conversationId, Role = "user", Parts = parts, Context = stored, CreatedAt = Stamp() });
            });
        }
        catch (Exception)
        {
            Release(run);
            // A decision that arrived while this send held the run slot could not resume the turn: a conversation never stays waiting with nothing pending
            try
            {
                await ResumeIfSettledAsync(conversationId, caller);
            }
            catch (Exception)
            {
                // the original failure is what the person gets
            }
            throw;
        }
        var seq = await EmitAsync(conversationId, "turn", new JsonObject { ["turnId"] = run.TurnId });
        Launch(run, false);
        return new AiTurnStart(run.TurnId, seq);
    }

    /// <summary>
    /// Goes on with an interrupted conversation (the person's next request brings a fresh identity): decided approvals run, approvals still pending make it wait again, and the model is called again.
    /// The conversation is then <c>running</c> and owned by this copy.
    /// </summary>
    public async Task<AiTurnStart> ContinueAsync(string conversationId, AiCaller caller)
    {
        var conversation = await OwnedConversationAsync(conversationId, caller);
        if (conversation.Status is "running" or "restarting") throw new AiError("turn_running", "The conversation is already running a turn.", 409);
        if (conversation.Status != "interrupted") throw new AiError("bad_request", "The conversation has nothing to continue.", 400);
        var settings = Deps.Settings();
        var model = await ResolveModelAsync(settings);
        var run = Claim(conversationId, caller);
        try
        {
            if (await BudgetProblemAsync(caller.UserId) is { } blocked) throw new AiError(blocked.Code, blocked.Message, 429);
            var patch = new AiConversationPatch { Status = "running", ProviderType = model.Provider.Type, Model = settings.Model, Auth = StoredAuth(caller), UpdatedAt = Stamp() };
            LeaseFields(patch);
            if (!await Deps.Store.Conversations.UpdateAsync(conversationId, patch, new AiExpect { Status = "interrupted" })) throw new AiError("turn_running", "The conversation is already running a turn.", 409);
        }
        catch (Exception)
        {
            Release(run);
            throw;
        }
        var seq = await EmitAsync(conversationId, "turn", new JsonObject { ["turnId"] = run.TurnId });
        Launch(run, true);
        return new AiTurnStart(run.TurnId, seq);
    }

    private JsonObject StoredAuth(AiCaller caller) => Identity.Capture(caller);

    /// <summary>What a call that was waiting for a decision when the person wrote again is told, by what became of its approval.</summary>
    private static string SupersededText(AiApproval? approval) => approval switch
    {
        { Status: "approved" } => AiSentences.SupersededDecided,
        { Status: "denied" } => !string.IsNullOrEmpty(approval.Reason) ? $"{AiSentences.Declined} Reason: {approval.Reason}" : AiSentences.Declined,
        _ => AiSentences.Superseded,
    };

    /// <summary>A <c>waiting_approval</c> conversation whose approvals are all decided and that has no run (a send took the slot and failed): resumes it.</summary>
    public Task ResumeIfSettledAsync(string conversationId, AiCaller caller) =>
        LockedAsync(conversationId, async () =>
        {
            var conversation = await Deps.Store.Conversations.GetAsync(conversationId);
            if (conversation is not { Status: "waiting_approval" } || (await Deps.Store.Approvals.PendingAsync(conversationId)).Count > 0) return;
            AiRun run;
            try
            {
                run = Claim(conversationId, caller, limit: false);
            }
            catch (AiError)
            {
                return;
            }
            var patch = new AiConversationPatch { Status = "running", UpdatedAt = Stamp() };
            LeaseFields(patch);
            if (!await Deps.Store.Conversations.UpdateAsync(conversationId, patch, new AiExpect { Status = "waiting_approval" }))
            {
                Release(run);
                return;
            }
            Launch(run, true);
        });

    /// <summary>
    /// Decides a pending approval. When it was the last one of the batch the turn goes on (the work continues without the request).
    /// </summary>
    public async Task DecideAsync(string conversationId, string approvalId, AiCaller caller, AiDecideRequest d)
    {
        await OwnedConversationAsync(conversationId, caller);
        // Nothing is recorded that this copy could not go on with: the approval stays pending and the person decides again on the next copy
        if (ShuttingDown) throw new AiError("shutting_down", "The server is restarting. Try again in a moment.", 503);
        var approval = await Deps.Store.Approvals.GetAsync(approvalId);
        if (approval is null || approval.ConversationId != conversationId) throw new AiError("not_found", "Approval not found.", 404);
        if (approval.Status != "pending") throw new AiError("approval_stale", "The approval was already decided.", 409);
        var settings = Deps.Settings();
        var approving = d.Decision == "approve";
        AiEdited? edited = null;
        if (approving && d.HasArgs)
        {
            if (d.Args is not JsonObject sent) throw new AiError("bad_request", AiSentences.NotAnObject, 400);
            // The view showed the arguments redacted: a value sent back as it was shown is the original again
            var args = (JsonObject)AiResults.RestoreMasked(sent, approval.Args)!;
            if (AiGuard.TargetsOwnSettings(approval.Tool, args)) throw new AiError("bad_request", AiGuard.OwnSettingsMessage, 400);
            var builtin = AiBuiltinTools.Names.Contains(approval.Tool);
            string? invalid = null;
            if (!builtin)
            {
                try
                {
                    invalid = await Deps.Tools.ValidateAsync(caller.ToPrincipal(), approval.Tool, args);
                }
                catch (Exception)
                {
                    invalid = AiSentences.UnknownTool;
                }
            }
            if (!string.IsNullOrEmpty(invalid)) throw new AiError("bad_request", $"Invalid arguments for tool {approval.Tool}: {invalid}", 400);
            // The class of the arguments that will run, not of the ones the model sent
            var cls = builtin ? "read" : await ClassOfAsync(caller, approval.Tool, args);
            edited = new AiEdited((JsonObject)args.DeepClone(), AiApprovals.ArgsHash(args), cls);
        }
        var approvedClass = edited?.Class ?? approval.Class;
        if (approving && d.Scope == "conversation" && !AiApprovals.Decide(approval.Tool, approvedClass, settings.AlwaysAsk, []).CanGrant)
            throw new AiError("bad_request", "This call cannot be approved for the whole conversation.", 400);

        await LockedAsync(conversationId, async () =>
        {
            // Take the conversation's run slot first (nothing awaits between the check and the claim), so a send cannot start a second run in the gaps below;
            // a run that is already there picks the decision up at the end of its batch
            AiRun? reserved;
            try
            {
                reserved = Claim(conversationId, caller, limit: false);
            }
            catch (AiError)
            {
                reserved = null;
            }
            AiRun? resuming = null;
            try
            {
                if (reserved is not null)
                {
                    var pending = await Deps.Store.Approvals.PendingAsync(conversationId);
                    if (pending.All(a => a.Id == approvalId) && ActiveTurnsOf(caller.UserId) - 1 >= MaxTurnsPerUser) throw new AiError("too_many_turns", "You already have two turns running.", 429);
                }
                resuming = await RecordAsync(conversationId, approvalId, approval, caller, d, edited, reserved);
            }
            finally
            {
                if (reserved is not null && !ReferenceEquals(reserved, resuming)) Release(reserved);
            }
            if (resuming is not null) Launch(resuming, true);
        });
    }

    private sealed record AiEdited(JsonObject Args, string ArgsHash, string Class);

    private async Task<string> ClassOfAsync(AiCaller caller, string tool, JsonObject args)
    {
        try
        {
            return (await Deps.Tools.ClassifyAsync(caller.ToPrincipal(), tool, args)) switch { QdToolClass.Read => "read", QdToolClass.Change => "change", _ => "destructive" };
        }
        catch (Exception)
        {
            return "destructive";
        }
    }

    /// <summary>Records the decision under the lock; the run to start when it was the last one of the batch (and a slot was reserved).</summary>
    private async Task<AiRun?> RecordAsync(string conversationId, string approvalId, AiApproval approval, AiCaller caller, AiDecideRequest d, AiEdited? edited, AiRun? reserved)
    {
        var approving = d.Decision == "approve";
        var decision = new AiDecision
        {
            Status = approving ? "approved" : "denied", Scope = approving ? (d.Scope ?? "once") : null, Reason = !string.IsNullOrEmpty(d.Reason) ? d.Reason : null,
            DecidedBy = caller.UserId, DecidedAt = Stamp(), Args = edited?.Args, ArgsHash = edited?.ArgsHash, Class = edited?.Class,
        };
        if (!await Deps.Store.Approvals.DecideAsync(approvalId, decision)) throw new AiError("approval_stale", "The approval was already decided.", 409);
        if (approving && d.Scope == "conversation")
        {
            var current = await Deps.Store.Conversations.GetAsync(conversationId);
            if (current is not null && !current.Grants.Contains(approval.Tool))
                await Deps.Store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { Grants = new List<string>([.. current.Grants, approval.Tool]) });
        }
        Audit(new AiAuditEntry(approving ? "ai.approval.approved" : "ai.approval.denied", conversationId, approval.Tool, edited?.ArgsHash ?? approval.ArgsHash, edited?.Class ?? approval.Class, caller.UserId, caller.UserName));
        await EmitAsync(conversationId, "approval-decided", new JsonObject { ["approvalId"] = approvalId, ["status"] = approving ? "approved" : "denied" });
        // The identity of the turn is the one of the person's last request on it (the decision is one)
        await Deps.Store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { Auth = StoredAuth(caller) });
        // Announced so that a copy that owns the turn, or one that can resume it, hears of it
        if (Deps.Bus is { } bus)
            Track(() => bus.PublishAsync(AiEvents.Decided, new Dictionary<string, object?> { ["conversationId"] = conversationId, ["userId"] = caller.UserId }));
        // A run that is still busy with the batch picks the decision up when the batch ends; otherwise the last decision resumes the turn
        if (reserved is null || (await Deps.Store.Approvals.PendingAsync(conversationId)).Count > 0) return null;
        var patch = new AiConversationPatch { Status = "running", UpdatedAt = Stamp() };
        LeaseFields(patch);
        var resumed = await Deps.Store.Conversations.UpdateAsync(conversationId, patch, new AiExpect { Status = "waiting_approval" });
        return resumed ? reserved : null;
    }

    /// <summary>Stops the running turn (the provider call and the tools see their token cancelled) and waits until it has ended; a conversation that waits for approvals is closed.</summary>
    public async Task StopAsync(string conversationId)
    {
        var run = RunOf(conversationId);
        if (run is not null)
        {
            run.Stop.Cancel();
            await FinishedAsync(run);
            // A decision that holds the slot starts its run only now: that run sees the stop, and nothing approved runs
            await WaitLockAsync(conversationId);
            if (ReferenceEquals(RunOf(conversationId), run)) await FinishedAsync(run);
            return;
        }
        await LockedAsync(conversationId, async () =>
        {
            var conversation = await Deps.Store.Conversations.GetAsync(conversationId);
            if (conversation is { Status: "running" } && Deps.Bus is { } bus)
            {
                // The turn runs on another copy: it stops it
                try
                {
                    await bus.PublishAsync(AiEvents.Stop, new Dictionary<string, object?> { ["conversationId"] = conversationId });
                }
                catch (Exception)
                {
                    // nothing else can be done here
                }
                return;
            }
            if (conversation is not { Status: "waiting_approval" }) return;
            await AiResults.CloseOpenCallsAsync(this, conversationId, AiSentences.Stopped, expireApproved: true);
            await Deps.Store.Approvals.ExpireAsync(conversationId);
            await Deps.Store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { Status = "idle", UpdatedAt = Stamp() });
            await EmitAsync(conversationId, "done", new JsonObject { ["status"] = "stopped" });
        });
    }

    /// <summary>Resolves when no turn of the conversation is running (the tests wait on it).</summary>
    public async Task IdleAsync(string conversationId)
    {
        var run = RunOf(conversationId);
        while (run is not null)
        {
            await FinishedAsync(run);
            run = RunOf(conversationId);
        }
        await WaitLockAsync(conversationId);
        while (true)
        {
            Task[] tasks;
            lock (_sync) tasks = [.. _background];
            if (tasks.Length == 0) break;
            await Task.WhenAll(tasks);
        }
    }

    /// <summary>Aborts every running turn and waits for them: nothing keeps running (timers, provider calls) after it.</summary>
    public async Task DisposeAsync()
    {
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
        AiRun[] runs;
        lock (_sync) runs = [.. _runs.Values];
        foreach (var run in runs) run.Stop.Cancel();
        _backgroundAbort.Cancel();
        Task[] tasks;
        lock (_sync) tasks = [.. runs.Select(r => r.Task).OfType<Task>(), .. _background];
        if (tasks.Length > 0) await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(HaltForceMs));
        foreach (var run in runs) run.ReleaseLease?.Invoke();
    }

    // ---- runs --------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Asks the identity stored on the conversation who the person is now (permissions as they are, no request). Nothing back: the identity ended and the turn stops with <c>identity_ended</c>.</summary>
    private async Task RefreshAsync(AiRun run)
    {
        var conversation = await Deps.Store.Conversations.GetAsync(run.ConversationId);
        var stored = conversation?.Auth;
        // A conversation with no stored identity (made outside a send) keeps the identity the run started with
        if (!AiIdentity.IsStored(stored)) return;
        var caller = await Identity.CurrentAsync(stored!);
        if (caller is null) throw new IdentityEndedException();
        run.Caller = caller;
    }

    private int ActiveTurnsOf(string userId)
    {
        lock (_sync) return _runs.Values.Count(r => r.UserId == userId);
    }

    /// <summary>
    /// The one place a run is registered: it refuses (the check and the registration are one step) when the conversation has a run or the person has two running turns.
    /// <paramref name="limit"/> false skips the second check (decide checks it itself before it records a decision).
    /// </summary>
    private AiRun Claim(string conversationId, AiCaller caller, bool limit = true)
    {
        lock (_sync)
        {
            if (ShuttingDown) throw new AiError("shutting_down", "The server is restarting. Try again in a moment.", 503);
            if (_runs.ContainsKey(conversationId)) throw new AiError("turn_running", "The conversation is already running a turn.", 409);
            if (limit && _runs.Values.Count(r => r.UserId == caller.UserId) >= MaxTurnsPerUser) throw new AiError("too_many_turns", "You already have two turns running.", 429);
            var run = new AiRun(conversationId, caller);
            _runs[conversationId] = run;
            if (Deps.Lease is { } lease) run.ReleaseLease = lease.Hold(conversationId);
            return run;
        }
    }

    /// <summary>The run leaves the map and its lease is no longer renewed.</summary>
    public void Release(AiRun run)
    {
        lock (_sync)
        {
            if (_runs.GetValueOrDefault(run.ConversationId) == run) _runs.Remove(run.ConversationId);
        }
        run.ReleaseLease?.Invoke();
    }

    /// <summary>Starts the work of a registered run in the background; the run leaves the map when it ends.</summary>
    private void Launch(AiRun run, bool resume)
    {
        run.Task = Task.Run(async () =>
        {
            try
            {
                if (resume)
                {
                    await SettleDecidedAsync(run);
                    // Approvals still pending make the conversation wait; a call nobody will answer is closed so that the next request is valid
                    if (!Halted(run) && !run.Stop.IsCancellationRequested)
                    {
                        if (await EndBatchAsync(run)) return;
                        await AiResults.CloseOpenCallsAsync(this, run.ConversationId, AiSentences.Interrupted);
                    }
                }
                await LoopAsync(run, !resume);
            }
            catch (IdentityEndedException)
            {
                try
                {
                    await EndIdentityAsync(run);
                }
                catch (Exception e)
                {
                    await CrashAsync(run, e);
                }
            }
            catch (Exception e)
            {
                await CrashAsync(run, e);
            }
            finally
            {
                Release(run);
            }
        });
    }

    /// <summary>An unexpected failure (a store that fails): end the turn as an error if it can still be written.</summary>
    private async Task CrashAsync(AiRun run, Exception error)
    {
        Error($"ai: the turn of conversation {run.ConversationId} failed: {AiResults.RedactText(error.Message)}");
        try
        {
            await FinishAsync(run, "error", "internal_error", AiSentences.Internal);
        }
        catch (Exception)
        {
            // the store is gone: the conversation stays as it is for the takeover
        }
    }

    private async Task<AiConversation> OwnedConversationAsync(string conversationId, AiCaller caller)
    {
        var conversation = await Deps.Store.Conversations.GetAsync(conversationId);
        if (conversation is null || conversation.UserId != caller.UserId) throw new AiError("not_found", "Conversation not found.", 404);
        return conversation;
    }

    private sealed record AiModelResolution(IQdAiProvider Provider, QdResolvedConnection Connection, AiCapabilities? Capabilities);

    /// <summary>The provider, the connection and the capabilities of the model of the settings; a model without tools cannot be the assistant.</summary>
    private async Task<AiModelResolution> ResolveModelAsync(AiSettings settings)
    {
        var connection = Deps.Connection();
        var provider = connection is null ? null : Deps.Providers.ForConnection(connection);
        if (connection is null || provider is null || settings.Model.Trim().Length == 0) throw new AiError("not_configured", AiSentences.NotConfigured, 503);
        IReadOnlyList<AiModelInfo> models;
        try
        {
            models = await Deps.Providers.ModelsAsync(connection, settings.Models);
        }
        catch (Exception e)
        {
            Debug($"ai: the models of the connection could not be listed: {e.Message}");
            models = settings.Models;
        }
        var capabilities = models.FirstOrDefault(m => m.Id == settings.Model)?.Capabilities;
        if (capabilities is { Tools: false }) throw new AiError("capability_missing", "The model of the assistant has no tools capability.", 400, new { capability = "tools" });
        return new AiModelResolution(provider, connection, capabilities);
    }

    private Task<(string Code, string Message)?> BudgetProblemAsync(string userId, long? usedToday = null) => AiBudget.ProblemAsync(Deps.Store, Deps.Settings(), Now(), userId, usedToday);

    private sealed class IdentityEndedException : Exception;
}

/// <summary>The internal bus events of the plugin: they tell the other copies of the server, never a client.</summary>
public static class AiEvents
{
    /// <summary>A person stopped a conversation's turn on one copy: the copy that owns the turn aborts it.</summary>
    public const string Stop = "ai:stop";

    /// <summary>An approval was decided on one copy: the copy that owns the turn goes on with it.</summary>
    public const string Decided = "ai:decided";

    /// <summary>A conversation of the assistant was created, renamed, deleted or changed state: the Console's history list and the other open tabs of its owner refresh. Sent to the owner alone.</summary>
    public const string ConversationUpdated = "ai:conversation-updated";

    /// <summary>Declares the events of the plugin for the event catalog: the two internal ones (no client sees them, no history, no triggers) and the one the Console's socket carries to the conversation's owner alone.</summary>
    public static void Declare(Qodalis.Server.Events.QdEventCatalogBuilder e) => e
        .Add(ConversationUpdated, "A conversation of the assistant was created, renamed, deleted or changed state; sent to its owner only", "AI assistant",
            schema: Qodalis.Server.Abstractions.Events.QdEventPolicy.Fields("conversationId"), sample: new JsonObject { ["conversationId"] = "c1" }, audience: Qodalis.Server.Abstractions.Events.QdEventAudienceSpec.UserOnly)
        .Add(Stop, "A person stopped a conversation of the assistant on a copy of the server that does not run its turn: the copy that runs it stops the turn", "AI assistant",
            schema: Qodalis.Server.Abstractions.Events.QdEventPolicy.Fields("conversationId"), sample: new JsonObject { ["conversationId"] = "c1" }, audience: Qodalis.Server.Abstractions.Events.QdEventAudienceSpec.Internal, triggers: false, history: false)
        .Add(Decided, "An approval of the assistant was decided: the copies of the server see whether the conversation that waited for it can go on", "AI assistant",
            schema: Qodalis.Server.Abstractions.Events.QdEventPolicy.Fields("conversationId", "userId"), sample: new JsonObject { ["conversationId"] = "c1", ["userId"] = "u1" }, audience: Qodalis.Server.Abstractions.Events.QdEventAudienceSpec.Internal, triggers: false, history: false);
}

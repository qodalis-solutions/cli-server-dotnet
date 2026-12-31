using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Ai;

public sealed partial class AiTurnRunner
{
    private sealed class ProviderTimeoutException : Exception;

    private sealed class StreamState
    {
        public string MessageId { get; } = Guid.NewGuid().ToString();
        public List<JsonObject> Parts { get; set; } = [];
        public AiUsage? Usage { get; set; }
        public bool Forwarded { get; set; }
        public (string Reason, string? Message, JsonNode? ProviderData)? Ended { get; set; }
    }

    private sealed record ModelOutcome(string Kind, string? Code = null, string? Message = null, List<PendingCall>? Calls = null);

    private sealed record PendingCall(string CallId, string Name, JsonNode? Args, bool Duplicate);

    private sealed record RawResult(string Text, bool IsError, JsonNode? Blocks = null, JsonNode? Structured = null);

    // ---- what the lease and the bus ask --------------------------------------------------------------------------------------------------------------

    void IAiLeaseHandlers.Lost(string conversationId) => Lose(conversationId);

    Task IAiLeaseHandlers.InterruptedAsync(AiConversation conversation) => TakenInterruptedAsync(conversation);

    Task IAiLeaseHandlers.RestartedAsync(AiConversation conversation) => TakenRestartedAsync(conversation);

    Task IAiLeaseHandlers.HaltAsync() => HaltAsync();

    /// <summary>Graceful shutdown: provider calls stop at once, tool calls get the grace, then every turn this copy owns is <c>restarting</c>. Never waits without a limit.</summary>
    public async Task HaltAsync()
    {
        _halting = true;
        AiRun[] runs;
        lock (_sync) runs = [.. _runs.Values];
        foreach (var run in runs) run.Halt.Cancel();
        var grace = Deps.ShutdownGraceMs ?? 10_000;
        var tasks = runs.Select(r => r.Task).OfType<Task>().ToArray();
        if (tasks.Length > 0) await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(grace));
        AiRun[] rest;
        lock (_sync) rest = [.. runs.Where(r => _runs.GetValueOrDefault(r.ConversationId) == r)];
        foreach (var run in rest)
        {
            run.Abandoned = true;
            run.Stop.Cancel();
        }
        var restTasks = rest.Select(r => r.Task).OfType<Task>().ToArray();
        // A tool that ignores its signal cannot hold the shutdown for ever
        if (restTasks.Length > 0) await Task.WhenAny(Task.WhenAll(restTasks), Task.Delay(Deps.ForceMs ?? HaltForceMs));
        // A turn that is still there is stuck in a tool that ignores its signal: this copy writes what the turn cannot (restarting, the owner let go, the lease over), so the next copy takes it at once
        foreach (var run in rest)
        {
            if (RunOf(run.ConversationId) != run) continue;
            try
            {
                await SuspendForcedAsync(run);
            }
            catch (Exception e)
            {
                Error($"ai: the turn of conversation {run.ConversationId} could not be left restarting: {AiResults.RedactText(e.Message)}");
            }
        }
    }

    /// <summary>The same write as <see cref="SuspendAsync"/> for a run that cannot write itself; a result that comes in later writes nothing.</summary>
    private Task SuspendForcedAsync(AiRun run) => LockedAsync(run.ConversationId, async () =>
    {
        if (run.Lost) return;
        // Whatever the stuck task does from here on is not written
        run.Lost = true;
        var patch = new AiConversationPatch { Status = "restarting", UpdatedAt = Stamp() };
        if (Deps.Lease is { } lease)
        {
            patch.OwnerId = (string?)null;
            patch.LeaseUntil = lease.Expired();
        }
        if (!await Deps.Store.Conversations.UpdateAsync(run.ConversationId, patch, Owner())) { Release(run); return; }
        await EmitAsync(run.ConversationId, "restarting", new JsonObject());
        Release(run);
    });

    private static string? Text(QdEvent e, string key) => e.Data.TryGetValue(key, out var v) ? v switch
    {
        string s => s,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } j => j.GetString(),
        JsonValue n when n.TryGetValue<string>(out var s) => s,
        _ => null,
    } : null;

    private Task OnStopEvent(QdEvent e, CancellationToken ct)
    {
        if (Text(e, "conversationId") is { } cid && RunOf(cid) is not null) Track(() => StopAsync(cid));
        return Task.CompletedTask;
    }

    private Task OnDecidedEvent(QdEvent e, CancellationToken ct)
    {
        if (Text(e, "conversationId") is { } cid && Text(e, "userId") is { } userId && RunOf(cid) is null)
            Track(() => ResumeIfSettledAsync(cid, new AiCaller { UserId = userId, UserName = "", Permissions = [] }));
        return Task.CompletedTask;
    }

    // ---- ownership ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// True when another copy owns the conversation now. Asked through a conditional write (the lease renewal, expecting this copy's owner id), so the check and the proof of ownership are one atomic step of the
    /// store; a copy that finds it lost stops the run and logs once. Called before each batch of writes a run makes.
    /// </summary>
    public async Task<bool> NotOursAsync(AiRun run)
    {
        if (run.Lost) return true;
        var lease = Deps.Lease;
        if (lease is null) return false;
        if (await Deps.Store.Conversations.UpdateAsync(run.ConversationId, new AiConversationPatch { LeaseUntil = lease.LeaseUntil() }, new AiExpect { OwnerId = lease.OwnerId })) return false;
        Error($"ai: conversation {run.ConversationId} belongs to another copy of the server now; this copy stops its turn and writes nothing more");
        Lose(run.ConversationId);
        return true;
    }

    /// <summary>The lease of a conversation passed to another copy: the turn stops and writes nothing more.</summary>
    public void Lose(string conversationId)
    {
        var run = RunOf(conversationId);
        if (run is null) return;
        run.Lost = true;
        run.Stop.Cancel();
        run.Halt.Cancel();
        Release(run);
    }

    private async Task SuspendAsync(AiRun run) => await LockedAsync(run.ConversationId, async () =>
    {
        if (await NotOursAsync(run)) return;
        var patch = new AiConversationPatch { Status = "restarting", UpdatedAt = Stamp() };
        if (Deps.Lease is { } lease)
        {
            patch.OwnerId = (string?)null;
            patch.LeaseUntil = lease.Expired();
        }
        if (!await Deps.Store.Conversations.UpdateAsync(run.ConversationId, patch, Owner())) { Lose(run.ConversationId); return; }
        await EmitAsync(run.ConversationId, "restarting", new JsonObject());
        Release(run);
    });

    /// <summary>A turn a crash left <c>running</c> (this copy took it over): its open calls are answered and it ends as <c>interrupted</c>.</summary>
    public Task TakenInterruptedAsync(AiConversation conversation) => LockedAsync(conversation.Id, async () =>
    {
        await AiResults.CloseOpenCallsAsync(this, conversation.Id, AiSentences.Interrupted, a => a is { Status: "pending" });
        var patch = new AiConversationPatch { Status = "interrupted", UpdatedAt = Stamp() };
        LetGo(patch);
        if (!await Deps.Store.Conversations.UpdateAsync(conversation.Id, patch, Owner())) return;
        await EmitAsync(conversation.Id, "done", new JsonObject { ["status"] = "error", ["code"] = "interrupted", ["message"] = AiSentences.InterruptedTurn });
    });

    /// <summary>A turn a graceful shutdown left <c>restarting</c>: its open calls are answered and it goes on by itself while the identity still revalidates.</summary>
    public async Task TakenRestartedAsync(AiConversation conversation)
    {
        var run = await LockedAsync<AiRun?>(conversation.Id, async () =>
        {
            await AiResults.CloseOpenCallsAsync(this, conversation.Id, AiSentences.Restarted, a => a is { Status: "pending" });
            AiCaller? caller = null;
            if (AiIdentity.IsStored(conversation.Auth))
            {
                try
                {
                    caller = await Identity.CurrentAsync(conversation.Auth);
                }
                catch (Exception)
                {
                    caller = null;
                }
            }
            if (caller is null)
            {
                var gone = new AiConversationPatch { Status = "interrupted", UpdatedAt = Stamp() };
                LetGo(gone);
                await Deps.Store.Conversations.UpdateAsync(conversation.Id, gone, Owner());
                await EmitAsync(conversation.Id, "done", new JsonObject { ["status"] = "error", ["code"] = "identity_ended", ["message"] = AiSentences.IdentityEnded });
                return null;
            }
            AiRun taken;
            try
            {
                taken = Claim(conversation.Id, caller, limit: false);
            }
            catch (AiError)
            {
                return null;
            }
            var patch = new AiConversationPatch { Status = "running", UpdatedAt = Stamp() };
            if (!await Deps.Store.Conversations.UpdateAsync(conversation.Id, patch, new AiExpect { Status = "restarting", OwnerId = Deps.Lease?.OwnerId }))
            {
                Release(taken);
                return null;
            }
            return taken;
        });
        if (run is null) return;
        await EmitAsync(conversation.Id, "turn", new JsonObject { ["turnId"] = run.TurnId });
        Launch(run, true);
    }

    /// <summary>The identity ended: calls that nobody decided are closed, the decided and the pending ones wait for Continue; the commands the conversation started stop.</summary>
    private async Task EndIdentityAsync(AiRun run)
    {
        await LockedAsync(run.ConversationId, async () =>
        {
            if (await NotOursAsync(run)) return;
            await AiResults.CloseOpenCallsAsync(this, run.ConversationId, AiSentences.IdentityEndedCall, a => a is not null);
            var patch = new AiConversationPatch { Status = "interrupted", UpdatedAt = Stamp() };
            LetGo(patch);
            if (!await Deps.Store.Conversations.UpdateAsync(run.ConversationId, patch, Owner())) { Lose(run.ConversationId); return; }
            await EmitAsync(run.ConversationId, "done", new JsonObject { ["status"] = "error", ["code"] = "identity_ended", ["message"] = AiSentences.IdentityEnded });
            Release(run);
        });
        if (Deps.Shell is not null)
        {
            try
            {
                await Deps.Shell.StopStartedByAsync(new QdToolOrigin("ai", run.ConversationId));
            }
            catch (Exception)
            {
                // the commands end with the server
            }
        }
    }

    // ---- the loop ----------------------------------------------------------------------------------------------------------------------------------

    /// <summary><paramref name="preload"/>: a person's message started this turn (a turn that goes on after an approval, a <c>continue</c> or a takeover does not preload again).</summary>
    private async Task LoopAsync(AiRun run, bool preload)
    {
        while (true)
        {
            if (Halted(run)) { await SuspendAsync(run); return; }
            if (run.Stop.IsCancellationRequested) { await FinishAsync(run, "stopped"); return; }
            if (run.Steps >= Deps.Settings().MaxSteps) { await FinishAsync(run, "limit"); return; }
            await RefreshAsync(run);
            var used = await AiBudget.UsedTodayByAsync(Deps.Store, Now(), run.UserId);
            if (await BudgetProblemAsync(run.UserId, used) is { } blocked) { await FinishAsync(run, "error", blocked.Code, blocked.Message); return; }
            if (preload && run.Steps == 0) await PreloadToolsAsync(run);
            run.Steps++;
            var outcome = await ModelCallAsync(run, used);
            run.Nudging = false;
            if (outcome.Kind == "halted" || Halted(run)) { await SuspendAsync(run); return; }
            switch (outcome.Kind)
            {
                case "stopped": await FinishAsync(run, "stopped"); return;
                case "error": await FinishAsync(run, "error", outcome.Code, outcome.Message); return;
                case "answer": await FinishAsync(run, "completed"); return;
                case "empty": run.Nudged = true; run.Nudging = true; continue;
            }
            await RunCallsAsync(run, outcome.Calls!);
            if (Halted(run)) { await SuspendAsync(run); return; }
            if (run.Stop.IsCancellationRequested) { await FinishAsync(run, "stopped"); return; }
            if (await EndBatchAsync(run)) return;
            await SettleDecidedAsync(run);
            if (Halted(run)) { await SuspendAsync(run); return; }
        }
    }

    /// <summary>Ends the turn: the conversation is <c>idle</c> (written before the <c>done</c> event, so a client that reads on <c>done</c> sees it), then the event.</summary>
    private async Task FinishAsync(AiRun run, string status, string? code = null, string? message = null)
    {
        await LockedAsync(run.ConversationId, async () =>
        {
            if (await NotOursAsync(run)) return;
            if (status is "stopped" or "error")
            {
                await AiResults.CloseOpenCallsAsync(this, run.ConversationId, AiSentences.Stopped, expireApproved: true);
                await Deps.Store.Approvals.ExpireAsync(run.ConversationId);
            }
            var patch = new AiConversationPatch { Status = "idle", UpdatedAt = Stamp() };
            LetGo(patch);
            if (!await Deps.Store.Conversations.UpdateAsync(run.ConversationId, patch, Owner())) { Lose(run.ConversationId); return; }
            var data = new JsonObject { ["status"] = status };
            if (!string.IsNullOrEmpty(code)) data["code"] = code;
            if (!string.IsNullOrEmpty(message)) data["message"] = message;
            await EmitAsync(run.ConversationId, "done", data);
            Release(run);
        });
        // After the first completed turn the conversation gets its title (the turn is over for the person; this goes on in the background of the run)
        if (status == "completed" && Deps.Completion is { } completion) Track(() => AiTitles.MakeAsync(this, completion, run.ConversationId, run.UserId, () => run.Lost, _backgroundAbort.Token));
    }

    /// <summary>
    /// Waits when an approval of the batch is pending. A decision another copy made between the read of the pending approvals and the write of <c>waiting_approval</c> found the status <c>running</c> and could not
    /// resume: look again once the status is written, and go on when nothing is pending.
    /// </summary>
    private async Task<bool> EndBatchAsync(AiRun run)
    {
        if (!await EndBatchOnceAsync(run)) return false;
        if (!run.Lost)
        {
            try
            {
                await ResumeIfSettledAsync(run.ConversationId, run.Caller);
            }
            catch (Exception)
            {
                // the next decision resumes it
            }
        }
        return true;
    }

    private Task<bool> EndBatchOnceAsync(AiRun run) => LockedAsync(run.ConversationId, async () =>
    {
        if (await NotOursAsync(run)) return true;
        if ((await Deps.Store.Approvals.PendingAsync(run.ConversationId)).Count == 0) return false;
        var patch = new AiConversationPatch { Status = "waiting_approval", UpdatedAt = Stamp() };
        LetGo(patch);
        if (!await Deps.Store.Conversations.UpdateAsync(run.ConversationId, patch, Owner())) { Lose(run.ConversationId); return true; }
        await EmitAsync(run.ConversationId, "done", new JsonObject { ["status"] = "waiting_approval" });
        Release(run);
        return true;
    });

    // ---- the model call ----------------------------------------------------------------------------------------------------------------------------

    private async Task<List<QdToolInfo>> VisibleToolsAsync(AiRun run) =>
        AiToolList.FilterVisible(await Deps.Tools.ListAsync(run.Caller.ToPrincipal(), false, CancellationToken.None), Deps.Settings());

    private async Task<ModelOutcome> ModelCallAsync(AiRun run, long usedBefore)
    {
        AiModelResolution model;
        try
        {
            model = await ResolveModelAsync(Deps.Settings());
        }
        catch (Exception e)
        {
            Error($"ai: the model of conversation {run.ConversationId} cannot be used: {AiResults.RedactText(e.Message)}");
            return new("error", "not_configured", AiSentences.NotConfigured);
        }
        var conversation = await Deps.Store.Conversations.GetAsync(run.ConversationId);
        var stored = await Deps.Store.Messages.AllAsync(run.ConversationId);
        var request = await BuildRequestAsync(run, model, stored, conversation!);
        var squeezed = false;
        var state = new StreamState();
        Exception? failure = null;
        try
        {
            var attempt = 1;
            while (true)
            {
                try
                {
                    await StreamAsync(run, model, request, state, usedBefore);
                    break;
                }
                catch (Exception e)
                {
                    // The provider says the request is too long: summarise the oldest turns (once) and ask again
                    if (e is AiProviderError { Code: "context_too_long" } && !squeezed && Deps.Completion is not null && !state.Forwarded && !run.Stop.IsCancellationRequested && !Halted(run))
                    {
                        squeezed = true;
                        var squeeze = new Squeeze();
                        var smaller = await BuildRequestAsync(run, model, stored, conversation!, squeeze);
                        if (squeeze.Changed)
                        {
                            request = smaller;
                            continue;
                        }
                    }
                    var retry = e is AiProviderError pe && Retryable.Contains(pe.Code) && attempt < ModelTries && !state.Forwarded && !run.Stop.IsCancellationRequested && !Halted(run);
                    if (!retry) throw;
                    var error = (AiProviderError)e;
                    var delay = Deps.RetryDelayMs?.Invoke(attempt, error) ?? error.RetryAfterMs ?? 1000L * (1L << (attempt - 1));
                    await SleepAsync(run, delay);
                    attempt++;
                }
            }
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            await RecordUsageAsync(run, model, state);
        }
        return await AfterCallAsync(run, model, state, failure, stored);
    }

    private static (string Code, string Message) ProviderFailure(Exception failure)
    {
        if (failure is AiProviderError { Code: "auth" }) return ("provider_auth", AiSentences.Auth);
        if (failure is AiProviderError { Code: "context_too_long" }) return ("context_too_long", AiSentences.ContextTooLong);
        return ("provider_unavailable", AiSentences.Unavailable);
    }

    private async Task<ModelOutcome> AfterCallAsync(AiRun run, AiModelResolution model, StreamState state, Exception? failure, IReadOnlyList<AiStoredMessage> stored)
    {
        // A provider call cut off by a shutdown leaves nothing: the next copy makes the call again
        if (Halted(run) && (failure is not null || state.Ended is null)) return new("halted");
        var aborted = run.Stop.IsCancellationRequested;
        var calls = state.Parts.Where(p => Kind(p) == "tool-call").ToList();
        if (failure is not null || aborted || state.Ended is null)
        {
            // Keep what was shown (never a half-made call), then say how it ended
            var shown = state.Parts.Where(p => Kind(p) != "tool-call").ToList();
            if (shown.Count > 0) await StoreAssistantAsync(run, state.MessageId, shown, null, model);
            if (aborted) return new("stopped");
            if (failure is null) return new("error", "provider_unavailable", AiSentences.NoEnd);
            if (failure is ProviderTimeoutException) return new("error", "provider_unavailable", AiSentences.Timeout);
            var (code, message) = ProviderFailure(failure);
            return new("error", code, message);
        }
        var end = state.Ended.Value;
        if (end.Reason == "error")
        {
            var shown = state.Parts.Where(p => Kind(p) != "tool-call").ToList();
            if (shown.Count > 0) await StoreAssistantAsync(run, state.MessageId, shown, null, model);
            return new("error", "provider_unavailable", AiSentences.ProviderError);
        }
        var parts = state.Parts;
        if (end.Reason == "refused" && calls.Count == 0 && !parts.Any(p => Kind(p) == "text" && (p["text"]?.GetValue<string>() ?? "").Trim().Length > 0))
        {
            var text = (end.Message ?? "").Trim();
            if (text.Length == 0) text = AiSentences.Refused;
            parts = [.. parts, new JsonObject { ["kind"] = "text", ["text"] = text }];
            await EmitAsync(run.ConversationId, "text", new JsonObject { ["messageId"] = state.MessageId, ["delta"] = text });
        }
        // The model stopped with nothing to say: once per turn it is asked again, then the person is told
        if (end.Reason == "stop" && calls.Count == 0 && !parts.Any(p => Kind(p) == "text" && (p["text"]?.GetValue<string>() ?? "").Trim().Length > 0))
        {
            if (!run.Nudged)
            {
                if (parts.Count > 0) await StoreAssistantAsync(run, state.MessageId, parts, end.ProviderData, model);
                return new("empty");
            }
            parts = [.. parts, new JsonObject { ["kind"] = "text", ["text"] = AiSentences.NoAnswer }];
            await EmitAsync(run.ConversationId, "text", new JsonObject { ["messageId"] = state.MessageId, ["delta"] = AiSentences.NoAnswer });
        }
        // A second use of an id in one answer gets its own id, and so does an id an earlier step of the conversation used (providers that count calls from 0 repeat them)
        var seen = stored.SelectMany(m => m.Parts).Where(p => Kind(p) == "tool-call").Select(p => p["callId"]!.GetValue<string>()).ToHashSet();
        var inAnswer = new HashSet<string>();
        var pending = new List<PendingCall>();
        var renamed = new List<JsonObject>();
        foreach (var p in parts)
        {
            if (Kind(p) != "tool-call") { renamed.Add(p); continue; }
            var original = p["callId"]!.GetValue<string>();
            var callId = original;
            var duplicate = !inAnswer.Add(callId);
            var n = 2;
            while (seen.Contains(callId)) callId = $"{original}~{n++}";
            seen.Add(callId);
            pending.Add(new PendingCall(callId, p["name"]!.GetValue<string>(), p["args"]?.DeepClone(), duplicate));
            var copy = (JsonObject)p.DeepClone();
            copy["callId"] = callId;
            renamed.Add(copy);
        }
        if (renamed.Count > 0) await StoreAssistantAsync(run, state.MessageId, renamed, end.ProviderData, model);
        return pending.Count > 0 ? new("calls", Calls: pending) : new("answer");
    }

    private static string? Kind(JsonObject part) => part["kind"]?.GetValue<string>();

    private async Task StoreAssistantAsync(AiRun run, string id, List<JsonObject> parts, JsonNode? providerData, AiModelResolution model)
    {
        if (await NotOursAsync(run)) return;
        await Deps.Store.Messages.AppendAsync(new AiStoredMessage
        {
            Id = id, ConversationId = run.ConversationId, Role = "assistant", Parts = parts,
            ProviderData = providerData is not null ? new AiProviderData { Type = model.Provider.Type, Data = providerData } : null, CreatedAt = Stamp(),
        });
    }

    /// <summary>One try of the call: forwards the text and reasoning as events, collects the parts, the usage and the end. Silence past the idle timeout is a failure.</summary>
    private async Task StreamAsync(AiRun run, AiModelResolution model, AiChatRequest request, StreamState state, long usedBefore)
    {
        state.Parts = [];
        state.Ended = null;
        if (run.Stop.IsCancellationRequested || Halted(run)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, run.Halt.Token);
        IAsyncEnumerator<AiChatEvent>? iterator = null;
        try
        {
            iterator = model.Provider.ChatAsync(request, model.Connection, linked.Token).GetAsyncEnumerator(linked.Token);
            while (true)
            {
                var more = await NextWithinAsync(iterator, linked);
                if (!more) return;
                if (run.Stop.IsCancellationRequested || Halted(run)) return;
                await TakeAsync(run, state, iterator.Current, usedBefore);
                if (state.Ended is not null) return;
            }
        }
        finally
        {
            // A generator that is blocked cannot be closed; cancel its signal and let it go
            linked.Cancel();
            if (iterator is not null) CloseQuietly(iterator);
        }
    }

    private void CloseQuietly(IAsyncEnumerator<AiChatEvent> iterator) => Track(async () =>
    {
        try
        {
            await iterator.DisposeAsync();
        }
        catch (Exception)
        {
            // closing a stream that already failed
        }
    });

    /// <summary>The next event of the provider; false at its end or when the stop (or the shutdown) won the race; a <see cref="ProviderTimeoutException"/> when none comes in time.</summary>
    private async Task<bool> NextWithinAsync(IAsyncEnumerator<AiChatEvent> iterator, CancellationTokenSource signal)
    {
        var next = iterator.MoveNextAsync().AsTask();
        var stopped = Task.Delay(Timeout.Infinite, signal.Token);
        var idle = Task.Delay(IdleTimeoutMs);
        var first = await Task.WhenAny(next, stopped, idle);
        if (first == next) return await next;
        // The stop won, or the provider said nothing in time: the read is left to finish by itself (cancelled through the signal), nothing waits for it
        signal.Cancel();
        _ = next.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        if (first == stopped) return false;
        throw new ProviderTimeoutException();
    }

    private async Task TakeAsync(AiRun run, StreamState state, AiChatEvent e, long usedBefore)
    {
        if (run.Lost) return;
        switch (e.Type)
        {
            case "text" or "reasoning":
                if (string.IsNullOrEmpty(e.Delta)) return;
                // The first thing a call shows is the moment to be sure the conversation is still this copy's
                if (!state.Forwarded && await NotOursAsync(run)) return;
                var last = state.Parts.Count > 0 ? state.Parts[^1] : null;
                if (last is not null && Kind(last) == e.Type) last["text"] = last["text"]!.GetValue<string>() + e.Delta;
                else state.Parts.Add(new JsonObject { ["kind"] = e.Type, ["text"] = e.Delta });
                state.Forwarded = true;
                await EmitAsync(run.ConversationId, e.Type, new JsonObject { ["messageId"] = state.MessageId, ["delta"] = e.Delta });
                break;
            case "tool-call":
                state.Parts.Add(new JsonObject { ["kind"] = "tool-call", ["callId"] = e.CallId ?? "", ["name"] = e.Name ?? "", ["args"] = e.Args?.DeepClone() });
                state.Forwarded = true;
                break;
            case "usage":
                var u = state.Usage ??= new AiUsage();
                u.Input += e.Input;
                u.Output += e.Output;
                u.CacheRead += e.CacheRead ?? 0;
                u.CacheWrite += e.CacheWrite ?? 0;
                state.Forwarded = true;
                await EmitAsync(run.ConversationId, "usage", new JsonObject
                {
                    ["input"] = u.Input, ["output"] = u.Output, ["cacheRead"] = u.CacheRead, ["cacheWrite"] = u.CacheWrite,
                    ["usedToday"] = usedBefore + u.Billable(), ["dailyLimit"] = Deps.Settings().DailyTokensPerUser,
                });
                break;
            case "end":
                state.Ended = (e.Reason ?? "stop", e.Message, e.ProviderData);
                break;
        }
    }

    private static double Price(double? specific, double input) => specific ?? input;

    /// <summary>One usage row per model call, and the totals of the conversation.</summary>
    private async Task RecordUsageAsync(AiRun run, AiModelResolution model, StreamState state)
    {
        if (state.Usage is not { } u) return;
        var prices = model.Capabilities?.Prices;
        double? cost = null;
        if (prices is not null)
        {
            var c = (u.Input * prices.Input + u.Output * prices.Output + u.CacheRead * Price(prices.CacheRead, prices.Input) + u.CacheWrite * Price(prices.CacheWrite, prices.Input)) / 1_000_000d;
            if (double.IsFinite(c)) cost = c;
        }
        await Deps.Store.Usage.AddAsync(new AiUsageRow
        {
            UserId = run.UserId, ConversationId = run.ConversationId, Purpose = "assistant", ProviderType = model.Provider.Type, Model = Deps.Settings().Model,
            Input = u.Input, Output = u.Output, CacheRead = u.CacheRead, CacheWrite = u.CacheWrite, Cost = cost, At = Stamp(),
        });
        var conversation = await Deps.Store.Conversations.GetAsync(run.ConversationId);
        if (conversation is not null)
        {
            var t = conversation.Tokens;
            await Deps.Store.Conversations.UpdateAsync(run.ConversationId, new AiConversationPatch
            {
                Tokens = new AiUsage { Input = t.Input + u.Input, Output = t.Output + u.Output, CacheRead = t.CacheRead + u.CacheRead, CacheWrite = t.CacheWrite + u.CacheWrite },
            }, Owner());
        }
    }

    /// <summary>A pause that ends early when the turn is stopped or halted.</summary>
    private static async Task SleepAsync(AiRun run, long ms)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, run.Halt.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(ms), linked.Token);
        }
        catch (OperationCanceledException)
        {
            // ended early
        }
    }

    /// <summary>How a request is squeezed when the provider found it too long: <see cref="Changed"/> is set when a summary made it smaller.</summary>
    private sealed class Squeeze
    {
        public bool Changed { get; set; }
    }

    private const string SummarySystem =
        "Summarise the conversation so far for the assistant that will continue it: what the person wants, what was decided, what was done (with the names and ids of things), and what is still open. Be complete and brief. Answer with the summary only.";

    /// <summary>The history for the call, with the oldest turns summarised (and the summary stored) when it is too big for the model; null when that failed.</summary>
    private async Task<AiFittedHistory?> FitSummaryAsync(AiRun run, AiModelResolution model, IReadOnlyList<AiStoredMessage> stored, AiConversation conversation, long overheadTokens, bool force)
    {
        var completion = Deps.Completion!;
        async Task<string> Summarise(string text) => (await completion.GenerateAsync(new AiGenerateInput
        {
            Purpose = "summary", UserId = run.UserId, ConversationId = run.ConversationId, Which = AiCompletion.Small, System = SummarySystem, MaxOutputTokens = 1500,
            Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = text }] }],
        }, run.Stop.Token)).Text;
        try
        {
            var fitted = await AiHistory.FitAsync(new AiFitInput
            {
                Messages = stored, Summary = conversation.Summary, SummaryUpTo = conversation.SummaryUpTo, ContextWindow = (model.Capabilities ?? AiCompletion.UnknownCapabilities()).ContextWindow,
                Summarise = Summarise, ProviderType = model.Provider.Type, OverheadTokens = overheadTokens, Force = force,
            });
            if (fitted.SummaryUpTo is not null && fitted.SummaryUpTo != conversation.SummaryUpTo)
                await Deps.Store.Conversations.UpdateAsync(run.ConversationId, new AiConversationPatch { Summary = fitted.Summary, SummaryUpTo = fitted.SummaryUpTo }, Owner());
            return fitted;
        }
        catch (Exception e)
        {
            // No summary (a budget, a provider that fails): the call goes on with the whole history and the provider may refuse it
            Debug($"ai: the history of conversation {run.ConversationId} could not be summarised: {AiResults.RedactText(e.Message)}");
            return null;
        }
    }

    private async Task<AiChatRequest> BuildRequestAsync(AiRun run, AiModelResolution model, IReadOnlyList<AiStoredMessage> stored, AiConversation conversation, Squeeze? squeeze = null)
    {
        var settings = Deps.Settings();
        var lastUser = stored.LastOrDefault(m => m.Role == "user");
        var context = lastUser?.Context as JsonObject;
        var page = context?["page"] as JsonObject;
        var pagePlugin = page?["plugin"] is JsonValue pv && pv.TryGetValue<string>(out var pp) ? pp : null;
        var visible = await VisibleToolsAsync(run);
        var selected = AiToolList.Select(visible, AiBuiltinTools.Tools, pagePlugin, conversation.LoadedTools);
        run.Listed = [.. selected.Select(t => t.Name)];
        var lastText = lastUser is null ? "" : string.Join(" ", lastUser.Parts.Select(p => Kind(p) == "text" ? p["text"]?.GetValue<string>() ?? "" : "")).Trim();
        var topic = lastText.Length > 0 ? AiBuiltinTools.PickGuideTopic(lastText, Guide) : null;
        var tools = selected.Select(t => new AiToolDefinition { Name = t.Name, Description = t.Description, InputSchema = t.InputSchema }).ToList();
        AiServerInfo? server = null;
        if (Deps.ServerInfo is not null)
        {
            try
            {
                server = await Deps.ServerInfo(run.Caller);
            }
            catch (Exception)
            {
                server = null;
            }
        }
        var language = context?["language"] is JsonValue lv && lv.TryGetValue<string>(out var l) && l.Length > 0 ? l : "en";
        var make = Deps.Instructions ?? AiInstructions.Build;
        var system = make(new AiInstructionsInput
        {
            Server = server ?? AiServerInfo.None, PersonName = run.Caller.UserName, PersonLanguage = language,
            Page = page is not null && pagePlugin is not null ? new AiPageContext { Plugin = pagePlugin, Kind = Str(page["kind"]), Id = Str(page["id"]), Title = Str(page["title"]) } : null,
            Route = Str(context?["route"]), Extra = settings.Instructions, ToolAreas = AiToolList.ToolAreas(visible),
            Guide = topic is null ? null : (topic.Topic, topic.Text),
        });
        var capabilities = model.Capabilities;
        var request = new AiChatRequest
        {
            Model = settings.Model, System = system, Messages = AiHistory.ToModelMessages(stored, model.Provider.Type), Tools = tools,
            MaxOutputTokens = Math.Min(capabilities is { MaxOutput: > 0 } ? capabilities.MaxOutput : 4096, MaxOutputTokens),
        };
        if (Deps.Completion is not null)
        {
            var overhead = AiHistory.EstimateTokens(system.Length + AiJson.Serialize(tools).Length);
            if (await FitSummaryAsync(run, model, stored, conversation, overhead, squeeze is not null) is { } fitted)
            {
                request.Messages = fitted.Messages;
                if (squeeze is not null) squeeze.Changed = fitted.SummaryUpTo != conversation.SummaryUpTo;
            }
        }
        // The call after an empty answer: the note is only sent, never stored or shown
        if (run.Nudging) request.Messages = [.. request.Messages, new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = AiSentences.WriteAnswer }] }];
        if (!string.IsNullOrEmpty(settings.Effort) && capabilities is { Reasoning: true }) request.Effort = settings.Effort;
        return request;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ---- the calls ---------------------------------------------------------------------------------------------------------------------------------

    private async Task RunCallsAsync(AiRun run, List<PendingCall> calls)
    {
        foreach (var call in calls)
        {
            if (run.Stop.IsCancellationRequested || Halted(run)) return;
            // The person as they are now, and the tools they may still use: a permission lost between two calls is lost for the next
            await RefreshAsync(run);
            await HandleCallAsync(run, call, await VisibleToolsAsync(run));
        }
    }

    /// <summary>The key of a call in the failures of a turn: the tool name and the canonical JSON of its arguments.</summary>
    private static string CallKey(string name, JsonNode? args) => $"{name} {AiApprovals.CanonicalJson(args)}";

    /// <summary>A call that ended in an error (its own, or a refusal of it: arguments, unknown tool) is remembered for the rest of the turn (the first 500 characters of the error).</summary>
    private static void RememberFailure(AiRun run, string name, JsonNode? args, AiRawResult raw)
    {
        // A stop or a cancel is not the failure of the call
        if (!raw.IsError || run.Stop.IsCancellationRequested) return;
        run.Failed[CallKey(name, args)] = raw.Text.Length > 500 ? raw.Text[..500] : raw.Text;
    }

    /// <summary>A call that ran and succeeded and is not a read changed something: what failed earlier in the turn may work now, so the turn forgets its failures.</summary>
    private static void ForgetFailuresAfterChange(AiRun run, string cls, AiRawResult raw)
    {
        if (!raw.IsError && cls != "read") run.Failed.Clear();
    }

    private static string TitleOf(string description)
    {
        var line = description.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length > 120 ? line[..119] + "…" : line;
    }

    private static string ClassName(QdToolClass c) => c switch { QdToolClass.Read => "read", QdToolClass.Change => "change", _ => "destructive" };

    /// <summary>One call: refuse it, run it or ask for it, in the order of sections 4.3 and 5.1.</summary>
    private async Task HandleCallAsync(AiRun run, PendingCall call, List<QdToolInfo> visible)
    {
        if (await NotOursAsync(run)) return;
        var settings = Deps.Settings();
        var name = call.Name;
        var builtin = AiBuiltinTools.Names.Contains(name);
        var info = (builtin ? AiBuiltinTools.Tools : (IReadOnlyList<QdToolInfo>)visible).FirstOrDefault(t => t.Name == name);

        // `own`: the refusal is the call's own failure (the same call fails the same way again), so the turn remembers it
        async Task Refuse(string text, JsonNode? args, bool own = true)
        {
            if (own) RememberFailure(run, name, args, new AiRawResult { Text = text, IsError = true });
            await EmitAsync(run.ConversationId, "tool-call", new JsonObject { ["callId"] = call.CallId, ["name"] = name, ["title"] = info is not null ? TitleOf(info.Description) : "", ["args"] = AiResults.RedactDeep(args), ["class"] = "read" });
            await AiResults.StoreAsync(this, run, call.CallId, new AiRawResult { Text = text, IsError = true });
        }

        if (call.Duplicate) { await Refuse(AiSentences.Duplicate, call.Args, false); return; }
        // The same call that failed earlier in this turn, whatever made it fail, is not run again (nor asked about)
        if (run.Failed.TryGetValue(CallKey(name, call.Args), out var earlier)) { await Refuse(AiSentences.RepeatedCall.Replace("{error}", earlier, StringComparison.Ordinal), call.Args, false); return; }
        if (info is null) { await Refuse(AiSentences.UnknownTool, call.Args); return; }
        // A visible tool the model was not given in this step (the provider passed the call through): load it and have the model call it again
        if (!builtin && run.Listed is { } listed && !listed.Contains(name))
        {
            if (!await NotOursAsync(run)) await LoadToolsAsync(run.ConversationId, [name]);
            await Refuse(AiSentences.ToolLoaded.Replace("{name}", name, StringComparison.Ordinal), call.Args, false);
            return;
        }
        if (call.Args is not JsonObject args) { await Refuse(AiSentences.NotAnObject, call.Args); return; }
        if (AiGuard.TargetsOwnSettings(name, args)) { await Refuse(AiGuard.OwnSettingsMessage, args); return; }
        var caller = run.Caller.ToPrincipal();
        if (!builtin)
        {
            string? invalid;
            try
            {
                invalid = await Deps.Tools.ValidateAsync(caller, name, args);
            }
            catch (Exception e)
            {
                invalid = e.Message;
            }
            if (!string.IsNullOrEmpty(invalid)) { await Refuse($"Invalid arguments for tool {name}: {invalid}", args); return; }
        }
        var cls = builtin ? "read" : await ClassOfAsync(run.Caller, name, args);
        var conversation = await Deps.Store.Conversations.GetAsync(run.ConversationId);
        var decision = AiApprovals.Decide(name, cls, settings.AlwaysAsk, conversation?.Grants ?? []);
        await EmitAsync(run.ConversationId, "tool-call", new JsonObject { ["callId"] = call.CallId, ["name"] = name, ["title"] = TitleOf(info.Description), ["args"] = AiResults.RedactDeep(args), ["class"] = cls });
        if (decision.Action == "run")
        {
            var raw = await ExecuteAsync(run, name, args, visible);
            if (run.Abandoned) return;
            RememberFailure(run, name, args, raw);
            ForgetFailuresAfterChange(run, cls, raw);
            await AiResults.StoreAsync(this, run, call.CallId, raw);
            return;
        }
        await AskApprovalAsync(run, call, args, cls, decision.CanGrant, builtin);
    }

    /// <summary>Creates the approval with its preview (a failing preview is shown as its error and does not block it) and announces it.</summary>
    private async Task AskApprovalAsync(AiRun run, PendingCall call, JsonObject args, string cls, bool canGrant, bool builtin)
    {
        JsonNode? preview = null;
        if (!builtin)
        {
            try
            {
                var shown = await Deps.Tools.PreviewAsync(run.Caller.ToPrincipal(), call.Name, args, run.Stop.Token);
                preview = shown is { Blocks.Count: > 0 } ? AiResults.BlocksToJson(shown.Blocks) : null;
            }
            catch (Exception e)
            {
                preview = new JsonArray(new JsonObject { ["type"] = "callout", ["tone"] = "danger", ["value"] = $"The preview failed: {QdSecretRedaction.Redact(e.Message)}" });
            }
        }
        if (await NotOursAsync(run)) return;
        var approval = new AiApproval
        {
            Id = Guid.NewGuid().ToString(), ConversationId = run.ConversationId, CallId = call.CallId, Tool = call.Name, Args = args, ArgsHash = AiApprovals.ArgsHash(args), Class = cls,
            Preview = preview is not null ? AiResults.RedactDeep(AiJson.Sanitize(preview)) : null, Status = "pending",
        };
        await Deps.Store.Approvals.CreateAsync(approval);
        await EmitAsync(run.ConversationId, "approval", AiApprovals.View(approval, canGrant));
    }

    /// <summary>Runs a tool: a built-in in process, a server tool through the tool service as the person, marked with the origin of the assistant.</summary>
    private async Task<AiRawResult> ExecuteAsync(AiRun run, string name, JsonObject args, List<QdToolInfo> visible)
    {
        if (AiBuiltinTools.Names.Contains(name))
        {
            var result = AiBuiltinTools.Run(name, args, visible, Guide);
            if (result.Loaded is { Count: > 0 } && !await NotOursAsync(run)) await LoadToolsAsync(run.ConversationId, result.Loaded);
            return new AiRawResult { Text = result.Text, IsError = result.IsError };
        }
        if (!visible.Any(t => t.Name == name)) return new AiRawResult { Text = AiSentences.UnknownTool, IsError = true };
        try
        {
            var options = new QdToolCallOptions { Origin = new QdToolOrigin("ai", run.ConversationId) };
            var result = await Deps.Tools.CallAsync(run.Caller.ToPrincipal(), name, args, options, run.Stop.Token);
            return new AiRawResult { Text = result.Text, IsError = result.IsError, Structured = result.Structured, Blocks = result.Blocks is { Count: > 0 } ? AiResults.BlocksToJson(result.Blocks) : null };
        }
        catch (Exception e)
        {
            // A tool the person may no longer use is not a tool for them
            return new AiRawResult { Text = e is QdToolNotFoundException ? AiSentences.UnknownTool : $"Error executing tool: {QdSecretRedaction.Redact(e.Message)}", IsError = true };
        }
    }

    /// <summary>
    /// Once, when a person's message starts a turn, on a server with more tools than are listed: the tools the guide topic that fits the message names, then the
    /// feature tools of the area the message names, then the best ranked matches (at most 30 in all) are added to the conversation's loaded tools as a <c>tools_search</c>
    /// would, but only while there is room (below 40; nothing is dropped). Only tools the person may see are considered. Nothing is shown and no event is written.
    /// </summary>
    private async Task PreloadToolsAsync(AiRun run)
    {
        try
        {
            var visible = await VisibleToolsAsync(run);
            if (visible.Count <= AiToolList.MaxListedTools) return;
            var last = (await Deps.Store.Messages.AllAsync(run.ConversationId)).LastOrDefault(m => m.Role == "user");
            var text = last is null ? "" : string.Join(" ", last.Parts.Select(p => Kind(p) == "text" ? p["text"]?.GetValue<string>() ?? "" : "")).Trim();
            if (text.Length == 0) return;
            var found = AiBuiltinTools.PreloadNames(text, visible, Guide);
            if (found.Count > 0 && !await NotOursAsync(run)) await LoadToolsAsync(run.ConversationId, found, AiBuiltinTools.MergePreloaded);
        }
        catch (Exception e)
        {
            Debug($"ai: the tools for the request of conversation {run.ConversationId} were not loaded: {e.Message}");
        }
    }

    private async Task LoadToolsAsync(string conversationId, IReadOnlyList<string> found, Func<IEnumerable<string>, IReadOnlyList<string>, List<string>>? merge = null)
    {
        var conversation = await Deps.Store.Conversations.GetAsync(conversationId);
        if (conversation is null) return;
        await Deps.Store.Conversations.UpdateAsync(conversationId, new AiConversationPatch { LoadedTools = (merge ?? AiBuiltinTools.MergeLoaded)(conversation.LoadedTools, found) });
    }

    // ---- approvals that were decided ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives every call whose approval was decided its result, in the order of the calls: an approved one runs with the arguments the person approved (the edited ones, with a note for the model), a denied one gets
    /// the person's refusal.
    /// </summary>
    private async Task SettleDecidedAsync(AiRun run)
    {
        var stored = await Deps.Store.Messages.AllAsync(run.ConversationId);
        var answered = stored.Where(m => m is { Role: "tool", Result: not null }).Select(m => m.Result!.CallId).ToHashSet();
        var approvals = await Deps.Store.Approvals.ListAsync(run.ConversationId);
        foreach (var message in stored)
        {
            if (message.Role != "assistant") continue;
            foreach (var part in message.Parts)
            {
                // After a stop or a shutdown no approved call runs (the turn that follows closes the open ones)
                if (run.Stop.IsCancellationRequested || Halted(run)) return;
                if (Kind(part) != "tool-call" || answered.Contains(part["callId"]!.GetValue<string>())) continue;
                var callId = part["callId"]!.GetValue<string>();
                var approval = approvals.FirstOrDefault(a => a.CallId == callId && a.Status is "approved" or "denied");
                if (approval is null) continue;
                if (approval.Status == "denied")
                {
                    var text = !string.IsNullOrEmpty(approval.Reason) ? $"{AiSentences.Declined} Reason: {approval.Reason}" : AiSentences.Declined;
                    await AiResults.StoreAsync(this, run, callId, new AiRawResult { Text = text, IsError = true });
                    continue;
                }
                var raw = await RunApprovedAsync(run, approval);
                if (run.Abandoned) return;
                RememberFailure(run, approval.Tool, approval.Args, raw);
                ForgetFailuresAfterChange(run, approval.Class, raw);
                var original = part["args"] as JsonObject ?? [];
                if (approval.ArgsHash != AiApprovals.ArgsHash(original))
                    raw = new AiRawResult { Text = $"[The person changed the arguments before approving. The call ran with: {approval.Args.ToJsonString(AiJson.Options)}]\n{raw.Text}", IsError = raw.IsError, Blocks = raw.Blocks, Structured = raw.Structured };
                await AiResults.StoreAsync(this, run, callId, raw);
            }
        }
    }

    /// <summary>
    /// Runs an approved call as the person is now: a tool that is gone or no longer theirs is "Unknown tool", arguments the tool's schema no longer takes are an error naming the problem, and in both cases nothing runs
    /// and the turn goes on.
    /// </summary>
    private async Task<AiRawResult> RunApprovedAsync(AiRun run, AiApproval approval)
    {
        await RefreshAsync(run);
        if (AiGuard.TargetsOwnSettings(approval.Tool, approval.Args)) return new AiRawResult { Text = AiGuard.OwnSettingsMessage, IsError = true };
        var visible = await VisibleToolsAsync(run);
        if (!AiBuiltinTools.Names.Contains(approval.Tool))
        {
            if (!visible.Any(t => t.Name == approval.Tool)) return new AiRawResult { Text = AiSentences.UnknownTool, IsError = true };
            string? invalid;
            try
            {
                invalid = await Deps.Tools.ValidateAsync(run.Caller.ToPrincipal(), approval.Tool, approval.Args);
            }
            catch (Exception e)
            {
                invalid = e.Message;
            }
            if (!string.IsNullOrEmpty(invalid)) return new AiRawResult { Text = $"Invalid arguments for tool {approval.Tool}: {invalid}", IsError = true };
        }
        return await ExecuteAsync(run, approval.Tool, approval.Args, visible);
    }
}

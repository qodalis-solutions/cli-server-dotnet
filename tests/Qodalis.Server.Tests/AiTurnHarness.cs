using System.Text;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>One call a fake tool received.</summary>
internal sealed record AiToolCall(string Tool, JsonObject Args, QdToolOrigin? Origin, bool HasCaller, CancellationToken Signal);

/// <summary>Everything a turn test needs: the real tool service with fake tools, a store, a scripted provider and the runner.</summary>
internal sealed class AiHarness : IAsyncDisposable
{
    public const string SecretValue = "sk-test-0123456789-secret";

    public static readonly AiCaller Ann = new() { UserId = "u1", UserName = "Ann", Permissions = ["*"] };

    public McpPlainHost Host { get; private set; } = null!;
    public AiTestHelpers.Rig Rig { get; private init; } = null!;
    public IAiStore Store => Rig.Store;
    public IQdAiProvider Provider { get; private set; } = null!;
    public AiScriptedProvider Scripted { get; private init; } = null!;
    public AiTurnRunner Runner { get; private set; } = null!;
    public AiSettings Settings { get; set; } = null!;
    public List<AiToolCall> Calls { get; } = [];
    public DateTimeOffset Clock { get; set; } = DateTimeOffset.Parse("2026-12-30T10:00:00Z");
    public List<AiAuditEntry> Audit { get; } = [];
    public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool SlowSawCancel { get; private set; }
    public bool PreviewFails { get; set; }
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource GateReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static long? Num(JsonNode? n) => n is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(n).GetInt64();

    public AiCompletion? Completion { get; private set; }

    public static AiSettings DefaultSettings(JsonObject? o = null, IReadOnlyList<AiModelInfo>? models = null, string? smallModel = null)
    {
        static IReadOnlyList<string> L(JsonNode? n, params string[] fallback) => n is JsonArray a ? [.. a.Select(x => x!.GetValue<string>())] : fallback;
        return new AiSettings
        {
            Model = "test-model", Connection = "main", Tools = L(o?["tools"], "t_*", "shell_*", "plugins_settings_set", "f_*", "server_info"), Exclude = L(o?["exclude"]), AlwaysAsk = L(o?["alwaysAsk"]),
            Shell = o?["shell"]?.GetValue<bool>() ?? false, MaxSteps = (int?)Num(o?["maxSteps"]) ?? 25, DailyTokensPerUser = Num(o?["dailyTokensPerUser"]) ?? 2_000_000,
            MonthlyTokens = Num(o?["monthlyTokens"]) ?? 0, Models = models ?? [], SmallModel = smallModel ?? "",
        };
    }

    private McpToolDefinition Def(string name, JsonObject properties, string[] required, Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> call, McpToolAnnotations? annotations = null,
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolClass>>? classify = null, Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>>? preview = null, string? description = null, string[]? permissions = null) => new()
    {
        RequiredPermissions = permissions ?? [], Name = name, Description = description ?? $"tool {name}", InputSchema = McpSchema.Object(properties, required), Annotations = annotations, ClassifyAsync = classify, PreviewAsync = preview,
        CallAsync = async (args, context, ct) =>
        {
            Calls.Add(new AiToolCall(name, (JsonObject)args.DeepClone(), QdToolOriginScope.Current, context.Principal is not null, ct));
            return await call(args, context, ct);
        },
    };

    private static JsonObject Props(params (string Name, string Type)[] p) => new(p.Select(x => KeyValuePair.Create(x.Name, (JsonNode?)McpSchema.Property(x.Type))));

    private static string Q(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>The filler read tools <c>f_01</c>... (none by default, as in Node; the vectors case field <c>extraTools</c> asks for more).</summary>
    public int FillerCount { get; set; }

    /// <summary>The tools of the hidden-tool tests: <c>vault_peek</c> (needs <c>secrets:reveal</c>, which an unprotected server refuses anonymously, so the caller does not see it), <c>secret_list</c> (the test excludes it) and <c>vault_names</c> (visible).</summary>
    public bool VaultTools { get; set; }

    private List<McpToolDefinition> Tools()
    {
        var read = new McpToolAnnotations { ReadOnlyHint = true };
        var list = new List<McpToolDefinition>
        {
            Def("t_read", Props(("q", "string")), [], (a, _, _) => Task.FromResult(McpToolResult.Ok($"read:{Q(a, "q")}")), read),
            Def("t_change", Props(("v", "string"), ("note", "string"), ("nested", "object")), ["v"], (a, _, _) => Task.FromResult(McpToolResult.Ok($"changed:{Q(a, "v")}")),
                preview: (a, _, _) => PreviewFails ? throw new InvalidOperationException("no preview for " + SecretValue) : Task.FromResult(new QdToolPreview([new TextOutput { Value = $"Will set {Q(a, "v")}" }]))),
            Def("t_fail", Props(("q", "string"), ("nested", "object")), [], (a, _, _) => Task.FromResult(McpToolResult.Error($"failed:{Q(a, "q")}")), read),
            Def("t_flex", Props(("mode", "string")), [], (a, _, _) => Task.FromResult(McpToolResult.Ok("flexed")),
                classify: (a, _, _) => Task.FromResult(Q(a, "mode") == "delete" ? QdToolClass.Destructive : QdToolClass.Change)),
            Def("t_delete", Props(("id", "string")), ["id"], (a, _, _) => Task.FromResult(McpToolResult.Ok($"deleted:{Q(a, "id")}")), new McpToolAnnotations { DestructiveHint = true }),
            Def("t_wide", Props(), [], (_, _, _) => Task.FromResult(new McpToolResult { Text = new string('w', 600_000), Blocks = [new TextOutput { Value = new string('b', 600_000) }], Structured = new JsonObject { ["k"] = 1 } }), read),
            Def("t_utf8", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok(string.Concat(Enumerable.Repeat("é", 700_000)))), read),
            Def("t_big", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok(new string('B', 10_000_000))), read),
            Def("t_secret", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok($"the key is {SecretValue}")), read),
            Def("t_nan", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok("nan", new JsonObject { ["x"] = double.NaN, ["y"] = double.PositiveInfinity })), read),
            Def("t_slow", Props(), [], async (_, _, ct) =>
            {
                SlowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    SlowSawCancel = true;
                    throw;
                }
                return McpToolResult.Ok("never");
            }, read),
            Def("t_gate", Props(), [], async (_, _, _) =>
            {
                GateReached.TrySetResult();
                await Gate.Task;
                return McpToolResult.Ok("gated");
            }, read),
            Def("t_deaf", Props(), [], async (_, _, _) =>
            {
                SlowStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite);
                return McpToolResult.Ok("never");
            }, read),
            Def("plugins_settings_set", Props(("plugin", "string"), ("changes", "object")), ["plugin", "changes"], (_, _, _) => Task.FromResult(McpToolResult.Ok("set"))),
            Def("shell_run", Props(("command", "string")), [], (_, _, _) => Task.FromResult(McpToolResult.Ok("ran")), new McpToolAnnotations { DestructiveHint = true }),
            Def("shell_read", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok("output")), read),
        };
        if (VaultTools)
        {
            McpToolDefinition Vault(string n, string[] permissions) => Def(n, Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok("ran")), read, description: $"The {n} of the vault secret", permissions: permissions);
            list.Add(Vault("vault_peek", [Qodalis.Server.Security.QdRoutePolicy.SecretsReveal]));
            list.Add(Vault("secret_list", []));
            list.Add(Vault("vault_names", []));
        }
        for (var i = 1; i <= FillerCount; i++) { var n = $"f_{i:00}"; list.Add(Def(n, Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok($"{n} ran")), read, description: i == 30 ? "Reports the lunar phase" : $"Filler number {i}")); }
        return list;
    }

    public static async Task<AiHarness> StartAsync(JsonObject? settings = null, IEnumerable<AiScriptStep>? script = null, string store = "memory", IQdAiProvider? provider = null, AiIdentity? identity = null, Func<AiHarness, IAiLease>? lease = null, int? idleMs = null, int? graceMs = null, int? forceMs = null,
        Qodalis.Server.Abstractions.Events.IQdEventBus? bus = null, IAiShell? shell = null, bool completion = false, IReadOnlyList<AiModelInfo>? models = null, string? smallModel = null, int? fillers = null, bool vault = false, IReadOnlyList<AiGuideTopic>? guide = null)
    {
        var rig = await AiTestHelpers.Rig.MakeAsync(store);
        var h = new AiHarness { Rig = rig, Scripted = new AiScriptedProvider(script), Settings = DefaultSettings(settings, models, smallModel), FillerCount = fillers ?? 0, VaultTools = vault };
        var host = await McpPlainHost.StartAsync(_ => { }, services => services.AddMcpToolProvider(new FakeToolProvider("fake", [.. h.Tools()])));
        h.Host = host;
        h.Provider = provider ?? h.Scripted;
        var providers = new AiProviders();
        providers.Register(h.Provider);
        if (completion) h.Completion = new AiCompletion(() => rig.Store, providers, () => h.Settings, () => AiTestHelpers.Connection(), () => h.Clock, (_, _) => 0);
        var deps = new AiTurnDeps
        {
            Completion = h.Completion, Guide = guide,
            Store = rig.Store, Tools = host.Host.Services.GetRequiredService<IQdTools>(), Providers = providers, Settings = () => h.Settings, Connection = () => AiTestHelpers.Connection(),
            Now = () => h.Clock, RetryDelayMs = (_, _) => 0, Audit = h.Audit.Add, IdleTimeoutMs = idleMs, Identity = identity, Lease = lease?.Invoke(h), ShutdownGraceMs = graceMs, ForceMs = forceMs, Bus = bus, Shell = shell,
        };
        h.Runner = new AiTurnRunner(deps);
        return h;
    }

    public async Task<AiConversation> ConversationAsync(string userId = "u1")
    {
        var c = AiTestHelpers.Conversation(x => { x.UserId = userId; x.CreatedAt = AiBudget.Iso(Clock); x.UpdatedAt = AiBudget.Iso(Clock); });
        await Store.Conversations.CreateAsync(c);
        return c;
    }

    public async Task<AiTurnStart> SendAsync(string conversationId, string text, AiCaller? caller = null, bool wait = true)
    {
        var start = await Runner.SendAsync(conversationId, caller ?? Ann, new AiSendMessage { Text = text });
        if (wait) await Runner.IdleAsync(conversationId);
        return start;
    }

    public async Task<AiApproval> ApprovalOfAsync(string conversationId, string callId) =>
        (await Store.Approvals.ListAsync(conversationId)).Single(a => a.CallId == callId);

    public async Task DecideAsync(string conversationId, string callId, bool approve, string? scope = null, JsonNode? args = null, bool hasArgs = false, string? reason = null, AiCaller? caller = null, bool wait = true)
    {
        var approval = await ApprovalOfAsync(conversationId, callId);
        await Runner.DecideAsync(conversationId, approval.Id, caller ?? Ann, new AiDecideRequest { Decision = approve ? "approve" : "deny", Scope = scope, HasArgs = hasArgs, Args = args, Reason = reason });
        if (wait) await Runner.IdleAsync(conversationId);
    }

    public async Task<List<AiEvent>> EventsAsync(string conversationId) => [.. await Store.Events.AfterAsync(conversationId, 0, 10_000)];

    public async Task<AiEvent> LastDoneAsync(string conversationId) => (await EventsAsync(conversationId)).Last(e => e.Type == "done");

    public static JsonObject MessageJson(AiStoredMessage m)
    {
        var o = new JsonObject { ["role"] = m.Role, ["parts"] = new JsonArray([.. m.Parts.Select(p => (JsonNode?)p.DeepClone())]) };
        if (m.Result is { } r) o["result"] = new JsonObject { ["callId"] = r.CallId, ["text"] = r.Text, ["isError"] = r.IsError, ["truncated"] = r.Truncated };
        return o;
    }

    public static AiScriptStep Step(JsonNode step)
    {
        if (step is JsonObject o && o["throw"] is { } code) return AiScriptStep.Failing(new AiProviderError(code.GetValue<string>(), "scripted failure"));
        return new AiScriptStep { Events = [.. step.AsArray().Select(Event)] };
    }

    private static AiChatEvent Event(JsonNode? n)
    {
        var o = n!.AsObject();
        long Num(string k) => o[k]?.GetValue<long>() ?? 0;
        return o["type"]!.GetValue<string>() switch
        {
            "text" => AiChatEvent.Text(o["delta"]!.GetValue<string>()),
            "reasoning" => AiChatEvent.Reasoning(o["delta"]!.GetValue<string>()),
            "tool-call" => AiChatEvent.ToolCall(o["callId"]!.GetValue<string>(), o["name"]!.GetValue<string>(), o["args"]?.DeepClone()),
            "usage" => AiChatEvent.Usage(Num("input"), Num("output"), o["cacheRead"] is null ? null : Num("cacheRead"), o["cacheWrite"] is null ? null : Num("cacheWrite")),
            _ => AiChatEvent.End(o["reason"]!.GetValue<string>(), o["message"]?.GetValue<string>(), o["providerData"]?.DeepClone()),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await Runner.DisposeAsync();
        await Host.DisposeAsync();
        Rig.Dispose();
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>What a plugin asks of <see cref="AiService.CompleteAsync"/> (spec section 4.4): one model call without tools.</summary>
public sealed class AiCompleteRequest
{
    /// <summary>Why: the usage row says it (<c>tasks.summary</c>).</summary>
    public required string Purpose { get; init; }

    public string? System { get; init; }

    /// <summary>The text of a single user message; or give <see cref="Messages"/>.</summary>
    public string? Prompt { get; init; }

    public IReadOnlyList<AiMessage>? Messages { get; init; }

    /// <summary>A JSON schema the answer must fit.</summary>
    public JsonObject? Schema { get; init; }

    /// <summary><c>small</c> (default) or <c>assistant</c>.</summary>
    public string Model { get; init; } = AiCompletion.Small;

    public long? MaxOutputTokens { get; init; }
}

public sealed record AiCompleteResult(string Text, JsonNode? Structured, AiUsage Usage);

/// <summary>One call of <see cref="AiCompletion.GenerateAsync"/>.</summary>
public sealed class AiGenerateInput
{
    public required string Purpose { get; init; }
    public required string UserId { get; init; }
    public string? ConversationId { get; init; }
    public string Which { get; init; } = AiCompletion.Small;
    public string System { get; init; } = "";
    public required List<AiMessage> Messages { get; init; }
    public long? MaxOutputTokens { get; init; }
    public JsonObject? ResponseSchema { get; init; }
}

/// <summary>The model a call goes to.</summary>
public sealed record AiModelTarget(IQdAiProvider Provider, QdResolvedConnection Connection, string Id, AiCapabilities? Capabilities);

/// <summary>
/// One model call without tools (spec sections 4.4 and 4.7): what other plugins get from <see cref="AiService.CompleteAsync"/>, and what the turn uses for the title of a conversation and the summary of
/// a long history. It counts against the budget of the person, writes a usage row with the purpose of the caller, and answers in a JSON schema when asked (with one repair call for a model that cannot
/// do it by itself).
/// </summary>
public sealed class AiCompletion(Func<IAiStore> store, AiProviders providers, Func<AiSettings> settings, Func<QdResolvedConnection?> connection, Func<DateTimeOffset>? now = null,
    Func<int, AiProviderError, long>? retryDelayMs = null, ILogger? logger = null)
{
    public const string Assistant = "assistant";
    public const string Small = "small";
    public const int Tries = 3;
    private const long DefaultMaxOutput = 2048;
    private static readonly string[] Retryable = ["rate_limited", "overloaded", "unavailable"];

    /// <summary>What is assumed of a model the provider does not list and the settings do not describe.</summary>
    public static AiCapabilities UnknownCapabilities() => new()
    {
        Tools = true, ParallelTools = false, Streaming = true, Images = false, Files = false, Reasoning = false, StructuredOutput = false, PromptCaching = false, ContextWindow = 128_000, MaxOutput = 4096,
    };

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    public DateTimeOffset Now() => _now();

    private string ModelId(string which)
    {
        var s = settings();
        var small = s.SmallModel.Trim();
        return which == Small && small.Length > 0 ? small : s.Model.Trim();
    }

    /// <summary>Asks the provider for its models (kept 10 minutes), so that <see cref="Capabilities"/> can answer; a provider that cannot be asked leaves the manual models.</summary>
    public async Task RefreshAsync()
    {
        var c = connection();
        if (c is null || providers.ForConnection(c) is null) return;
        try
        {
            await providers.ModelsAsync(c, settings().Models);
        }
        catch (Exception)
        {
            // the manual models stay
        }
    }

    /// <summary>The capabilities of a configured model as far as they are known without asking; null: the assistant is not configured.</summary>
    public AiCapabilities? Capabilities(string which = Assistant)
    {
        var c = connection();
        var id = ModelId(which);
        if (c is null || id.Length == 0 || providers.ForConnection(c) is null) return null;
        var manual = settings().Models.FirstOrDefault(m => m.Id == id);
        return manual?.Capabilities ?? providers.CachedModels(c.Name)?.FirstOrDefault(m => m.Id == id)?.Capabilities ?? UnknownCapabilities();
    }

    /// <summary>The provider, the connection and the model of a choice; not configured: 503 <c>not_configured</c>.</summary>
    public async Task<AiModelTarget> TargetAsync(string which)
    {
        var c = connection();
        var provider = c is null ? null : providers.ForConnection(c);
        var id = ModelId(which);
        if (c is null || provider is null || id.Length == 0) throw new AiError("not_configured", AiSentences.NotConfigured, 503);
        IReadOnlyList<AiModelInfo> models;
        try
        {
            models = await providers.ModelsAsync(c, settings().Models);
        }
        catch (Exception e)
        {
            logger?.LogDebug("ai: the models of the connection could not be listed: {Message}", AiResults.RedactText(e.Message));
            models = settings().Models;
        }
        return new AiModelTarget(provider, c, id, models.FirstOrDefault(m => m.Id == id)?.Capabilities);
    }

    /// <summary>One call: the text and the usage; the usage row is written (also for a call that fails after it used tokens).</summary>
    public async Task<AiCompleteResult> GenerateAsync(AiGenerateInput input, CancellationToken cancellationToken = default)
    {
        var target = await TargetAsync(input.Which);
        var ceiling = target.Capabilities is { MaxOutput: > 0 } caps ? caps.MaxOutput : input.MaxOutputTokens ?? DefaultMaxOutput;
        var request = new AiChatRequest
        {
            Model = target.Id, System = input.System, Messages = input.Messages, Tools = [], MaxOutputTokens = Math.Min(input.MaxOutputTokens ?? DefaultMaxOutput, ceiling), ResponseSchema = input.ResponseSchema,
        };
        var usage = new AiUsage();
        var text = "";
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                text = "";
                var before = (usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite);
                try
                {
                    await foreach (var e in target.Provider.ChatAsync(request, target.Connection, cancellationToken))
                    {
                        if (e.Type == "text") text += e.Delta;
                        else if (e.Type == "usage")
                        {
                            usage.Input += e.Input;
                            usage.Output += e.Output;
                            usage.CacheRead += e.CacheRead ?? 0;
                            usage.CacheWrite += e.CacheWrite ?? 0;
                        }
                        else if (e.Type == "end" && e.Reason == "error") throw new AiProviderError("unavailable", e.Message ?? AiSentences.ProviderError);
                    }
                    break;
                }
                catch (AiProviderError error)
                {
                    (usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite) = before;
                    var retry = Retryable.Contains(error.Code) && attempt < Tries && !cancellationToken.IsCancellationRequested;
                    if (!retry) throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(retryDelayMs?.Invoke(attempt, error) ?? error.RetryAfterMs ?? 1000L * (1L << (attempt - 1))), cancellationToken);
                }
            }
        }
        catch (Exception error)
        {
            throw Failure(error, cancellationToken);
        }
        finally
        {
            await RecordAsync(input, target, usage);
        }
        return new AiCompleteResult(text, null, usage);
    }

    private Exception Failure(Exception error, CancellationToken cancellationToken)
    {
        switch (error)
        {
            case AiError or AiCapabilityError:
                return error;
            case OperationCanceledException when cancellationToken.IsCancellationRequested:
                return error;
            case AiProviderError { Code: "auth" }:
                return new AiError("provider_auth", AiSentences.Auth, 502);
            case AiProviderError { Code: "context_too_long" }:
                return new AiError("context_too_long", AiSentences.ContextTooLong, 400);
        }
        logger?.LogDebug("ai: a model call failed: {Message}", AiResults.RedactText(error.Message));
        return new AiError("provider_unavailable", AiSentences.Unavailable, 503);
    }

    private async Task RecordAsync(AiGenerateInput input, AiModelTarget target, AiUsage usage)
    {
        if (usage.Input + usage.Output + usage.CacheRead + usage.CacheWrite == 0) return;
        double? cost = null;
        if (target.Capabilities?.Prices is { } p)
        {
            var c = (usage.Input * p.Input + usage.Output * p.Output + usage.CacheRead * (p.CacheRead ?? p.Input) + usage.CacheWrite * (p.CacheWrite ?? p.Input)) / 1_000_000d;
            if (double.IsFinite(c)) cost = c;
        }
        await store().Usage.AddAsync(new AiUsageRow
        {
            UserId = input.UserId, ConversationId = input.ConversationId, Purpose = input.Purpose, ProviderType = target.Provider.Type, Model = target.Id,
            Input = usage.Input, Output = usage.Output, CacheRead = usage.CacheRead, CacheWrite = usage.CacheWrite, Cost = cost, At = AiBudget.Iso(_now()),
        });
    }

    /// <summary>The call of another plugin: one model call, checked against what the model can do and the budget of the caller, with the repair of a schema answer.</summary>
    public async Task<AiCompleteResult> CompleteAsync(AiCompleteRequest request, string userId, CancellationToken cancellationToken = default)
    {
        var which = request.Model == Assistant ? Assistant : Small;
        var target = await TargetAsync(which);
        List<AiMessage> messages = request.Messages is { } given ? [.. given] : [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = request.Prompt ?? "" }] }];
        var parts = messages.Where(m => m.Role != "tool").SelectMany(m => m.Parts ?? []).ToList();
        var caps = target.Capabilities;
        if (caps is not null && parts.Any(p => p["kind"]?.GetValue<string>() == "image") && !caps.Images) throw new AiCapabilityError("images", $"the model {target.Id} has no images capability: the request carries an image");
        if (caps is not null && parts.Any(p => p["kind"]?.GetValue<string>() == "file") && !caps.Files) throw new AiCapabilityError("files", $"the model {target.Id} has no files capability: the request carries a file");
        if (await AiBudget.ProblemAsync(store(), settings(), _now(), userId) is { } blocked) throw new AiError(blocked.Code, blocked.Message, 429);
        var system = request.System ?? "";
        AiGenerateInput Make(string sys, List<AiMessage> list, bool withSchema) => new()
        {
            Purpose = request.Purpose, UserId = userId, Which = which, System = sys, Messages = list, MaxOutputTokens = request.MaxOutputTokens, ResponseSchema = withSchema ? request.Schema : null,
        };
        if (request.Schema is null) return await GenerateAsync(Make(system, messages, false), cancellationToken);
        var native = caps?.StructuredOutput == true;
        var asked = native ? system : $"{(system.Length > 0 ? system + "\n\n" : "")}Answer only with one JSON value that fits this JSON Schema, with no other text:\n{request.Schema.ToJsonString()}";
        var first = await GenerateAsync(Make(asked, messages, native), cancellationToken);
        var parsed = Parse(first.Text, request.Schema);
        if (parsed.Reason is null) return first with { Structured = parsed.Value };
        if (native) throw new AiError("invalid_output", $"The model's answer does not fit the schema: {parsed.Reason}", 502);
        // One repair call: the model sees its answer and what is wrong with it
        List<AiMessage> repair =
        [
            .. messages,
            new AiMessage { Role = "assistant", Parts = [new JsonObject { ["kind"] = "text", ["text"] = first.Text }] },
            new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = $"That answer is not valid ({parsed.Reason}). Answer again with only the JSON value that fits the schema." }] },
        ];
        var second = await GenerateAsync(Make(asked, repair, false), cancellationToken);
        var total = new AiUsage
        {
            Input = first.Usage.Input + second.Usage.Input, Output = first.Usage.Output + second.Usage.Output, CacheRead = first.Usage.CacheRead + second.Usage.CacheRead, CacheWrite = first.Usage.CacheWrite + second.Usage.CacheWrite,
        };
        var again = Parse(second.Text, request.Schema);
        if (again.Reason is not null) throw new AiError("invalid_output", $"The model's answer does not fit the schema: {again.Reason}", 502);
        return new AiCompleteResult(second.Text, again.Value, total);
    }

    private static (JsonNode? Value, string? Reason) Parse(string text, JsonObject schema)
    {
        var body = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text.Trim(), "^```(?:json)?\\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase), "\\s*```$", "");
        JsonNode? value;
        try
        {
            value = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return (null, "it is not JSON");
        }
        return AiJsonSchema.Problem(schema, value) is { } problem ? (null, problem) : (value, null);
    }

    /// <summary>What the person used today: the budget line of the status.</summary>
    public Task<long> UsedTodayAsync(string userId) => AiBudget.UsedTodayByAsync(store(), _now(), userId);
}

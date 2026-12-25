using Qodalis.Cli.Expressions;
using System.Globalization;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>The executors of the <c>control.*</c> steps (their config is rendered and checked by the engine before they run).</summary>
public static class FlowControlSteps
{
    /// <summary>The longest a <c>control.wait</c> may wait.</summary>
    public const long MaxWaitMs = 30L * 86_400_000;

    public static readonly IReadOnlyDictionary<string, Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>> Executors =
        new Dictionary<string, Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>>(StringComparer.Ordinal)
        {
            ["control.set"] = (ctx, _) => Task.FromResult(Set(ctx)),
            ["control.if"] = (ctx, _) => Task.FromResult(If(ctx)),
            ["control.switch"] = (ctx, _) => Task.FromResult(Switch(ctx)),
            ["control.wait"] = (ctx, _) => Task.FromResult(Wait(ctx)),
            ["control.assert"] = (ctx, _) => Task.FromResult(Assert(ctx)),
            ["control.end"] = (ctx, _) => Task.FromResult(End(ctx)),
            ["control.fail"] = (ctx, _) => Task.FromResult(Fail(ctx)),
        };

    public static FlowStepResult Set(FlowStepContext ctx)
    {
        var values = ctx.Config["values"] as JsonObject ?? new JsonObject();
        return FlowStepResult.Next("out", values.DeepClone(), (JsonObject)values.DeepClone());
    }

    public static FlowStepResult If(FlowStepContext ctx)
    {
        var result = FlowExpression.IsTruthy(ctx.Config["condition"]);
        return FlowStepResult.Next(result ? "true" : "false", new JsonObject { ["result"] = result });
    }

    public static FlowStepResult Switch(FlowStepContext ctx)
    {
        var cases = (ctx.Config["cases"] as JsonArray ?? []).Select(c => FlowExpression.IsString(c, out var s) ? s : null).OfType<string>().ToList();
        var text = FlowExpression.ToText(ctx.Config["value"]);
        return cases.Contains(text, StringComparer.Ordinal)
            ? FlowStepResult.Next($"case:{text}", new JsonObject { ["matched"] = text })
            : FlowStepResult.Next("default", new JsonObject { ["matched"] = "default" });
    }

    private static bool Present(JsonNode? value) => value != null && !(FlowExpression.IsString(value, out var s) && s.Length == 0);

    public static FlowStepResult Wait(FlowStepContext ctx)
    {
        var hasDuration = Present(ctx.Config["duration"]);
        var hasUntil = Present(ctx.Config["until"]);
        if (hasDuration == hasUntil) throw new FlowStepException("config_error", "control.wait needs exactly one of duration and until");
        var current = ctx.Now();
        DateTimeOffset at;
        if (hasDuration)
        {
            if (FlowModel.ParseDuration(ctx.Config["duration"]) is not { } ms) throw new FlowStepException("config_error", "duration must be a duration such as 30s, 5m or 1.5h");
            at = current.AddMilliseconds(ms);
        }
        else
        {
            if (!FlowExpression.IsString(ctx.Config["until"], out var text)
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at))
                throw new FlowStepException("config_error", "until must be an ISO date and time");
        }
        if ((at - current).TotalMilliseconds > MaxWaitMs) throw new FlowStepException("config_error", "a wait is at most 30 days");
        // A time in the past resumes at once
        if (at <= current) return FlowStepResult.Next("out", new JsonObject { ["resumedAt"] = FlowTime.Iso(current) });
        return FlowStepResult.Wait(FlowTime.Iso(at));
    }

    /// <summary>The check: continues by <c>out</c> when the condition is true, else fails the step with <c>check_failed</c> (the message, or "the check failed").</summary>
    public static FlowStepResult Assert(FlowStepContext ctx)
    {
        if (!FlowExpression.IsTruthy(ctx.Config["condition"]))
            throw new FlowStepException("check_failed", FlowExpression.IsString(ctx.Config["message"], out var message) && message.Length > 0 ? message : "the check failed");
        return FlowStepResult.Next("out", new JsonObject { ["result"] = true });
    }

    public static FlowStepResult End(FlowStepContext ctx) => FlowStepResult.Complete(ctx.Config["output"]?.DeepClone());

    public static FlowStepResult Fail(FlowStepContext ctx)
    {
        var message = ctx.Config["message"];
        return FlowStepResult.Fail("failed", FlowExpression.IsString(message, out var text) ? text : message == null ? "failed" : FlowExpression.ToText(message));
    }
}

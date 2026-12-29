using Qodalis.Server.Expressions;
using System.Globalization;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The executors of the <c>control.*</c> steps (their config is rendered and checked by the engine before they run).</summary>
public static class FlowControlSteps
{
    /// <summary>The longest a <c>control.wait</c> may wait.</summary>
    public const long MaxWaitMs = 30L * 86_400_000;

    /// <summary>The most items a <c>control.loop</c> goes through.</summary>
    public const int MaxLoopItems = 1000;

    public static readonly IReadOnlyDictionary<string, Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>> Executors =
        new Dictionary<string, Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>>(StringComparer.Ordinal)
        {
            ["control.set"] = (ctx, _) => Task.FromResult(Set(ctx)),
            ["control.if"] = (ctx, _) => Task.FromResult(If(ctx)),
            ["control.switch"] = (ctx, _) => Task.FromResult(Switch(ctx)),
            ["control.wait"] = (ctx, _) => Task.FromResult(Wait(ctx)),
            ["control.assert"] = (ctx, _) => Task.FromResult(Assert(ctx)),
            ["action.log"] = (ctx, _) => Task.FromResult(Log(ctx)),
            ["control.loop"] = (ctx, _) => Task.FromResult(Loop(ctx)),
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

    /// <summary>Writes a line to the server log (and the step row): the message, then the data as JSON when there is any.</summary>
    public static FlowStepResult Log(FlowStepContext ctx)
    {
        var level = FlowExpression.IsString(ctx.Config["level"], out var l) ? l : "info";
        var message = ctx.Config["message"] == null ? "" : FlowExpression.ToText(ctx.Config["message"]);
        var data = ctx.Config["data"] as JsonObject;
        var line = data != null ? $"{message} {FlowExpression.CompactJson(data)}" : message;
        ctx.Logger?.Log(level switch { "debug" => "debug", "warning" => "warn", "error" => "error", _ => "info" }, line);
        var output = new JsonObject { ["level"] = level, ["message"] = message };
        if (data != null) output["data"] = data.DeepClone();
        return FlowStepResult.Next("out", output);
    }

    /// <summary>
    /// The loop: the cursor lives in <c>vars</c> (saved with every checkpoint), present while the body runs and gone (null) when the loop is done. Leaves by <c>each</c> with the item
    /// and its index set, then by <c>done</c> with <c>{ count }</c>.
    /// </summary>
    public static FlowStepResult Loop(FlowStepContext ctx)
    {
        var key = $"_loop_{ctx.NodeId}";
        var name = FlowExpression.IsString(ctx.Config["as"], out var a) && a.Length > 0 ? a : "item";
        JsonArray items;
        int index;
        var kept = false;
        // The cursor is followed only when the token comes back from the loop's own body; entered from anywhere else the loop starts over with the items rendered now
        if (ctx.FromBody != false && ctx.Context.Vars[key] is JsonObject cursor && cursor["items"] is JsonArray keptItems && FlowExpression.IsNumber(cursor["index"], out var keptIndex))
        {
            kept = true;
            items = keptItems;
            index = (int)keptIndex + 1;
            // The cursor is moved in place: handing the list back would copy it on every pass (a long loop would then be quadratic)
            if (index < items.Count) cursor["index"] = index;
        }
        else
        {
            if (ctx.Config["items"] is not JsonArray list) throw new FlowStepException("config_error", "items must give a list");
            if (list.Count > MaxLoopItems) throw new FlowStepException("config_error", $"a loop has at most {MaxLoopItems} items");
            items = list;
            index = 0;
        }
        if (index >= items.Count) return FlowStepResult.Next("done", new JsonObject { ["count"] = items.Count }, new JsonObject { [key] = null });
        var vars = new JsonObject { [name] = items[index]?.DeepClone(), [$"{name}_index"] = index };
        if (!kept) vars[key] = new JsonObject { ["items"] = items.DeepClone(), ["index"] = index };
        return FlowStepResult.Next("each", new JsonObject { ["index"] = index, ["count"] = items.Count }, vars);
    }

    public static FlowStepResult End(FlowStepContext ctx) => FlowStepResult.Complete(ctx.Config["output"]?.DeepClone());

    public static FlowStepResult Fail(FlowStepContext ctx)
    {
        var message = ctx.Config["message"];
        return FlowStepResult.Fail("failed", FlowExpression.IsString(message, out var text) ? text : message == null ? "failed" : FlowExpression.ToText(message));
    }
}

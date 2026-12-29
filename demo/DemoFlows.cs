using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Demo;

/// <summary>The demo host's own flow pieces: the step <c>demo.roll_dice</c> and the actions <c>custom.greet</c> and <c>custom.create_account</c> the example flows use.</summary>
public static class DemoFlows
{
    /// <summary>The hosts the HTTP step of flows and HTTP jobs may call: the weather-check flow and the ping-site job.</summary>
    public static readonly string[] HttpHosts = ["api.open-meteo.com", "cli.qodalis.com"];

    /// <summary><c>demo.roll_dice</c> rolls a die with <c>sides</c> sides (default 6) and answers <c>{ value }</c>. Pure, so the engine runs it inline.</summary>
    public static FlowStepType RollDice { get; } = new()
    {
        Type = "demo.roll_dice",
        Title = "Roll the dice",
        Group = "Demo",
        Ports = ["out"],
        Inline = true,
        ConfigSchema = JsonNode.Parse("""{ "type": "object", "properties": { "sides": { "type": "integer", "title": "Sides", "description": "How many sides the die has (2 to 100)", "minimum": 2, "maximum": 100 } } }""")!.AsObject(),
        OutputSchema = JsonNode.Parse("""{ "type": "object", "properties": { "value": { "type": "integer" } } }""")!.AsObject(),
        Execute = (ctx, _) =>
        {
            var sides = ctx.Config["sides"] is JsonValue v && v.TryGetValue<double>(out var n) ? (int)n : 6;
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["value"] = 1 + Random.Shared.Next(sides) }));
        },
    };

    /// <summary><c>custom.greet</c>: says hello with a terminal command.</summary>
    public static JsonNode Greet { get; } = JsonNode.Parse("""
        {
          "name": "greet",
          "title": "Greet someone",
          "description": "Says hello with a terminal command.",
          "icon": "👋",
          "group": "Demo",
          "permissions": ["commands:execute"],
          "inputs": [ { "name": "name", "title": "Name", "type": "string", "required": true, "default": "world" } ],
          "run": { "type": "command", "commands": ["echo Hello, {{ input.name }}"] },
          "output": { "greeting": "{{ result.text }}" }
        }
        """)!;

    /// <summary><c>custom.create_account</c>: the step the employee-onboarding flow uses; the demo only echoes what a real one would do.</summary>
    public static JsonNode CreateAccount { get; } = JsonNode.Parse("""
        {
          "name": "create_account",
          "title": "Create an account",
          "description": "Creates the account of a new employee (the demo only echoes it).",
          "icon": "🪪",
          "group": "Demo",
          "permissions": ["commands:execute"],
          "inputs": [
            { "name": "name", "title": "Name", "type": "string", "required": true },
            { "name": "email", "title": "Email", "type": "string", "required": true },
            { "name": "team", "title": "Team", "type": "string", "default": "general" }
          ],
          "run": { "type": "command", "commands": ["echo create-account {{ input.email }} team={{ input.team }}"] },
          "output": { "account": "{{ input.email }}", "team": "{{ input.team }}" }
        }
        """)!;
}

using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared vectors of the AI assistant (a byte copy of web-cli <c>docs/superpowers/specs/2026-12-30-ai-assistant-vectors.json</c>, run by every
/// server, never edited here): a difference between what a server does and a vector is a bug in one of the servers.
/// </summary>
internal static class AiVectors
{
    internal const string FileName = "2026-12-30-ai-assistant-vectors.json";

    internal static string CopyPath => Path.Combine(AppContext.BaseDirectory, "ai-fixtures", FileName);

    internal static JsonObject Root => JsonNode.Parse(File.ReadAllText(CopyPath))!.AsObject();

    /// <summary>The class (<c>read</c>, <c>change</c> or <c>destructive</c>) of every tool of a server with all plugins.</summary>
    internal static Dictionary<string, string> ToolClasses() =>
        Root["toolClasses"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);

    /// <summary>The spec file next to the worktrees (<c>../web-cli/docs/superpowers/specs/</c>), or null when no sibling holds it.</summary>
    internal static string? FindSpec()
    {
        var relative = Path.Combine("docs", "superpowers", "specs", FileName);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var beside = dir.Parent is null ? null : Path.Combine(dir.Parent.FullName, "web-cli", relative);
            if (beside is not null && File.Exists(beside)) return beside;
        }
        return null;
    }
}

public class AiVectorsFreshnessTests
{
    [SkippableFact]
    public void TheVectorsFileIsTheSpecFile()
    {
        var spec = AiVectors.FindSpec();
        Skip.If(spec is null, "web-cli's spec file is not reachable from here");
        Assert.True(File.ReadAllBytes(spec!).AsSpan().SequenceEqual(File.ReadAllBytes(AiVectors.CopyPath)),
            "tests/Qodalis.Server.Tests/ai-fixtures/" + AiVectors.FileName + " differs from " + spec);
    }
}

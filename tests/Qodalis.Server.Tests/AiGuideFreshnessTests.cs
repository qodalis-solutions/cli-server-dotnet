using System.Diagnostics;
using Qodalis.Server.Plugin.Ai;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>Drift check: the operator guide the plugin ships (<c>plugins/ai/assistant-guide.json</c>, embedded) must be what web-cli's build tool makes of <c>docs/assistant</c> now. Skipped without the sibling web-cli or without node.</summary>
public class AiGuideFreshnessTests
{
    private static string? WebCli()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var beside = dir.Parent is null ? null : Path.Combine(dir.Parent.FullName, "web-cli");
            if (beside is not null && File.Exists(Path.Combine(beside, "tools", "build-assistant-guide.js")) && Directory.Exists(Path.Combine(beside, "docs", "assistant"))) return beside;
        }
        return null;
    }

    private static string? Node()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(dir, "node");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    [SkippableFact]
    public void The_operator_guide_is_what_the_build_tool_makes_of_docs_assistant()
    {
        var webCli = WebCli();
        var node = Node();
        Skip.If(webCli is null || node is null, "the sibling web-cli folder (or node) is absent");
        var dir = Path.Combine(Path.GetTempPath(), $"assistant-guide-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var output = Path.Combine(dir, "guide.json");
            var start = new ProcessStartInfo(node!) { RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(Path.Combine(webCli!, "tools", "build-assistant-guide.js"));
            start.ArgumentList.Add("--out");
            start.ArgumentList.Add(output);
            using (var process = Process.Start(start)!)
            {
                if (!process.WaitForExit(120_000))
                {
                    process.Kill(true);
                    throw new TimeoutException("build-assistant-guide.js did not finish");
                }
                Assert.Equal(0, process.ExitCode);
            }
            using var shipped = typeof(AiPluginEntry).Assembly.GetManifestResourceStream("assistant-guide.json")!;
            using var copy = new MemoryStream();
            shipped.CopyTo(copy);
            Assert.True(File.ReadAllBytes(output).AsSpan().SequenceEqual(copy.ToArray()), "plugins/ai/assistant-guide.json differs from what web-cli's tools/build-assistant-guide.js makes of docs/assistant");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

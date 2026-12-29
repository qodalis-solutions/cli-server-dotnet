extern alias demo;
using System.Text.RegularExpressions;
using demo::Qodalis.Server.Demo.Processors;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The demo processors on output v2 (echo, hash, base64, hello, time, math, status, system): one text block (no
/// style) per one-value command, every usage or validation message an error (exit 1), status and system as typed
/// key-values; the v1 plain text a client and MCP see.
/// </summary>
public sealed class DemoProcessorsOutputTests : IAsyncLifetime
{
    private ConfigTestHost _h = null!;

    public async Task InitializeAsync() => _h = await ConfigTestHost.StartAsync(qd => qd
        .AddProcessor<CliEchoCommandProcessor>()
        .AddProcessor<CliHashCommandProcessor>()
        .AddProcessor<CliBase64CommandProcessor>()
        .AddProcessor<CliHelloCommandProcessor>()
        .AddProcessor<CliTimeCommandProcessor>()
        .AddProcessor<CliMathCommandProcessor>()
        .AddProcessor<CliStatusCommandProcessor>()
        .AddProcessor<CliSystemCommandProcessor>());

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<OutputCommands.Result> Stream(string line) => OutputCommands.StreamAsync(_h.Client, _h.Service<ICliCommandRegistry>(), line);

    /// <summary>One text block without a style, exit 0; the v1 text is the same.</summary>
    private async Task<string> Text(string line)
    {
        var result = await Stream(line);
        Assert.Equal(0, result.ExitCode);
        var text = Assert.IsType<TextOutput>(Assert.Single(result.Blocks));
        Assert.Null(text.Style);
        Assert.Equal((0, text.Value), await ConfigCommands.PlainAsync(_h.Client, _h.Service<ICliCommandRegistry>(), line));
        return text.Value!;
    }

    /// <summary>One error text, exit 1 (for v1 clients too).</summary>
    private async Task<string> Error(string line)
    {
        var result = await Stream(line);
        Assert.Equal(1, result.ExitCode);
        var text = Assert.IsType<TextOutput>(Assert.Single(result.Blocks));
        Assert.Equal("error", text.Style);
        Assert.Equal((1, text.Value), await ConfigCommands.PlainAsync(_h.Client, _h.Service<ICliCommandRegistry>(), line));
        return text.Value!;
    }

    [Fact]
    public async Task Echo_ThePositionalText()
    {
        Assert.Equal("hello world", await Text("echo hello world"));
        Assert.Equal("a  b c", await Text("echo \"a  b\" c"));
    }

    [Fact]
    public async Task Hash_TheDigest_UsageAndUnknownAlgorithmAreErrors()
    {
        Assert.Equal("md5: 900150983cd24fb0d6963f7d28e17f72", await Text("hash abc --algorithm md5"));
        Assert.Equal("sha256: ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await Text("hash abc"));
        Assert.Equal("sha1: a9993e364706816aba3e25717850c26c9cd0d89d", await Text("hash abc --algorithm SHA1"));
        Assert.Equal("Error: usage: hash <text> [--algorithm sha256]", await Error("hash"));
    }

    [Fact]
    public async Task Hash_UnsupportedAlgorithm()
    {
        // the parameter's allowed values may refuse it first; the processor's own message otherwise
        var result = await Stream("hash abc --algorithm crc32");
        Assert.Equal(1, result.ExitCode);
        var processor = new CliHashCommandProcessor();
        var output = new TestOutput();
        var command = new CliProcessCommand { Command = "hash", Value = "abc", Args = new() { ["algorithm"] = "crc32" } };
        Assert.Equal(1, await processor.HandleOutputAsync(command, output.Output, CancellationToken.None));
        Assert.Equal("Error: unsupported algorithm: crc32. Supported: md5, sha1, sha256, sha512", output.Errors.Single());
    }

    [Fact]
    public async Task Base64_EncodeDecode_UsagesAndInvalidInputAreErrors()
    {
        Assert.Equal("aGVsbG8=", await Text("base64 encode hello"));
        Assert.Equal("aGVsbG8=", await Text("b64 enc hello"));
        Assert.Equal("hello", await Text("base64 decode aGVsbG8="));
        Assert.Equal("Error: usage: base64 encode|decode <text>", await Error("base64"));
        Assert.Equal("Error: Invalid Base64 input", await Error("base64 dec %%%"));
        var output = new TestOutput();
        Assert.Equal(1, await new CliBase64EncodeProcessor().HandleOutputAsync(new CliProcessCommand { Command = "encode" }, output.Output, CancellationToken.None));
        Assert.Equal(1, await new CliBase64DecodeProcessor().HandleOutputAsync(new CliProcessCommand { Command = "decode" }, output.Output, CancellationToken.None));
        Assert.Equal(["Error: usage: base64 encode <text>", "Error: usage: base64 decode <base64string>"], output.Errors);
    }

    [Fact]
    public async Task Hello_NameFlagPositionalOrWorld()
    {
        Assert.Equal("Hello, World!", await Text("hello"));
        Assert.Equal("Hello, Ada!", await Text("hello Ada"));
        Assert.Equal("Hello, Bob!", await Text("hello Ada --name Bob"));
    }

    [Fact]
    public async Task Time_UtcOrLocal_InTheFormat()
    {
        // Not through Text(): it runs the command twice and compares, which differs when the second changes in between
        Assert.Matches(new Regex(@"^UTC: \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), await TimeText("time --utc"));
        Assert.Matches(new Regex(@"^Local: \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), await TimeText("time"));

        async Task<string> TimeText(string line)
        {
            var result = await Stream(line);
            Assert.Equal(0, result.ExitCode);
            return Assert.IsType<TextOutput>(Assert.Single(result.Blocks)).Value!;
        }
    }

    [Fact]
    public async Task Math_AddMultiply_NumbersAsJavaScriptPrintsThem_UsageAndBadNumbersAreErrors()
    {
        Assert.Equal("2 + 3 = 5", await Text("math add --a 2 --b 3"));
        Assert.Equal("2 * 3.5 = 7", await Text("math multiply --a 2 --b 3.5"));
        Assert.Equal("0.1 + 0.2 = 0.30000000000000004", await Text("math add --a 0.1 --b 0.2"));
        Assert.Equal("Error: usage: math add|multiply --a <number> --b <number>", await Error("math"));
        var output = new TestOutput();
        var command = new CliProcessCommand { Command = "add", Args = new() { ["a"] = "x", ["b"] = "1" } };
        Assert.Equal(1, await new CliMathAddProcessor().HandleOutputAsync(command, output.Output, CancellationToken.None));
        Assert.Equal("Error: --a and --b must be numbers", output.Errors.Single());
    }

    [Fact]
    public async Task Status_ServerUptimeOsAndTheRuntime()
    {
        var result = await Stream("status");
        Assert.Equal(0, result.ExitCode);
        var entries = Assert.IsType<KeyValueOutput>(Assert.Single(result.Blocks)).Entries!;
        Assert.Equal(["Server status Running", "Uptime duration", "OS ", ".NET "],
            entries.Select(e => $"{e.Key} {e.Type}{(e.Key == "Server" ? " " + e.Value : "")}"));
        Assert.Equal("success", entries[0].Tones!["Running"]);
        Assert.Equal(Environment.Version.ToString(), entries[3].Value!.ToString());
        var (exitCode, text) = await ConfigCommands.PlainAsync(_h.Client, _h.Service<ICliCommandRegistry>(), "status");
        Assert.Equal(0, exitCode);
        Assert.Matches(new Regex(@"^Server: Running\nUptime: \S.*\nOS: .+\n\.NET: \d+\.\d+\.\d+$"), text);
    }

    [Fact]
    public async Task System_TypedCoresMemoryAndUptime()
    {
        var result = await Stream("system");
        Assert.Equal(0, result.ExitCode);
        var entries = Assert.IsType<KeyValueOutput>(Assert.Single(result.Blocks)).Entries!;
        Assert.Equal(["Hostname ", "OS ", "Architecture ", "CPU cores number", "Memory free bytes", "Memory total bytes", ".NET ", "Server uptime duration"],
            entries.Select(e => $"{e.Key} {e.Type}"));
        Assert.Equal(Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture), entries[3].Value!.ToString());
        Assert.Equal(System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), entries[2].Value!.ToString());
        var (exitCode, text) = await ConfigCommands.PlainAsync(_h.Client, _h.Service<ICliCommandRegistry>(), "system");
        Assert.Equal(0, exitCode);
        Assert.Contains($"\nCPU cores: {Environment.ProcessorCount}\n", text);
        Assert.Matches(new Regex(@"\nMemory total: [\d.]+ (B|KB|MB|GB|TB)\n"), text);
    }

    /// <summary>Collects the blocks a processor writes; <see cref="Errors"/> the error texts.</summary>
    private sealed class TestOutput
    {
        public Qodalis.Server.Abstractions.Output.CliCollectingOutput Output { get; } = new();

        public List<string> Errors => Output.Blocks.OfType<TextOutput>().Where(t => t.Style == "error").Select(t => t.Value!).ToList();

    }
}

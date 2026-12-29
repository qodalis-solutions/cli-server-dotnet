using System.Security.Cryptography;
using System.Text;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Demo.Processors;

public class CliHashCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private static readonly string[] SupportedAlgorithms = ["md5", "sha1", "sha256", "sha512"];

    public override string Command { get; set; } = "hash";

    public override bool? AcceptsRawInput { get; set; } = true;
    public override string Description { get; set; } = "Computes hash of the input text";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("hash hello", "SHA-256 digest of hello"),
        new("hash hello --algorithm md5", "MD5 digest of hello"),
    ];

    public override string? Documentation { get; set; } =
        "Computes a digest of the text on the server and prints it in hexadecimal. The default algorithm is sha256.";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "algorithm",
            Aliases = ["-a"],
            Description = "Hash algorithm (md5, sha1, sha256, sha512)",
            Type = CommandParameterType.String,
            DefaultValue = "sha256",
            AllowedValues = ["md5", "sha1", "sha256", "sha512"],
        },
    ];

    private static string Algorithm(CliProcessCommand command) =>
        command.Args.TryGetValue("algorithm", out var a) ? a.ToString()!.ToLowerInvariant() : "sha256";

    /// <summary><c>&lt;algorithm&gt;: &lt;hex digest of the UTF-8 text&gt;</c>.</summary>
    private static string Digest(string algo, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[] hash = algo switch
        {
            "md5" => MD5.HashData(bytes),
            "sha1" => SHA1.HashData(bytes),
            "sha256" => SHA256.HashData(bytes),
            "sha512" => SHA512.HashData(bytes),
            _ => throw new InvalidOperationException($"Unsupported algorithm: {algo}"),
        };
        return $"{algo}: {Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var text = QdValueHelpers.GetPositionalText(command);
        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult("Usage: hash <text> [--algorithm sha256]");

        var algo = Algorithm(command);
        if (!SupportedAlgorithms.Contains(algo))
            return Task.FromResult($"Unsupported algorithm: {algo}. Supported: {string.Join(", ", SupportedAlgorithms)}");

        return Task.FromResult(Digest(algo, text));
    }

    /// <summary>Output v2: one text <c>&lt;algorithm&gt;: &lt;digest&gt;</c>; the usage and an unknown algorithm are errors (exit 1).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var text = QdValueHelpers.GetPositionalText(command);
        if (string.IsNullOrWhiteSpace(text))
        {
            output.Error("Error: usage: hash <text> [--algorithm sha256]");
            return Task.FromResult(1);
        }

        var algo = Algorithm(command);
        if (!SupportedAlgorithms.Contains(algo))
        {
            output.Error($"Error: unsupported algorithm: {algo}. Supported: {string.Join(", ", SupportedAlgorithms)}");
            return Task.FromResult(1);
        }

        output.Text(Digest(algo, text));
        return Task.FromResult(0);
    }
}

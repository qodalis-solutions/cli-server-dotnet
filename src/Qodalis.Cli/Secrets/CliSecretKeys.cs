using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Secrets;

internal static class CliSecretFiles
{
    /// <summary>Options to create a file only its owner can read and write (mode 0600 on Unix).</summary>
    public static FileStreamOptions Private(FileMode mode, FileShare share = FileShare.None)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = share };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }
}

/// <summary>The master keys: the current one (null: none yet), where it came from and every key by kid.</summary>
public sealed class CliSecretKeys
{
    public byte[]? Current { get; init; }

    /// <summary><c>env</c>, <c>file</c>, <c>code</c>, <c>generated</c> or <c>none</c>.</summary>
    public string Source { get; init; } = "none";

    /// <summary>By kid: the current key and the previous ones.</summary>
    public Dictionary<string, byte[]> Keys { get; init; } = [];
}

/// <summary>The keys a host sets in code (<c>QCLI_SECRETS_KEY</c> and the file win over them).</summary>
public sealed class CliSecretKeyOptions
{
    /// <summary>The current key as base64, base64url or hex of 32 bytes.</summary>
    public string? Key { get; set; }

    /// <summary>The current key as 32 bytes (when <see cref="Key"/> is not set).</summary>
    public byte[]? KeyBytes { get; set; }

    /// <summary>Keys the vault used before, as text.</summary>
    public List<string> PreviousKeys { get; set; } = [];

    /// <summary>Keys the vault used before, as 32 bytes each.</summary>
    public List<byte[]> PreviousKeyBytes { get; set; } = [];
}

/// <summary>Finds the master keys of the vault.</summary>
public static partial class CliSecretKeyLoader
{
    public const string EnvKey = "QCLI_SECRETS_KEY";
    public const string EnvKeyFile = "QCLI_SECRETS_KEY_FILE";
    public const string EnvPreviousKeys = "QCLI_SECRETS_KEY_PREVIOUS";

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexRegex();

    [GeneratedRegex("^[A-Za-z0-9+/_-]+={0,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Base64Regex();

    /// <summary>The process environment's variables of the vault, for <see cref="Load"/>.</summary>
    public static IReadOnlyDictionary<string, string?> ProcessEnvironment() => new Dictionary<string, string?>
    {
        [EnvKey] = Environment.GetEnvironmentVariable(EnvKey),
        [EnvKeyFile] = Environment.GetEnvironmentVariable(EnvKeyFile),
        [EnvPreviousKeys] = Environment.GetEnvironmentVariable(EnvPreviousKeys),
    };

    /// <summary>A master key as base64, base64url or hex of exactly 32 bytes; anything else throws an <see cref="ArgumentException"/>.</summary>
    public static byte[] Parse(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        byte[]? key = null;
        if (HexRegex().IsMatch(trimmed)) key = Convert.FromHexString(trimmed);
        else if (Base64Regex().IsMatch(trimmed))
        {
            var normalized = trimmed.TrimEnd('=').Replace('-', '+').Replace('_', '/');
            if (normalized.Length % 4 != 1)
            {
                normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
                try { key = Convert.FromBase64String(normalized); }
                catch (FormatException) { key = null; }
            }
        }
        if (key is not { Length: 32 }) throw new ArgumentException("a secrets key must be base64, base64url or hex of exactly 32 bytes");
        return key;
    }

    private static byte[] KeyOf(string? text, byte[]? bytes)
    {
        if (text != null) return Parse(text);
        if (bytes is not { Length: 32 }) throw new ArgumentException("a secrets key must be exactly 32 bytes");
        return bytes;
    }

    /// <summary>
    /// Reads a generated key file. The file is created before its bytes are written, so a host that starts at the same time may find it
    /// empty or still locked by the writer: that is waited out (at most about two seconds) before the content is judged.
    /// </summary>
    private static byte[] ReadKeyFile(string file)
    {
        for (var attempt = 0; ; attempt++)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
                continue;
            }
            // A generated key is 44 characters (32 bytes in base64): less is a file the writer has not finished, judged by what was read, not by a second look at the file
            if (text.Trim().Length < 44 && attempt < 100)
            {
                Thread.Sleep(20);
                continue;
            }
            return Parse(text);
        }
    }

    /// <summary>
    /// Creates <c>&lt;dataDir&gt;/secrets.key</c> with a new key (create-new, mode 0600), or reads it when another process created it first.
    /// Called on the first write of a vault that has no key.
    /// </summary>
    public static CliSecretKeys Generate(string dataDir)
    {
        var file = Path.Combine(dataDir, "secrets.key");
        Directory.CreateDirectory(dataDir);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            // Not FileShare.None: on Unix that is a lock taken after the file exists, and a host reading in between made this open fail, leaving an empty key file for good
            using (var stream = new FileStream(file, CliSecretFiles.Private(FileMode.CreateNew, FileShare.ReadWrite)))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(key) + "\n");
                stream.Write(bytes);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (IOException) when (File.Exists(file))
        {
            key = ReadKeyFile(file);
        }
        return new CliSecretKeys { Current = key, Source = "generated", Keys = new() { [CliSecretCrypto.Kid(key)] = key } };
    }

    /// <summary>
    /// The master keys. Current key, first that is set wins: <c>QCLI_SECRETS_KEY</c>, the file <c>QCLI_SECRETS_KEY_FILE</c>, the host's <paramref name="code"/> key,
    /// <c>&lt;dataDir&gt;/secrets.key</c> (created with a new key when <paramref name="allowGenerated"/>), else <c>none</c>. A key that is set but malformed throws an
    /// <see cref="ArgumentException"/> naming the variable. Previous keys: <c>QCLI_SECRETS_KEY_PREVIOUS</c> (comma-separated) and the code's.
    /// </summary>
    public static CliSecretKeys Load(IReadOnlyDictionary<string, string?> env, string dataDir, CliSecretKeyOptions? code, bool allowGenerated)
    {
        string? Var(string name) => env.TryGetValue(name, out var v) && v != null && v.Trim().Length > 0 ? v.Trim() : null;
        var keys = new Dictionary<string, byte[]>();
        byte[]? current = null;
        var source = "none";
        var generatedFile = Path.Combine(dataDir, "secrets.key");
        if (Var(EnvKey) is { } envKey)
        {
            try { current = Parse(envKey); }
            catch (ArgumentException e) { throw new ArgumentException($"{EnvKey}: {e.Message}"); }
            source = "env";
        }
        else if (Var(EnvKeyFile) is { } envFile)
        {
            string text;
            try { text = File.ReadAllText(envFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ArgumentException($"{EnvKeyFile} {envFile} cannot be read: {e.Message}"); }
            try { current = Parse(text); }
            catch (ArgumentException e) { throw new ArgumentException($"{EnvKeyFile} {envFile}: {e.Message}"); }
            source = "file";
        }
        else if (code?.Key != null || code?.KeyBytes != null)
        {
            current = KeyOf(code.Key, code.KeyBytes);
            source = "code";
        }
        else if (File.Exists(generatedFile))
        {
            try { current = ReadKeyFile(generatedFile); }
            catch (ArgumentException e) { throw new ArgumentException($"{generatedFile}: {e.Message}"); }
            source = "generated";
        }
        else if (allowGenerated)
        {
            current = Generate(dataDir).Current;
            source = "generated";
        }
        if (current != null) keys[CliSecretCrypto.Kid(current)] = current;
        var previous = new List<byte[]>();
        foreach (var part in (Var(EnvPreviousKeys) ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            try { previous.Add(Parse(part)); }
            catch (ArgumentException e) { throw new ArgumentException($"{EnvPreviousKeys}: {e.Message}"); }
        }
        foreach (var text in code?.PreviousKeys ?? []) previous.Add(KeyOf(text, null));
        foreach (var bytes in code?.PreviousKeyBytes ?? []) previous.Add(KeyOf(null, bytes));
        foreach (var key in previous) keys.TryAdd(CliSecretCrypto.Kid(key), key);
        return new CliSecretKeys { Current = current, Source = source, Keys = keys };
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>Every failure of opening an export file is this one: the passphrase is wrong or the file is damaged (nothing says which).</summary>
public sealed class CliSecretExportFileException() : CliSecretException("invalid_export_file", "the file cannot be opened: the passphrase is wrong or the file is damaged");

/// <summary>One line or entry of an import file: the key, its value and the 1-based line (the index for JSON).</summary>
public sealed record CliSecretImportEntry(string Key, string Value, int Line)
{
    public string Value { get; set; } = Value;
    public int Line { get; set; } = Line;
}

/// <summary>A line of an import file that is not an entry: its number and why, never its text.</summary>
public sealed record CliSecretImportError(int Line, string Reason);

public sealed record CliSecretParsedEntries(List<CliSecretImportEntry> Entries, List<CliSecretImportError> Errors);

/// <summary>
/// Import (<c>.env</c> and JSON files) and the encrypted export file of the vault (spec 1b.7). Pure: nothing here reads or writes the vault. The file is
/// <c>{ format: 1, kdf: { name: "pbkdf2-sha256", iterations: 600000, salt }, iv, data }</c> (base64), <c>data</c> being AES-256-GCM of the JSON text with the
/// 16-byte tag after the ciphertext and no additional data; the key is PBKDF2-HMAC-SHA256 of the UTF-8 passphrase.
/// </summary>
public static class CliSecretTransfer
{
    public const int ExportFormat = 1;
    public const string ExportKdf = "pbkdf2-sha256";
    public const int ExportIterations = 600_000;
    public const int ExportMinPassphrase = 12;
    public const string ExportContentType = "application/vnd.qcli.secrets";

    /// <summary>The most an import body or an export file may hold, in characters.</summary>
    public const int MaxChars = 1_000_000;

    private static bool IsKey(string key)
    {
        if (key.Length == 0 || !(key[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_')) return false;
        return key.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-');
    }

    /// <summary>
    /// <c>.env</c> text: <c>KEY=value</c> per line; an <c>export </c> prefix, blank lines and <c>#</c> comments are skipped; a value may be in double quotes (the escapes
    /// <c>\n \r \t \" \\</c>), in single quotes (literal) or bare (an inline <c> #</c> comment ends it, the value is trimmed). A key that comes again replaces the earlier
    /// value (at the place of the first). A line that is none of these is an error with its line number, never its text.
    /// </summary>
    public static CliSecretParsedEntries ParseEnv(string content)
    {
        var entries = new List<CliSecretImportEntry>();
        var errors = new List<CliSecretImportError>();
        var lines = content.TrimStart('\uFEFF').Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = index + 1;
            var s = lines[index].Trim();
            if (s.Length == 0 || s.StartsWith('#')) continue;
            if (s.Length > 6 && s.StartsWith("export", StringComparison.Ordinal) && char.IsWhiteSpace(s[6])) s = s[6..].TrimStart();
            var eq = s.IndexOf('=');
            if (eq < 1) { errors.Add(new(line, "not KEY=value")); continue; }
            var key = s[..eq].Trim();
            if (!IsKey(key)) { errors.Add(new(line, "invalid key")); continue; }
            var rest = s[(eq + 1)..].TrimStart();
            string value;
            if (rest.StartsWith('"') || rest.StartsWith('\''))
            {
                var quote = rest[0];
                var sb = new StringBuilder();
                var i = 1;
                var closed = false;
                for (; i < rest.Length; i++)
                {
                    var c = rest[i];
                    if (quote == '"' && c == '\\' && i + 1 < rest.Length)
                    {
                        var next = rest[i + 1];
                        sb.Append(next switch { 'n' => "\n", 'r' => "\r", 't' => "\t", '"' => "\"", '\\' => "\\", _ => $"\\{next}" });
                        i++;
                    }
                    else if (c == quote) { closed = true; break; }
                    else sb.Append(c);
                }
                if (!closed) { errors.Add(new(line, "unterminated quote")); continue; }
                var after = rest[(i + 1)..].Trim();
                if (after.Length > 0 && !after.StartsWith('#')) { errors.Add(new(line, "text after the closing quote")); continue; }
                value = sb.ToString();
            }
            else
            {
                var hash = -1;
                for (var i = 0; i + 1 < rest.Length; i++)
                    if (char.IsWhiteSpace(rest[i]) && rest[i + 1] == '#') { hash = i; break; }
                value = (hash < 0 ? rest : rest[..hash]).Trim();
            }
            var existing = entries.FirstOrDefault(e => e.Key == key);
            if (existing != null) { existing.Value = value; existing.Line = line; }
            else entries.Add(new(key, value, line));
        }
        return new(entries, errors);
    }

    /// <summary>A JSON file of <c>{ "KEY": "value" }</c>: text, numbers and booleans are taken as text; anything else is an error naming the key.</summary>
    public static CliSecretParsedEntries EntriesOfJson(string content)
    {
        JsonNode? doc;
        try { doc = JsonNode.Parse(content.TrimStart('\uFEFF')); }
        catch (Exception e) when (e is JsonException or ArgumentException) { return new([], [new(0, "not a JSON document")]); }
        if (doc is not JsonObject obj) return new([], [new(0, "the document is not an object of key and value")]);
        var entries = new List<CliSecretImportEntry>();
        var errors = new List<CliSecretImportError>();
        var i = 0;
        foreach (var (key, value) in obj)
        {
            i++;
            if (value is JsonValue v && v.TryGetValue<string>(out var text)) entries.Add(new(key, text, i));
            else if (value is JsonValue n && n.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False) entries.Add(new(key, n.GetValueKind() == JsonValueKind.Number ? n.ToJsonString() : n.GetValueKind() == JsonValueKind.True ? "true" : "false", i));
            else errors.Add(new(i, $"the value of {key} is not text"));
        }
        return new(entries, errors);
    }

    /// <summary>The name an imported key gets: lower case with <c>_</c> as <c>-</c> (unless <paramref name="keepNames"/>), below the folder.</summary>
    public static string ImportName(string key, string? folder, bool keepNames)
    {
        var name = keepNames ? key : key.ToLowerInvariant().Replace('_', '-');
        var prefix = (folder ?? "").Trim('/');
        return prefix.Length > 0 ? $"{prefix}/{name}" : name;
    }

    /// <summary>Whether the name an import would make is usable (null) or why not.</summary>
    public static string? ImportNameProblem(string name) => CliSecretConstants.IsValidName(name) ? null : "not a valid secret name";

    private static byte[] Derive(string passphrase, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, ExportIterations, HashAlgorithmName.SHA256, 32);

    /// <summary>Seals the plain text as an export file. <paramref name="salt"/> and <paramref name="iv"/> are for tests with fixed vectors.</summary>
    public static Task<string> SealExportFileAsync(string plain, string passphrase, byte[]? salt = null, byte[]? iv = null) => Task.Run(() =>
    {
        salt ??= RandomNumberGenerator.GetBytes(16);
        iv ??= RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Derive(passphrase, salt), 16)) aes.Encrypt(iv, data, cipher, tag);
        var sealedData = new byte[cipher.Length + 16];
        cipher.CopyTo(sealedData, 0);
        tag.CopyTo(sealedData, cipher.Length);
        return $"{{\"format\":{ExportFormat},\"kdf\":{{\"name\":\"{ExportKdf}\",\"iterations\":{ExportIterations},\"salt\":\"{Convert.ToBase64String(salt)}\"}},\"iv\":\"{Convert.ToBase64String(iv)}\",\"data\":\"{Convert.ToBase64String(sealedData)}\"}}";
    });

    private static byte[]? Bytes(JsonElement? v, int? length = null)
    {
        if (v is not { ValueKind: JsonValueKind.String } e) return null;
        var text = e.GetString()!;
        if (!Regex.IsMatch(text, "^[A-Za-z0-9+/]+={0,2}$")) return null;
        try
        {
            var b = Convert.FromBase64String(text);
            return length != null && b.Length != length ? null : b;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Opens a file; anything wrong (not JSON, another format, a changed byte, the wrong passphrase) throws <see cref="CliSecretExportFileException"/>.</summary>
    public static Task<string> OpenExportFileAsync(string file, string passphrase) => Task.Run(() =>
    {
        try
        {
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new CliSecretExportFileException();
            if (!root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var f) || f != ExportFormat) throw new CliSecretExportFileException();
            if (!root.TryGetProperty("kdf", out var kdf) || kdf.ValueKind != JsonValueKind.Object) throw new CliSecretExportFileException();
            if (!kdf.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != ExportKdf) throw new CliSecretExportFileException();
            if (!kdf.TryGetProperty("iterations", out var iterations) || iterations.ValueKind != JsonValueKind.Number || !iterations.TryGetInt32(out var it) || it != ExportIterations) throw new CliSecretExportFileException();
            var salt = Bytes(kdf.TryGetProperty("salt", out var s) ? s : null);
            var iv = Bytes(root.TryGetProperty("iv", out var i) ? i : null, 12);
            var data = Bytes(root.TryGetProperty("data", out var d) ? d : null);
            if (salt == null || salt.Length < 8 || salt.Length > 64 || iv == null || data == null || data.Length < 16) throw new CliSecretExportFileException();
            var plain = new byte[data.Length - 16];
            using (var aes = new AesGcm(Derive(passphrase, salt), 16)) aes.Decrypt(iv, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception)
        {
            throw new CliSecretExportFileException();
        }
    });
}

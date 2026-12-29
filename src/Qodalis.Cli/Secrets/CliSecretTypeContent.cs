using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>What a typed secret holds once checked: the fields in their stored order, the string that is sealed and what a record keeps in the clear.</summary>
public sealed class SecretContent
{
    public required string Type { get; init; }

    /// <summary><c>{ value }</c> for text, <c>{ $: document }</c> for json, else the fields.</summary>
    public required JsonObject Fields { get; init; }

    /// <summary>The string the envelope seals: the text, the canonical JSON of the document (json) or of the fields.</summary>
    public required string Sealed { get; init; }

    /// <summary>The names a list shows (<c>text</c> none; <c>json</c> the top-level keys of an object).</summary>
    public required List<string> FieldNames { get; init; }

    public CliSecretCertificateInfo? Certificate { get; init; }
    public CliSecretFileInfo? File { get; init; }
}

/// <summary>
/// The fields of the six secret types: checking and merging them, the canonical JSON that is sealed (the bytes every server seals), reading one field (<c>#field</c>)
/// and the certificate parsing (with the BCL). Port of the Node <c>secret-types.ts</c>.
/// </summary>
public static partial class CliSecretTypeContent
{
    private const int MaxKeys = 100;
    private static readonly string[] LoginFields = ["username", "password", "url", "notes"];
    private static readonly string[] CertificateFields = ["certificate", "privateKey", "chain", "passphrase"];
    private static readonly string[] FileFields = ["content", "fileName", "contentType"];

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Base64Pattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.+_-]*/[A-Za-z0-9][A-Za-z0-9.+_-]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContentTypePattern();

    [GeneratedRegex("-----BEGIN CERTIFICATE-----[\\s\\S]*?-----END CERTIFICATE-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemCertificate();

    [GeneratedRegex("[\\u0000-\\u001f\\u007f]", RegexOptions.CultureInvariant)]
    private static partial Regex Control();

    [GeneratedRegex("^(0|[1-9][0-9]*)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArrayIndex();

    /// <summary>The most the sealed string of a type may hold, in UTF-8 bytes.</summary>
    public static int SealedLimit(string type) => type is CliSecretTypes.Certificate or CliSecretTypes.File ? CliSecretConstants.MaxLargeBytes : CliSecretConstants.MaxValueBytes;

    // ---- canonical JSON (what JSON.stringify gives in Node)

    /// <summary>The canonical JSON of a value: keys in insertion order (an integer-like key first, as JavaScript orders them), no whitespace, non-ASCII kept.</summary>
    public static string Canonical(JsonNode? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    public static string Canonical(string text) => Canonical(JsonValue.Create(text));

    private static bool IsArrayIndex(string key) => key.Length <= 10 && ArrayIndex().IsMatch(key) && ulong.Parse(key, CultureInfo.InvariantCulture) < uint.MaxValue;

    private static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                var props = o.ToList();
                foreach (var p in props.Where(p => IsArrayIndex(p.Key)).OrderBy(p => ulong.Parse(p.Key, CultureInfo.InvariantCulture)).Concat(props.Where(p => !IsArrayIndex(p.Key))))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, p.Key);
                    sb.Append(':');
                    Write(sb, p.Value);
                }
                sb.Append('}');
                return;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, a[i]);
                }
                sb.Append(']');
                return;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String:
                        WriteString(sb, v.GetValue<string>());
                        return;
                    case JsonValueKind.True:
                        sb.Append("true");
                        return;
                    case JsonValueKind.False:
                        sb.Append("false");
                        return;
                    case JsonValueKind.Null:
                        sb.Append("null");
                        return;
                    default:
                        sb.Append(JsNumber(v.GetValue<double>()));
                        return;
                }
        }
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                    else if (char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>A number the way <c>Number.prototype.toString</c> prints it (no fraction for a whole number, an exponent only past 1e21 or under 1e-6).</summary>
    public static string JsNumber(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        if (d == 0) return "0";
        var sign = d < 0 ? "-" : "";
        d = Math.Abs(d);
        var r = d.ToString("E16", CultureInfo.InvariantCulture);
        // the shortest digits that read back as the same double
        var digits = "";
        var exp = 0;
        for (var precision = 0; precision <= 16; precision++)
        {
            var e = d.ToString("E" + precision, CultureInfo.InvariantCulture);
            if (double.Parse(e, CultureInfo.InvariantCulture) == d)
            {
                r = e;
                break;
            }
        }
        var parts = r.Split('E');
        digits = parts[0].Replace(".", "").TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        exp = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var k = digits.Length;
        var n = exp + 1;
        string result;
        if (k <= n && n <= 21) result = digits + new string('0', n - k);
        else if (0 < n && n <= 21) result = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0) result = "0." + new string('0', -n) + digits;
        else
        {
            var e = n - 1;
            var expText = (e < 0 ? "-" : "+") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
            result = k == 1 ? digits + "e" + expText : digits[..1] + "." + digits[1..] + "e" + expText;
        }
        return sign + result;
    }

    // ---- fields

    private static bool IsString(JsonNode? n, out string s)
    {
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            s = v.GetValue<string>();
            return true;
        }
        s = "";
        return false;
    }

    private static string? Text(JsonObject o, string key) => o.TryGetPropertyValue(key, out var n) && IsString(n, out var s) ? s : null;

    private static JsonObject CopyOf(JsonObject? o)
    {
        var copy = new JsonObject();
        if (o != null) foreach (var (k, v) in o) copy[k] = v?.DeepClone();
        return copy;
    }

    /// <summary>
    /// Checks the fields of a secret of a type and makes what is sealed and what the record keeps in the clear. <paramref name="patch"/> is what the writer sends: with
    /// <paramref name="current"/> (the stored fields) it is an update: a field in the patch replaces (a new one is appended after the existing ones), JSON null removes one,
    /// a field left out keeps its value; a json document is replaced whole by <c>{ "$": document }</c>. Throws <see cref="CliSecretFieldsException"/> (the names of the
    /// fields, never a value) or <see cref="CliSecretTooLargeException"/>.
    /// </summary>
    public static SecretContent Build(string type, JsonObject patch, JsonObject? current = null)
    {
        var errors = new Dictionary<string, string>();
        string[]? allowed = type switch
        {
            CliSecretTypes.Login => LoginFields,
            CliSecretTypes.Certificate => CertificateFields,
            CliSecretTypes.File => FileFields,
            CliSecretTypes.Json => ["$"],
            CliSecretTypes.Text => ["value"],
            _ => null,
        };
        // Merge, in order: the existing fields, then the new ones
        var merged = CopyOf(current);
        foreach (var (key, value) in patch)
        {
            if (allowed != null && !allowed.Contains(key))
            {
                errors[key] = $"a {type} secret has no such field";
                continue;
            }
            if (type == CliSecretTypes.KeyValue && !KeyPattern().IsMatch(key))
            {
                errors[key] = "a key starts with a letter or _ and holds letters, digits and _ . - (at most 64 characters)";
                continue;
            }
            if (value == null && type != CliSecretTypes.Json) merged.Remove(key);
            else merged[key] = value?.DeepClone();
        }
        var fieldNames = new List<string>();
        CliSecretCertificateInfo? certificate = null;
        CliSecretFileInfo? file = null;
        var sealedText = "";

        if (type == CliSecretTypes.Text)
        {
            if (!merged.TryGetPropertyValue("value", out var v) || !IsString(v, out sealedText!)) errors["value"] = "must be text";
        }
        else if (type == CliSecretTypes.Json)
        {
            if (!merged.ContainsKey("$")) errors["$"] = "a JSON document is required";
            else
            {
                sealedText = Canonical(merged["$"]);
                fieldNames = merged["$"] is JsonObject doc ? [.. doc.Select(p => p.Key)] : [];
            }
        }
        else
        {
            foreach (var (key, value) in merged)
            {
                if (errors.ContainsKey(key)) continue;
                if (type is CliSecretTypes.Login or CliSecretTypes.KeyValue && !IsString(value, out _)) errors[key] = "must be text";
            }
            if (type == CliSecretTypes.Certificate) certificate = CheckCertificate(merged, errors);
            if (type == CliSecretTypes.File)
            {
                if (!merged.TryGetPropertyValue("content", out var content) || !IsString(content, out var contentText) || contentText == "") errors["content"] = "base64 content is required";
                else if (!Base64Pattern().IsMatch(contentText)) errors["content"] = "not valid base64";
                if (merged.TryGetPropertyValue("fileName", out var fileName) && !(IsString(fileName, out var fn) && fn != "" && fn.Length <= 255 && !fn.Contains('/') && !fn.Contains('\\') && !Control().IsMatch(fn)))
                    errors["fileName"] = "a file name has 1 to 255 characters, no / or \\ and no control characters";
                if (merged.TryGetPropertyValue("contentType", out var contentType) && !(IsString(contentType, out var ct) && ContentTypePattern().IsMatch(ct)))
                    errors["contentType"] = "must look like type/subtype";
                if (!errors.ContainsKey("fileName") && !merged.ContainsKey("fileName")) merged["fileName"] = "file";
                if (!errors.ContainsKey("contentType") && !merged.ContainsKey("contentType")) merged["contentType"] = "application/octet-stream";
            }
            var names = merged.Select(p => p.Key).ToList();
            if (type == CliSecretTypes.KeyValue && names.Count > MaxKeys) errors["fields"] = $"at most {MaxKeys} keys";
            if (names.Count == 0 && errors.Count == 0) errors["fields"] = "at least one field is required";
            fieldNames = names;
            if (errors.Count == 0)
            {
                sealedText = Canonical(merged);
                if (type == CliSecretTypes.File)
                    file = new CliSecretFileInfo(Text(merged, "fileName")!, Text(merged, "contentType")!, Convert.FromBase64String(Text(merged, "content")!).LongLength);
            }
        }
        if (errors.Count > 0) throw new CliSecretFieldsException(errors);
        if (Encoding.UTF8.GetByteCount(sealedText) > SealedLimit(type))
            throw new CliSecretTooLargeException($"a {type} secret is at most {SealedLimit(type) / 1024} KiB");
        return new SecretContent
        {
            Type = type,
            Fields = type == CliSecretTypes.Text ? new JsonObject { ["value"] = sealedText } : merged,
            Sealed = sealedText,
            FieldNames = fieldNames,
            Certificate = certificate,
            File = file,
        };
    }

    /// <summary>The fields object of a sealed string (<c>{ value }</c> for text, <c>{ $: document }</c> for json), or null when it does not parse.</summary>
    public static JsonObject? FieldsOfSealed(string type, string sealedText)
    {
        if (type == CliSecretTypes.Text) return new JsonObject { ["value"] = sealedText };
        try
        {
            var parsed = JsonNode.Parse(sealedText);
            if (type == CliSecretTypes.Json) return new JsonObject { ["$"] = parsed };
            return parsed as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text a reference gives: without a field the text, a login's password, else the sealed JSON; with a field, that field of a typed secret (a json secret follows a
    /// dot path). Null when there is no such field.
    /// </summary>
    public static string? Read(string type, string sealedText, string? field = null)
    {
        if (field == null)
        {
            if (type != CliSecretTypes.Login) return sealedText;
            var f = FieldsOfSealed(type, sealedText);
            return f != null && f.TryGetPropertyValue("password", out var password) && IsString(password, out var pw) ? pw : null;
        }
        if (field == "" || type == CliSecretTypes.Text) return null;
        var fields = FieldsOfSealed(type, sealedText);
        if (fields == null) return null;
        if (type != CliSecretTypes.Json)
            return fields.TryGetPropertyValue(field, out var value) && IsString(value, out var s) ? s : null;
        var node = fields["$"];
        foreach (var step in field.Split('.'))
        {
            if (step == "") return null;
            if (node is JsonArray array)
            {
                if (!ArrayIndex().IsMatch(step) || !int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= array.Count) return null;
                node = array[index];
            }
            else if (node is JsonObject obj && obj.TryGetPropertyValue(step, out var next)) node = next;
            else return null;
        }
        return IsString(node, out var text) ? text : Canonical(node);
    }

    // ---- certificates (the BCL)

    private static CliSecretCertificateInfo? CheckCertificate(JsonObject f, Dictionary<string, string> errors)
    {
        X509Certificate2? cert = null;
        if (!f.TryGetPropertyValue("certificate", out var c) || !IsString(c, out var certText) || certText == "") errors["certificate"] = "a PEM certificate is required";
        else
        {
            try { cert = X509Certificate2.CreateFromPem(certText); }
            catch (Exception e) when (e is CryptographicException or ArgumentException) { errors["certificate"] = "not a PEM certificate that can be read"; }
        }
        string? passphrase = null;
        if (f.TryGetPropertyValue("passphrase", out var p) && !IsString(p, out passphrase!)) errors["passphrase"] = "must be text";
        if (f.TryGetPropertyValue("privateKey", out var k))
        {
            if (!IsString(k, out var keyText)) errors["privateKey"] = "must be a PEM private key";
            else
            {
                var problem = CheckPrivateKey(keyText, passphrase, cert);
                if (problem != null) errors["privateKey"] = problem;
            }
        }
        if (f.TryGetPropertyValue("chain", out var chain))
        {
            if (!IsString(chain, out var chainText)) errors["chain"] = "must be PEM text";
            else
            {
                var blocks = PemCertificate().Matches(chainText);
                var good = blocks.Count > 0;
                foreach (Match block in blocks)
                {
                    try { using var _ = X509Certificate2.CreateFromPem(block.Value); }
                    catch (Exception e) when (e is CryptographicException or ArgumentException) { good = false; }
                }
                if (!good) errors["chain"] = "must hold PEM certificates that can be read";
            }
        }
        if (cert == null || errors.ContainsKey("certificate")) return null;
        using (cert) return InfoOf(cert);
    }

    private const string Unreadable = "not a PEM private key that can be read (an encrypted key needs its passphrase)";

    /// <summary>The problem with a private key (null: fine): unreadable, or not the key of the certificate.</summary>
    private static string? CheckPrivateKey(string pem, string? passphrase, X509Certificate2? cert)
    {
        if (!PemEncoding.TryFind(pem, out var fields)) return Unreadable;
        var label = pem[fields.Label];
        var encrypted = label == "ENCRYPTED PRIVATE KEY";
        if (encrypted && passphrase == null) return Unreadable;
        try
        {
            if (cert != null)
            {
                var algorithm = cert.PublicKey.Oid.Value;
                if (algorithm == "1.2.840.113549.1.1.1")
                {
                    using var rsa = RSA.Create();
                    if (encrypted) rsa.ImportFromEncryptedPem(pem, passphrase); else rsa.ImportFromPem(pem);
                    using var pub = cert.GetRSAPublicKey()!;
                    var a = rsa.ExportParameters(false);
                    var b = pub.ExportParameters(false);
                    return a.Modulus!.AsSpan().SequenceEqual(b.Modulus) && a.Exponent!.AsSpan().SequenceEqual(b.Exponent) ? null : "does not match the certificate";
                }
                if (algorithm == "1.2.840.10045.2.1")
                {
                    using var ec = ECDsa.Create();
                    if (encrypted) ec.ImportFromEncryptedPem(pem, passphrase); else ec.ImportFromPem(pem);
                    using var pub = cert.GetECDsaPublicKey()!;
                    var a = ec.ExportParameters(false);
                    var b = pub.ExportParameters(false);
                    return a.Q.X!.AsSpan().SequenceEqual(b.Q.X) && a.Q.Y!.AsSpan().SequenceEqual(b.Q.Y) ? null : "does not match the certificate";
                }
                return "does not match the certificate";
            }
            // No certificate to compare with: the key only has to open
            try
            {
                using var rsa = RSA.Create();
                if (encrypted) rsa.ImportFromEncryptedPem(pem, passphrase); else rsa.ImportFromPem(pem);
                return null;
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException)
            {
                using var ec = ECDsa.Create();
                if (encrypted) ec.ImportFromEncryptedPem(pem, passphrase); else ec.ImportFromPem(pem);
                return null;
            }
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or AsnContentException)
        {
            return Unreadable;
        }
    }

    private static CliSecretCertificateInfo InfoOf(X509Certificate2 cert) => new(
        Name(cert.SubjectName.RawData),
        Name(cert.IssuerName.RawData),
        Iso(cert.NotBefore),
        Iso(cert.NotAfter),
        string.Join(':', SHA256.HashData(cert.RawData).Select(b => b.ToString("X2", CultureInfo.InvariantCulture))));

    private static string Iso(DateTime local) => local.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, string> AttributeNames = new()
    {
        ["2.5.4.3"] = "CN", ["2.5.4.4"] = "SN", ["2.5.4.5"] = "serialNumber", ["2.5.4.6"] = "C", ["2.5.4.7"] = "L", ["2.5.4.8"] = "ST", ["2.5.4.9"] = "street",
        ["2.5.4.10"] = "O", ["2.5.4.11"] = "OU", ["2.5.4.12"] = "title", ["2.5.4.42"] = "GN", ["2.5.4.43"] = "initials", ["2.5.4.46"] = "dnQualifier",
        ["2.5.4.17"] = "postalCode", ["2.5.4.65"] = "pseudonym", ["1.2.840.113549.1.9.1"] = "emailAddress", ["0.9.2342.19200300.100.1.25"] = "DC",
        ["0.9.2342.19200300.100.1.1"] = "UID",
    };

    /// <summary>A distinguished name as <c>type=value</c> pairs in the order of the certificate, joined by <c>, </c> (what the other servers show).</summary>
    private static string Name(byte[] der)
    {
        var parts = new List<string>();
        var name = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
        while (name.HasData)
        {
            var set = name.ReadSetOf();
            while (set.HasData)
            {
                var pair = set.ReadSequence();
                var oid = pair.ReadObjectIdentifier();
                var tag = pair.PeekTag();
                string value;
                if (tag.TagValue == (int)UniversalTagNumber.BMPString) value = pair.ReadCharacterString(UniversalTagNumber.BMPString);
                else if (tag.TagValue == (int)UniversalTagNumber.UTF8String) value = pair.ReadCharacterString(UniversalTagNumber.UTF8String);
                else if (tag.TagValue == (int)UniversalTagNumber.PrintableString) value = pair.ReadCharacterString(UniversalTagNumber.PrintableString);
                else if (tag.TagValue == (int)UniversalTagNumber.IA5String) value = pair.ReadCharacterString(UniversalTagNumber.IA5String);
                else if (tag.TagValue == (int)UniversalTagNumber.T61String) value = pair.ReadCharacterString(UniversalTagNumber.T61String);
                else value = Encoding.UTF8.GetString(pair.ReadEncodedValue().Span);
                parts.Add($"{(AttributeNames.TryGetValue(oid, out var short_) ? short_ : oid)}={value}");
            }
        }
        return string.Join(", ", parts);
    }
}

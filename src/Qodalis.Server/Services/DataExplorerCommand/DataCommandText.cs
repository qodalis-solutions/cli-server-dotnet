using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Services;

/// <summary>Terminal safety of the <c>data</c> command: what a database sends never reaches a terminal as a control sequence.</summary>
internal static partial class DataCommandText
{
    /// <summary>Controls (except tab and line feed), DEL, the C1 range, line and paragraph separators and the bidirectional overrides.</summary>
    [GeneratedRegex(@"[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u2028\u2029\u202a-\u202e\u2066-\u2069]")]
    private static partial Regex Unsafe();

    /// <summary>What JSON leaves as it is but a terminal could act on.</summary>
    [GeneratedRegex(@"[\u007f-\u009f\u2028\u2029\u202a-\u202e\u2066-\u2069]")]
    private static partial Regex JsonUnsafe();

    private static string Spelled(char c) => c <= 0xff ? $"\\x{(int)c:x2}" : $"\\u{(int)c:x4}";

    /// <summary>Text of a database (or of an error) for a terminal: control sequences are spelled out, never sent. Line feeds and tabs stay.</summary>
    public static string Safe(string text) => Unsafe().Replace(text.Replace("\r\n", "\n").Replace('\r', '\n'), m => Spelled(m.Value[0]));

    /// <summary>A table cell: one line, so a line feed and a tab are spelled out as well.</summary>
    public static string Cell(string text) => Safe(text).Replace("\n", "\\n").Replace("\t", "\\t");

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The JSON of an answer as text, pretty printed: a character a terminal could act on (C1 controls, separators, bidirectional
    /// overrides) that the serializer leaves as it is becomes its <c>\uNNNN</c> escape, which is the same JSON string.
    /// </summary>
    public static string Json(JsonNode? value) =>
        JsonUnsafe().Replace(value == null ? "null" : value.ToJsonString(Pretty), m => $"\\u{(int)m.Value[0]:x4}");
}

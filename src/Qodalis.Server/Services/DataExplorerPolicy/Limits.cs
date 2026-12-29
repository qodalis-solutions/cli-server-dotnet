using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>
/// The source options that keep data from leaking (spec: web-cli
/// <c>docs/superpowers/specs/2026-11-12-data-explorer-hardening-design.md</c>): the length bound, permissions and the
/// messages the checks share.
/// </summary>
internal static class Limits
{
    /// <summary>
    /// The longest query text the policy reads, in characters. Far above anything written by hand; a longer text is
    /// refused outright, so no check can be driven with megabytes.
    /// </summary>
    internal const int MaxQueryLength = 100000;

    /// <summary>
    /// Why a query text is refused for its length, or <c>null</c>: "The query is longer than 100,000 characters". The
    /// executor calls it before anything else; every check also answers with it (or with the safe value of its kind:
    /// <c>SplitSqlStatements</c> returns the text as one statement, <c>StatementKind</c> says other-write,
    /// <c>WriteEstimateQuery</c> says null) for a longer text.
    /// </summary>
    internal static string? QueryLengthError(string? query) =>
        query is not null && query.Length > MaxQueryLength ? "The query is longer than 100,000 characters" : null;

    /// <summary>Whether the text is over <see cref="MaxQueryLength"/>.</summary>
    internal static bool QueryTooLong(string? query) => query is not null && query.Length > MaxQueryLength;

    /// <summary>Whether a source only reads (<c>ReadOnly</c> defaults to true).</summary>
    internal static bool IsReadOnly(DataExplorerProviderOptions options) => options.ReadOnly;

    /// <summary>The permissions of <paramref name="permissions"/> the caller lacks (none on an open server).</summary>
    internal static List<string> MissingPermissions(IReadOnlyCollection<string>? permissions, DataExplorerCaller? caller)
    {
        if (permissions == null || permissions.Count == 0 || caller?.HasPermission == null) return [];
        return permissions.Where(p => !caller.HasPermission(p)).ToList();
    }

    /// <summary>Whether the caller may use the source.</summary>
    internal static bool CanUseSource(DataExplorerProviderOptions options, DataExplorerCaller? caller) =>
        MissingPermissions(options.RequiredPermissions, caller).Count == 0;

    /// <summary>Whether the caller may export results of the source (advisory).</summary>
    internal static bool CanExport(DataExplorerProviderOptions options, DataExplorerCaller? caller) =>
        MissingPermissions(options.ExportPermissions, caller).Count == 0;

    internal const string UnicodeIdentifierMessage = "This source masks columns: write names without Unicode escapes (U&\"...\")";

    internal static string MaskedColumnMessage(string name) => $"Masked column '{name}' can only be selected by its own name";

    internal static string WholeRowMessage(string name) => $"'{name}' is a whole row and this source masks columns: select its columns by name";

    /// <summary><c>\uXXXX</c> escapes decoded, as the driver reads them (<c>"$out"</c> is <c>$out</c>).</summary>
    internal static string DecodeJsonEscapes(string text)
    {
        var at = text.IndexOf("\\u", StringComparison.Ordinal);
        if (at < 0) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 5 < text.Length + 0 && text[i + 1] == 'u' && IsHex4(text, i + 2))
            {
                sb.Append((char)Convert.ToInt32(text.Substring(i + 2, 4), 16));
                i += 6;
            }
            else
            {
                sb.Append(text[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    private static bool IsHex4(string text, int at)
    {
        if (at + 4 > text.Length) return false;
        for (var i = at; i < at + 4; i++)
        {
            var c = text[i];
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return false;
        }
        return true;
    }

    /// <summary>The depth a parsed value may nest to when it is walked for masked fields (deeper is refused, never walked).</summary>
    internal const int MaxMaskWalkDepth = 200;

    internal static string MaskedRefusal(string what) => $"This source masks columns: {what} is not allowed";
}

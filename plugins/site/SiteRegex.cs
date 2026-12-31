namespace Qodalis.Server.Plugin.Site;

/// <summary>The time a pattern applied to what a visitor or a caller sent may take: a pattern written without backtracking is far below it, and one that is not (or a mistake in a later edit) gives up instead of holding a request.</summary>
internal static class SiteRegex
{
    /// <summary>The match timeout of request-facing patterns.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
}

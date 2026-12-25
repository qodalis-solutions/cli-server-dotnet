using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// The paging rule of every list endpoint: <c>page</c> (at least 1) and <c>size</c> (1..100, default 20) answer <c>{ items, total }</c>;
/// anything else is a 400 <c>{ error, field }</c>. Without <c>page</c> a list keeps the answer it always had.
/// </summary>
public static class CliListPage
{
    public const int DefaultSize = 20;
    public const int MaxSize = 100;

    /// <summary>
    /// True when the request asks for a page (the <c>page</c> parameter is present): <paramref name="page"/> and <paramref name="size"/> are read.
    /// False otherwise; <paramref name="error"/> is then the 400 to return for an invalid value, or null when the list should answer as before.
    /// </summary>
    public static bool TryRead(IQueryCollection query, out int page, out int size, out IActionResult? error) => TryRead(query, out page, out size, out error, MaxSize);

    /// <summary><see cref="TryRead(IQueryCollection, out int, out int, out IActionResult?)"/> with another largest page size (the subscribers list takes up to 500).</summary>
    public static bool TryRead(IQueryCollection query, out int page, out int size, out IActionResult? error, int maxSize)
    {
        (page, size, error) = (1, DefaultSize, null);
        var hasPage = query.TryGetValue("page", out var rawPage) && rawPage.ToString().Length > 0;
        // a size is checked even without a page, so a typo does not pass silently
        if (query.TryGetValue("size", out var rawSize) && rawSize.ToString().Length > 0 && !(int.TryParse(rawSize.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out size) && size >= 1 && size <= maxSize))
        {
            (page, size) = (1, DefaultSize);
            error = Bad($"size must be a whole number from 1 to {maxSize}", "size");
            return false;
        }
        if (!hasPage) return false;
        if (!int.TryParse(rawPage.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out page) || page is < 1 or > 1_000_000)
        {
            (page, size) = (1, DefaultSize);
            error = Bad("page must be a whole number from 1 to 1000000", "page");
            return false;
        }
        return true;
    }

    /// <summary>The query of the request (empty when a controller is used without an HTTP context, as unit tests do).</summary>
    public static IQueryCollection QueryOf(ControllerBase controller) => controller.ControllerContext?.HttpContext?.Request.Query ?? QueryCollection.Empty;

    /// <summary>One page of an ordered list as <c>{ items, total }</c>.</summary>
    public static CliPagedResult<T> Of<T>(IReadOnlyList<T> all, int page, int size) =>
        new([.. all.Skip((page - 1) * size).Take(size)], all.Count);

    /// <summary>Case-insensitive text filter: true when <paramref name="q"/> is empty or any value contains it.</summary>
    public static bool Matches(string? q, params string?[] values) =>
        string.IsNullOrWhiteSpace(q) || values.Any(v => v != null && v.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The sort key of a name: lower-cased, compared by ordinal, so every server orders the same ("order_items" before "orders").</summary>
    public static string Key(string? name) => (name ?? "").ToLowerInvariant();

    private static IActionResult Bad(string error, string field) => new BadRequestObjectResult(new { error, field });
}

/// <summary>The answer of a paged list.</summary>
public sealed record CliPagedResult<T>(IReadOnlyList<T> Items, int Total);

namespace Qodalis.Server.Plugin.Ai;

/// <summary>Cutting a long text in the middle (spec section 4.3: 20000 characters to the model, 1 MiB stored, 4000 in an event). Characters are UTF-16 units, as in Node.</summary>
public static class AiTruncate
{
    private static string CutLine(int cut) => $"\n[... {cut} characters cut ...]\n";

    /// <summary>
    /// A text of at most <paramref name="limit"/> characters is returned as it is. A longer one keeps its first and last parts with a line between them that says how many
    /// characters were cut; the result is exactly <paramref name="limit"/> long (the first part is one longer than the last when the room is odd).
    /// </summary>
    public static (string Text, bool Truncated) Middle(string text, int limit)
    {
        if (text.Length <= limit) return (text, false);
        // The line holds the number it reports, so its size is found by settling the number
        var cut = text.Length - limit;
        for (var i = 0; i < 4; i++) cut = text.Length - Math.Max(0, limit - CutLine(cut).Length);
        var kept = Math.Max(0, limit - CutLine(cut).Length);
        var head = (kept + 1) / 2;
        var tail = kept - head;
        return (text[..head] + CutLine(text.Length - kept) + (tail > 0 ? text[(text.Length - tail)..] : ""), true);
    }
}

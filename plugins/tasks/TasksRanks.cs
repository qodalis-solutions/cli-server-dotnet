using System.Numerics;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>The error of a rank that is malformed or a pair that is not in order.</summary>
public sealed class TasksRankException(string message) : Exception(message);

/// <summary>
/// Ranks: fractional indexes that order the tasks of a status column. A rank is a non-empty text of base-62 digits (<c>0-9A-Za-z</c>, in ASCII order, so
/// an ordinal comparison orders them) read as the fraction <c>0.d1d2d3...</c>; it never ends in <c>0</c>. <see cref="Between"/> makes a rank strictly between
/// two others, so a move writes one row. Everything here is deterministic, so the ports match byte for byte (the shared vectors judge them).
/// </summary>
public static class TasksRanks
{
    public const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private const int Base = 62;

    /// <summary>A rank longer than this makes the column renumber (section 4).</summary>
    public const int MaxLength = 64;

    private static int Digit(char c) => Digits.IndexOf(c);

    private static char Middle => Digits[Base / 2];

    /// <summary>True for a well-formed rank: base-62 digits, not empty, not ending in <c>0</c>.</summary>
    public static bool IsRank(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.EndsWith('0')) return false;
        foreach (var c in value) if (Digit(c) < 0) return false;
        return true;
    }

    /// <summary>Text comparison by code unit: the order of the ranks (and of a binary collation in a database).</summary>
    public static int Compare(string a, string b) => Math.Sign(string.CompareOrdinal(a, b));

    /// <summary>The order of a column: by rank, ties by id (both ordinal).</summary>
    public static int CompareByRankThenId(string rankA, string idA, string rankB, string idB)
    {
        var c = string.CompareOrdinal(rankA, rankB);
        return c != 0 ? Math.Sign(c) : Math.Sign(string.CompareOrdinal(idA, idB));
    }

    /// <summary>A rank strictly between <paramref name="a"/> and <paramref name="b"/>; a null: before everything, b null: after everything; both null: the middle.</summary>
    public static string Between(string? a, string? b)
    {
        if (a != null && !IsRank(a)) throw new TasksRankException($"not a rank: {a}");
        if (b != null && !IsRank(b)) throw new TasksRankException($"not a rank: {b}");
        if (a != null && b != null && string.CompareOrdinal(a, b) >= 0) throw new TasksRankException($"{a} is not below {b}");
        if (a == null && b == null) return Middle.ToString();
        if (a == null) return Before(b!);
        if (b == null) return After(a);
        return Midpoint(a, b);
    }

    /// <summary>The next rank after the last one (null: the first of a column).</summary>
    public static string After(string? a)
    {
        if (a == null) return Middle.ToString();
        if (!IsRank(a)) throw new TasksRankException($"not a rank: {a}");
        return AfterCore(a);
    }

    private static string AfterCore(string a)
    {
        if (a.Length == 0) return Middle.ToString();
        var d = Digit(a[0]);
        if (d < Base - 1) return Digits[d + 1].ToString();
        return Digits[Base - 1] + AfterCore(a[1..]);
    }

    /// <summary>A rank below <paramref name="b"/> (the first of a column).</summary>
    public static string Before(string b)
    {
        if (!IsRank(b)) throw new TasksRankException($"not a rank: {b}");
        return BeforeCore(b);
    }

    private static string BeforeCore(string b)
    {
        var d = Digit(b[0]);
        if (d > 1) return Digits[d - 1].ToString();
        if (d == 1) return Digits[0].ToString() + Middle;
        return Digits[0] + BeforeCore(b[1..]);
    }

    private static string Slice(string s, int from) => from >= s.Length ? "" : s[from..];

    private static string Midpoint(string a, string? b)
    {
        if (b != null)
        {
            var n = 0;
            while (n < b.Length && (n < a.Length ? a[n] : Digits[0]) == b[n]) n++;
            if (n > 0) return b[..n] + Midpoint(Slice(a, n), Slice(b, n));
        }
        var da = a.Length > 0 ? Digit(a[0]) : 0;
        var db = b != null ? Digit(b[0]) : Base;
        if (db - da > 1) return Digits[(da + db + 1) / 2].ToString();
        if (b != null && b.Length > 1) return b[..1];
        return Digits[da] + Midpoint(Slice(a, 1), null);
    }

    /// <summary>True when a rank must trigger the renumbering of its column.</summary>
    public static bool NeedsRenumbering(string rank) => rank.Length > MaxLength;

    /// <summary>
    /// <paramref name="count"/> ranks in order, evenly spread over the range, with as many places as it takes to leave room for inserts between them (about
    /// three times the count). The renumbering of a column assigns these in the column's order.
    /// </summary>
    public static string[] Spread(int count)
    {
        if (count < 0) throw new TasksRankException("count must be a whole number");
        if (count == 0) return [];
        var places = 1;
        BigInteger range = Base;
        var wanted = (BigInteger)(count + 1) * 3;
        while (range < wanted)
        {
            places++;
            range *= Base;
        }
        var step = range / (count + 1);
        var output = new string[count];
        for (var i = 1; i <= count; i++)
        {
            var v = step * i;
            var chars = new char[places];
            for (var p = places - 1; p >= 0; p--)
            {
                chars[p] = Digits[(int)(v % Base)];
                v /= Base;
            }
            output[i - 1] = new string(chars).TrimEnd('0');
        }
        return output;
    }
}

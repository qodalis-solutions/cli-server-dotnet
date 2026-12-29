namespace Qodalis.Server.Plugin.Identity;

/// <summary>The user name of a sign-up (contract 12.20, A6; the vectors of A10 are binding).</summary>
public static class IdentityNames
{
    /// <summary>
    /// A user name from a handle: lower-case, characters outside <c>[a-z0-9._-]</c> become <c>-</c>, leading characters that are not a
    /// letter or digit are dropped, at most 60 characters; <c>user</c> when nothing is left.
    /// </summary>
    public static string BaseName(string value)
    {
        var chars = value.ToLowerInvariant().Select(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-' ? c : '-').ToArray();
        var name = new string(chars.SkipWhile(c => !(c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))).ToArray());
        if (name.Length > 60) name = name[..60];
        return name.Length == 0 ? "user" : name;
    }

    /// <summary>The placeholder address of a sign-up without a usable verified email.</summary>
    public static string Placeholder(string name, string provider) => $"{name}@{provider}.users.invalid";

    /// <summary>The base of the name: the hook's name, else the login, else the verified email's local part, else <c>user</c> (blank values do not count).</summary>
    public static string Base(string? hookName, string? login, string? email)
    {
        static string? Some(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        var emailLocal = Some(email)?.Split('@')[0];
        return BaseName(Some(hookName) ?? Some(login) ?? Some(emailLocal) ?? "user");
    }

    /// <summary>The candidate <paramref name="n"/> (1-based): the base, then <c>&lt;base cut to fit 64&gt;-&lt;n&gt;</c>.</summary>
    public static string Candidate(string baseName, int n) => n == 1 ? baseName : $"{baseName[..Math.Min(baseName.Length, 64 - n.ToString().Length - 1)]}-{n}";

    /// <summary>The first of 50 candidates whose lower-case name and placeholder address are not taken (<paramref name="taken"/>: lower-case names and emails); null when none is free.</summary>
    public static string? Choose(string? hookName, string? login, string? email, string provider, ISet<string> taken)
    {
        var baseName = Base(hookName, login, email);
        for (var n = 1; n <= 50; n++)
        {
            var name = Candidate(baseName, n);
            if (taken.Contains(name.ToLowerInvariant()) || taken.Contains(Placeholder(name, provider).ToLowerInvariant())) continue;
            return name;
        }
        return null;
    }
}

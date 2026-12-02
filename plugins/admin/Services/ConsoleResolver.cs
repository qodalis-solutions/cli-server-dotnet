namespace Qodalis.Cli.Plugin.Admin.Services;

/// <summary>
/// Resolves the Qodalis Console's dist directory at runtime.
/// </summary>
public static class ConsoleResolver
{
    /// <summary>The Console's npm packages: the new name, then the old one.</summary>
    private static readonly string[] Packages = ["console", "cli-server-dashboard"];

    /// <summary>The Console repo's folder names: the new one, then the old one.</summary>
    private static readonly string[] Repos = ["qodalis-console", "cli-server-dashboard"];

    /// <summary>
    /// Resolves the Console's dist directory. Looks for:
    /// 1. The explicitly configured path (<see cref="AdminConfig.ConsolePath"/>)
    /// 2. <c>node_modules/@qodalis/console/dist</c>, then <c>node_modules/@qodalis/cli-server-dashboard/dist</c> (the npm
    ///    package installed nearby, under its new or old name)
    /// 3. The sibling repo's <c>dist</c>: <c>qodalis-console</c>, then <c>cli-server-dashboard</c> (walks up from the
    ///    content root)
    /// </summary>
    public static string? Resolve(string? explicitPath, string contentRootPath)
    {
        // 1. Explicit override
        if (!string.IsNullOrEmpty(explicitPath) && Directory.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        // 2. npm package — search upwards from content root for node_modules (max 5 levels)
        var current = contentRootPath;
        for (var depth = 0; current != null && depth < 5; depth++)
        {
            foreach (var package in Packages)
            {
                var candidate = Path.Combine(current, "node_modules", "@qodalis", package, "dist");
                if (Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            current = Path.GetDirectoryName(current);
        }

        // 3. Sibling repo — walk up from content root looking for <repo>/dist
        current = contentRootPath;
        for (var depth = 0; current != null && depth < 5; depth++)
        {
            var parent = Path.GetDirectoryName(current);
            if (parent != null)
            {
                foreach (var repo in Repos)
                {
                    var candidate = Path.Combine(parent, repo, "dist");
                    if (Directory.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            current = parent;
        }

        return null;
    }
}

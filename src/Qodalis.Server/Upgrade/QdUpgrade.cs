using System.Collections;

namespace Qodalis.Server.Upgrade;

/// <summary>The upgrade from a 3.0.0 install cannot continue (an old variable is set, or both an old and a new folder or table exist).</summary>
public sealed class QdUpgradeException(string message) : InvalidOperationException(message);

/// <summary>The outcome of <see cref="QdUpgrade.MoveDataFolder"/>.</summary>
public enum QdDataFolderMove
{
    /// <summary>The old folder was renamed to the new one.</summary>
    Moved,

    /// <summary>There is no old folder: nothing to do (the first start, or the folder was moved before).</summary>
    Absent,
}

/// <summary>
/// What the server does at its first start after the upgrade from 3.0.0, before anything reads the stores it touches (spec
/// 2026-12-29-qd-rename-design). Every step is idempotent and logs one line. The same steps, in the same order, as the Node and Python servers:
/// refuse an old configuration (<see cref="RefuseOldConfiguration"/>), move the data folder (<see cref="MoveDataFolder"/>), rename the tables and
/// the migration history (<c>QdEfStoreRenames</c>, the databases plugin), rewrite the stored official package names, rename the Redis config keys, and
/// reinstall the official plugins installed at run time.
/// </summary>
public static class QdUpgrade
{
    /// <summary>The data folder of 3.0.0 and earlier, next to <c>qd-data</c> (the default when no folder is configured).</summary>
    public const string PreviousDataFolderName = "qcli-data";

    /// <summary>
    /// Stops the start when an old <c>QCLI_*</c> variable is set: the message names each variable and its new name
    /// (<c>QCLI_SECRETS_KEY is no longer read; set QD_SECRETS_KEY</c>). Nothing is opened or created before this check.
    /// </summary>
    /// <param name="environment">The variables (name → value); null: the process's environment.</param>
    /// <exception cref="QdUpgradeException">One or more old variables are set.</exception>
    public static void RefuseOldConfiguration(IReadOnlyDictionary<string, string?>? environment = null)
    {
        environment ??= CurrentEnvironment();
        var found = OldVariables.SetIn(environment);
        if (found.Count == 0) return;
        throw new QdUpgradeException(string.Join("\n", found.Select(f => $"{f.Old} is no longer read; set {f.New}")));
    }

    /// <summary>
    /// Stops the start when the configuration (appsettings, environment, any source) has a <c>Qcli</c> section: <c>Qcli:Config</c>, <c>Qcli:Reports:Definitions</c> or any
    /// child. The message names the old section and the new <c>Qd:</c> one; a section that is ignored silently is what the upgrade must not do.
    /// </summary>
    /// <exception cref="QdUpgradeException">The configuration has a <c>Qcli</c> section.</exception>
    public static void RefuseOldSection(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var section = configuration.GetChildren().FirstOrDefault(c => string.Equals(c.Key, "Qcli", StringComparison.OrdinalIgnoreCase));
        if (section == null) return;
        var paths = new List<string>();
        void Walk(Microsoft.Extensions.Configuration.IConfigurationSection s)
        {
            var children = s.GetChildren().ToList();
            if (children.Count == 0) paths.Add(s.Path);
            foreach (var c in children) Walk(c);
        }
        Walk(section);
        throw new QdUpgradeException(string.Join("\n", (paths.Count == 0 ? ["Qcli"] : paths)
            .Select(p => $"the configuration section {p} is no longer read; use Qd{p["Qcli".Length..]}")));
    }

    private static Dictionary<string, string?> CurrentEnvironment()
    {
        var all = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) all[(string)e.Key] = e.Value as string;
        return all;
    }

    /// <summary>
    /// Renames <c>qcli-data</c> to <c>qd-data</c> next to <paramref name="resolvedDefault"/> when only the old folder exists. Called when the
    /// default data folder was used (no <c>DataDir</c> option, no <c>QD_DATA_DIR</c>): a configured folder is never touched. Both folders existing is
    /// an error naming both: the server never merges or picks.
    /// </summary>
    /// <param name="resolvedDefault">Where the default data folder resolves (<c>&lt;working directory&gt;/qd-data</c>).</param>
    /// <param name="log">Where the one line goes (default: the standard error).</param>
    public static QdDataFolderMove MoveDataFolder(string resolvedDefault, Action<string>? log = null)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(resolvedDefault.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        if (parent == null) return QdDataFolderMove.Absent;
        var previous = Path.Combine(parent, PreviousDataFolderName);
        if (!Directory.Exists(previous)) return QdDataFolderMove.Absent;
        if (Directory.Exists(resolvedDefault))
            throw new QdUpgradeException($"both {previous} and {resolvedDefault} exist: the server will not merge them. Move what you need from {previous} to {resolvedDefault} and remove {previous}");
        Directory.Move(previous, resolvedDefault);
        (log ?? (line => Console.Error.WriteLine(line)))($"[qd-upgrade] moved the data folder {previous} to {resolvedDefault}");
        return QdDataFolderMove.Moved;
    }
}

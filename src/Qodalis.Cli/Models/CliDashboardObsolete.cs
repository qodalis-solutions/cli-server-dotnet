using System.Diagnostics.CodeAnalysis;

namespace Qodalis.Cli.Models;

// The Qodalis Console's old names (spec 2026-12-02-qodalis-console-rename-design): kept as obsolete aliases that
// derive from, wrap or forward to the new types, with the same runtime values. Obsolete is a warning, never an error.

/// <summary>The old name of <see cref="CliConsoleExtension"/>: a Console extension (it derives from it).</summary>
[Obsolete("Use CliConsoleExtension.")]
public class CliDashboardExtension : CliConsoleExtension
{
    public CliDashboardExtension()
    {
    }

    [SetsRequiredMembers]
    private CliDashboardExtension(CliConsoleExtension valid)
    {
        Id = valid.Id;
        Title = valid.Title;
        Titles = valid.Titles;
        Icon = valid.Icon;
        Group = valid.Group;
        Order = valid.Order;
        Permission = valid.Permission;
        Entry = valid.Entry;
        Styles = valid.Styles;
        Version = valid.Version;
        Widgets = valid.Widgets;
        Search = valid.Search;
        Package = valid.Package;
    }

    /// <summary>See <see cref="CliConsoleExtension.Validate"/>; the copy keeps the old type.</summary>
    public new CliDashboardExtension Validate() => new(base.Validate());
}

/// <summary>
/// The old name of <see cref="CliConsoleExtensions"/>: it forwards to the host's Console extensions (resolved from the
/// services, the same list), or to a list of its own when constructed with extensions.
/// </summary>
[Obsolete("Use CliConsoleExtensions.")]
public class CliDashboardExtensions
{
    /// <summary>The Console extensions this forwards to.</summary>
    public CliConsoleExtensions Console { get; }

    public CliDashboardExtensions(IEnumerable<CliConsoleExtension> extensions) : this(new CliConsoleExtensions(extensions))
    {
    }

    public CliDashboardExtensions(CliConsoleExtensions console)
    {
        Console = console ?? throw new ArgumentNullException(nameof(console));
    }

    /// <inheritdoc cref="CliConsoleExtensions.All"/>
    public IReadOnlyList<CliConsoleExtension> All => Console.All;

    /// <inheritdoc cref="CliConsoleExtensions.Contains"/>
    public bool Contains(string id) => Console.Contains(id);

    /// <inheritdoc cref="CliConsoleExtensions.Add"/>
    public CliConsoleExtension Add(CliConsoleExtension extension) => Console.Add(extension);

    /// <inheritdoc cref="CliConsoleExtensions.Remove"/>
    public bool Remove(string id) => Console.Remove(id);
}

/// <summary>The old name of <see cref="CliConsoleModule"/> (it derives from it).</summary>
[Obsolete("Use CliConsoleModule.")]
public sealed class CliDashboardModule : CliConsoleModule
{
}

/// <summary>The old name of <see cref="CliConsoleModules"/>: the same modules (the same instances).</summary>
[Obsolete("Use CliConsoleModules.")]
public static class CliDashboardModules
{
    /// <inheritdoc cref="CliConsoleModules.Jobs"/>
    public static readonly CliConsoleModule Jobs = CliConsoleModules.Jobs;

    /// <inheritdoc cref="CliConsoleModules.Audit"/>
    public static readonly CliConsoleModule Audit = CliConsoleModules.Audit;

    /// <inheritdoc cref="CliConsoleModules.FileSystem"/>
    public static readonly CliConsoleModule FileSystem = CliConsoleModules.FileSystem;

    /// <inheritdoc cref="CliConsoleModules.DataExplorer"/>
    public static readonly CliConsoleModule DataExplorer = CliConsoleModules.DataExplorer;

    /// <inheritdoc cref="CliConsoleModules.Tokens"/>
    public static readonly CliConsoleModule Tokens = CliConsoleModules.Tokens;

    /// <inheritdoc cref="CliConsoleModules.Users"/>
    public static readonly CliConsoleModule Users = CliConsoleModules.Users;

    /// <inheritdoc cref="CliConsoleModules.Account"/>
    public static readonly CliConsoleModule Account = CliConsoleModules.Account;
}

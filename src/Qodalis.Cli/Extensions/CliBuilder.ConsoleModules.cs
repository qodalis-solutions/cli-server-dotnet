using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Qodalis.Cli.Models;

namespace Qodalis.Cli.Extensions;

public partial class CliBuilder
{
    /// <summary><c>/*! &lt;package&gt; &lt;version&gt; */</c>, the first line of a module's <c>extension.js</c> (the Console repo's module builds; any package name, so a build carrying <c>@qodalis/console-module-&lt;id&gt;</c> in an
    /// npm package of the old name is read as the new name).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, long Length, DateTimeOffset Modified), string> FileHashes = new();

    private static readonly Regex ModuleBanner = new(@"^/\*!\s+((?:@[a-z0-9-~][a-z0-9-._~]*/)?[a-z0-9-~][a-z0-9-._~]*)\s+(\S{1,50})\s+\*/", RegexOptions.CultureInvariant);

    /// <summary>
    /// The npm package and version of a module's build: the banner of its <c>extension.js</c>, else its
    /// <c>package.json</c> when its name is a Console module's (<c>console-module-</c>, or the old <c>cli-dashboard-</c>). Null
    /// when neither says.
    /// </summary>
    public static (string Package, string Version)? ConsoleModuleIdentity(IFileProvider files)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            var js = files.GetFileInfo("extension.js");
            if (js.Exists)
            {
                using var reader = new StreamReader(js.CreateReadStream());
                var head = new char[300];
                var read = reader.ReadBlock(head, 0, head.Length);
                var banner = ModuleBanner.Match(new string(head, 0, read));
                if (banner.Success) return (banner.Groups[1].Value, banner.Groups[2].Value);
            }
            var pkg = files.GetFileInfo("package.json");
            if (pkg.Exists)
            {
                using var stream = pkg.CreateReadStream();
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    && doc.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                    && IsConsoleModulePackageName(name.GetString()!))
                    return (name.GetString()!, version.GetString()!);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable: no identity
        }
        return null;
    }

    private readonly Dictionary<string, (CliConsoleModule Module, IFileProvider Files)> _consoleModules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IFileProvider?> _consoleModuleOverrides = new(StringComparer.Ordinal);
    // Every module a plugin added, with or without a build, so ConfigureConsoleModule can register one later
    private readonly Dictionary<string, CliConsoleModule> _consoleModuleDefinitions = new(StringComparer.Ordinal);
    private bool _consoleModuleFilter;

    /// <summary>
    /// Adds a Console module embedded in <paramref name="assembly"/> under <c>wwwroot/&lt;id&gt;</c> (or
    /// <c>wwwroot/&lt;build&gt;</c>, <see cref="CliConsoleModule.Build"/>; the plugin's
    /// build of <c>@qodalis/console-module-&lt;id&gt;</c>): serves its files at the module's prefix, outside the
    /// API and to anyone (the Console's <c>import()</c> sends no token; the page's API enforces access), and
    /// registers it as a Console extension. Does nothing when the assembly carries no build, when the CLI's routes
    /// are off, or when the module is already registered.
    /// </summary>
    public CliBuilder AddConsoleModule(CliConsoleModule module, Assembly assembly) =>
        AddConsoleModule(module, EmbeddedConsoleModule(assembly, module.BuildId));

    /// <summary>
    /// Adds a Console module from <paramref name="files"/> (<c>extension.js</c>, optional <c>extension.css</c>); see
    /// <see cref="AddConsoleModule(CliConsoleModule, Assembly)"/>. A null provider, or one without
    /// <c>extension.js</c>, leaves the page out.
    /// </summary>
    public CliBuilder AddConsoleModule(CliConsoleModule module, IFileProvider? files)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (!ServerOptions.CliRoutes || _consoleModules.ContainsKey(module.Id)) return this;
        _consoleModuleDefinitions.TryAdd(module.Id, module);
        if (_consoleModuleOverrides.TryGetValue(module.Id, out var chosen) || _consoleModuleOverrides.TryGetValue(module.BuildId, out chosen)) files = chosen;
        if (!HasModuleEntry(files)) return this;

        AddConsoleExtension(ConsoleModuleExtension(module, files!));
        Serve(module, files!);
        return this;
    }

    private void Serve(CliConsoleModule module, IFileProvider files)
    {
        _consoleModules[module.Id] = (module, files);
        if (_consoleModuleFilter) return;
        _consoleModuleFilter = true;
        Services.AddTransient<IStartupFilter>(_ => new ConsoleModulesStartupFilter(_consoleModules));
    }

    /// <summary>
    /// Serves another build of a Console module (<paramref name="files"/>), or leaves the page out (null). Works
    /// before or after the plugin adds the module (also when the plugin's package carries no build). Pages built from
    /// this module's build (<see cref="CliConsoleModule.Build"/>) follow it.
    /// </summary>
    public CliBuilder ConfigureConsoleModule(string id, IFileProvider? files)
    {
        _consoleModuleOverrides[id] = files;
        foreach (var module in _consoleModuleDefinitions.Values.Where(m => m.Id == id || (m.Build == id && !_consoleModuleOverrides.ContainsKey(m.Id))).ToList())
        {
            var index = _consoleModules.ContainsKey(module.Id) ? _consoleExtensions.FindIndex(e => e.Id == module.Id) : -1;
            _consoleModules.Remove(module.Id);
            if (index >= 0) _consoleExtensions.RemoveAt(index);
            if (!HasModuleEntry(files)) continue;

            _consoleExtensions.Insert(index >= 0 ? index : _consoleExtensions.Count, ConsoleModuleExtension(module, files!).Validate());
            Serve(module, files!);
        }
        return this;
    }

    /// <summary>The build embedded in <paramref name="assembly"/> under <c>wwwroot/&lt;id&gt;</c> (a module's build id), or null.</summary>
    public static IFileProvider? EmbeddedConsoleModule(Assembly assembly, string id)
    {
        try
        {
            var files = new ManifestEmbeddedFileProvider(assembly, $"wwwroot/{id}");
            return files.GetFileInfo("extension.js").Exists ? files : null;
        }
        catch (InvalidOperationException)
        {
            // No embedded files at all
            return null;
        }
    }

    /// <summary>
    /// The module's Console extension; the URLs carry the files' hash (<c>?v=</c>), so a new build loads at once. Its
    /// <c>package</c> and <c>version</c> come from the build (<see cref="ConsoleModuleIdentity"/>).
    /// </summary>
    public static CliConsoleExtension ConsoleModuleExtension(CliConsoleModule module, IFileProvider files)
    {
        string? Version(string file)
        {
            var info = files.GetFileInfo(file);
            if (!info.Exists) return null;
            using var stream = info.CreateReadStream();
            return Convert.ToHexStringLower(SHA256.HashData(stream))[..12];
        }

        var prefix = module.ResolvedPrefix;
        var css = Version("extension.css");
        var identity = ConsoleModuleIdentity(files);
        return new CliConsoleExtension
        {
            Package = identity?.Package,
            Version = identity?.Version,
            Id = module.Id,
            Title = module.Title,
            Titles = module.Titles,
            Icon = module.Icon,
            Group = module.Group,
            Order = module.Order,
            Permission = module.Permission,
            Widgets = module.Widgets,
            Search = module.Search,
            Entry = $"{prefix}/extension.js?v={Version("extension.js")}",
            Styles = css == null ? null : [$"{prefix}/extension.css?v={css}"],
        };
    }

    /// <summary>A Console module's npm package name: <c>console-module-</c> in it, or the old <c>cli-dashboard-</c>.</summary>
    private static bool IsConsoleModulePackageName(string name) =>
        name.Contains("console-module-", StringComparison.Ordinal) || name.Contains("cli-dashboard-", StringComparison.Ordinal);

    // ---- The old names (obsolete aliases forwarding to the new ones)

    /// <inheritdoc cref="ConsoleModuleIdentity"/>
    [Obsolete("Use CliBuilder.ConsoleModuleIdentity.")]
    public static (string Package, string Version)? DashboardModuleIdentity(IFileProvider files) => ConsoleModuleIdentity(files);

    /// <inheritdoc cref="AddConsoleModule(CliConsoleModule, Assembly)"/>
    [Obsolete("Use CliBuilder.AddConsoleModule.")]
    public CliBuilder AddDashboardModule(CliConsoleModule module, Assembly assembly) => AddConsoleModule(module, assembly);

    /// <inheritdoc cref="AddConsoleModule(CliConsoleModule, IFileProvider)"/>
    [Obsolete("Use CliBuilder.AddConsoleModule.")]
    public CliBuilder AddDashboardModule(CliConsoleModule module, IFileProvider? files) => AddConsoleModule(module, files);

    /// <inheritdoc cref="ConfigureConsoleModule"/>
    [Obsolete("Use CliBuilder.ConfigureConsoleModule.")]
    public CliBuilder ConfigureDashboardModule(string id, IFileProvider? files) => ConfigureConsoleModule(id, files);

    /// <inheritdoc cref="EmbeddedConsoleModule"/>
    [Obsolete("Use CliBuilder.EmbeddedConsoleModule.")]
    public static IFileProvider? EmbeddedDashboardModule(Assembly assembly, string id) => EmbeddedConsoleModule(assembly, id);

    /// <inheritdoc cref="ConsoleModuleExtension"/>
    [Obsolete("Use CliBuilder.ConsoleModuleExtension.")]
    public static CliConsoleExtension DashboardModuleExtension(CliConsoleModule module, IFileProvider files) => ConsoleModuleExtension(module, files);

    private static bool HasModuleEntry(IFileProvider? files) => files != null && files.GetFileInfo("extension.js").Exists;

    /// <summary>Serves every registered module's files at its prefix, before the rest of the pipeline (no auth).</summary>
    private sealed class ConsoleModulesStartupFilter(Dictionary<string, (CliConsoleModule Module, IFileProvider Files)> modules) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            foreach (var (module, files) in modules.Values)
            {
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = files,
                    RequestPath = module.ResolvedPrefix,
                    // Immutable only when v is the hash of the file this copy serves: during a rolling update one copy can get the URL of the new build and hold
                    // the old file, and that answer must not be kept for a year (contract 20.3)
                    OnPrepareResponse = context =>
                    {
                        var asked = context.Context.Request.Query["v"].ToString();
                        string? current = null;
                        if (asked.Length > 0)
                        {
                            // The hash of a file is kept with the file's size and time: reading and hashing a bundle on every request is a cost the first one pays
                            var stamp = (context.File.PhysicalPath ?? context.File.Name, context.File.Length, context.File.LastModified);
                            current = FileHashes.GetOrAdd(stamp, _ =>
                            {
                                using var stream = context.File.CreateReadStream();
                                return Convert.ToHexStringLower(SHA256.HashData(stream))[..12];
                            });
                        }
                        context.Context.Response.Headers.CacheControl = asked.Length > 0 && asked == current ? Qodalis.Cli.Abstractions.Http.CliCacheControl.Immutable : "no-cache";
                    },
                });
            }
            next(app);
        };
    }
}

#:package System.Reflection.MetadataLoadContext@10.0.0
// Prints every public/protected type and member name of the server assemblies, one per line, sorted.
// usage: dotnet run scripts/rename-qd/export-identifiers.cs -- <assembly-name-prefix> <dir-of-assemblies>...
using System.Reflection;
using System.Runtime.InteropServices;

var prefix = args[0];
var dirs = args.Skip(1).ToArray();
var files = dirs.SelectMany(d => Directory.GetFiles(d, prefix + "*.dll", SearchOption.TopDirectoryOnly)).GroupBy(Path.GetFileName).Select(g => g.First()).ToList();
var all = dirs.SelectMany(d => Directory.GetFiles(d, "*.dll")).Concat(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")).ToList();
var resolver = new PathAssemblyResolver(all);
using var mlc = new MetadataLoadContext(resolver);
var names = new SortedSet<string>(StringComparer.Ordinal);
foreach (var file in files)
{
    Assembly asm;
    try { asm = mlc.LoadFromAssemblyPath(file); } catch { continue; }
    Type[] types;
    try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
    foreach (var t in types)
    {
        if (!(t.IsPublic || t.IsNestedPublic || t.IsNestedFamily || t.IsNestedFamORAssem)) continue;
        var typeName = (t.FullName ?? t.Name).Replace('+', '.');
        names.Add($"T {typeName}");
        const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var m in t.GetMembers(f))
        {
            bool visible = m switch
            {
                MethodBase mb => mb.IsPublic || mb.IsFamily || mb.IsFamilyOrAssembly,
                FieldInfo fi => fi.IsPublic || fi.IsFamily || fi.IsFamilyOrAssembly,
                PropertyInfo pi => (pi.GetMethod?.IsPublic ?? false) || (pi.GetMethod?.IsFamily ?? false) || (pi.SetMethod?.IsPublic ?? false) || (pi.SetMethod?.IsFamily ?? false),
                EventInfo ei => ei.AddMethod?.IsPublic ?? false,
                _ => false,
            };
            if (!visible) continue;
            if (m is MethodBase mb2 && (mb2.IsSpecialName || mb2.IsConstructor)) continue;
            if (m is Type) continue;
            names.Add($"M {typeName}::{m.Name}");
        }
    }
}
foreach (var n in names) Console.WriteLine(n);

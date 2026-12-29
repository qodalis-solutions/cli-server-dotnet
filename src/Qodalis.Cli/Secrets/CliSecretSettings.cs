using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Config;

namespace Qodalis.Cli.Secrets;

/// <summary>
/// Keeps secret settings in the vault: a literal becomes the managed secret of its setting (owner none, managed), the config store keeps the reference;
/// <c>{ "secretRef": "name" }</c> points at a shared secret. Settings resolve through the unscoped service. Where the vault cannot take a value (a shared
/// settings store without a master key) the literal is stored as it always was.
/// </summary>
public sealed class CliConfigSecretResolver(CliSecrets secrets) : ICliConfigSecretResolver
{
    public string? Resolve(string stored, CliConfigSecretContext? setting = null)
    {
        if (setting?.Probe == true) return secrets.Resolve(stored);
        return secrets.Use(setting != null ? $"setting:{setting.Provider}/{setting.Section}/{setting.Key}" : "setting").Resolve(stored);
    }

    public string? Check(string reference, CliConfigContext? context = null)
    {
        // A setting may point at one field of a typed secret: `prod/db#password`
        var name = reference.Contains('#') ? reference[..reference.IndexOf('#')] : reference;
        var caller = context != null ? PersonOf(context) : null;
        return CliSecretReferenceRules.Problem(secrets, name, caller, n =>
        {
            var info = secrets.DescribeSync(n);
            if (info == null) return $"there is no secret {n}";
            if (info.Managed) return $"{n} is managed by the server and cannot be used by another setting";
            if (info.Owner != null) return $"{n} belongs to the plugin {info.Owner}";
            if (!info.Readable) return $"{n} cannot be read with this server's keys (it needs {info.Kid})";
            return null;
        });
    }

    /// <summary>The person who saves a setting, as the rules of the vault judge them (an administrator when they hold <c>secrets:admin</c>).</summary>
    private static CliSecretPerson PersonOf(CliConfigContext context)
    {
        var c = context.Caller;
        return new CliSecretPerson { UserId = c?.UserId, UserName = c?.UserName, Groups = c?.Groups, TokenId = c?.TokenId, Admin = context.HasPermission("secrets:admin") };
    }

    public async Task<JsonNode?> StoreAsync(string provider, string section, string key, JsonNode? value)
    {
        var managed = CliSecretSettings.ManagedName(provider, section, key);

        async Task DropManagedAsync()
        {
            if (secrets.DescribeSync(managed) != null) await secrets.DeleteAsync(managed);
        }

        if (value == null || value is JsonValue empty && empty.TryGetValue<string>(out var text) && text == "")
        {
            await DropManagedAsync();
            return value?.DeepClone();
        }
        if (CliConfigValues.IsSecretRef(value))
        {
            await DropManagedAsync();
            return JsonValue.Create(CliSecretReferences.Of(value["secretRef"]!.GetValue<string>()));
        }
        if (!secrets.Status().Writable) return value.DeepClone();
        try
        {
            await secrets.SetAsync(managed, value.GetValue<string>(),
                CliSecretSetOptions.OwnedBy(null, $"Setting {provider}.{section}.{key}", managed: true));
        }
        catch (CliSecretException e) when (e.Code == "invalid")
        {
            throw new CliConfigException(400, "validation failed", new Dictionary<string, string> { [key] = e.Message });
        }
        return JsonValue.Create(CliSecretReferences.Of(managed));
    }
}

/// <summary>The settings that refer to secrets: where a secret is used, which secret settings still hold plain text, moving them into the vault.</summary>
public static class CliSecretSettings
{
    /// <summary>The managed secret that holds the value of a secret setting: <c>config:&lt;provider&gt;:&lt;section&gt;:&lt;key&gt;</c>.</summary>
    public static string ManagedName(string provider, string section, string key) => $"config:{provider}:{section}:{key}";

    private static List<(CliStoredConfigProvider Provider, string Section, string Key, string Stored)> Stored(CliConfigRegistry registry)
    {
        var all = new List<(CliStoredConfigProvider, string, string, string)>();
        foreach (var provider in registry.Providers.OfType<CliStoredConfigProvider>())
            foreach (var (section, key, stored) in provider.StoredSecrets())
                all.Add((provider, section, key, stored));
        return all;
    }

    /// <summary>The settings whose store holds a reference to the secret.</summary>
    public static IReadOnlyList<CliSecretUse> SettingsUsing(CliConfigRegistry registry, string name)
    {
        return [.. Stored(registry).Where(s => CliSecretReferences.IsReference(s.Stored) && CliSecretReferences.NameOf(s.Stored) == name).Select(s => new CliSecretUse("setting", s.Provider.Id, s.Section, s.Key))];
    }

    /// <summary>Points the settings that refer to a renamed shared secret (<c>name</c> or <c>name#field</c>) at its new name; the result's undo puts the old references back.</summary>
    public static Func<IReadOnlyDictionary<string, string>, Task<CliSecretRewriteResult>> SettingsRenameRewriter(CliConfigRegistry registry) => async renames =>
    {
        await ReadyQuietly(registry);
        var done = new List<(CliStoredConfigProvider Provider, string Section, string Key, string Before)>();
        var context = new CliConfigContext(null, _ => true, "rename");
        static async Task Write(CliStoredConfigProvider provider, string section, string key, string reference, CliConfigContext context) =>
            await provider.UpdateAsync(section, new Dictionary<string, JsonNode?> { [key] = new JsonObject { ["secretRef"] = reference } }, null, context);
        async Task Undo()
        {
            for (var i = done.Count - 1; i >= 0; i--)
            {
                var d = done[i];
                try { await Write(d.Provider, d.Section, d.Key, CliSecretReferences.Parse(d.Before) is { } r ? r.Name + (r.Field != null ? "#" + r.Field : "") : d.Before, context); } catch { /* best effort */ }
            }
        }
        try
        {
            foreach (var s in Stored(registry))
            {
                if (!CliSecretReferences.IsReference(s.Stored)) continue;
                var parsed = CliSecretReferences.Parse(s.Stored)!;
                if (!renames.TryGetValue(parsed.Name, out var to)) continue;
                await Write(s.Provider, s.Section, s.Key, to + (parsed.Field != null ? "#" + parsed.Field : ""), context);
                done.Add((s.Provider, s.Section, s.Key, s.Stored));
            }
        }
        catch
        {
            await Undo();
            throw;
        }
        return new CliSecretRewriteResult(done.Count, "settings", Undo);
    };

    /// <summary>The secret settings that hold a literal (not a reference) in their store.</summary>
    public static async Task<IReadOnlyList<CliPlainTextSetting>> FindPlainTextSettingsAsync(CliConfigRegistry registry)
    {
        await ReadyQuietly(registry);
        return [.. Stored(registry).Where(s => !CliSecretReferences.IsReference(s.Stored)).Select(s => new CliPlainTextSetting(s.Provider.Id, s.Section, s.Key))];
    }

    /// <summary>Writes each plain-text secret setting again, which moves it into the vault (the rule of a new write); one that fails is counted and left as it is.</summary>
    public static async Task<(int Moved, int Failed)> MigratePlainTextSettingsAsync(CliConfigRegistry registry, CliSecrets secrets)
    {
        await ReadyQuietly(registry);
        var plain = Stored(registry).Where(s => !CliSecretReferences.IsReference(s.Stored)).ToList();
        if (plain.Count == 0) return (0, 0);
        if (!secrets.Status().Writable) return (0, plain.Count);
        int moved = 0, failed = 0;
        var context = new CliConfigContext(null, _ => true, "migrate");
        foreach (var s in plain)
        {
            try
            {
                await s.Provider.UpdateAsync(s.Section, new Dictionary<string, JsonNode?> { [s.Key] = JsonValue.Create(s.Stored) }, null, context);
                moved++;
            }
            catch
            {
                failed++;
            }
        }
        return (moved, failed);
    }

    private static async Task ReadyQuietly(CliConfigRegistry registry)
    {
        try { await registry.ReadyAsync(); }
        catch { /* a store that cannot be read has nothing to list */ }
    }
}

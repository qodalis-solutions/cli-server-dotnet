using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Qodalis.Cli.Plugin.Reports;

public sealed partial class ReportsService
{
    public const string FilesPrefix = "/api/qcli/reports/files";

    private static readonly Dictionary<string, string> ContentTypes = new()
    {
        ["csv"] = "text/csv; charset=utf-8",
        ["zip"] = "application/zip",
        ["json"] = "application/json; charset=utf-8",
        ["html"] = "text/html; charset=utf-8",
        ["svg"] = "image/svg+xml; charset=utf-8",
        ["xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ["pdf"] = "application/pdf",
        ["png"] = "image/png",
    };

    public static string ContentTypeOfFile(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 && ContentTypes.TryGetValue(name[(dot + 1)..].ToLowerInvariant(), out var t) ? t : "application/octet-stream";
    }

    private string FilesDir => string.IsNullOrEmpty(_options.FilesDir) ? Path.Combine(_options.DataDir ?? Path.Combine(AppContext.BaseDirectory, "data"), "reports", "files") : _options.FilesDir;

    private string FileDir(string runId) => Path.Combine(FilesDir, runId);

    private async Task WriteFileAsync(string runId, string name, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(FileDir(runId));
        await File.WriteAllBytesAsync(Path.Combine(FileDir(runId), name), bytes, ct);
    }

    private async Task<byte[]?> ReadFileAsync(string runId, string name, CancellationToken ct)
    {
        if (!SafeId.IsMatch(name) || name.StartsWith('.') || !SafeId.IsMatch(runId)) return null;
        try
        {
            return await File.ReadAllBytesAsync(Path.Combine(FileDir(runId), name), ct);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void RemoveRunFiles(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (!SafeId.IsMatch(id)) continue;
            try
            {
                Directory.Delete(FileDir(id), true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string PartOf(ReportExportOptions o)
    {
        var part = o.Dataset ?? o.Block;
        return part != null && SafeId.IsMatch(part) ? part : "";
    }

    /// <summary>Makes the file of a format for a run; with <paramref name="persist"/> it is kept next to the run (<c>files</c>).</summary>
    private async Task<ExportedFile> MakeFileAsync(ReportRun run, ReportDefinition def, string format, ReportExportOptions options, bool persist, CancellationToken ct)
    {
        if (!_exporters.TryGetValue(format, out var exporter)) throw ReportException.Of("format_unavailable", $"the format \"{format}\" is not available", ("format", format));
        var bytes = await exporter.ExportAsync(run, def, options, ct);
        var d = exporter.Describe(run, options) ?? (exporter.ContentType, exporter.Extension);
        var name = ReportsExport.FileName(run, d.Item2, PartOf(options));
        if (persist)
        {
            await WriteFileAsync(run.Id, name, bytes, ct);
            run.Files = [.. run.Files.Where(f => f.Name != name), new ReportFile { Format = format, Name = name, Size = bytes.Length, CreatedAt = Iso(Now) }];
            await Store.UpdateRunAsync(run.Id, run.Files, null, ct);
        }
        return new ExportedFile(name, d.Item1, bytes, run);
    }

    /// <summary><c>GET /reports/{id}/export</c>: runs the report (stored with its rows and the file, trigger <c>export</c>) and answers the file.</summary>
    public async Task<ExportedFile> ExportReportAsync(string id, string? format, IReadOnlyDictionary<string, object?> parameters, string? timeZone, ReportExportOptions options, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(id, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        format ??= "";
        if (!_exporters.ContainsKey(format)) throw ReportException.Of("format_unavailable", $"the format \"{format}\" is not available", ("format", format));
        var run = await ExecuteAsync(def, parameters, timeZone ?? "UTC", caller, new ExecuteOptions("export", true, true), ct);
        var file = await MakeFileAsync(run, def, format, options, true, ct);
        await AuditAsync("reports.export", caller, $"reports:report/{id}", $"Report exported as {format}", new() { ["format"] = format, ["runId"] = run.Id });
        return file;
    }

    /// <summary>Exports a stored run whose rows were kept; the file is made once and cached with the run.</summary>
    public async Task<ExportedFile> ExportStoredRunAsync(string reportId, string runId, string? format, ReportExportOptions options, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        var stored = await RequireStoredRunAsync(reportId, runId, ct);
        format ??= "";
        if (!_exporters.TryGetValue(format, out var exporter))
        {
            // A format only a worker has: serve the file the worker already made for this run
            var made = CachedFileOf(stored, format, options);
            var bytes = made != null ? await ReadFileAsync(stored.Id, made.Name, ct) : null;
            if (made != null && bytes != null) return new ExportedFile(made.Name, ContentTypeOfFile(made.Name), bytes, stored.ToRun());
            throw ReportException.Of("format_unavailable", $"the format \"{format}\" is not available", ("format", format));
        }
        var run = stored.ToRun();
        var d = exporter.Describe(run, options) ?? (exporter.ContentType, exporter.Extension);
        var cachedName = ReportsExport.FileName(run, d.Item2, PartOf(options));
        var cached = await ReadFileAsync(run.Id, cachedName, ct);
        if (cached != null && run.Files.Any(f => f.Name == cachedName)) return new ExportedFile(cachedName, d.Item1, cached, run);
        if (run.RowsKept != true) throw ReportException.Of("not_found", "the rows of this run were not kept, so it cannot be exported; run the report again");
        var file = await MakeFileAsync(run, def, format, options, true, ct);
        await AuditAsync("reports.export", caller, $"reports:report/{reportId}", $"Run exported as {format}", new() { ["format"] = format, ["runId"] = runId });
        return file;
    }

    // ------------------------------------------------------------ signed links

    /// <summary>The key of the signed links' secret in a shared store.</summary>
    public const string LinkSecretKey = "reports.linkSecret";

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private string? _generatedSecret;

    /// <summary>Resolves the link secret at startup (the shared store's row is created or read) so nothing signs with another key.</summary>
    internal void ResolveLinkSecret() => _ = LinkSecret;

    /// <summary>The key of the signed links: the setting, else the one in the shared (database) store under <c>reports.linkSecret</c>, else one generated once and kept in the plugin's state directory (random for this process without one).</summary>
    private string LinkSecret
    {
        get
        {
            if (!string.IsNullOrEmpty(_options.LinkSecret)) return _options.LinkSecret;
            lock (_jobsGate)
            {
                if (_generatedSecret != null) return _generatedSecret;
                var path = _options.StateDir == null ? null : Path.Combine(_options.StateDir, "link-secret");
                string? saved = null;
                try
                {
                    if (path != null && File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } text) saved = text;
                }
                catch (IOException)
                {
                }
                // a store shared between processes (a database) keeps the secret, so an API and a worker agree; a file of an earlier release seeds it
                try
                {
                    var shared = Store.EnsureSharedSettingAsync(LinkSecretKey, saved ?? NewSecret()).GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(shared)) return _generatedSecret = shared;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Warn("the link secret could not be read from the reports store: links are signed with a key of this process", ex);
                    return _generatedSecret = saved ?? NewSecret();
                }
                if (saved != null) return _generatedSecret = saved;
                var secret = NewSecret();
                if (path != null)
                {
                    try
                    {
                        Directory.CreateDirectory(_options.StateDir!);
                        File.WriteAllText(path, secret);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Warn("the link secret could not be kept: links stop working at a restart", ex);
                    }
                }
                else WarnOnce("secret", "no link secret is set: signed links stop working at a restart");
                return _generatedSecret = secret;
            }
        }
    }

    private string Sign(string payload) => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(LinkSecret), Encoding.UTF8.GetBytes(payload)));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string s)
    {
        try
        {
            var t = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public string MakeToken(string runId, string format, long expiresAtSeconds)
    {
        var payload = Base64Url(Encoding.UTF8.GetBytes($"{runId}.{format}.{expiresAtSeconds}"));
        return $"{payload}.{Sign(payload)}";
    }

    /// <summary><c>POST /reports/{id}/runs/{runId}/link</c>: a signed link to the run's file in <paramref name="format"/> (made when missing and the rows were kept).</summary>
    public async Task<ReportLink> CreateLinkAsync(string reportId, string runId, string? format, double? expiresInHours, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        var stored = await RequireStoredRunAsync(reportId, runId, ct);
        format ??= "";
        var file = await FileOfRunAsync(stored, def, format, ct);
        var maxHours = Settings.RunRetentionDays * 24;
        var hours = expiresInHours ?? Math.Min(24, maxHours);
        if (!double.IsFinite(hours) || hours <= 0 || hours > maxHours) throw ReportException.Of("invalid_parameter", $"expiresInHours is from 1 to {maxHours}", ("parameter", "expiresInHours"));
        var expiry = (long)Math.Floor(Now.ToUnixTimeMilliseconds() / 1000.0 + hours * 3600);
        var token = MakeToken(runId, format, expiry);
        var expiresAt = Js.IsoDate(expiry * 1000);
        await AuditAsync("reports.link.create", caller, $"reports:report/{reportId}", $"Download link made for {file.Name}", new() { ["runId"] = runId, ["format"] = format, ["expiresAt"] = expiresAt });
        return new ReportLink(LinkUrl(token), token, expiresAt, file.Name);
    }

    /// <summary>The link's base: <c>PublicBaseUrl</c>, else the origin of the request being handled (API, terminal, MCP); empty outside a request.</summary>
    private string LinkBase()
    {
        var configured = _options.PublicBaseUrl;
        if (!string.IsNullOrEmpty(configured)) return configured.TrimEnd('/');
        var request = (_services.GetService(typeof(IHttpContextAccessor)) as IHttpContextAccessor)?.HttpContext?.Request;
        if (request == null || !request.Host.HasValue) return "";
        var port = request.Host.Port;
        var defaultPort = request.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        var host = port == null || port == defaultPort ? request.Host.Host : request.Host.Value;
        return $"{request.Scheme}://{host}";
    }

    public bool CanLink => LinkBase().Length > 0;

    public string LinkUrl(string token) => $"{LinkBase()}{FilesPrefix}/{token}";

    private async Task<(string Name, byte[] Bytes)> FileOfRunAsync(StoredRun stored, ReportDefinition def, string format, CancellationToken ct)
    {
        var existing = stored.Files.FirstOrDefault(f => f.Format == format);
        if (existing != null)
        {
            var bytes = await ReadFileAsync(stored.Id, existing.Name, ct);
            if (bytes != null) return (existing.Name, bytes);
        }
        if (!_exporters.ContainsKey(format)) throw ReportException.Of("format_unavailable", $"the format \"{format}\" is not available", ("format", format));
        if (stored.Data == null) throw ReportException.Of("not_found", "the rows of this run were not kept, so no file can be made; run the report again");
        var file = await MakeFileAsync(stored.ToRun(), def, format, new ReportExportOptions(), true, ct);
        return (file.Name, file.Bytes);
    }

    /// <summary>Verifies a token of <c>GET /api/qcli/reports/files/{token}</c> and returns the file.</summary>
    public async Task<ExportedFile> FileByTokenAsync(string token, CancellationToken ct = default)
    {
        static ReportException Bad() => ReportException.Of("not_found", "this link is not valid");
        var parts = (token ?? "").Split('.');
        if (parts.Length != 2) throw Bad();
        var expected = Encoding.UTF8.GetBytes(Sign(parts[0]));
        var given = Encoding.UTF8.GetBytes(parts[1]);
        if (expected.Length != given.Length || !CryptographicOperations.FixedTimeEquals(expected, given)) throw Bad();
        var payload = FromBase64Url(parts[0]);
        if (payload == null) throw Bad();
        var fields = Encoding.UTF8.GetString(payload).Split('.');
        if (fields.Length != 3 || fields[0] == "" || fields[1] == "" || !long.TryParse(fields[2], out var expiry) || expiry < 0 || !SafeId.IsMatch(fields[0])) throw Bad();
        if (expiry * 1000 < Now.ToUnixTimeMilliseconds()) throw new ReportException(410, "link_expired", "this link has expired");
        var stored = await Store.GetRunAsync(fields[0], ct);
        var def = stored != null ? await FindDefinitionAsync(stored.ReportId, ct) : null;
        if (stored == null || def == null) throw Bad();
        var file = await FileOfRunAsync(stored, def, fields[1], ct);
        return new ExportedFile(file.Name, ContentTypeOfFile(file.Name), file.Bytes, stored.ToRun());
    }
}

/// <summary>A signed download link.</summary>
public sealed record ReportLink(string Url, string Token, string ExpiresAt, string Name);

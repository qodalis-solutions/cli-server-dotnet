namespace Qodalis.Server.Mcp;

/// <summary>
/// Options of the MCP endpoint (<c>POST /api/qd/mcp</c>), enabled with <c>QdBuilder.AddMcp()</c>.
/// The endpoint exposes the registered CLI commands as MCP tools to AI clients (Claude Code,
/// Claude Desktop, Cursor, …) with the same permissions as a CLI user.
/// </summary>
public sealed class McpOptions
{
    /// <summary>Enables the endpoint. Defaults to <c>true</c> once the options are given.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Allow-list of tool names (a trailing <c>*</c> matches a prefix, e.g. <c>weather_*</c>).
    /// <c>null</c> or empty = every tool.
    /// </summary>
    public List<string>? Tools { get; set; }

    /// <summary>Deny-list of tool names, same syntax as <see cref="Tools"/>, applied after it.</summary>
    public List<string>? Exclude { get; set; }

    /// <summary>
    /// Static bearer token required by the endpoint when the server has no authentication provider
    /// (e.g. no users plugin). Ignored when the server is protected: sessions and API tokens are used then.
    /// When neither applies the endpoint is as open as <c>/execute</c>.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>Optional instructions returned by <c>initialize</c>.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Only tools annotated <c>readOnlyHint: true</c> are listed and callable (e.g. <c>config_get</c>, not
    /// <c>config_set</c>), the server-side counterpart of the MCP client's <c>QD_READ_ONLY</c>. Default false.
    /// Changeable at runtime through the <c>mcp</c> config provider, like <see cref="Tools"/>, <see cref="Exclude"/>
    /// and <see cref="Instructions"/>.
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// Lists and runs the <c>shell_*</c> tools (a command without a terminal) on the endpoint. Default false: the shell stays out of MCP
    /// clients unless the host opts in, in read-only mode too. The tool service (the AI assistant) has the tools either way.
    /// </summary>
    public bool Shell { get; set; }
}

namespace Qodalis.Server.Abstractions;

/// <summary>
/// Defines a CLI command processor that handles a specific command and its sub-commands.
/// </summary>
public interface ICliCommandProcessor
{
    /// <summary>
    /// Gets the primary command keyword (e.g., "echo", "hash", "http").
    /// </summary>
    string Command { get; }

    /// <summary>
    /// Gets a human-readable description of what this command does.
    /// </summary>
    string Description { get; }

    /// <summary>
    /// Gets the author of this command processor.
    /// </summary>
    ICliCommandAuthor Author { get; }

    /// <summary>
    /// Gets whether this processor accepts commands not listed in <see cref="Processors"/>.
    /// When <c>false</c>, only declared sub-commands are allowed.
    /// </summary>
    bool? AllowUnlistedCommands { get; }

    /// <summary>
    /// Gets whether a value argument is required for this command.
    /// </summary>
    bool? ValueRequired { get; }

    /// <summary>
    /// Gets whether the command reads the positional value when one is given (optional input, as opposed to
    /// <see cref="ValueRequired"/>). Used to expose a <c>value</c> argument, e.g. on MCP tools.
    /// </summary>
    bool? AcceptsRawInput => null;

    /// <summary>
    /// When <c>false</c>, the command (and its sub-commands) is not offered as MCP tools by the server's commands provider: a plugin that has dedicated tools for
    /// the same work (the tasks plugin's <c>tasks_*</c>) keeps the two families from differing in what they can do. Only a root command is looked at; default: offered.
    /// </summary>
    bool? ExposeToMcp => null;

    /// <summary>
    /// <c>true</c> when the command (and, unless they say otherwise, its sub-commands) only reads: it writes nothing on the server. The commands
    /// provider turns it into the tool's <c>readOnlyHint</c>. Mark only a command whose sub-commands all read, or set <c>false</c> on the sub-command that changes
    /// something: <c>false</c> ends the inheritance, so it is never read-only. A command cannot be both <see cref="ReadOnly"/> and <see cref="Destructive"/>.
    /// </summary>
    bool? ReadOnly => null;

    /// <summary>
    /// <c>true</c> when the command (and, unless they say otherwise, its sub-commands) deletes, removes, restarts or otherwise cannot be undone. The
    /// commands provider turns it into the tool's <c>destructiveHint</c>. A command cannot be both <see cref="ReadOnly"/> and <see cref="Destructive"/>.
    /// </summary>
    bool? Destructive => null;

    /// <summary>
    /// Gets the version of this command processor.
    /// </summary>
    string Version { get; }

    /// <summary>
    /// Gets the nested sub-command processors (e.g., "encode" and "decode" under "base64").
    /// </summary>
    IEnumerable<ICliCommandProcessor>? Processors { get; }

    /// <summary>
    /// Gets the parameter descriptors accepted by this command.
    /// </summary>
    IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; }

    /// <summary>
    /// Permissions the caller must hold to execute this command when the server is protected
    /// (e.g. by the users plugin). Enforced server-side in addition to <c>commands:execute</c>.
    /// </summary>
    IEnumerable<string>? RequiredPermissions => null;

    /// <summary>
    /// Other names of the command (root or sub-command). The server resolves them like the command itself, for
    /// execution, streaming and permissions.
    /// </summary>
    IEnumerable<string>? Aliases => null;

    /// <summary>Example command lines for the command's help in the web CLI.</summary>
    IEnumerable<CliCommandExample>? Examples => null;

    /// <summary>Longer help text for <c>help &lt;command&gt;</c>: plain text, paragraphs separated by a blank line.</summary>
    string? Documentation => null;

    /// <summary>The group the command is listed under in the web CLI's help (e.g. <c>weather</c>).</summary>
    string? Module => null;

    /// <summary>One emoji shown next to the command in the web CLI's help.</summary>
    string? Icon => null;

    /// <summary>
    /// Handles the command execution and returns a plain-text result.
    /// </summary>
    /// <param name="command">The parsed command containing the command name, value, and arguments.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The command output as a string.</returns>
    Task<string> HandleAsync
        (
        CliProcessCommand command,
        CancellationToken cancellationToken = default
        );

    /// <summary>
    /// Optional structured response handler. When implemented, the executor
    /// prefers this over HandleAsync for rich output (tables, key-value, etc.).
    /// Return null to fall back to HandleAsync.
    /// </summary>
    /// <param name="command">The parsed command containing the command name, value, and arguments.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A structured response, or <c>null</c> to fall back to <see cref="HandleAsync"/>.</returns>
    Task<ICliStructuredResponse?> HandleStructuredAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<ICliStructuredResponse?>(null);
    }
}

/// <summary>
/// Represents a parsed CLI command with its arguments, value, and chain of sub-commands.
/// </summary>
public class CliProcessCommand
{
    /// <summary>
    /// Gets or sets the primary command keyword.
    /// </summary>
    public string Command { get; set; } = "";

    /// <summary>
    /// Gets or sets optional structured data associated with the command.
    /// </summary>
    public object? Data { get; set; }

    /// <summary>
    /// Gets or sets the chain of sub-command keywords following the primary command.
    /// </summary>
    public IEnumerable<string> ChainCommands { get; set; } = [];

    /// <summary>
    /// Gets or sets the original raw command string as entered by the user.
    /// </summary>
    public string RawCommand { get; set; } = "";

    /// <summary>
    /// Gets or sets the primary value argument of the command.
    /// </summary>
    public string? Value { get; set; } = "";

    /// <summary>
    /// Gets or sets the positional arguments after the command and sub-command words, split like a
    /// shell (quotes removed, backslash escapes applied, flags excluded). Sent by newer browsers;
    /// <c>null</c> when missing. Read it through
    /// <see cref="Helpers.QdValueHelpers.GetPositionals(CliProcessCommand)"/>, which falls back to
    /// splitting <see cref="Value"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("positionals")]
    public List<string>? Positionals { get; set; }

    /// <summary>
    /// Gets or sets the named arguments parsed from the command input.
    /// </summary>
    public Dictionary<string, object> Args { get; set; } = [];

    /// <summary>
    /// The highest output version the client renders (server output v2); missing means 1, and the server answers
    /// with v1 blocks only.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("outputVersion")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OutputVersion { get; set; }

    /// <summary>
    /// Whether the client can answer prompts on this request (only on <c>/execute/stream</c>); missing means false.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("interactive")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Interactive { get; set; }

    /// <summary>
    /// Whether the client can open interactive sessions (output v2 <c>session</c> blocks; web CLI 2.12 and newer);
    /// missing means false.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("sessions")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Sessions { get; set; }
}
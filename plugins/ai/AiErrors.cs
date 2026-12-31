namespace Qodalis.Server.Plugin.Ai;

/// <summary>A failure of a request, with the HTTP status and the code of the API (spec section 4.6).</summary>
public sealed class AiError(string code, string message, int status, object? extra = null) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public object? Extra { get; } = extra;
}

/// <summary>The sentences a person (or the model) reads that the spec does not give (the shared vectors file lists the ones the servers must repeat).</summary>
public static class AiSentences
{
    public const string UnknownTool = "Unknown tool";
    public const string NotAnObject = "Invalid arguments: the arguments of a call must be an object";
    public const string Duplicate = "Duplicate call id: the call was not run.";
    public const string Declined = "The person declined this call.";
    public const string Stopped = "The turn was stopped before the call ran.";
    public const string Superseded = "The person wrote again before this call was decided; it did not run.";
    public const string SupersededDecided = "The person wrote again after deciding this call; it did not run.";
    public const string IdentityEndedCall = "The session of the person ended before this call ran.";
    public const string Interrupted = "Interrupted before it finished; its outcome is unknown.";
    public const string Restarted = "The server restarted while this ran; check its outcome.";
    public const string IdentityEnded = "The session of the person ended. Sign in again, then continue.";
    public const string InterruptedTurn = "The server stopped while this turn ran. Continue to go on.";
    public const string BudgetUser = "You have used your daily limit of assistant tokens. It resets at midnight UTC.";
    public const string BudgetServer = "The monthly limit of assistant tokens of this server is used up.";
    public const string Auth = "The model provider rejected the credentials of the assistant. Ask an administrator to check the connection.";
    public const string ContextTooLong = "The conversation is too long for the model.";
    public const string Unavailable = "The model provider is not available right now. Try again in a moment.";
    public const string Timeout = "The model provider did not answer in time.";
    public const string NoEnd = "The model provider ended its answer without saying why.";
    public const string ProviderError = "The model provider reported an error.";
    public const string NoAnswer = "The model returned no answer. Ask again or rephrase the request.";
    public const string WriteAnswer = "Your last step had no answer and no tool call. If the tool you need is not in your list, call tools_search with its name now. Otherwise call the tool, or write the answer for the person.";
    public const string ToolLoaded = "The tool {name} was not in your list; it is now. Call it again.";
    public const string RepeatedCall = "You already made this exact call in this turn and it failed with: {error}. Change the arguments, use another tool, or tell the person what is missing.";
    public const string Refused = "The model declined to answer.";
    public const string Internal = "The assistant failed unexpectedly.";
    public const string NotConfigured = "The assistant is not configured.";
    public const string OwnSettings = "The assistant cannot change its own settings.";
}

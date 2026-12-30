namespace Qodalis.Server.Plugin.Ai;

/// <summary>What the lease asks of the runner (the conversations the lease gives it).</summary>
public interface IAiLeaseHandlers
{
    /// <summary>The conversations this copy runs a turn of.</summary>
    IReadOnlyList<string> Running();

    /// <summary>The lease of a turn this copy runs now belongs to another copy: the turn stops without writing.</summary>
    void Lost(string conversationId);

    /// <summary>A turn a crash left <c>running</c>: end it as interrupted.</summary>
    Task InterruptedAsync(AiConversation conversation);

    /// <summary>A turn a graceful shutdown left <c>restarting</c>: go on with it or end it.</summary>
    Task RestartedAsync(AiConversation conversation);

    /// <summary>Graceful shutdown.</summary>
    Task HaltAsync();
}

/// <summary>Who owns a running conversation (spec section 4.3, "Rules"): the copy of the server that started a turn holds the conversation with an owner and a lease it renews while the turn runs.</summary>
public interface IAiLease
{
    string OwnerId { get; }

    /// <summary>True once a graceful shutdown began: nothing takes a conversation over and no run starts.</summary>
    bool Closing { get; }

    void Bind(IAiLeaseHandlers handlers);

    /// <summary>The end of the lease a conversation gets when this copy starts or renews a turn on it.</summary>
    string LeaseUntil();

    /// <summary>The end of a lease that is already over (<c>restarting</c>: the next copy takes the conversation at once).</summary>
    string Expired();

    /// <summary>Renews the lease of a conversation until the returned action is called.</summary>
    Action Hold(string conversationId);
}

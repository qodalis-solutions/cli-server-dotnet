using StackExchange.Redis;

namespace Qodalis.Server.Plugin.Config.Redis;

/// <summary>Thrown at once, without reaching Redis, while the store is inside the window that follows a command that was not answered (contract 40).</summary>
public sealed class RedisConfigUnavailableException(string message) : Exception(message);

/// <summary>
/// Contract 40, fail fast: a command that was not answered (a timeout, a cancelled command, a refused or lost connection) opens a window of one second in which every call is refused
/// at once with <see cref="RedisConfigUnavailableException"/> and nothing reaches Redis, instead of every call waiting for the timeout again. A reply that is an error (<c>WRONGTYPE</c>, an
/// unknown command) is Redis answering, so it opens nothing. A ping is the probe: it always goes to Redis, an answer closes the window and a failure opens it.
/// </summary>
internal sealed class RedisFailFast(TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    private long _openUntil; // unix milliseconds, 0: closed

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Whether the window is open.</summary>
    public bool IsOpen => Volatile.Read(ref _openUntil) > Now;

    /// <summary>Whether this failure is Redis not answering (anything but an error reply).</summary>
    public static bool NotAnswered(Exception ex) => ex is not RedisServerException and not RedisConfigUnavailableException;

    /// <summary>Opens the window for a failure that was not an answer (a call that swallowed its exception reports it here).</summary>
    public void Note(Exception ex)
    {
        if (NotAnswered(ex)) Volatile.Write(ref _openUntil, Now + (long)Window.TotalMilliseconds);
    }

    public async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        if (IsOpen) throw new RedisConfigUnavailableException("Redis did not answer a moment ago: the store is unavailable for a second");
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            Note(ex);
            throw;
        }
    }

    public async Task<T> ProbeAsync<T>(Func<Task<T>> call)
    {
        try
        {
            var result = await call();
            Volatile.Write(ref _openUntil, 0);
            return result;
        }
        catch (Exception ex)
        {
            Note(ex);
            throw;
        }
    }
}

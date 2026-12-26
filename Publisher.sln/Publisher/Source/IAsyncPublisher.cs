using FastCSharp.Observability;

namespace FastCSharp.Publisher;

public delegate  Task<M?> Handler<M>(M? message);

/// <summary>
/// The interface to use to publish objects.
/// </summary>
/// <typeparam name="T">The type of the objects to be published.</typeparam>
public interface IAsyncPublisher<T>: IDisposable, IHealthReporter
{ 
    /// <summary>
    /// Publishes the object passed as argument.
    /// It is very important to verify the return value of this method. If it returns false, it means that the
    /// publication was not confirmed, for a reason that may be gone in the next attempt, and it should be handled accordingly. 
    /// The message may have been published anyway, so publishing it again may duplicate it.
    /// </summary>
    /// <param name="message">The object to publish.</param>
    /// <returns>A Boolean future indicating if the message was published or not.</returns>
    /// <exception cref="FastCSharp.Exceptions.PermanentFailureException">Publishing again is useless, e.g. because the destination does not exist.</exception>
    Task<bool> PublishAsync(T? message);

    /// <summary>
    /// Publishes the object's list passed as argument.
    /// It is very important to verify the return value of this method. If it returns false, it means that the
    /// publication was not confirmed, for a reason that may be gone in the next attempt, and it should be handled accordingly. 
    /// The message may have been published anyway, so publishing it again may duplicate it.
    /// There is no guarantee of which messages are refused. 
    /// </summary>
    /// <param name="message">The object to publish.</param>
    /// <returns>A Boolean future indicating if the message was published or not.</returns>
    /// <exception cref="FastCSharp.Exceptions.PermanentFailureException">Publishing again is useless, e.g. because the destination does not exist.</exception>
    Task<bool> PublishAsync(IEnumerable<T> messages);

    public IAsyncPublisher<T> ForExchange(string exchange);

    public IAsyncPublisher<T> ForQueue(string queue);

    public IAsyncPublisher<T> ForRouting(string key);

}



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

    /// <summary>
    /// Chooses the exchange. This publisher doesn't change: publish with the one that is returned, which may be kept and shared.
    /// </summary>
    /// <param name="exchange">The key of the exchange in the configuration.</param>
    /// <returns>A publisher for that exchange.</returns>
    public IAsyncPublisher<T> ForExchange(string exchange);

    /// <summary>
    /// Chooses a queue, instead of a routing key. This publisher doesn't change: publish with the one that is returned. 
    /// Publishing fails if the message doesn't reach any queue.
    /// </summary>
    /// <param name="queue">The key of the queue in the configuration of the exchange.</param>
    /// <returns>A publisher for that queue.</returns>
    public IAsyncPublisher<T> ForQueue(string queue);

    /// <summary>
    /// Chooses a routing key, instead of a queue. This publisher doesn't change: publish with the one that is returned.
    /// </summary>
    /// <param name="key">One of the routing keys in the configuration of the exchange.</param>
    /// <returns>A publisher for that routing key.</returns>
    public IAsyncPublisher<T> ForRouting(string key);

}



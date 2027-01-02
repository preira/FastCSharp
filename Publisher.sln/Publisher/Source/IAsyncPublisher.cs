using FastCSharp.Observability;

namespace FastCSharp.Publisher;

/// <summary>
/// Changes or checks a message before it is published.
/// </summary>
/// <typeparam name="M">The type of the message.</typeparam>
/// <param name="message">The message, or what the previous handler returned.</param>
/// <returns>The message for the next handler, or to be published.</returns>
public delegate  Task<M?> Handler<M>(M? message);

/// <summary>
/// The interface to use to publish objects.
/// </summary>
/// <typeparam name="T">The type of the objects to be published.</typeparam>
public interface IAsyncPublisher<T>: IDisposable, IHealthReporter
{ 
    /// <summary>
    /// Publishes the object passed as argument.
    /// It is very important to verify the result, which may be used as a bool. If it is false, the publication was not confirmed, 
    /// for a reason that may be gone in the next attempt, and it should be handled accordingly. 
    /// Its Status tells the reason, and MayHaveBeenPublished whether publishing it again may duplicate it.
    /// </summary>
    /// <param name="message">The object to publish.</param>
    /// <param name="cancellationToken">Stops waiting. If the message was already sent, it may have been published.</param>
    /// <returns>Whether it was published and, if not, why.</returns>
    /// <exception cref="FastCSharp.Exceptions.PermanentFailureException">Publishing again is useless, e.g. because the destination does not exist.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    Task<PublishResult> PublishAsync(T? message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the object's list passed as argument.
    /// It is very important to verify the result, which may be used as a bool. If it is false, not all were confirmed, 
    /// for a reason that may be gone in the next attempt, and it should be handled accordingly. 
    /// Its Status tells the reason, and MayHaveBeenPublished whether publishing them again may duplicate some.
    /// There is no guarantee of which messages are refused. An empty list is a success.
    /// </summary>
    /// <param name="messages">The objects to publish.</param>
    /// <param name="cancellationToken">Stops waiting. If the message was already sent, it may have been published.</param>
    /// <returns>Whether it was published and, if not, why.</returns>
    /// <exception cref="FastCSharp.Exceptions.PermanentFailureException">Publishing again is useless, e.g. because the destination does not exist.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    Task<PublishResult> PublishAsync(IEnumerable<T> messages, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the objects, in order, and tells what happened to each one. It is very important to verify the result, which may be used as a bool. 
    /// After a failure, publish NotPublished to resume, or NotSent to skip the ones that failed.
    /// Once the messages are ready to be sent it only throws if it is cancelled before the first one: 
    /// any other failure, even if it is permanent, is in the result. Otherwise it wouldn't be known which ones were published.
    /// </summary>
    /// <param name="messages">The objects to publish.</param>
    /// <param name="mode">Whether to wait for the confirmation of each one before sending the next.</param>
    /// <param name="cancellationToken">Stops the batch. The ones that were sent, but not confirmed, may have been published.</param>
    /// <returns>What happened to each one.</returns>
    /// <exception cref="OperationCanceledException">It was cancelled before any message was sent.</exception>
    Task<BatchResult<T>> PublishBatchAsync(IEnumerable<T> messages, BatchMode mode = BatchMode.Fast, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes a message with its routing values, such as the store of an order. Choose the destination with To, without values.
    /// To publish several messages with the same values, give them to To instead, and use PublishAsync.
    /// </summary>
    /// <param name="routing">The values that decide where this message goes.</param>
    /// <param name="message">The object to publish.</param>
    /// <param name="cancellationToken">Stops waiting. If the message was already sent, it may have been published.</param>
    /// <returns>Whether it was published and, if not, why. It is the same as in PublishAsync.</returns>
    /// <exception cref="ArgumentException">The values aren't valid. The message tells everything that is wrong.</exception>
    /// <exception cref="InvalidOperationException">No destination was chosen, or the values were already given to To.</exception>
    /// <exception cref="FastCSharp.Exceptions.PermanentFailureException">Publishing again is useless, e.g. because the destination does not exist.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    /// <exception cref="NotSupportedException">This implementation of the interface doesn't support it.</exception>
    Task<PublishResult> PublishWithRoutingAsync(IRoutingValues routing, T? message, CancellationToken cancellationToken = default) => 
        throw new NotSupportedException($"{GetType().Name} doesn't support messages with routing values.");

    /// <summary>
    /// Publishes a batch in which each message has its own routing values. Choose the destination with To, without values. 
    /// Otherwise it is the same as PublishBatchAsync, including the order. All the values are checked before sending the first message.
    /// </summary>
    /// <param name="messages">The objects to publish, with their values.</param>
    /// <param name="mode">Whether to wait for the confirmation of each one before sending the next.</param>
    /// <param name="cancellationToken">Stops the batch. The ones that were sent, but not confirmed, may have been published.</param>
    /// <returns>What happened to each one. Publish NotPublished, or NotSent, to resume: they have the values.</returns>
    /// <exception cref="ArgumentException">Some values aren't valid. Nothing was published.</exception>
    /// <exception cref="InvalidOperationException">No destination was chosen, or the values were already given to To.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled before any message was sent.</exception>
    /// <exception cref="NotSupportedException">This implementation of the interface doesn't support it.</exception>
    Task<BatchResult<Routed<T>>> PublishWithRoutingAsync(IEnumerable<Routed<T>> messages, BatchMode mode = BatchMode.Fast, CancellationToken cancellationToken = default) => 
        throw new NotSupportedException($"{GetType().Name} doesn't support messages with routing values.");

    /// <summary>
    /// Chooses the destination. What it is depends on the broker, and is only known by the configuration: 
    /// for example, an exchange and a routing key in RabbitMQ. 
    /// If it depends on values, give them here, for all the messages, or with each one, in PublishWithRoutingAsync.
    /// This publisher doesn't change: publish with the one that is returned, which may be kept and shared.
    /// </summary>
    /// <param name="destination">The key of the destination in the configuration.</param>
    /// <returns>A publisher for that destination.</returns>
    /// <exception cref="ArgumentException">It isn't in the configuration.</exception>
    public IAsyncPublisher<T> To(string destination);

    /// <summary>
    /// Chooses a destination that depends on values that are only known when publishing, such as the country of an order.
    /// The configuration has their names, and decides what to do with them: for example, a routing key such as order.{country} in RabbitMQ.
    /// The values are checked now, and not when publishing.
    /// This publisher doesn't change: publish with the one that is returned, which may be kept and shared.
    /// </summary>
    /// <param name="destination">The key of the destination in the configuration.</param>
    /// <param name="values">The value of each name. It must have all the names, and no others.</param>
    /// <returns>A publisher for that destination, with those values.</returns>
    /// <exception cref="ArgumentException">The destination isn't in the configuration, or the values aren't valid. The message tells everything that is wrong.</exception>
    /// <exception cref="NotSupportedException">This implementation of the interface doesn't support it.</exception>
    public IAsyncPublisher<T> To(string destination, Dictionary<string, string> values) => 
        throw new NotSupportedException($"{GetType().Name} doesn't support destinations with values.");

    /// <summary>
    /// Chooses the exchange. This publisher doesn't change: publish with the one that is returned, which may be kept and shared.
    /// </summary>
    /// <param name="exchange">The key of the exchange in the configuration.</param>
    /// <returns>A publisher for that exchange.</returns>
    [Obsolete("Use To, with a destination in the configuration. See the README.")]
    public IAsyncPublisher<T> ForExchange(string exchange);

    /// <summary>
    /// Chooses a queue, instead of a routing key. This publisher doesn't change: publish with the one that is returned. 
    /// Publishing fails if the message doesn't reach any queue.
    /// </summary>
    /// <param name="queue">The key of the queue in the configuration of the exchange.</param>
    /// <returns>A publisher for that queue.</returns>
    [Obsolete("Use To, with a destination in the configuration. See the README.")]
    public IAsyncPublisher<T> ForQueue(string queue);

    /// <summary>
    /// Chooses a routing key, instead of a queue. This publisher doesn't change: publish with the one that is returned.
    /// </summary>
    /// <param name="key">One of the routing keys in the configuration of the exchange.</param>
    /// <returns>A publisher for that routing key.</returns>
    [Obsolete("Use To, with a destination in the configuration. See the README.")]
    public IAsyncPublisher<T> ForRouting(string key);

}



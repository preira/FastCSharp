using FastCSharp.Pool;
using FastCSharp.Observability;
using System.Text.Json;

namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// The connections of a publisher, which are shared, and their channels, which are lent to one owner at a time.
/// </summary>
public interface IRabbitConnectionPool : IDisposable, IAsyncDisposable, IHealthReporter
{
    /// <summary>
    /// Borrows a channel to publish to a destination, which must exist. Always dispose it, to return it to the pool. 
    /// Borrow one for each task, since a channel must not be used by several at the same time.
    /// </summary>
    /// <param name="owner">Who will use the channel, usually <c>this</c>. No other object can, but several tasks of the same owner are not told apart.</param>
    /// <param name="exchangeName">The name of the exchange.</param>
    /// <param name="queue">The name of the queue, which must exist, if the destination is a queue.</param>
    /// <param name="routingKey">
    /// Only used by the obsolete BasicPublishAsync, without a routing key. Will no longer be supported in the next major version, 4.0: give it when publishing.
    /// </param>
    /// <param name="cancellationToken">Gives up waiting.</param>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    /// <exception cref="TimeoutException">There was no channel available within the timeout of the pool.</exception>
    Task<IRabbitChannel> GetChannelAsync(object owner, string exchangeName, string? queue = null, string? routingKey = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that there is a connection to the broker, opening one if there is none.
    /// </summary>
    Task<bool> IsConnectedAsync();

    /// <summary>
    /// The statistics of the channels.
    /// </summary>
    IPoolStats? Stats { get; }
    /// <summary>The statistics of the channels, in total and by period. Null if they aren't being gathered.</summary>
    JsonDocument? FullStatsReport { get; }
}

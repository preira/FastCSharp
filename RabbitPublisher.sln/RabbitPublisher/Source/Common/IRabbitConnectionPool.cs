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
    /// </summary>
    /// <param name="owner">Who will use the channel. No one else can.</param>
    /// <exception cref="TimeoutException">There was no channel available within the timeout of the pool.</exception>
    Task<IRabbitChannel> GetChannelAsync(object owner, string exchangeName, string? queue = null, string? routingKey = null);

    /// <summary>
    /// Checks that there is a connection to the broker, opening one if there is none.
    /// </summary>
    Task<bool> IsConnectedAsync();

    /// <summary>
    /// The statistics of the channels.
    /// </summary>
    IPoolStats? Stats { get; }
    JsonDocument? FullStatsReport { get; }
}

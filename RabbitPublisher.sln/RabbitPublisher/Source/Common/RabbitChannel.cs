using FastCSharp.Exceptions;
using FastCSharp.Pool;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;


namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// A channel lent by <see cref="IRabbitConnectionPool"/>. It must not be shared: RabbitMQ requires that only one task uses it at a time, 
/// and the pool can't notice when several do, if they have the same owner. Borrow one for each task, and wait for everything 
/// that was published before returning it.
/// </summary>
public interface IRabbitChannel : IAsyncDisposable
{
    /// <summary>
    /// Publishes a message to the exchange, with this routing key. Ends when the broker confirms it.
    /// </summary>
    /// <param name="owner">Who borrowed the channel.</param>
    /// <param name="routingKey">The routing key. To publish to a queue, it is the one that the queue is bound with.</param>
    /// <param name="body">The message.</param>
    /// <param name="cancellationToken">Stops waiting for the confirmation.</param>
    /// <exception cref="NotSupportedException">This implementation of the interface was written before this method existed.</exception>
    public Task BasicPublishAsync(object owner, string routingKey, byte[] body, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} must implement {nameof(BasicPublishAsync)} with a routing key.");

    /// <summary>
    /// Publishes a message to the exchange, with the queue or the routing key that were given when the channel was borrowed.
    /// </summary>
    /// <param name="owner">Who borrowed the channel.</param>
    /// <param name="body">The message.</param>
    /// <param name="cancellationToken">Stops waiting for the confirmation.</param>
    [Obsolete("Give the routing key: BasicPublishAsync(owner, routingKey, body). This method will no longer be supported in the next major version, 4.0. See the README.")]
    public Task BasicPublishAsync(object owner, byte[] body, CancellationToken cancellationToken = default);

    /// <summary>
    /// Set it before returning the channel if a message wasn't confirmed, e.g. because of a timeout, a cancellation or a lost connection. 
    /// The channel is then closed instead of lent again. Otherwise the next owner could get an error that isn't about its messages.
    /// It isn't necessary when the broker refused the message (<see cref="RabbitMQ.Client.Exceptions.PublishException"/>).
    /// </summary>
    public bool IsStalled { get; set;  }
}

/// <inheritdoc/>
internal sealed class RabbitChannel : Individual<IChannel>, IRabbitChannel
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private readonly RabbitConnections connections;
    private readonly RabbitConnection connection;
    private readonly ILogger logger;
    private string exchangeName = "";
    private string routingKey = "";
    private bool isQueueExpected;

    private RabbitChannel(IChannel channel, RabbitConnection connection, RabbitConnections connections, ILogger logger) : base(channel)
    {
        this.connection = connection;
        this.connections = connections;
        this.logger = logger;
    }

    /// <summary>
    /// Creates a channel in the first connection that has room for it.
    /// </summary>
    public static async Task<RabbitChannel> CreateAsync(RabbitConnections connections, ILogger logger)
    {
        var connection = await connections.ReserveAsync();
        try
        {
            // It would wait for an answer until the broker accepts messages again.
            connection.ThrowIfBlocked();
            var channel = await (await connection.Opening).CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
            return new RabbitChannel(channel, connection, connections, logger);
        }
        catch
        {
            await connections.ReleaseAsync(connection);
            throw;
        }
    }

    public bool IsConnected => connection.IsOpen;

    /// <summary>
    /// What is sent while the broker doesn't accept messages is only published when it does, maybe long after the publisher gave up.
    /// </summary>
    public void ThrowIfBlocked() => connection.ThrowIfBlocked();

    internal long ConnectionNumber => connection.Number;

    /// <summary>
    /// A channel that is in use when its connection isn't needed anymore works until it is returned. Then it is closed.
    /// One that the broker closed never works again. But if it was closed with the connection, it recovers with it.
    /// </summary>
    public override bool IsStalled
    {
        get => base.IsStalled || connection.IsDraining || connection.IsLost || (connection.IsOpen && value.CloseReason != null);
        set
        {
            base.IsStalled = value;
            // It may have failed because a destination was deleted. Not when closing, which is in the background: the next request must check it.
            if (value) connection.Destinations.Clear();
        }
    }

    /// <summary>
    /// The ones of the least busy connection are lent first. Among equals, the pool rotates them.
    /// </summary>
    protected override long Priority => connection.Load;

    protected override void OnAvailabilityChanged(bool isAvailable) => connection.OnAvailabilityChanged(isAvailable);

    /// <summary>
    /// Chooses where to publish to. Checks that it exists, once per connection.
    /// </summary>
    public async Task SetDestinationAsync(object owner, string exchange, string? queue, string? key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var channel = GetValue(owner);
        // Usually because the connection was lost. Failing before sending tells that nothing was published. 
        // Whatever the reason was, it isn't about this message, so it can't be a permanent error.
        if (channel.CloseReason is { } reason) throw new ResourceUnavailableException($"The channel was closed before it was used: {reason.ReplyText}");
        exchangeName = exchange;
        routingKey = queue ?? key ?? "";
        if (string.IsNullOrWhiteSpace(queue)) queue = null;
        isQueueExpected = queue != null;
        if (connection.Destinations.ContainsKey((exchange, queue))) return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(timeout);
        try
        {
            // Only once per connection: checking for each message wouldn't guarantee more, since they may be deleted just after it.
            // Later, the broker tells if the exchange doesn't exist, or if a message that is mandatory reaches no queue.
            await channel.ExchangeDeclarePassiveAsync(exchange, cancellation.Token);
            if (queue != null) await channel.QueueDeclarePassiveAsync(queue, cancellation.Token);
        }
        catch (OperationCanceledException e) when (cancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The broker did not confirm that the exchange '{exchange}' exists within {timeout.TotalMilliseconds} ms.", e);
        }
        connection.Destinations[(exchange, queue)] = true;
    }

    /// <inheritdoc/>
    public Task BasicPublishAsync(object owner, byte[] body, CancellationToken cancellationToken = default) => 
        BasicPublishAsync(owner, routingKey, body, cancellationToken);

    /// <inheritdoc/>
    public async Task BasicPublishAsync(object owner, string routingKey, byte[] body, CancellationToken cancellationToken = default) 
        => await GetValue(owner).BasicPublishAsync(
            exchangeName, 
            routingKey, 
            // Whether there is a queue for the message is up to the topology, unless the publisher chose one. See the README.
            mandatory: isQueueExpected, 
            // Quorum queues always store the messages on disk, but a queue is only a quorum queue if declared as such.
            // One for each message: the client writes the headers of the message in it, such as the ones used for tracing.
            // The publisher always writes JSON.
            new BasicProperties { Persistent = true, ContentType = "application/json" }, 
            body, 
            cancellationToken);

    /// <summary>
    /// Closes the channel and, if it is the last one of a connection that isn't needed anymore, the connection.
    /// </summary>
    protected override async ValueTask CloseValueAsync()
    {
        try
        {
            await value.DisposeAsync().AsTask().WaitAsync(CloseTimeout);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not close a channel gracefully.");
        }
        finally
        {
            await connections.ReleaseAsync(connection);
        }
    }
}

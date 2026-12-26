using FastCSharp.Pool;
using RabbitMQ.Client;


namespace FastCSharp.RabbitPublisher.Common;

public interface IRabbitChannel : IAsyncDisposable
{
    /// <summary>
    /// Publishes a message to the exchange.
    /// You need to pass the this reference as the owner of the channel. 
    /// the remaining parameters are the same as the ones in the RabbitMQ.Client.IChannel.BasicPublish method.
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="body"></param>
    /// <param name="cancellationToken"></param>
    public Task BasicPublishAsync(
        object owner,
        byte[] body,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the next publish sequence number for the given owner.
    /// </summary>
    /// <param name="owner"></param>
    /// <returns></returns>
    public Task<ulong?> NextPublishSeqNoAsync(object owner);

    public bool IsStalled { get; set;  }
}

/// <inheritdoc/>
internal class RabbitChannel : Individual<IChannel>, IRabbitChannel
{
    // Quorum queues always store the messages on disk, but a queue is only a quorum queue if declared as such.
    private static readonly BasicProperties Persistent = new() { Persistent = true };
    private readonly string exchangeName;
    private readonly string? routingKey;
    private readonly string? queue;

    private RabbitChannel(
        IChannel channel, 
        string exchangeName, 
        string? queue, 
        string? routingKey) 
    : base(channel)
    {
        this.exchangeName = exchangeName;
        this.routingKey = routingKey;
        this.queue = queue;
    }

    /// <summary>
    /// Checks that the exchange and the queue exist before using the channel, which is closed if they don't.
    /// </summary>
    public static async Task<RabbitChannel> CreateAsync(IChannel channel, string exchangeName, string? queue = null, string? routingKey = null)
    {
        try
        {
            await channel.ExchangeDeclarePassiveAsync(exchangeName);
            if (!string.IsNullOrWhiteSpace(queue))
            {
                await channel.QueueDeclarePassiveAsync(queue);
            }
        }
        catch
        {
            // Not awaited: with an unresponsive broker it would delay the error. DisposeAsync has its own limit.
            _ = CloseQuietlyAsync(channel);
            throw;
        }
        return new RabbitChannel(channel, exchangeName, queue, routingKey);
    }

    private static async Task CloseQuietlyAsync(IChannel channel)
    {
        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception)
        {
            // The error that matters is the one of the verification.
        }
    }

    /// <inheritdoc/>
    public async Task BasicPublishAsync(
        object owner,
        byte[] body,
        CancellationToken cancellationToken = default) 
        // Not mandatory: whether there is a queue for the message is up to the topology. See the README.
        => await GetValue(owner).BasicPublishAsync(exchangeName, queue ?? routingKey ?? "", mandatory: false, Persistent, body, cancellationToken);

    /// <inheritdoc/>
    public async Task<ulong?> NextPublishSeqNoAsync(object owner) => await GetValue(owner)!.GetNextPublishSequenceNumberAsync();

}

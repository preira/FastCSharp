using RabbitMQ.Client;
using Microsoft.Extensions.Logging;
using FastCSharp.Pool;
using System.Collections.Concurrent;

namespace FastCSharp.RabbitPublisher.Common;

internal class RabbitConnection : Individual<IConnection>, IRabbitConnection
{
    public bool IsOpen => connection.IsOpen;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private readonly IConnection connection;
    private PoolConfig PoolConfig { get; }
    private readonly Func<IPoolShrinkStrategy>? newShrinkStrategy;
    private readonly ConcurrentDictionary<Tuple<string, string?, string?>, AsyncPool<RabbitChannel, IChannel>> channelsPools;
    readonly private ILogger logger;
    private ILoggerFactory LoggerFactory { get; set; }

    private readonly bool isRecoverable;

    /// <summary>
    /// A lost connection is only useful if it can be recovered.
    /// </summary>
    public override bool IsStalled
    {
        get => base.IsStalled || (!isRecoverable && !connection.IsOpen);
        set => base.IsStalled = value;
    }

    public RabbitConnection(
        IConnection connection, 
        ILoggerFactory loggerFactory, 
        PoolShrinkConfig? shrink = null, 
        Func<IPoolShrinkStrategy>? newShrinkStrategy = null, 
        bool isRecoverable = true)
    : base(connection)
    {
        this.connection = connection;
        this.isRecoverable = isRecoverable;
        LoggerFactory = loggerFactory;
        logger = loggerFactory.CreateLogger<RabbitConnection>();
        channelsPools = new();

        this.newShrinkStrategy = newShrinkStrategy;
        PoolConfig = new PoolConfig
            {
                MinSize = 1,
                MaxSize = 10,
                DefaultWaitTimeout = TimeSpan.FromMilliseconds(1000),
                GatherStats = false,
                Initialize = false,
                Shrink = shrink
            };
    }

    public async Task<IRabbitChannel> GetChannelAsync(object owner, string exchangeName, string? queue, string? routingKey)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var pool = channelsPools.GetOrAdd(Tuple.Create(exchangeName, queue, routingKey), _ =>
        {
            logger.LogDebug("Creating a channel pool for exchange '{ExchangeName}' and queue '{Queue}'.", exchangeName, queue);
            return new AsyncPool<RabbitChannel, IChannel>(
                async () => await CreateAsync(exchangeName, queue, routingKey),
                LoggerFactory,
                PoolConfig,
                shrinkStrategy: newShrinkStrategy?.Invoke()
            );
        });

        return await pool.BorrowAsync(owner);
    }
    
    private async Task<RabbitChannel> CreateAsync(string exchangeName, string? queue, string? routingKey, bool confirms = true)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var channel = await connection!.CreateChannelAsync(
            new CreateChannelOptions(confirms, confirms)
        );
        if(channel == null)
        {
            throw new InvalidOperationException("FastCSharp could not create a new channel.");
        }
        return await RabbitChannel.CreateAsync(channel, exchangeName, queue, routingKey);
    }

    /// <summary>
    /// Closes the channels and then the connection, waiting for the broker to acknowledge it.
    /// Otherwise the broker may see it as a connection loss.
    /// </summary>
    public async Task CloseAsync() 
    {
        await Task.WhenAll(channelsPools.Values.Select(async pool => await pool.DisposeAsync()));
        channelsPools.Clear();
        if(connection.IsOpen)
        {
            await connection.CloseAsync();
        }
    } 

    protected override async ValueTask CloseValueAsync() 
    {
        try
        {
            // An unresponsive broker must not prevent the application from stopping.
            await CloseAsync().WaitAsync(CloseTimeout);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not close the connection gracefully.");
        }
        await connection.DisposeAsync();
    }
}

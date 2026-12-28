using FastCSharp.RabbitCommon;
using RabbitMQ.Client;
using Microsoft.Extensions.Logging;
using FastCSharp.Pool;
using FastCSharp.Observability;
using System.Text.Json;

namespace FastCSharp.RabbitPublisher.Common;

internal sealed class RabbitConnectionPool : IRabbitConnectionPool
{
    static private int instanceCount = 0;
    private readonly RabbitConnections connections;
    private readonly AsyncPool<RabbitChannel, IChannel> channels;
    private readonly TimeSpan closeTimeout;

    public IPoolStats? Stats => channels.Stats;
    public JsonDocument? FullStatsReport => channels.FullStatsReport;

    /// <summary>How many connections there are.</summary>
    internal int Connections => connections.Count;
    /// <summary>How many channels there are, in all the connections.</summary>
    internal int Channels => channels.Count;

    public RabbitConnectionPool(string name, RabbitPublisherConfig config, RabbitConnector connector, ILoggerFactory loggerFactory, IServiceProvider services)
        : this(name, config.Pool ?? new(), () => ConnectAsync(config, connector, loggerFactory), connector.IsRecoverable(config), loggerFactory, 
            (config.Pool?.Shrink ?? new()).NewStrategy(services))
    {
    }

    internal RabbitConnectionPool(
        string name, 
        RabbitPoolConfig config, 
        Func<Task<IConnection>> connect, 
        bool isRecoverable, 
        ILoggerFactory loggerFactory, 
        IPoolShrinkStrategy? strategy = null,
        TimeProvider? timeProvider = null)
    {
        var minSize = Math.Max(config.MinSize ?? 1, 0);
        var maxSize = Math.Max(config.MaxSize ?? 5, minSize);
        var maxChannels = config.MaxChannels ?? RabbitPoolConfig.DefaultMaxChannels;
        if (maxSize < 1) throw new ArgumentException($"{nameof(config.MaxSize)} must be greater than 0.");
        if (maxChannels < 1) throw new ArgumentException($"{nameof(config.MaxChannels)} must be greater than 0.");
        closeTimeout = config.CloseTimeout ?? TimeSpan.FromSeconds(10);

        var logger = loggerFactory.CreateLogger<RabbitConnectionPool>();
        connections = new RabbitConnections(connect, isRecoverable, minSize, maxSize, maxChannels, strategy ?? (config.Shrink ?? new()).NewStrategy(), logger);
        channels = new AsyncPool<RabbitChannel, IChannel>(
            () => RabbitChannel.CreateAsync(connections, logger),
            loggerFactory,
            new PoolConfig
            {
                Name = name,
                StatsLog = config.StatsLog,
                // Channels are only closed with their connection, or when they break.
                MinSize = 0,
                MaxSize = maxSize * maxChannels,
                GatherStats = config.GatherStats ?? false,
                DefaultWaitTimeout = config.DefaultWaitTimeout,
                Shrink = config.Shrink,
                CloseTimeout = config.CloseTimeout
            },
            timeProvider,
            connections
        );
        if (config.Initialize == true) connections.Initialize();
    }

    private static async Task<IConnection> ConnectAsync(RabbitPublisherConfig config, RabbitConnector connector, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger<RabbitConnectionPool>();
        var clientName = $"{config.ClientName ?? "FastCSharp.RabbitPublisher"}-{Interlocked.Increment(ref instanceCount):D6}";
        try
        {
            var connection = await connector.ConnectAsync(config, clientName);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Created RabbitConnection with name '{ClientProvidedName}'", clientName);
            }
            return connection;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not connect to '{Connection}', virtual host '{VHost}'. The server may be unreachable, or the credentials may be incorrect.", 
                config.Connection, config.VHost ?? "/");
            throw;
        }
    }

    public async Task<IRabbitChannel> GetChannelAsync(object owner, string exchangeName, string? queue = null, string? routingKey = null)
    {
        var channel = await channels.BorrowAsync(owner);
        try
        {
            await channel.SetDestinationAsync(owner, exchangeName, queue, routingKey, channels.DefaultTimeout);
            return channel;
        }
        catch
        {
            channel.IsStalled = true;
            await channel.DisposeAsync();
            throw;
        }
    }

    public async Task<bool> IsConnectedAsync()
    {
        await using var channel = await channels.BorrowAsync(this);
        return channel.IsConnected;
    }

    public Task<IHealthReport> ReportHealthStatusAsync() => channels.ReportHealthStatusAsync();

    // In another thread, to avoid a deadlock if the caller has a synchronization context.
    public void Dispose() => Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();

    /// <summary>
    /// Closes the available channels, and waits for the ones in use before closing the connections.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await channels.DisposeAsync();
        await connections.CloseAsync(closeTimeout);
    }
}

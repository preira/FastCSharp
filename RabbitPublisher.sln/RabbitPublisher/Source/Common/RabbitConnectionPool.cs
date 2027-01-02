using FastCSharp.RabbitCommon;
using RabbitMQ.Client;
using Microsoft.Extensions.Logging;
using FastCSharp.Pool;
using FastCSharp.Observability;
using System.Text.Json;

namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// How to open the connections, and what they are capable of.
/// </summary>
/// <param name="ConnectAsync">Opens a connection.</param>
/// <param name="IsRecoverable">Whether they recover by themselves when they are lost.</param>
/// <param name="ChannelMax">How many channels each one may have, according to its configuration. Null if there is no limit.</param>
internal sealed record RabbitConnectionSource(Func<Task<IConnection>> ConnectAsync, bool IsRecoverable, int? ChannelMax = null);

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
        : this(name, config.Pool ?? new(), 
            new(() => ConnectAsync(config, connector, loggerFactory), connector.IsRecoverable(config), connector.ChannelMax(config)), 
            loggerFactory, (config.Pool?.Shrink ?? new()).NewStrategy(services))
    {
    }

    internal RabbitConnectionPool(
        string name, 
        RabbitPoolConfig config, 
        RabbitConnectionSource source, 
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
        if (maxChannels > source.ChannelMax)
        {
            logger.LogWarning("The connections of '{Name}' will have up to {ChannelMax} channels, which is the ChannelMax of the connection, instead of the {MaxChannels} of MaxChannels.", 
                name, source.ChannelMax, maxChannels);
            maxChannels = (int)source.ChannelMax;
        }
        connections = new RabbitConnections(source.ConnectAsync, source.IsRecoverable, minSize, maxSize, maxChannels, strategy ?? (config.Shrink ?? new()).NewStrategy(), logger);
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
        var clientName = $"{config.ClientName ?? "FastCSharp.RabbitPublisher"}-{Interlocked.Increment(ref instanceCount):D6}";
        // If it fails, the error is logged by the pool of channels, whose name has the connection and the virtual host.
        var connection = await connector.ConnectAsync(config, clientName);
        var logger = loggerFactory.CreateLogger<RabbitConnectionPool>();
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Created RabbitConnection with name '{ClientProvidedName}'", clientName);
        }
        return connection;
    }

    public async Task<IRabbitChannel> GetChannelAsync(object owner, string exchangeName, string? queue = null, string? routingKey = null, CancellationToken cancellationToken = default)
    {
        connections.ThrowIfBlocked();
        var channel = await channels.BorrowAsync(owner, cancellationToken: cancellationToken);
        try
        {
            channel.ThrowIfBlocked();
        }
        catch
        {
            // The channel is good, and works again as soon as the broker accepts messages.
            await channel.DisposeAsync();
            throw;
        }
        try
        {
            await channel.SetDestinationAsync(owner, exchangeName, queue, routingKey, channels.DefaultTimeout, cancellationToken);
            return channel;
        }
        catch
        {
            channel.IsStalled = true;
            await channel.DisposeAsync();
            throw;
        }
    }

    // It doesn't need a channel: when all are in use the connection is still good.
    public Task<bool> IsConnectedAsync() => connections.IsConnectedAsync(channels.DefaultTimeout);

    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        var report = await channels.ReportHealthStatusAsync();
        return connections.BlockedReason is { } reason
            ? new FastHealthReport(report.Name, FastHealthStatus.Degraded, $"The broker isn't accepting messages: {reason}. {report.Description}")
            : report;
    }

    // In another thread, to avoid a deadlock if the caller has a synchronization context.
    public void Dispose() => Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();

    /// <summary>
    /// Closes the available channels, and waits for the ones in use before closing the connections.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        connections.RejectRequests();
        await channels.DisposeAsync();
        await connections.CloseAsync(closeTimeout);
    }
}

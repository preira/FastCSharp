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
    readonly AsyncPool<RabbitConnection, IConnection> pool;

    public IPoolStats? Stats => pool.Stats;
    public JsonDocument? FullStatsReport => pool.FullStatsReport;

    public RabbitConnectionPool(string name, RabbitPublisherConfig config, RabbitConnector connector, ILoggerFactory loggerFactory, IServiceProvider services)
    {
        // The channels follow the same strategy as the connections.
        var shrink = config.Pool?.Shrink ?? new();
        IPoolShrinkStrategy newStrategy() => shrink.NewStrategy(services);
        var logger = loggerFactory.CreateLogger<RabbitConnectionPool>();
        pool = new AsyncPool<RabbitConnection, IConnection>(
            async () =>
            {
                var clientName = $"{config.ClientName ?? "FastCSharp.RabbitPublisher"}-{Interlocked.Increment(ref instanceCount):D6}";
                try
                {
                    var connection = await connector.ConnectAsync(config, clientName);
                    logger.LogInformation("Created RabbitConnection with name '{ClientProvidedName}'", clientName);
                    return new RabbitConnection(connection, loggerFactory, shrink, newStrategy);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not connect to '{Connection}', virtual host '{VHost}'. The server may be unreachable, or the credentials may be incorrect.", 
                        config.Connection, config.VHost ?? "/");
                    throw;
                }
            },
            loggerFactory,
            new PoolConfig
            {
                Name = name,
                StatsLog = config.Pool?.StatsLog,
                MinSize = config.Pool?.MinSize ?? 1,
                MaxSize = config.Pool?.MaxSize ?? 5,
                Initialize = config.Pool?.Initialize ?? false,
                GatherStats = config.Pool?.GatherStats ?? false,
                DefaultWaitTimeout = config.Pool?.DefaultWaitTimeout ?? TimeSpan.FromMilliseconds(100),
                Shrink = shrink,
                CloseTimeout = config.Pool?.CloseTimeout
            },
            shrinkStrategy: newStrategy()
        );
    }

    public async Task<IRabbitConnection> GetConnectionAsync(object owner) => await pool.BorrowAsync(owner);

    public Task<IHealthReport> ReportHealthStatusAsync() => pool.ReportHealthStatusAsync();

    public void Dispose() => pool.Dispose();

    public ValueTask DisposeAsync() => pool.DisposeAsync();
}

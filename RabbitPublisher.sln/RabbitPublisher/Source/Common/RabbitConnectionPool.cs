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

    public RabbitConnectionPool(RabbitPublisherConfig config, RabbitConnector connector, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger<RabbitConnectionPool>();
        pool = new AsyncPool<RabbitConnection, IConnection>(
            async () =>
            {
                var name = $"{config.ClientName ?? "FastCSharp.RabbitPublisher"}-{Interlocked.Increment(ref instanceCount):D6}";
                try
                {
                    var connection = await connector.ConnectAsync(config, name, automaticRecovery: true);
                    logger.LogInformation("Created RabbitConnection with name '{ClientProvidedName}'", name);
                    return new RabbitConnection(connection, loggerFactory);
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
                MinSize = config.Pool?.MinSize ?? 1,
                MaxSize = config.Pool?.MaxSize ?? 5,
                Initialize = config.Pool?.Initialize ?? false,
                GatherStats = config.Pool?.GatherStats ?? false,
                DefaultWaitTimeout = config.Pool?.DefaultWaitTimeout ?? TimeSpan.FromMilliseconds(100)
            }
        );
    }

    public async Task<IRabbitConnection> GetConnectionAsync(object owner) => await pool.BorrowAsync(owner);

    public Task<IHealthReport> ReportHealthStatusAsync() => pool.ReportHealthStatusAsync();

    public void Dispose() => pool.Dispose();

    public ValueTask DisposeAsync() => pool.DisposeAsync();
}

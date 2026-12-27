using FastCSharp.RabbitCommon;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FastCSharp.RabbitPublisher.Common;

internal record RabbitExchange(ExchangeConfig Config, TimeSpan Timeout, string PoolName, IRabbitConnectionPool Pool);

/// <summary>
/// Finds an exchange and the connection pool to reach it. There is a pool for each configured publisher.
/// </summary>
internal sealed class RabbitExchanges : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, RabbitExchange> exchanges = new();
    public IEnumerable<RabbitExchange> All => exchanges.Values;

    public RabbitExchanges(IOptions<RabbitConfig> options, RabbitConnector connector, ILoggerFactory loggerFactory, IServiceProvider services)
        : this(options.Value, publisher => new RabbitConnectionPool(PoolName(publisher), publisher, connector, loggerFactory, services))
    {
    }

    internal RabbitExchanges(RabbitConfig config, Func<RabbitPublisherConfig, IRabbitConnectionPool> newPool)
    {
        foreach (var publisher in config.Publishers.Where(p => p.Exchanges.Count > 0))
        {
            var pool = newPool(publisher);
            var poolName = PoolName(publisher);
            foreach (var (key, exchange) in publisher.Exchanges)
            {
                exchanges.Add(key, new(exchange, publisher.Timeout, poolName, pool));
            }
        }
    }

    private static string PoolName(RabbitPublisherConfig publisher) => 
        $"{publisher.Connection}:{publisher.VHost ?? "/"} [{string.Join(", ", publisher.Exchanges.Keys)}]";

    public RabbitExchange Get(string key) => exchanges.TryGetValue(key, out var exchange) 
        ? exchange
        : throw new KeyNotFoundException($"Could not find the exchange '{key}' in the Publishers of section {nameof(RabbitConfig)}. Please check your configuration.");

    public void Dispose()
    {
        foreach (var pool in Pools) pool.Dispose();
    }

    public async ValueTask DisposeAsync() => await Task.WhenAll(Pools.Select(async pool => await pool.DisposeAsync()));

    private IEnumerable<IRabbitConnectionPool> Pools => exchanges.Values.Select(e => e.Pool).Distinct();
}

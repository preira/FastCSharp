using FastCSharp.RabbitCommon;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FastCSharp.RabbitPublisher.Common;

internal record RabbitExchange(ExchangeConfig Config, TimeSpan Timeout, string PoolName, IRabbitConnectionPool Pool);

internal record RabbitDestination(RabbitExchange Exchange, string? Queue, RoutingKeyTemplate RoutingKey);

/// <summary>
/// Finds a destination, or an exchange, and the connection pool to reach it. There is a pool for each configured publisher.
/// </summary>
internal sealed class RabbitExchanges : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, RabbitExchange> exchanges = new();
    private readonly Dictionary<string, RabbitDestination> destinations = new();
    public IEnumerable<RabbitExchange> All => destinations.Values.Select(d => d.Exchange).Concat(exchanges.Values);

    public RabbitExchanges(IOptions<RabbitConfig> options, RabbitConnector connector, ILoggerFactory loggerFactory, IServiceProvider services)
        : this(options.Value, publisher => new RabbitConnectionPool(PoolName(publisher), publisher, connector, loggerFactory, services))
    {
    }

    internal RabbitExchanges(RabbitConfig config, Func<RabbitPublisherConfig, IRabbitConnectionPool> newPool)
    {
        // Before creating any pool, which may already open its connections.
        var routingKeys = config.Publishers.SelectMany(p => p.Destinations).ToDictionary(d => d.Key, d => new RoutingKeyTemplate(d.Key, d.Value.RoutingKey));
        foreach (var publisher in config.Publishers.Where(p => Keys(p).Any()))
        {
            var pool = newPool(publisher);
            var poolName = PoolName(publisher);
            foreach (var (key, destination) in publisher.Destinations)
            {
                var exchange = new RabbitExchange(new() { Name = destination.Exchange }, publisher.Timeout, poolName, pool);
                destinations.Add(key, new(exchange, destination.Queue, routingKeys[key]));
            }
#pragma warning disable CS0618 // They are obsolete, but still accepted.
            foreach (var (key, exchange) in publisher.Exchanges)
            {
                exchanges.Add(key, new(exchange, publisher.Timeout, poolName, pool));
            }
#pragma warning restore CS0618
        }
    }

#pragma warning disable CS0618 // They are obsolete, but still accepted.
    private static IEnumerable<string> Keys(RabbitPublisherConfig publisher) => publisher.Destinations.Keys.Concat(publisher.Exchanges.Keys).Distinct();
#pragma warning restore CS0618

    private static string PoolName(RabbitPublisherConfig publisher) => 
        $"{publisher.Connection}:{publisher.VHost ?? "/"} [{string.Join(", ", Keys(publisher))}]";

    public RabbitDestination GetDestination(string key)
    {
        if (destinations.TryGetValue(key, out var destination)) return destination;
        throw NotFound(key, [.. destinations.Keys]);
    }

    private static ArgumentException NotFound(object? key, string[] keys)
    {
        var existing = keys.Length == 0 ? "none" : string.Join(", ", keys);
        return new ArgumentException($"Could not find the destination '{key}' in the Publishers of section {nameof(RabbitConfig)}. " +
            $"Please check your configuration: the destinations are {existing}.", nameof(key));
    }

    /// <summary>
    /// The pool used by a destination or, if there is none with that key, by an exchange.
    /// </summary>
    /// <param name="key">What was used to inject the pool, which may be anything.</param>
    public IRabbitConnectionPool GetPool(object? key)
    {
        if (key is string name)
        {
            if (destinations.TryGetValue(name, out var destination)) return destination.Exchange.Pool;
            if (exchanges.TryGetValue(name, out var exchange)) return exchange.Pool;
        }
        throw NotFound(key, [.. destinations.Keys.Union(exchanges.Keys)]);
    }

    public RabbitExchange Get(string key) => exchanges.TryGetValue(key, out var exchange) 
        ? exchange
        : throw new KeyNotFoundException($"Could not find the exchange '{key}' in the Publishers of section {nameof(RabbitConfig)}. Please check your configuration.");

    public void Dispose()
    {
        foreach (var pool in Pools) pool.Dispose();
    }

    public async ValueTask DisposeAsync() => await Task.WhenAll(Pools.Select(async pool => await pool.DisposeAsync()));

    private IEnumerable<IRabbitConnectionPool> Pools => All.Select(e => e.Pool).Distinct();
}

using FastCSharp.Exceptions;
using FastCSharp.Pool;
using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;

namespace FastCSharp.RabbitCommon;

/// <summary>
/// RabbitMQ configuration. Connections describe how to reach a cluster and how to authenticate. 
/// Publishers and subscribers choose a connection and a virtual host, and own their exchanges and queues.
/// </summary>
public class RabbitConfig
{
    internal const string DurationFormat = "Write the durations as hh:mm:ss, e.g. 00:00:05 for 5 seconds.";
    private static readonly TimeSpan MaxInterval = TimeSpan.FromHours(1);

    /// <summary>How to reach each cluster. The key is what the publishers and the subscribers have in their Connection.</summary>
    public Dictionary<string, RabbitConnectionConfig> Connections { get; set; } = new();
    /// <summary>The publishers. The ones of the same entry share connections, and the ones of different entries never do.</summary>
    public List<RabbitPublisherConfig> Publishers { get; set; } = new();
    /// <summary>The subscribers, with their queues.</summary>
    public List<RabbitSubscriberConfig> Subscribers { get; set; } = new();

    /// <summary>
    /// Fails on the first inconsistency, so that a bad configuration is noticed before any message is lost.
    /// </summary>
    internal RabbitConfig Validate()
    {
        foreach (var (name, connection) in Connections)
        {
            Ensure(!string.IsNullOrWhiteSpace(connection.HostName) || connection.Hosts?.Count > 0, $"Connection '{name}' has no HostName nor Hosts.");
            Ensure(connection.Credential == null || (connection.UserName == null && connection.Password == null), 
                $"Connection '{name}' must have either a Credential or a UserName and Password, not both.");
            Ensure((connection.UserName == null) == (connection.Password == null), 
                $"Connection '{name}' must have both a UserName and a Password. If the password comes from another source, such as an environment variable, it is missing there.");
            Ensure(connection.Heartbeat == null || (connection.Heartbeat >= TimeSpan.Zero && connection.Heartbeat <= MaxInterval),
                $"The Heartbeat '{connection.Heartbeat}' of the connection '{name}' must be from 0, which leaves it up to the broker, to 1 hour. {DurationFormat}");
            Ensure(connection.NetworkRecoveryInterval == null || (connection.NetworkRecoveryInterval > TimeSpan.Zero && connection.NetworkRecoveryInterval <= MaxInterval),
                $"The NetworkRecoveryInterval '{connection.NetworkRecoveryInterval}' of the connection '{name}' must be positive and up to 1 hour. {DurationFormat}");
        }

        foreach (var connection in Publishers.Concat<RabbitClientConfig>(Subscribers).Select(client => client.Connection))
        {
            Ensure(connection != null && Connections.ContainsKey(connection), 
                $"There is a publisher or subscriber using the connection '{connection}', which is not in Connections.");
        }

        foreach (var publisher in Publishers)
        {
            var keys = string.Join(", ", publisher.Keys);
            Ensure(publisher.Timeout > TimeSpan.Zero && publisher.Timeout.TotalMilliseconds < int.MaxValue,
                $"The Timeout '{publisher.Timeout}' of the publisher of '{keys}' must be positive and less than 24 days. {DurationFormat}");
        }

        var destinations = Publishers.SelectMany(p => p.Destinations).ToList();
        ValidateNames("Destination", destinations.Select(d => (d.Key, d.Value?.Exchange)), nameof(DestinationConfig.Exchange));
        foreach (var (key, destination) in destinations)
        {
            Ensure(destination.RoutingKey == null || destination.Queue == null, $"Destination '{key}' must have either a RoutingKey or a Queue, not both.");
            Ensure(destination.Queue == null || !string.IsNullOrWhiteSpace(destination.Queue), $"The Queue of the destination '{key}' is empty.");
        }
#pragma warning disable CS0618 // It is obsolete, but still accepted.
        ValidateNames("Exchange", Publishers.SelectMany(p => p.Exchanges).Select(e => (e.Key, e.Value?.Name)));
#pragma warning restore CS0618
        ValidateNames("Queue", Subscribers.SelectMany(s => s.Queues).Select(q => (q.Key, q.Value?.Name)));
        foreach (var (key, queue) in Subscribers.SelectMany(s => s.Queues))
        {
            // Any default would be wrong for someone, and they wouldn't notice. See docs/adr/0003.
            Ensure(queue.PrefetchCount != null, $"Queue '{key}' has no PrefetchCount, which is how many messages the broker delivers in advance. " +
                "Use 1 if they take long to process, more if they are fast or the broker is far, or 0 for no limit, which was the default before version 3.");
        }
        return this;
    }

    private static void ValidateNames(string kind, IEnumerable<(string Key, string? Name)> items, string setting = "Name")
    {
        HashSet<string> keys = new();
        foreach (var (key, name) in items)
        {
            Ensure(!string.IsNullOrWhiteSpace(name), $"{kind} '{key}' has no {setting}.");
            Ensure(keys.Add(key), $"{kind} '{key}' is declared more than once. The key must be unique, even across connections and virtual hosts.");
        }
    }

    private static void Ensure(bool condition, string error)
    {
        if (!condition) throw new IncorrectInitializationException($"{nameof(RabbitConfig)}: {error}");
    }
}

/// <summary>
/// How to reach a RabbitMQ cluster and authenticate.
/// </summary>
public class RabbitConnectionConfig
{
    /// <seealso href="https://www.rabbitmq.com/uri-spec.html"/>
    public string? HostName { get; set; }
    /// <seealso href="https://www.rabbitmq.com/networking.html#tcp-ports"/>
    public int? Port { get; set; }
    /// <summary>
    /// The nodes of the cluster. When set, HostName and Port are ignored.
    /// </summary>
    public IList<AmqpTcpEndpoint>? Hosts { get; set; }

    /// <summary>
    /// To use TLS, for HostName and for the Hosts that don't have their own. The default port becomes 5671, 
    /// and the certificate of the server must be valid for the ServerName, by default the name of the host.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/docs/ssl"/>
    public SslOption? Ssl { get; set; }

    /// <summary>The user. It goes together with the Password.</summary>
    public string? UserName { get; set; }
    /// <summary>The password of the user. Keep it out of the source code, for example in an environment variable.</summary>
    public string? Password { get; set; }
    /// <summary>
    /// The key of an <see cref="ICredentialsProvider"/> registered as a keyed service, to be used instead of 
    /// UserName and Password. Suits any other kind of authentication, such as OAuth 2 tokens or a secrets vault.
    /// </summary>
    public string? Credential { get; set; }

    /// <summary>
    /// How long without news from the broker until the connection is considered lost, 60 seconds by default. 
    /// The lowest between this and the one of the broker applies. With 0, it is the one of the broker.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/heartbeats.html"/>
    public TimeSpan? Heartbeat { get; set; }
    /// <summary>
    /// How long to wait between attempts to recover a lost connection, 5 seconds by default.
    /// </summary>
    public TimeSpan? NetworkRecoveryInterval { get; set; }
    /// <summary>
    /// Whether publishers and subscribers recover by themselves when the connection is lost. Enabled by default.
    /// </summary>
    public bool AutomaticRecoveryEnabled { get; set; } = true;
    /// <summary>
    /// The maximum number of channels in each connection, 0 if unlimited. It also limits the MaxChannels of the publishers.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/channels.html"/>
    public ushort? ChannelMax { get; set; }
}

/// <summary>
/// What the publishers and the subscribers have in common: how they connect.
/// </summary>
public abstract class RabbitClientConfig
{
    /// <summary>
    /// The key of the connection in <see cref="RabbitConfig.Connections"/>.
    /// </summary>
    public string? Connection { get; set; }
    /// <summary>
    /// The virtual host. When omitted, the default one ("/") is used.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/vhosts.html"/>
    public string? VHost { get; set; }
    /// <summary>
    /// The name shown for these connections in the RabbitMQ Management UI.
    /// </summary>
    public string? ClientName { get; set; }
}

/// <summary>
/// Where to publish to, and through which connections.
/// </summary>
public class RabbitPublisherConfig : RabbitClientConfig
{
    /// <summary>
    /// How long to wait for the broker to confirm a message, or a batch of messages.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How many connections and channels to use.</summary>
    public RabbitPoolConfig? Pool { get; set; }
    /// <summary>
    /// Where to publish to. The application chooses one by its key, without knowing what it is.
    /// </summary>
    public Dictionary<string, DestinationConfig> Destinations { get; set; } = new();
    /// <summary>The exchanges, by the key that is given to ForExchange.</summary>
    [Obsolete("Use Destinations. See the README of FastCSharp.RabbitPublisher.")]
    public Dictionary<string, ExchangeConfig> Exchanges { get; set; } = new();

    /// <summary>
    /// The keys of its destinations and exchanges.
    /// </summary>
#pragma warning disable CS0618 // They are obsolete, but still accepted.
    internal IEnumerable<string> Keys => Destinations.Keys.Concat(Exchanges.Keys).Distinct();
#pragma warning restore CS0618
}

/// <summary>
/// An exchange, optionally with a routing key or a queue.
/// </summary>
public class DestinationConfig
{
    /// <summary>
    /// The name of the exchange.
    /// </summary>
    public string? Exchange { get; set; }
    /// <summary>
    /// Who receives the message is up to the topology, and may be no one.
    /// It may have names in braces, such as order.{country}, whose values are given by the code when it chooses the destination.
    /// </summary>
    public string? RoutingKey { get; set; }
    /// <summary>
    /// The name of the queue, which is also the routing key. Publishing fails if the message doesn't reach any queue.
    /// </summary>
    public string? Queue { get; set; }
}

/// <summary>
/// MinSize and MaxSize are the number of connections, by default 1 and 5.
/// </summary>
public class RabbitPoolConfig : PoolConfig
{
    /// <summary>The MaxChannels when it isn't in the configuration.</summary>
    public const int DefaultMaxChannels = 10;

    /// <summary>
    /// How many channels each connection may have, 10 by default. Another connection is only opened when the others reach it.
    /// Each channel publishes one message, or one batch, at a time.
    /// </summary>
    public int? MaxChannels { get; set; }
}

/// <summary>
/// An exchange, with the queues and the routing keys that may be chosen. Prefer a <see cref="DestinationConfig"/>.
/// </summary>
public class ExchangeConfig
{
    /// <summary>The name of the exchange.</summary>
    public string? Name { get; set; }
    /// <summary>
    /// It isn't used: the type of an exchange is up to the topology. Accepted so that the existing configurations remain valid.
    /// </summary>
    [Obsolete("It isn't used. The type of an exchange is up to the topology.")]
    public string? Type { get; set; }
    /// <summary>The names of the queues, by the key that is given to ForQueue.</summary>
    public IDictionary<string, string?>? Queues { get; set; }
    /// <summary>The routing keys that may be given to ForRouting.</summary>
    public IList<string>? RoutingKeys { get; set; }
}

/// <summary>
/// The queues to consume, and through which connection.
/// </summary>
public class RabbitSubscriberConfig : RabbitClientConfig
{
    /// <summary>The queues, by the key that is given to AddRabbitSubscriber. Each key must be unique in the whole configuration.</summary>
    public Dictionary<string, QueueConfig> Queues { get; set; } = new();
}

/// <summary>
/// A queue, and how to consume it.
/// </summary>
public class QueueConfig
{
    /// <summary>The name of the queue.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// The maximum number of messages that the server delivers in advance, before the previous ones are acknowledged. 
    /// Required. 0 to leave it to the server.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/consumer-prefetch.html"/>
    public ushort? PrefetchCount { get; set; }

    /// <summary>
    /// Logs a warning every time a message is delivered again this number of times, 0 to disable. 
    /// Should be lower than the delivery limit of the queue. Only quorum queues count the deliveries.
    /// </summary>
    /// <seealso href="https://www.rabbitmq.com/docs/quorum-queues#poison-message-handling"/>
    public int RedeliveriesPerWarning { get; set; } = 5;

    /// <summary>
    /// The name of a registered circuit breaker, which wraps the callback. By default there is none, and the callback may also be wrapped by the code.
    /// </summary>
    public string? CircuitBreaker { get; set; }

    /// <summary>The settings of the application for this queue, available in the Options of the subscriber. The library doesn't use them.</summary>
    public IConfigurationSection? Options { get; set; }
}

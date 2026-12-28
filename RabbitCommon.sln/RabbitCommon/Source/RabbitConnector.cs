using FastCSharp.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace FastCSharp.RabbitCommon;

/// <summary>
/// Opens RabbitMQ connections according to the configuration. Shared by publishers and subscribers.
/// </summary>
public sealed class RabbitConnector
{
    private static readonly TimeSpan RenewalRetryInterval = TimeSpan.FromSeconds(30);
    private readonly RabbitConfig config;
    private readonly Dictionary<string, ICredentialsProvider> credentials = new();
    private readonly ILogger logger;

    internal RabbitConnector(IOptions<RabbitConfig> options, IServiceProvider services, ILogger<RabbitConnector> logger)
    {
        config = options.Value;
        this.logger = logger;
        foreach (var key in config.Connections.Values.Select(c => c.Credential).OfType<string>().Distinct())
        {
            credentials[key] = services.GetKeyedService<ICredentialsProvider>(key) ?? throw new IncorrectInitializationException(
                $"There is no {nameof(ICredentialsProvider)} registered with the key '{key}'. Register it with services.AddKeyedSingleton<{nameof(ICredentialsProvider)}>(\"{key}\", ...).");
        }
    }

    public async Task<IConnection> ConnectAsync(RabbitClientConfig client, string clientName)
    {
        var factory = NewConnectionFactory(client, clientName);
        var connection = await factory.CreateConnectionAsync();
        if (factory.CredentialsProvider != null)
        {
            _ = RenewCredentialsAsync(connection, factory.CredentialsProvider, factory.AutomaticRecoveryEnabled);
        }
        return connection;
    }

    /// <summary>
    /// Whether the connections of this client recover by themselves when they are lost.
    /// </summary>
    public bool IsRecoverable(RabbitClientConfig client) => config.Connections[client.Connection!].AutomaticRecoveryEnabled;

    internal ConnectionFactory NewConnectionFactory(RabbitClientConfig client, string clientName)
    {
        var connection = config.Connections[client.Connection!];
        var factory = new ConnectionFactory
        {
            ClientProvidedName = clientName,
            AutomaticRecoveryEnabled = connection.AutomaticRecoveryEnabled
        };

        if (connection.HostName != null) factory.HostName = connection.HostName;
        if (connection.Port != null) factory.Port = (int)connection.Port;
        if (connection.Ssl != null) factory.Ssl = connection.Ssl;
        if (connection.Hosts?.Count > 0) factory.EndpointResolverFactory = _ => new DefaultEndpointResolver(connection.Hosts);
        if (client.VHost != null) factory.VirtualHost = client.VHost;
        if (connection.UserName != null) factory.UserName = connection.UserName;
        if (connection.Password != null) factory.Password = connection.Password;
        if (connection.Credential != null) factory.CredentialsProvider = credentials[connection.Credential];
        if (connection.Heartbeat != null) factory.RequestedHeartbeat = (TimeSpan)connection.Heartbeat;
        if (connection.NetworkRecoveryInterval != null) factory.NetworkRecoveryInterval = (TimeSpan)connection.NetworkRecoveryInterval;
        if (connection.ChannelMax != null) factory.RequestedChannelMax = (ushort)connection.ChannelMax;

        return factory;
    }

    /// <summary>
    /// The broker closes the connection when its token expires. For credentials with an expiration, 
    /// this sends new ones after two thirds of their validity and until the connection is closed for good.
    /// </summary>
    internal async Task RenewCredentialsAsync(IConnection connection, ICredentialsProvider provider, bool automaticRecovery)
    {
        using var closed = new CancellationTokenSource();
        connection.ConnectionShutdownAsync += (_, args) =>
        {
            // With automatic recovery, only a shutdown requested by the application is final.
            if (args.Initiator == ShutdownInitiator.Application || !automaticRecovery) Cancel(closed);
            return Task.CompletedTask;
        };

        TimeSpan? wait = null;
        while (true)
        {
            try
            {
                if (wait != null) await Task.Delay((TimeSpan)wait, closed.Token);
                var current = await provider.GetCredentialsAsync(closed.Token);
                // The first credentials were already used for opening the connection.
                if (wait != null) await connection.UpdateSecretAsync(current.Password, "Credentials renewed", closed.Token);
                if (current.ValidUntil == null) return;
                wait = current.ValidUntil * 2 / 3;
            }
            catch (Exception e) when (e is ObjectDisposedException || closed.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not renew the credentials '{Name}'. Retrying in {Interval}.", provider.Name, RenewalRetryInterval);
                wait = RenewalRetryInterval;
            }
        }
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { /* The renewal had already ended. */ }
    }
}

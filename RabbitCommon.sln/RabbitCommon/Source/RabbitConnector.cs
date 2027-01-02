using System.Diagnostics;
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
    // A delay has a limit, and renewing sooner does no harm.
    private static readonly TimeSpan MaxRenewalInterval = TimeSpan.FromDays(1);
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

    /// <summary>
    /// The connection may outlive whoever opens it, so it doesn't keep their context: the scope of the log, the trace and everything else in an AsyncLocal.
    /// </summary>
    public Task<IConnection> ConnectAsync(RabbitClientConfig client, string clientName)
    {
        if (ExecutionContext.IsFlowSuppressed()) return Task.Run(() => OpenAsync(client, clientName));
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => OpenAsync(client, clientName));
    }

    private async Task<IConnection> OpenAsync(RabbitClientConfig client, string clientName)
    {
        var factory = NewConnectionFactory(client, clientName);
        var requested = Stopwatch.GetTimestamp();
        var connection = await factory.CreateConnectionAsync();
        connection.ConnectionRecoveryErrorAsync += (_, args) =>
        {
            // Otherwise only the reason why it was lost would be known, and not why it doesn't recover.
            logger.LogWarning(args.Exception, "Could not recover the connection '{Name}'. Trying again in {Interval}.", clientName, factory.NetworkRecoveryInterval);
            return Task.CompletedTask;
        };
        if (factory.CredentialsProvider != null)
        {
            _ = RenewCredentialsAsync(connection, factory.CredentialsProvider, factory.AutomaticRecoveryEnabled, requested);
        }
        return connection;
    }

    /// <summary>
    /// Whether the connections of this client recover by themselves when they are lost.
    /// </summary>
    public bool IsRecoverable(RabbitClientConfig client) => config.Connections[client.Connection!].AutomaticRecoveryEnabled;

    /// <summary>
    /// How many channels each connection of this client may have, according to its configuration. Null if there is no limit.
    /// </summary>
    public int? ChannelMax(RabbitClientConfig client) => config.Connections[client.Connection!].ChannelMax is > 0 and var max ? max : null;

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
    /// <param name="connection">The connection to keep open.</param>
    /// <param name="provider">Gives the credentials.</param>
    /// <param name="automaticRecovery">Whether the connection recovers by itself when it is lost.</param>
    /// <param name="requested">When the connection started to open, which may take long. The ones that it used were issued after it.</param>
    internal async Task RenewCredentialsAsync(IConnection connection, ICredentialsProvider provider, bool automaticRecovery, long requested)
    {
        using var closed = new CancellationTokenSource();
        CancelWhenClosed(closed, connection, automaticRecovery);

        TimeSpan? wait = null;
        TimeSpan? validity = null;
        while (true)
        {
            try
            {
                if (wait != null) await Task.Delay((TimeSpan)wait, closed.Token);
                var asked = wait == null ? requested : Stopwatch.GetTimestamp();
                var current = await provider.GetCredentialsAsync(closed.Token);
                // The first credentials were already used for opening the connection.
                if (wait != null) await connection.UpdateSecretAsync(current.Password, "Credentials renewed", closed.Token);
                if (current.ValidUntil == null) return;
                (validity, requested) = (current.ValidUntil, asked);
                wait = Max(Min((TimeSpan)validity * 2 / 3, MaxRenewalInterval) - Stopwatch.GetElapsedTime(asked), TimeSpan.Zero);
            }
            catch (Exception e) when (e is ObjectDisposedException || closed.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                wait = RetryInterval(validity - Stopwatch.GetElapsedTime(requested));
                logger.LogError(e, "Could not renew the credentials '{Name}'. Retrying in {Interval}.", provider.Name, wait);
            }
        }
    }

    /// <summary>
    /// There must be time for several attempts before the credentials expire. After that the connection was already lost, so there is no hurry.
    /// </summary>
    private static TimeSpan RetryInterval(TimeSpan? remaining) => 
        remaining > TimeSpan.Zero ? Min(RenewalRetryInterval, Max((TimeSpan)remaining / 4, TimeSpan.FromSeconds(1))) : RenewalRetryInterval;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static void CancelWhenClosed(CancellationTokenSource source, IConnection connection, bool automaticRecovery) =>
        connection.ConnectionShutdownAsync += (_, args) =>
        {
            // With automatic recovery, only a shutdown requested by the application is final.
            if (args.Initiator == ShutdownInitiator.Application || !automaticRecovery) Cancel(source);
            return Task.CompletedTask;
        };

    private static void Cancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { /* The renewal had already ended. */ }
    }
}

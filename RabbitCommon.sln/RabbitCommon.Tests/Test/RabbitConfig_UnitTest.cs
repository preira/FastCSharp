using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace FastCSharp.RabbitCommon.Tests;

public class RabbitConfigTests
{
    private const string Json = """
    {
      "RabbitConfig": {
        "Connections": {
          "MAIN": { "HostName": "main-host", "Port": 5673, "UserName": "user", "Password": "pass", "ChannelMax": 7 },
          "CLOUD": { "Hosts": [ { "HostName": "node-1" }, { "HostName": "node-2" } ], "Credential": "cloud-token" }
        },
        "Publishers": [
          { "Connection": "MAIN", "VHost": "sales", "Destinations": { "ORDERS": { "Exchange": "orders", "RoutingKey": "new" } } },
          { "Connection": "MAIN", "VHost": "billing", "Pool": { "MaxChannels": 3 }, "Timeout": "00:00:03", "Destinations": { "INVOICES": { "Exchange": "invoices", "Queue": "invoices.q" } } }
        ],
        "Subscribers": [
          { "Connection": "CLOUD", "Queues": { "ORDERS_Q": { "Name": "orders.q", "PrefetchCount": 5 } } }
        ]
      }
    }
    """;

    private static readonly string[] ClusterHosts = ["node-1", "node-2"];

    private static ServiceProvider Services(string json, ICredentialsProvider? credentials = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRabbitConfig(new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build());
        if (credentials != null) services.AddKeyedSingleton("cloud-token", credentials);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void OneConnectionServesSeveralVirtualHosts()
    {
        using var services = Services(Json, Mock.Of<ICredentialsProvider>());
        var config = services.GetRequiredService<IOptions<RabbitConfig>>().Value;
        var connector = services.GetRequiredService<RabbitConnector>();

        var sales = connector.NewConnectionFactory(config.Publishers[0], "client");
        var billing = connector.NewConnectionFactory(config.Publishers[1], "client");

        Assert.Equal(("main-host", 5673, "sales", "user", "pass"), (sales.HostName, sales.Port, sales.VirtualHost, sales.UserName, sales.Password));
        Assert.Equal(("main-host", "billing"), (billing.HostName, billing.VirtualHost));
        Assert.Equal(7, sales.RequestedChannelMax);
        Assert.Equal(7, connector.ChannelMax(config.Publishers[0]));
        Assert.Null(connector.ChannelMax(config.Subscribers[0]));
        Assert.True(sales.AutomaticRecoveryEnabled);
        Assert.Equal(TimeSpan.FromSeconds(10), config.Publishers[0].Timeout);
        Assert.Equal(TimeSpan.FromSeconds(3), config.Publishers[1].Timeout);
    }

    [Fact]
    public void ClusterAndCredentialFromTheContainer()
    {
        var credentials = Mock.Of<ICredentialsProvider>();
        using var services = Services(Json, credentials);
        var config = services.GetRequiredService<IOptions<RabbitConfig>>().Value;

        var factory = services.GetRequiredService<RabbitConnector>().NewConnectionFactory(config.Subscribers[0], "client");

        Assert.Same(credentials, factory.CredentialsProvider);
        Assert.Equal("/", factory.VirtualHost);
        Assert.True(factory.AutomaticRecoveryEnabled);
        Assert.Equal(ClusterHosts, factory.EndpointResolverFactory([]).All().Select(e => e.HostName).Order());
    }

    [Fact]
    public void MissingCredentialThrows()
    {
        using var services = Services(Json);
        var error = Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<RabbitConnector>());
        Assert.Contains("cloud-token", error.Message);
    }

    [Theory]
    [InlineData("\"Connection\": \"CLOUD\"", "\"Connection\": \"NOPE\"", "NOPE")]
    [InlineData("\"INVOICES\"", "\"ORDERS\"", "more than once")]
    [InlineData("\"Name\": \"orders.q\",", "", "ORDERS_Q")]
    [InlineData("\"Exchange\": \"orders\",", "", "Destination 'ORDERS' has no Exchange")]
    [InlineData("\"RoutingKey\": \"new\"", "\"RoutingKey\": \"new\", \"Queue\": \"q\"", "either a RoutingKey or a Queue")]
    [InlineData("\"invoices.q\"", "\" \"", "The Queue of the destination 'INVOICES' is empty")]
    [InlineData("\"Exchange\": \"orders\"", "\"Name\": \"orders\"", "Exchange, RoutingKey, Queue")]
    [InlineData("\"Destinations\": { \"INVOICES\"", "\"Exchanges\": { \"X\": { } }, \"Destinations\": { \"INVOICES\"", "Exchange 'X' has no Name")]
    [InlineData("\"HostName\": \"main-host\",", "", "MAIN")]
    [InlineData("\"UserName\": \"user\",", "\"UserName\": \"user\", \"Credential\": \"cloud-token\",", "not both")]
    [InlineData("\"Password\": \"pass\",", "", "both a UserName and a Password")]
    [InlineData("\"UserName\": \"user\",", "", "both a UserName and a Password")]
    [InlineData("\"HostName\": \"main-host\"", "\"HostName\": \"\"", "MAIN")]
    [InlineData("\"HostName\": \"node-1\"", "\"Port\": 1", "'RabbitConfig:Connections:CLOUD:Hosts:0' has no HostName")]
    [InlineData("\"HostName\": \"main-host\"", "\"HostName\": \"main-host\", \"Ssl\": { \"ServerName\": \"x\" }", "MAIN:Ssl' must have Enabled")]
    [InlineData("{ \"HostName\": \"node-1\" }", "{ }", "'RabbitConfig:Connections:CLOUD:Hosts:0' has no HostName")]
    [InlineData(", \"PrefetchCount\": 5", "", "Queue 'ORDERS_Q' has no PrefetchCount")]
    [InlineData("\"PrefetchCount\"", "\"PrefetchCont\"", "'RabbitConfig:Subscribers:0:Queues:ORDERS_Q:PrefetchCont'")]
    [InlineData("\"PrefetchCount\": 5", "\"PrefetchCount\": 100000", "RabbitConfig:Subscribers:0:Queues:ORDERS_Q:PrefetchCount")]
    [InlineData("\"PrefetchCount\"", "\"PrefetchSize\"", "Unknown setting")]
    [InlineData("\"VHost\": \"billing\"", "\"VHots\": \"billing\"", "'RabbitConfig:Publishers:1:VHots'")]
    [InlineData("\"HostName\": \"node-1\"", "\"HostNme\": \"node-1\"", "Hosts:0:HostNme'")]
    [InlineData("\"MaxChannels\": 3", "\"Shrink\": { \"Perid\": \"00:01:00\" }", "Pool:Shrink:Perid'")]
    [InlineData("\"Publishers\"", "\"Publisers\"", "'RabbitConfig:Publisers'")]
    [InlineData("\"00:00:03\"", "\"3s\"", "'RabbitConfig:Publishers:1:Timeout'")]
    [InlineData("\"00:00:03\"", "\"00:00:00\"", "INVOICES")]
    [InlineData("\"00:00:03\"", "\"-00:00:03\"", "INVOICES")]
    [InlineData("\"00:00:03\"", "\"30\"", "hh:mm:ss")]
    [InlineData("\"ChannelMax\": 7", "\"Heartbeat\": \"-00:00:10\"", "Heartbeat")]
    [InlineData("\"ChannelMax\": 7", "\"Heartbeat\": \"60\"", "hh:mm:ss")]
    [InlineData("\"ChannelMax\": 7", "\"NetworkRecoveryInterval\": \"5\"", "hh:mm:ss")]
    [InlineData("\"ChannelMax\": 7", "\"NetworkRecoveryInterval\": \"00:00:00\"", "NetworkRecoveryInterval")]
    public void InconsistentConfigurationThrows(string valid, string invalid, string message)
    {
        var inconsistent = Json.Replace(valid, invalid);
        Assert.NotEqual(Json, inconsistent);
        using var services = Services(inconsistent);
        var error = Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<IOptions<RabbitConfig>>().Value);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void WhatBelongsToTheApplicationOrIsObsoleteIsAccepted()
    {
        using var services = Services(Json
            .Replace("\"PrefetchCount\": 5", "\"PrefetchCount\": 0, \"Options\": { \"Mine\": { \"X\": 1 } }")
            // With the same key as a destination, while the application isn't migrated.
            .Replace("\"VHost\": \"sales\"", "\"Exchanges\": { \"ORDERS\": { \"name\": \"orders\", \"Type\": \"topic\", \"Queues\": { \"Q\": \"q\" }, \"RoutingKeys\": [ \"new\" ] } }"));
        var config = services.GetRequiredService<IOptions<RabbitConfig>>().Value;
        Assert.Equal("1", config.Subscribers[0].Queues["ORDERS_Q"].Options!["Mine:X"]);
#pragma warning disable CS0618 // It must still work.
        Assert.Equal("orders", config.Publishers[0].Exchanges["ORDERS"].Name);
#pragma warning restore CS0618
    }

    [Theory]
    [InlineData("\"HostName\": \"a\", \"Ssl\": { \"Enabled\": true }", "a:5671:a")]
    [InlineData("\"HostName\": \"a\", \"Port\": 7000, \"Ssl\": { \"Enabled\": true, \"ServerName\": \"s\" }", "a:7000:s")]
    [InlineData("\"HostName\": \"a\", \"Ssl\": { \"Enabled\": false }", "a:5672:")]
    [InlineData("\"HostName\": \"a\"", "a:5672:")]
    [InlineData("\"Hosts\": [ { \"HostName\": \"a\" }, { \"HostName\": \"b\", \"Port\": 7000 } ], \"Ssl\": { \"Enabled\": true }", "a:5671:a b:7000:b")]
    [InlineData("\"Hosts\": [ { \"HostName\": \"a\", \"Ssl\": { \"Enabled\": false } }, { \"HostName\": \"b\" } ], \"Ssl\": { \"Enabled\": true }", "a:5672: b:5671:b")]
    [InlineData("\"Hosts\": [ { \"HostName\": \"a\", \"Ssl\": { \"Enabled\": true } }, { \"HostName\": \"b\" } ]", "a:5671:a b:5672:")]
    public void TlsIsUsedWhenEnabled(string connection, string expected)
    {
        using var services = Services($$"""{ "RabbitConfig": { "Connections": { "C": { {{connection}} } }, "Publishers": [ { "Connection": "C" } ] } }""");
        var factory = services.GetRequiredService<RabbitConnector>()
            .NewConnectionFactory(services.GetRequiredService<IOptions<RabbitConfig>>().Value.Publishers[0], "client");
        var endpoints = factory.EndpointResolverFactory?.Invoke([]).All() is { } all && all.Any() ? all : [factory.Endpoint];
        Assert.Equal(expected, string.Join(" ", endpoints.OrderBy(e => e.HostName).Select(e => $"{e.HostName}:{e.Port}:{(e.Ssl.Enabled ? e.Ssl.ServerName : "")}")));
    }

    [Theory]
    [InlineData("\"HostName\": \"127.0.0.1\", \"Port\": {0}, \"Ssl\": { \"Enabled\": true }", true)]
    [InlineData("\"Hosts\": [ { \"HostName\": \"127.0.0.1\", \"Port\": {0} } ], \"Ssl\": { \"Enabled\": true }", true)]
    [InlineData("\"HostName\": \"127.0.0.1\", \"Port\": {0}", false)]
    public async Task TheConnectionStartsWithTlsWhenEnabled(string connection, bool isTls)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        connection = connection.Replace("{0}", $"{((IPEndPoint)server.LocalEndpoint).Port}");
        using var services = Services($$"""{ "RabbitConfig": { "Connections": { "C": { {{connection}} } }, "Publishers": [ { "Connection": "C" } ] } }""");
        var connecting = services.GetRequiredService<RabbitConnector>()
            .ConnectAsync(services.GetRequiredService<IOptions<RabbitConfig>>().Value.Publishers[0], "client");

        var first = new byte[1];
        using (var client = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10))) await client.GetStream().ReadExactlyAsync(first);
        server.Stop();
        // The first byte of a TLS handshake, or of "AMQP".
        Assert.Equal(isTls ? 22 : (byte)'A', first[0]);
        await Assert.ThrowsAnyAsync<Exception>(() => connecting.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task ExpiringCredentialsAreRenewedUntilTheConnectionCloses()
    {
        var count = 0;
        var provider = new Mock<ICredentialsProvider>();
        provider.Setup(p => p.GetCredentialsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Credentials("token", "", $"token-{++count}", TimeSpan.FromMilliseconds(30)));
        var renewedTwice = new TaskCompletionSource();
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.UpdateSecretAsync("token-3", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => renewedTwice.TrySetResult()).Returns(Task.CompletedTask);

        using var services = Services(Json, provider.Object);
        var renewal = services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: false, Stopwatch.GetTimestamp());

        await renewedTwice.Task.WaitAsync(TimeSpan.FromSeconds(10));
        connection.Verify(c => c.UpdateSecretAsync("token-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        connection.Verify(c => c.UpdateSecretAsync("token-2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        await connection.RaiseAsync(c => c.ConnectionShutdownAsync += null, connection.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
        await renewal.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AFailedRenewalIsTriedAgainBeforeTheCredentialsExpire()
    {
        var count = 0;
        var provider = new Mock<ICredentialsProvider>();
        provider.Setup(p => p.GetCredentialsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++count == 2 ? throw new IOException("identity provider down") : new Credentials("token", "", $"token-{count}", TimeSpan.FromSeconds(6)));
        var renewed = new TaskCompletionSource();
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.UpdateSecretAsync("token-3", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => renewed.TrySetResult()).Returns(Task.CompletedTask);

        using var services = Services(Json, provider.Object);
        _ = services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: false, Stopwatch.GetTimestamp());
        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5.9));
        connection.Verify(c => c.UpdateSecretAsync("token-3", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        await connection.RaiseAsync(c => c.ConnectionShutdownAsync += null, connection.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
    }

    [Fact]
    public async Task TheTimeToOpenTheConnectionCountsForTheRenewal()
    {
        var count = 0;
        var provider = new Mock<ICredentialsProvider>();
        provider.Setup(p => p.GetCredentialsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Credentials("token", "", $"token-{++count}", TimeSpan.FromMinutes(1)));
        var renewed = new TaskCompletionSource();
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.UpdateSecretAsync("token-2", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => renewed.TrySetResult()).Returns(Task.CompletedTask);

        using var services = Services(Json, provider.Object);
        // It took 50 of the 60 seconds of the first one, so there are 10 left. The next one is only renewed after 40.
        var requested = Stopwatch.GetTimestamp() - 50 * Stopwatch.Frequency;
        _ = services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: false, requested);
        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        Assert.Equal(2, count);
        await connection.RaiseAsync(c => c.ConnectionShutdownAsync += null, connection.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
    }

    [Fact]
    public async Task CredentialsWithALongValidityDoNotFail()
    {
        var provider = new Mock<ICredentialsProvider>();
        provider.Setup(p => p.GetCredentialsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Credentials("token", "", "token", TimeSpan.FromDays(365)));
        provider.Setup(p => p.Name).Throws(new InvalidOperationException("Only used to log an error"));
        var connection = new Mock<IConnection>();

        using var services = Services(Json, provider.Object);
        var renewal = services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: false, Stopwatch.GetTimestamp());
        await Task.Delay(200);
        Assert.False(renewal.IsCompleted);
        await connection.RaiseAsync(c => c.ConnectionShutdownAsync += null, connection.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
        await renewal.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CredentialsWithoutExpirationAreNotRenewed()
    {
        var provider = new Mock<ICredentialsProvider>();
        provider.Setup(p => p.GetCredentialsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Credentials("basic", "user", "pass", null));
        var connection = new Mock<IConnection>();

        using var services = Services(Json, provider.Object);
        await services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: true, Stopwatch.GetTimestamp())
            .WaitAsync(TimeSpan.FromSeconds(10));

        connection.Verify(c => c.UpdateSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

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
          { "Connection": "MAIN", "VHost": "sales", "Exchanges": { "ORDERS": { "Name": "orders", "RoutingKeys": [ "new" ] } } },
          { "Connection": "MAIN", "VHost": "billing", "Timeout": "00:00:03", "Exchanges": { "INVOICES": { "Name": "invoices" } } }
        ],
        "Subscribers": [
          { "Connection": "CLOUD", "Queues": { "ORDERS_Q": { "Name": "orders.q", "PrefetchCount": 5 } } }
        ]
      }
    }
    """;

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

        var sales = connector.NewConnectionFactory(config.Publishers[0], "client", automaticRecovery: true);
        var billing = connector.NewConnectionFactory(config.Publishers[1], "client", automaticRecovery: true);

        Assert.Equal(("main-host", 5673, "sales", "user", "pass"), (sales.HostName, sales.Port, sales.VirtualHost, sales.UserName, sales.Password));
        Assert.Equal(("main-host", "billing"), (billing.HostName, billing.VirtualHost));
        Assert.Equal(7, sales.RequestedChannelMax);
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

        var factory = services.GetRequiredService<RabbitConnector>().NewConnectionFactory(config.Subscribers[0], "client", automaticRecovery: false);

        Assert.Same(credentials, factory.CredentialsProvider);
        Assert.Equal("/", factory.VirtualHost);
        Assert.False(factory.AutomaticRecoveryEnabled);
        Assert.Equal(new[] { "node-1", "node-2" }, factory.EndpointResolverFactory([]).All().Select(e => e.HostName).Order());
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
    [InlineData("\"HostName\": \"main-host\",", "", "MAIN")]
    [InlineData("\"UserName\": \"user\",", "\"UserName\": \"user\", \"Credential\": \"cloud-token\",", "not both")]
    public void InconsistentConfigurationThrows(string valid, string invalid, string message)
    {
        Assert.Contains(valid, Json);
        using var services = Services(Json.Replace(valid, invalid));
        var error = Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<IOptions<RabbitConfig>>().Value);
        Assert.Contains(message, error.Message);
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
        var renewal = services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: false);

        await renewedTwice.Task.WaitAsync(TimeSpan.FromSeconds(10));
        connection.Verify(c => c.UpdateSecretAsync("token-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        connection.Verify(c => c.UpdateSecretAsync("token-2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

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
        await services.GetRequiredService<RabbitConnector>().RenewCredentialsAsync(connection.Object, provider.Object, automaticRecovery: true)
            .WaitAsync(TimeSpan.FromSeconds(10));

        connection.Verify(c => c.UpdateSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

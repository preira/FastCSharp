using System.Net;
using System.Net.Sockets;
using FastCSharp.Exceptions;
using FastCSharp.Observability;
using FastCSharp.Publisher;
using FastCSharp.RabbitPublisher.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastCSharp.RabbitPublisher.Tests;

public class InjectionTests
{
    private static readonly string[] PoolNames = ["ONE:/ [EX_1, OLD]", "TWO:billing [EX_2]"];

    private static Dictionary<string, string?> Settings(int port1 = 1, int port2 = 1) => new()
    {
        ["RabbitConfig:Connections:ONE:HostName"] = "127.0.0.1",
        ["RabbitConfig:Connections:ONE:Port"] = $"{port1}",
        ["RabbitConfig:Connections:TWO:Hosts:0:HostName"] = "127.0.0.1",
        ["RabbitConfig:Connections:TWO:Hosts:0:Port"] = $"{port2}",
        ["RabbitConfig:Publishers:0:Connection"] = "ONE",
        ["RabbitConfig:Publishers:0:Pool:MaxSize"] = "1",
        ["RabbitConfig:Publishers:0:Pool:DefaultWaitTimeout"] = "00:00:02",
        ["RabbitConfig:Publishers:0:Destinations:EX_1:Exchange"] = "ex.1",
        // Obsolete, but must still work.
        ["RabbitConfig:Publishers:0:Exchanges:OLD:Name"] = "ex.old",
        ["RabbitConfig:Publishers:0:Exchanges:EX_1:Name"] = "ex.1",
        ["RabbitConfig:Publishers:1:Connection"] = "TWO",
        ["RabbitConfig:Publishers:1:VHost"] = "billing",
        ["RabbitConfig:Publishers:1:Pool:MaxSize"] = "1",
        ["RabbitConfig:Publishers:1:Pool:DefaultWaitTimeout"] = "00:00:02",
        ["RabbitConfig:Publishers:1:Destinations:EX_2:Exchange"] = "ex.2",
    };

    private static ServiceProvider Services(Dictionary<string, string?> settings, string sectionName = "RabbitConfig")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRabbitPublisher<string>(configuration, sectionName);
        services.AddRabbitPublisher<int>(configuration, sectionName);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void ThereIsOnePoolPerConfiguredPublisher()
    {
        using var services = Services(Settings());
        using var scope = services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAsyncPublisher<int>>());

        var pool = services.GetRequiredKeyedService<IRabbitConnectionPool>("EX_1");
        Assert.Same(pool, services.GetRequiredKeyedService<IRabbitConnectionPool>("OLD"));
        Assert.NotSame(pool, services.GetRequiredKeyedService<IRabbitConnectionPool>("EX_2"));
    }

    [Fact]
    public void InvalidStatsLogScheduleThrowsWhenAPublisherIsInjected()
    {
        var settings = Settings();
        settings["RabbitConfig:Publishers:1:Pool:GatherStats"] = "true";
        settings["RabbitConfig:Publishers:1:Pool:StatsLog:Schedule"] = "0 25 * * *";
        using var services = Services(settings);
        using var scope = services.CreateScope();

        var error = Assert.Throws<IncorrectInitializationException>(() => scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>());
        Assert.Contains("TWO:billing [EX_2]", error.Message);
        Assert.Contains("'0 25 * * *'", error.Message);
    }

    [Fact]
    public void CustomSectionName()
    {
        var settings = Settings().ToDictionary(s => s.Key.Replace("RabbitConfig", "Custom"), s => s.Value);
        using var services = Services(settings, "Custom");
        using var scope = services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>().To("EX_2"));
    }

    [Theory]
    [InlineData("EX_1", true)]
    [InlineData("EX_2", false)]
    public async Task DestinationUsesItsOwnConnection(string destination, bool isFirst)
    {
        // Fake brokers that only count the connections: enough to see which one the publisher reaches for.
        using var broker1 = new FakeBroker();
        using var broker2 = new FakeBroker();
        using var services = Services(Settings(broker1.Port, broker2.Port));
        using var scope = services.CreateScope();

        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>();
        Assert.False(await publisher.To(destination).PublishAsync("message"));

        Assert.Equal(isFirst, broker1.Connections > 0);
        Assert.Equal(!isFirst, broker2.Connections > 0);
    }

    [Fact]
    public async Task HealthReportCoversAllConnectionsUsedByDestinations()
    {
        using var services = Services(Settings());
        using var scope = services.CreateScope();

        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>();
        var report = await publisher.ReportHealthStatusAsync();

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(PoolNames, report.Dependencies.Keys.Order(StringComparer.Ordinal));
    }

    private sealed class FakeBroker : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private int connections;
        public int Connections => Volatile.Read(ref connections);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public FakeBroker()
        {
            listener.Start();
            _ = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref connections);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // The listener was stopped.
            }
        }

        public void Dispose() => listener.Stop();
    }
}

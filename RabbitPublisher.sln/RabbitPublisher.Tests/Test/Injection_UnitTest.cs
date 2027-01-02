using System.Net;
using System.Net.Sockets;
using FastCSharp.Exceptions;
using FastCSharp.Observability;
using FastCSharp.Publisher;
using FastCSharp.RabbitPublisher.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

    private static ServiceProvider Services(Dictionary<string, string?> settings, Action<IServiceCollection, IConfiguration> register)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        register(services, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Theory]
    [InlineData("RabbitConfig:Publishers:0:Connection", "NOPE", "'NOPE'")]
    [InlineData("RabbitConfig:Publishers:1:Pool:StatsLog:Schedule", "0 25 * * *", "'0 25 * * *'")]
    [InlineData("RabbitConfig:Publishers:1:Destinations:EX_2:RoutingKey", "order.{country", "'EX_2'")]
    public async Task AWrongConfigurationIsNoticedWhenTheHostStarts(string key, string value, string message)
    {
        async Task Start(Dictionary<string, string?> settings)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new());
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddRabbitPublisher<string>(builder.Configuration);
            using var host = builder.Build();
            await host.StartAsync();
            await host.StopAsync();
        }

        // The broker isn't there, but it doesn't matter, even if the connections are opened.
        var settings = Settings();
        settings["RabbitConfig:Publishers:0:Pool:Initialize"] = "true";
        settings["RabbitConfig:Publishers:1:Pool:GatherStats"] = "true";
        await Start(settings);

        settings[key] = value;
        var error = await Assert.ThrowsAsync<IncorrectInitializationException>(() => Start(settings));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void ThereIsOnlyOneSection()
    {
        using var same = Services(Settings(), (services, configuration) => services.AddRabbitPublisher<string>(configuration).AddRabbitPublisher<int>(configuration, "rabbitconfig"));
        var error = Assert.Throws<IncorrectInitializationException>(() => 
            Services(Settings(), (services, configuration) => services.AddRabbitPublisher<string>(configuration).AddRabbitPublisher<int>(configuration, "Other")));
        Assert.Contains("'RabbitConfig'", error.Message);
        Assert.Contains("'Other'", error.Message);
    }

    private sealed class Worker(IAsyncPublisher<string> publisher)
    {
        public IAsyncPublisher<string> Publisher => publisher;
    }

    [Fact]
    public void APublisherMayBeInjectedInASingleton()
    {
        using var services = Services(Settings(), (services, configuration) => services.AddRabbitPublisher<string>(configuration).AddSingleton<Worker>());
        var publisher = services.GetRequiredService<Worker>().Publisher;
        using (var scope = services.CreateScope()) Assert.NotSame(publisher, scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>());
        Assert.NotNull(publisher.To("EX_1"));
    }

    private sealed record Tenant(string Name);

    [Fact]
    public async Task HandlersRunInTheOrderInWhichTheyWereRegistered()
    {
        List<string> ran = new();
        Handler<string> Note(string name) => message => { ran.Add($"{name}:{message}"); return Task.FromResult<string?>(message + name); };
        using var services = Services(Settings(), (services, configuration) => services
            .AddSingleton<IList<Handler<string>>>([Note("3")])
            .AddRabbitPublisher<string>(configuration)
            .AddSingleton(Note("1"))
            .AddScoped(_ => new Tenant("2"))
            .AddScoped(sp => Note(sp.GetRequiredService<Tenant>().Name)));
        using var scope = services.CreateScope();
        // There is no broker, but they run before.
        Assert.False(await scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>().To("EX_1").PublishAsync("m"));
        Assert.Equal(["1:m", "2:m1", "3:m12"], ran);
    }

    [Fact]
    public async Task AHandlerMayBeRegisteredAsInTheReadme()
    {
        using var services = Services(Settings(), (services, _) => services
            .AddSingleton<Handler<string>>(message => Task.FromResult(message?.Trim())));
        Assert.Equal("m", await services.GetRequiredService<Handler<string>>()(" m "));
    }

    [Fact]
    public void ThePoolOfAnUnknownDestinationTellsTheOnesThatExist()
    {
        using var services = Services(Settings());
        foreach (var key in new object[] { "NOPE", 5 })
        {
            var error = Assert.Throws<ArgumentException>(() => services.GetRequiredKeyedService<IRabbitConnectionPool>(key));
            Assert.Contains($"'{key}'", error.Message);
            Assert.Contains("the destinations are EX_1, EX_2, OLD", error.Message);
        }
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

        Assert.Equal(FastHealthStatus.Unhealthy, report.Status);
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

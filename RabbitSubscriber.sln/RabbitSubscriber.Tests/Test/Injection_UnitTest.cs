using FastCSharp.Exceptions;
using FastCSharp.Subscriber;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastCSharp.RabbitSubscriber.Test;

public class Injection_UnitTest
{
    private readonly IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["RabbitConfig:Connections:ONE:HostName"] = "localhost",
        ["RabbitConfig:Subscribers:0:Connection"] = "ONE",
        ["RabbitConfig:Subscribers:0:Queues:Q_1:Name"] = "queue.1",
        ["RabbitConfig:Subscribers:0:Queues:Q_1:PrefetchCount"] = "1",
        ["RabbitConfig:Subscribers:0:Queues:Q_1:Options:Key"] = "one",
        ["RabbitConfig:Subscribers:1:Connection"] = "ONE",
        ["RabbitConfig:Subscribers:1:VHost"] = "billing",
        ["RabbitConfig:Subscribers:1:Queues:Q_2:Name"] = "queue.2",
        ["RabbitConfig:Subscribers:1:Queues:Q_2:PrefetchCount"] = "0",
        ["RabbitConfig:Subscribers:1:Queues:Q_2:Options:Key"] = "two",
    }).Build();

    private ServiceProvider Services(params string[] queues)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        foreach (var queue in queues) services.AddRabbitSubscriber<string>(configuration, queue);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void SubscriberIsInjectedWithItsQueue()
    {
        using var services = Services("Q_2");
        Assert.Equal("two", services.GetRequiredService<ISubscriber<string>>().Options!["Key"]);
    }

    [Fact]
    public void QueuesWithTheSameMessageTypeAreInjectedByKey()
    {
        using var services = Services("Q_1", "Q_2");
        Assert.Equal("one", services.GetRequiredKeyedService<ISubscriber<string>>("Q_1").Options!["Key"]);
        Assert.Equal("two", services.GetRequiredKeyedService<ISubscriber<string>>("Q_2").Options!["Key"]);
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<ISubscriber<string>>());
    }

    [Fact]
    public void RegisteringTheSameQueueTwiceIsHarmless()
    {
        using var services = Services("Q_1", "Q_1");
        Assert.NotNull(services.GetRequiredService<ISubscriber<string>>());
    }

    [Fact]
    public void UnknownQueueThrows()
    {
        using var services = Services("WRONG");
        var error = Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<ISubscriber<string>>());
        Assert.Contains("WRONG", error.Message);
        Assert.Contains("'Q_1', 'Q_2'", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AQueueWithoutAKeyThrowsAtOnce(string? queue)
    {
        Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddRabbitSubscriber<string>(configuration, queue!));
    }

    [Fact]
    public void RegistrationsCanBeChained()
    {
        var services = new ServiceCollection();
        Assert.Same(services, services.AddRabbitSubscriber<string>(configuration, "Q_1").AddRabbitSubscriber<string>(configuration, "Q_1").AddRabbitSubscriber<string>(configuration, "Q_2"));
    }
}

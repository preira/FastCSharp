// filepath: c:\Users\João\Projetos\Fast\RabbitPublisher.sln\RabbitPublisher\Source\AsyncRabbitPublisherTest.cs
using Xunit;
using Moq;
using Microsoft.Extensions.Logging;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Impl;
using FastCSharp.RabbitPublisher.Common;

#pragma warning disable CS0618 // The obsolete ways of choosing a destination must still work.
namespace FastCSharp.RabbitPublisher.Tests;

public class AsyncRabbitPublisherTest
{
    private static AsyncRabbitPublisher<string> NewPublisher()
    {
        var config = new RabbitConfig
        {
            Publishers = 
            {
                new RabbitPublisherConfig
                {
                    Exchanges =
                    {
                        ["ex"] = new ExchangeConfig
                        {
                            Name = "ex",
                            Queues = new Dictionary<string, string?> { ["q"] = "q" },
                            RoutingKeys = new List<string> { "rk" }
                        }
                    }
                }
            }
        };
        return new(new RabbitExchanges(config, _ => Mock.Of<IRabbitConnectionPool>()), Mock.Of<ILoggerFactory>());
    }

    [Fact]
    public void ForExchange_Valid_SetsExchange()
    {
        var pub = NewPublisher();
        var result = pub.ForExchange("ex");
        Assert.NotSame(pub, result);
    }

    [Fact]
    public void ForExchange_Invalid_Throws()
    {
        var pub = NewPublisher();
        Assert.Throws<KeyNotFoundException>(() => pub.ForExchange("invalid"));
    }

    [Fact]
    public void ForQueue_Valid_SetsQueue()
    {
        var pub = NewPublisher().ForExchange("ex");
        var result = pub.ForQueue("q");
        Assert.NotSame(pub, result);
    }

    [Fact]
    public void ForQueue_Invalid_Throws()
    {
        var pub = NewPublisher().ForExchange("ex");
        Assert.Throws<ArgumentException>(() => pub.ForQueue("invalid"));
    }

    [Fact]
    public void ForRouting_Valid_SetsRoutingKey()
    {
        var pub = NewPublisher().ForExchange("ex");
        var result = pub.ForRouting("rk");
        Assert.NotSame(pub, result);
    }

    [Fact]
    public void ForRouting_Invalid_Throws()
    {
        var pub = NewPublisher().ForExchange("ex");
        Assert.Throws<ArgumentException>(() => pub.ForRouting("invalid"));
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var pub = NewPublisher();
        pub.Dispose();
        pub.Dispose();
        Assert.True(true); // No exception means success
    }

}
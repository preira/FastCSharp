using Xunit;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using FastCSharp.Exceptions;
using FastCSharp.Circuit.Breaker;
using FastCSharp.Subscriber;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitSubscriber.Impl;
using FastCSharp.Observability;
using System.Text;

namespace FastCSharp.RabbitSubscriber.Test;

public class RabbitSubscriber_UnitTest
{
    ILoggerFactory loggerFactory;

    public RabbitSubscriber_UnitTest()
    {
        loggerFactory = LoggerFactory.Create(builder =>
        {
            builder
                .AddFilter("Microsoft", LogLevel.Warning)
                .AddFilter("System", LogLevel.Warning)
                .AddFilter("NonHostConsoleApp.Program", LogLevel.Debug)
                .SetMinimumLevel(LogLevel.Trace)
                .AddConsole();
        });
    }

    [Fact]
    public void RabbitSubscriber_New()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();

        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        using var subscriber = new RabbitSubscriber<object>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory);
        Assert.NotNull(subscriber);
    }

    [Fact]
    public async Task RabbitSubscriber_Register()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            // connection.IsOpen && channel.IsOpen
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));

            channel.Verify(channel => channel.QueueDeclarePassiveAsync(queue.Name, It.IsAny<CancellationToken>()), Times.Once);
            channel.Verify(channel => channel.BasicQosAsync(0, (ushort)queue.PrefetchCount, false, It.IsAny<CancellationToken>()), Times.Once);

            Assert.True(subscriber.IsHealthy);

        }
        channel.Verify(channel => channel.Dispose(), Times.Once);
        connection.Verify(conn => conn.Dispose(), Times.Once);

    }

    [Fact]
    public async Task RabbitSubscriber_TestConsumer()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);
        var channel = new Mock<IChannel>();
        channel.Setup(_channel => _channel.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), CancellationToken.None));

        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        connection.Setup(conn => conn.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            var basicProperties = new Mock<IBasicProperties>();
            basicProperties.SetupGet(prop => prop.MessageId).Returns("TestMessageId-1");
            ulong deliveryTag = 1;

            var deliverEventArgs = new BasicDeliverEventArgs(
                    Guid.NewGuid().ToString(),
                    deliveryTag,
                    false,
                    "exchange",
                    "routingKey",
                    basicProperties.Object,
                    JsonSerializer.SerializeToUtf8Bytes("message")
                );

            await AsyncInvoke_GetListenerAndAwaitTaskCompletion(channel, subscriber, deliverEventArgs, new Task<bool>(() => true));
            channel.Verify(channel => channel.BasicAckAsync(deliveryTag, false, It.IsAny<CancellationToken>()), Times.Once);

            await AsyncInvoke_GetListenerAndAwaitTaskCompletion(channel, subscriber, deliverEventArgs, new Task<bool>(() => false));
            channel.Verify(channel => channel.BasicRejectAsync(deliveryTag, true, It.IsAny<CancellationToken>()), Times.Once);

            // Only the message itself is discarded when it can't be read. This error is from the callback.
            await AsyncInvoke_GetListenerAndAwaitTaskCompletion(channel, subscriber, deliverEventArgs, new Task<bool>(() => throw new JsonException()));
            channel.Verify(channel => channel.BasicRejectAsync(deliveryTag, true, It.IsAny<CancellationToken>()), Times.Exactly(2));
            channel.Verify(channel => channel.BasicRejectAsync(deliveryTag, false, It.IsAny<CancellationToken>()), Times.Never);

            await AsyncInvoke_GetListenerAndAwaitTaskCompletion(channel, subscriber, deliverEventArgs, new Task<bool>(() => throw new Exception()));
            channel.Verify(channel => channel.BasicRejectAsync(deliveryTag, true, It.IsAny<CancellationToken>()), Times.Exactly(3));

            var report = await subscriber.ReportHealthStatusAsync();
            Assert.NotNull(report);
            Assert.Equal(FastHealthStatus.Healthy, report.Status);
        }
    }

    [Fact]
    public async Task RabbitSubscriber_TestConsumerJsonDeserializationFails()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);
        var channel = new Mock<IChannel>();

        channel.Setup(_channel => _channel.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()));

        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);



        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            var basicProperties = new Mock<IBasicProperties>();
            basicProperties.SetupGet(prop => prop.MessageId).Returns("TestMessageId-1");
            var deliverEventArgs = new BasicDeliverEventArgs(
                    Guid.NewGuid().ToString(), 
                    1, 
                    false, 
                    "exchange", 
                    "routingKey", 
                    basicProperties.Object,
                    new ReadOnlyMemory<byte>(new byte[5])
                );

            var eventHandlerAsync = subscriber.GetAsyncListener(
                    AsyncBooleanTrue()
                );
            await eventHandlerAsync(channel, deliverEventArgs);
            channel.Verify(channel => channel.BasicRejectAsync(deliverEventArgs.DeliveryTag, false, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task RabbitSubscriber_TestMalformedJson()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);
        var channel = new Mock<IChannel>();
        channel.Setup(_channel => _channel.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), CancellationToken.None));

        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        connection.Setup(conn => conn.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            var basicProperties = new Mock<IBasicProperties>();
            basicProperties.SetupGet(prop => prop.MessageId).Returns("TestMessageId-1");
            ulong deliveryTag = 1;

            var deliverEventArgs = new BasicDeliverEventArgs(
                    Guid.NewGuid().ToString(),
                    deliveryTag,
                    false,
                    "exchange",
                    "routingKey",
                    basicProperties.Object,
                    Encoding.UTF8.GetBytes("message") // malformed json
                );

            var eventHandler = subscriber.GetAsyncListener(
                async (msg) =>
                {
                    return true;
                });
            await eventHandler.Invoke(channel, deliverEventArgs);

            channel.Verify(channel => channel.BasicRejectAsync(deliveryTag, false, It.IsAny<CancellationToken>()), Times.Once);

            var report = await subscriber.ReportHealthStatusAsync();
            Assert.NotNull(report);
            Assert.Equal(FastHealthStatus.Healthy, report.Status);
        }
    }

    private static async Task AsyncInvoke_GetListenerAndAwaitTaskCompletion(
        Mock<IChannel> channel, RabbitSubscriber<string> subscriber, BasicDeliverEventArgs deliverEventArgs, Task<bool> task)
    {
        var eventHandler = subscriber.GetAsyncListener(
            async (msg) =>
            {
                task.Start();
                return await task;
            });
        await eventHandler.Invoke(channel, deliverEventArgs);

        while (!task.IsCompleted)
        {
            await Task.Delay(1);
        }
    }

    private static OnMessageCallback<string> AsyncBooleanTrue()
    {
        return async (msg) =>
        {
            var task = new Task<bool>(() => true);
            task.Start();
            return await task;
        };
    }

    [Fact]
    public async Task Test_ResetClosedConnection()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            connection.Setup(conn => conn.IsOpen).Returns(false);
            
            // Loops until the connection is recovered
            var resetTask = subscriber.ResetAsync();

            // this is time sensitive because we need to ensure the reset task is running and has already failed.
            await Task.Delay(500);

            connection.Setup(conn => conn.IsOpen).Returns(true);

            // Wait for the reset task to complete
            await resetTask;

            channel.Verify(channel => channel.Dispose(), Times.AtLeastOnce);
            connection.Verify(conn => conn.Dispose(), Times.AtLeastOnce);
        }

        connection.Verify(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        connectionFactory.Verify(factory => factory.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);

    }

    [Fact]
    public async Task Test_ResetOpenConnection()
    {
        int delay = 100;
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            channel.Verify(channel => channel.Dispose(), Times.Never);
            connection.Verify(conn => conn.Dispose(), Times.Never);
            
            connection.Verify(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>()), Times.Once);
            connectionFactory.Verify(factory => factory.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
            await Task.Delay(delay);
            channel.Setup(_channel => _channel.IsClosed).Returns(true);
            channel.Setup(_channel => _channel.IsOpen).Returns(false);
            await Task.Delay(delay);
            
            var resetTask = Task.Run(() => subscriber.ResetAsync());
            await Task.Delay(delay);
            channel.Setup(_channel => _channel.IsClosed).Returns(false);
            channel.Setup(_channel => _channel.IsOpen).Returns(true);
            await resetTask;

            channel.Verify(channel => channel.Dispose(), Times.AtLeastOnce);
            connection.Verify(conn => conn.Dispose(), Times.Never);
        }

        connection.Verify(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        connectionFactory.Verify(factory => factory.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Test_IsHealthyHandleChannelException()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);
        channel.Setup(_channel =>
            _channel
                .QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new Exception("Queue not found"));

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            Assert.False(subscriber.IsHealthy);
        }
    }

    [Fact]
    public async Task Test_ResetAndRegisterConsumerWithNullCallback()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);
        // channel.Setup(_channel =>
        //     _channel
        //         .QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
        //         .ThrowsAsync(new Exception("Queue not found"));

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await Assert.ThrowsAsync<IncorrectInitializationException>(async () => await subscriber.ResetAsync());
            Assert.False(subscriber.IsHealthy);
        }
    }

    [Fact]
    public async Task Test_ResetOK()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            await subscriber.ResetAsync();
        }
        channel.Verify(channel => channel.QueueDeclarePassiveAsync(queue.Name, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Test_ConcurrentResetsConnectOnce()
    {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.IsOpen).Returns(true);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        var connections = 0;

        using var subscriber = new RabbitSubscriber<string>(async () =>
        {
            Interlocked.Increment(ref connections);
            await Task.Delay(100);
            return connection.Object;
        }, new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => subscriber.RegisterAsync(_ => Task.FromResult(true))));
        Assert.Equal(1, connections);
    }

    [Fact]
    public async Task Test_TheShutdownOfAReplacedChannelIsLogged()
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        var (connection, first) = NewConnection();
        var (_, second) = NewConnection();
        connection.SetupSequence(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(first.Object).ReturnsAsync(second.Object);
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, factory.Object);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        // Only the channel is lost, not the connection.
        first.Setup(c => c.IsOpen).Returns(false);
        first.Setup(c => c.IsClosed).Returns(true);
        await subscriber.ResetAsync();
        await second.RaiseAsync(c => c.ChannelShutdownAsync += null, second.Object, new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "second channel closed"));

        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("second channel closed")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task Test_DisposeDoesNotWaitForeverForTheBroker()
    {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.IsOpen).Returns(true);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        using var brokerAnswers = new ManualResetEventSlim();
        connection.Setup(c => c.Dispose()).Callback(() => brokerAnswers.Wait());
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        await Task.Run(subscriber.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        brokerAnswers.Set();
        // Otherwise, there was nothing to wait for.
        connection.Verify(c => c.Dispose(), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Test_OnlyFailuresOfTheMessageCountTowardsTheDeliveryLimit(bool isResourceUnavailable)
    {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.IsOpen).Returns(true);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        var listener = subscriber.GetAsyncListener(_ => throw (isResourceUnavailable ? new ResourceUnavailableException("down") : new InvalidOperationException("bug")));
        await listener(channel.Object, new BasicDeliverEventArgs("tag", 7, false, "exchange", "key", Mock.Of<IReadOnlyBasicProperties>(), JsonSerializer.SerializeToUtf8Bytes("message")));

        channel.Verify(c => c.BasicNackAsync(7, false, true, It.IsAny<CancellationToken>()), isResourceUnavailable ? Times.Once : Times.Never);
        channel.Verify(c => c.BasicRejectAsync(7, true, It.IsAny<CancellationToken>()), isResourceUnavailable ? Times.Never : Times.Once);
    }

    [Fact]
    public async Task Test_DisposeStopsRetrying()
    {
        var subscriber = new RabbitSubscriber<string>(
            () => throw new InvalidOperationException("no broker"), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        var registration = subscriber.RegisterAsync(_ => Task.FromResult(true));
        await Task.Delay(100);
        Assert.False(registration.IsCompleted);

        subscriber.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(TimeSpan.FromSeconds(3)));

        // Events may still call these after the subscriber is gone.
        await subscriber.ResetAsync();
        await subscriber.UnSubscribeAsync();
    }

    private static (Mock<IConnection>, Mock<IChannel>) NewConnection()
    {
        var channel = new Mock<IChannel>();
        channel.Setup(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("queue.name", 0, 0));
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        return (connection, channel);
    }

    private static BasicDeliverEventArgs Delivery(ulong tag) =>
        new("tag", tag, false, "", "", Mock.Of<IReadOnlyBasicProperties>(), JsonSerializer.SerializeToUtf8Bytes("message"));

    // The client tells the consumer, after the previous messages.
    private static void SetUpConsumer(Mock<IChannel> channel, List<AsyncEventingBasicConsumer> consumers)
    {
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(i =>
            {
                var consumer = (AsyncEventingBasicConsumer)i.Arguments[6]!;
                consumers.Add(consumer);
                consumer.HandleBasicConsumeOkAsync("tag").GetAwaiter().GetResult();
            })).ReturnsAsync("tag");
    }

    [Fact]
    public void Test_AQueueWithoutPrefetchCountIsRejected()
    {
        var error = Assert.Throws<ArgumentException>(() => new RabbitSubscriber<string>(() => Task.FromResult(Mock.Of<IConnection>()), new QueueConfig { Name = "queue.name" }, loggerFactory));
        Assert.Contains("'queue.name' has no PrefetchCount", error.Message);
    }

    [Fact]
    public async Task Test_ThePrefetchCountIsTheConfiguredOne()
    {
        foreach (ushort expected in new ushort[] { 0, 50 })
        {
            var (connection, channel) = NewConnection();
            using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = expected }, loggerFactory);
            await subscriber.RegisterAsync(_ => Task.FromResult(true));
            channel.Verify(c => c.BasicQosAsync(0, expected, false, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task Test_MessagesDeliveredInAdvanceAreNotProcessedWhenPausedOrDisposedOrWithoutChannel()
    {
        var (connection, channel) = NewConnection();
        var processed = 0;
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        var listener = subscriber.GetAsyncListener(_ => { processed++; return Task.FromResult(true); });

        await subscriber.UnSubscribeAsync();
        await listener(channel.Object, Delivery(1));
        channel.Verify(c => c.BasicNackAsync(1, false, true, It.IsAny<CancellationToken>()), Times.Once);

        await subscriber.ResetAsync();
        await listener(channel.Object, Delivery(2));
        Assert.Equal(1, processed);

        channel.Setup(c => c.IsOpen).Returns(false);
        await listener(channel.Object, Delivery(3));
        channel.Setup(c => c.IsOpen).Returns(true);
        channel.Verify(c => c.BasicNackAsync(3, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        await subscriber.DisposeAsync();
        await listener(channel.Object, Delivery(4));
        channel.Verify(c => c.BasicNackAsync(4, false, true, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, processed);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Test_DisposeWaitsForTheMessageBeingProcessed(bool isAsync, bool isPaused)
    {
        var (connection, channel) = NewConnection();
        List<AsyncEventingBasicConsumer> consumers = new();
        SetUpConsumer(channel, consumers);
        var processing = new TaskCompletionSource<bool>();
        var steps = new List<string>();
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => processing.Task);
        channel.Setup(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>())).Callback(() => steps.Add("ack"));
        channel.Setup(c => c.Dispose()).Callback(() => steps.Add("close"));
        var delivery = consumers[0].HandleBasicDeliverAsync("tag", 1, false, "", "", new BasicProperties(), JsonSerializer.SerializeToUtf8Bytes("text"));

        if (isPaused) await subscriber.UnSubscribeAsync();
        var disposal = isAsync ? subscriber.DisposeAsync().AsTask() : Task.Run(subscriber.Dispose);
        await Task.Delay(200);
        Assert.False(disposal.IsCompleted);

        processing.SetResult(true);
        await delivery;
        await consumers[0].HandleBasicCancelOkAsync("tag");
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["ack", "close"], steps);
        channel.Verify(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Test_DisposeDoesNotWaitTwiceForACallbackThatDoesNotEnd()
    {
        var (connection, channel) = NewConnection();
        List<AsyncEventingBasicConsumer> consumers = new();
        SetUpConsumer(channel, consumers);
        var processing = new TaskCompletionSource<bool>();
        // As RabbitMQ.Client does.
        channel.Setup(c => c.Dispose()).Callback(() => processing.Task.Wait());
        var closed = new TaskCompletionSource();
        connection.Setup(c => c.Dispose()).Callback(closed.SetResult);
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => processing.Task);
        _ = consumers[0].HandleBasicDeliverAsync("tag", 1, false, "", "", new BasicProperties(), JsonSerializer.SerializeToUtf8Bytes("text"));

        // 5 seconds, and not 10.
        await subscriber.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(closed.Task.IsCompleted);

        processing.SetResult(true);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Test_ACallbackCancelledByTheDisposeDoesNotCountTowardsTheDeliveryLimit()
    {
        var (connection, channel) = NewConnection();
        List<AsyncEventingBasicConsumer> consumers = new();
        SetUpConsumer(channel, consumers);
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return true; });
        var delivery = consumers[0].HandleBasicDeliverAsync("tag", 1, false, "", "", new BasicProperties(), JsonSerializer.SerializeToUtf8Bytes("text"));

        var disposal = subscriber.DisposeAsync();
        await delivery.WaitAsync(TimeSpan.FromSeconds(2));
        await consumers[0].HandleBasicCancelOkAsync("tag");
        await disposal;
        channel.Verify(c => c.BasicNackAsync(1, false, true, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicRejectAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<Exception, bool> Refusals => new()
    {
        { new InvalidMessageException("no lines"), false },
        { new UnauthorizedAccessException("not yours"), false },
        // Of HttpClient, for example: the message may be the cause, and would otherwise be delivered forever.
        { new TaskCanceledException("timeout", new TimeoutException()), true },
        { new PermanentFailureException("no exchange"), true },
    };

    [Theory]
    [MemberData(nameof(Refusals), DisableDiscoveryEnumeration = true)]
    public async Task Test_OnlyRefusedMessagesAreRejectedForGood(Exception error, bool isRequeued)
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        await subscriber.GetAsyncListener(_ => throw error)(channel.Object, Delivery(1));
        channel.Verify(c => c.BasicRejectAsync(1, isRequeued, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("application/json", true)]
    [InlineData("Application/JSON; charset=utf-8", true)]
    [InlineData("text/json", true)]
    [InlineData("application/cloudevents+json", true)]
    [InlineData("application/xml", false)]
    [InlineData("text/plain; charset=UTF-8", true)]
    [InlineData("text/html", false)]
    [InlineData("not a type", false)]
    public async Task Test_OnlyJsonIsSupported(string? contentType, bool isSupported)
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        var isCalled = false;
        var properties = new BasicProperties { ContentType = contentType };
        await subscriber.GetAsyncListener(_ => { isCalled = true; return Task.FromResult(true); })(channel.Object,
            new("tag", 1, false, "", "", properties, JsonSerializer.SerializeToUtf8Bytes("text")));

        Assert.Equal(isSupported, isCalled);
        channel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), isSupported ? Times.Once : Times.Never);
        channel.Verify(c => c.BasicRejectAsync(1, false, It.IsAny<CancellationToken>()), isSupported ? Times.Never : Times.Once);
    }

    [Fact]
    public async Task Test_ATextThatIsNotJsonIsRejected()
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        await subscriber.GetAsyncListener(_ => Task.FromResult(true))(channel.Object,
            new("tag", 1, false, "", "", new BasicProperties { ContentType = "text/plain" }, "just a text"u8.ToArray()));
        channel.Verify(c => c.BasicRejectAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Test_TheCircuitBreakerWrapsTheCallbackAndNotTheHandlers()
    {
        var (connection, channel) = NewConnection();
        List<AsyncEventingBasicConsumer> consumers = new();
        SetUpConsumer(channel, consumers);
        var steps = new List<string>();
        var circuit = new Mock<ICircuitBreaker>();
        circuit.Setup(c => c.WrapAsync(It.IsAny<Func<(string?, CancellationToken), Task<bool>>>())).Returns((Func<(string?, CancellationToken), Task<bool>> callback) => async input =>
        {
            steps.Add("enter");
            var result = await callback(input);
            steps.Add("leave");
            return result;
        });
        MessageHandler<string> handler = (message, _) => { steps.Add("handler"); return Task.FromResult<string?>(message + "!"); };
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory, [handler], circuitBreaker: circuit.Object);
        await subscriber.RegisterAsync(message => { steps.Add(message!); return Task.FromResult(true); });
        await consumers[0].HandleBasicDeliverAsync("tag", 1, false, "", "", new BasicProperties(), JsonSerializer.SerializeToUtf8Bytes("text"));

        Assert.Equal(["handler", "enter", "text!", "leave"], steps);
        channel.Verify(c => c.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    public abstract class Unreadable;

    [Fact]
    public async Task Test_ATypeThatCanNotBeReadIsAFailure()
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<Unreadable>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        await subscriber.GetAsyncListener(_ => Task.FromResult(true))(channel.Object,
            new("tag", 1, false, "", "", Mock.Of<IReadOnlyBasicProperties>(), "{}"u8.ToArray()));
        channel.Verify(c => c.BasicRejectAsync(1, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Test_AFailedAckIsNotAFailureOfTheCallback()
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        var (connection, channel) = NewConnection();
        channel.Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Throws(new IOException("closed"));
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, factory.Object);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        await subscriber.GetAsyncListener(_ => Task.FromResult(true))(channel.Object, Delivery(1));

        channel.Verify(c => c.BasicRejectAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("Outcome: Processed")),
            It.IsAny<IOException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    private static int Registrations(Mock<IChannel> channel) => channel.Invocations.Count(i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Test_DoesNotWaitIfNoOneTellsHowLong(int? retryAfter)
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        var calls = 0;
        // An intermittent failure must not delay the next messages.
        var listener = subscriber.GetAsyncListener(_ => ++calls > 1 ? Task.FromResult(true) :
            throw new ResourceUnavailableException("down") { RetryAfter = retryAfter is { } ms ? TimeSpan.FromMilliseconds(ms) : null });

        await listener(channel.Object, Delivery(1));
        await listener(channel.Object, Delivery(2));
        channel.Verify(c => c.BasicNackAsync(1, false, true, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Once);
        channel.Verify(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Test_StopsConsumingWhileAResourceIsNotAvailable()
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        var calls = 0;
        var listener = subscriber.GetAsyncListener(_ =>
        {
            calls++;
            throw new ResourceUnavailableException("the database is down") { RetryAfter = TimeSpan.FromMilliseconds(500) };
        });

        await listener(channel.Object, Delivery(1));
        // Already delivered in advance.
        await listener(channel.Object, Delivery(2));
        Assert.Equal(1, calls);
        // Otherwise it would be delivered here again.
        Assert.Equal([nameof(IChannel.BasicCancelAsync), nameof(IChannel.BasicNackAsync), nameof(IChannel.BasicNackAsync)],
            channel.Invocations.Select(i => i.Method.Name).Where(n => n is nameof(IChannel.BasicCancelAsync) or nameof(IChannel.BasicNackAsync)));
        var report = await subscriber.ReportHealthStatusAsync();
        Assert.Equal(FastHealthStatus.Degraded, report.Status);
        Assert.Contains("the database is down", report.Description);
        // Who resets what isn't healthy would end the wait.
        Assert.True(subscriber.IsHealthy);
        Assert.Equal(1, Registrations(channel));

        await Task.Delay(900);
        Assert.Equal(2, Registrations(channel));
        Assert.DoesNotContain("waiting", (await subscriber.ReportHealthStatusAsync()).Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Test_TheApplicationDecidesWhenToResume(bool isReset)
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        await subscriber.GetAsyncListener(_ => throw new ResourceUnavailableException("down") { RetryAfter = TimeSpan.FromMilliseconds(500) })(channel.Object, Delivery(1));

        // Resumes at once, or stays paused.
        await (isReset ? subscriber.ResetAsync() : subscriber.UnSubscribeAsync());
        Assert.Equal(isReset ? 2 : 1, Registrations(channel));
        await Task.Delay(900);
        Assert.Equal(isReset ? 2 : 1, Registrations(channel));
        Assert.True(subscriber.IsHealthy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Test_ALostConsumerIsRegisteredAgainUnlessPaused(bool isPaused)
    {
        var (connection, channel) = NewConnection();
        List<AsyncEventingBasicConsumer> consumers = new();
        SetUpConsumer(channel, consumers);
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        // As when the queue is deleted.
        await consumers[0].HandleBasicCancelAsync("tag");
        Assert.False(subscriber.IsHealthy);
        if (isPaused) await subscriber.UnSubscribeAsync();
        await Task.Delay(6000);
        Assert.Equal(isPaused ? 1 : 2, consumers.Count);
        Assert.True(subscriber.IsHealthy);
        // Otherwise the dispose would wait for it.
        await consumers[^1].HandleBasicCancelOkAsync("tag");
    }

    [Fact]
    public async Task Test_PausingEndsARegistrationThatIsStillTrying()
    {
        var (connection, channel) = NewConnection();
        channel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("no queue"));
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        var registration = subscriber.RegisterAsync(_ => Task.FromResult(true));
        await Task.Delay(100);
        Assert.False(registration.IsCompleted);

        await subscriber.UnSubscribeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await registration.WaitAsync(TimeSpan.FromSeconds(2));

        // It only consumes when it is resumed.
        channel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("queue.name", 0, 0));
        Assert.DoesNotContain(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));
        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));
    }

    [Fact]
    public async Task Test_ACancelledRegistrationStopsTrying()
    {
        var (connection, channel) = NewConnection();
        // As when the host doesn't answer.
        var connecting = new TaskCompletionSource<IConnection>();
        using var subscriber = new RabbitSubscriber<string>(() => connecting.Task, new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        using var cancellation = new CancellationTokenSource();
        var registration = subscriber.RegisterAsync(_ => Task.FromResult(true), cancellation.Token);

        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(cancellation.Token, error.CancellationToken);

        connecting.SetResult(connection.Object);
        await Task.Delay(200);
        Assert.DoesNotContain(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));

        // It isn't paused forever.
        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));
    }

    [Fact]
    public async Task Test_AConsumerAcceptedWhileBeingCancelledIsRemoved()
    {
        var (connection, channel) = NewConnection();
        var accepting = new TaskCompletionSource<string>();
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Returns(accepting.Task);
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        using var cancellation = new CancellationTokenSource();
        var registration = subscriber.RegisterAsync(_ => Task.FromResult(true), cancellation.Token);
        Assert.Single(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicConsumeAsync));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.WaitAsync(TimeSpan.FromSeconds(2)));
        accepting.SetResult("tag");
        await Task.Delay(200);
        Assert.Single(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicCancelAsync));
        Assert.False(subscriber.IsHealthy);
    }

    [Fact]
    public async Task Test_CancellingAfterRegisteringHasNoEffect()
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        using var cancellation = new CancellationTokenSource();
        await subscriber.RegisterAsync(_ => Task.FromResult(true), cancellation.Token);
        cancellation.Cancel();
        await Task.Delay(100);
        Assert.DoesNotContain(channel.Invocations, i => i.Method.Name == nameof(IChannel.BasicCancelAsync));
        Assert.True(subscriber.IsHealthy);
    }

    [Fact]
    public async Task Test_TheCallbackIsCancelledWhenDisposedAndNotWhenPaused()
    {
        var (connection, channel) = NewConnection();
        AsyncEventingBasicConsumer? consumer = null;
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(i => consumer = (AsyncEventingBasicConsumer?)i.Arguments[6])).ReturnsAsync("tag");
        var received = new TaskCompletionSource<(string?, CancellationToken)>();
        MessageHandler<string> handler = (message, _) => Task.FromResult<string?>(message + " handled");
        var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory, [handler]);
        await subscriber.RegisterAsync((message, token) => { received.SetResult((message, token)); return Task.FromResult(true); });
        await consumer!.HandleBasicDeliverAsync("tag", 1, false, "", "", new BasicProperties(), JsonSerializer.SerializeToUtf8Bytes("text"));

        var (text, stopping) = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("text handled", text);
        await subscriber.UnSubscribeAsync();
        Assert.False(stopping.IsCancellationRequested);
        subscriber.Dispose();
        Assert.True(stopping.IsCancellationRequested);
    }

    [Fact]
    public async Task Test_TheHealthTellsThePhaseAndTheReason()
    {
        var (connection, channel) = NewConnection();
        var connecting = new TaskCompletionSource<IConnection>();
        var subscriber = new RabbitSubscriber<string>(() => connecting.Task, new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory, key: "SALES_Q");
        async Task Check(FastHealthStatus status, params string[] texts)
        {
            var report = await subscriber.ReportHealthStatusAsync();
            Assert.Equal("RabbitSubscriber<String> [SALES_Q]", report.Name);
            Assert.Equal(status, report.Status);
            Assert.All(texts, text => Assert.Contains(text, report.Description));
        }
        await Check(FastHealthStatus.Unhealthy, "RegisterAsync wasn't called");

        using var cancellation = new CancellationTokenSource();
        var cancelled = subscriber.RegisterAsync(_ => Task.FromResult(true), cancellation.Token);
        await Check(FastHealthStatus.Unhealthy, "Starting since", "no connection");
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await Check(FastHealthStatus.Unhealthy, "was cancelled");

        channel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("no queue"));
        connecting.SetResult(connection.Object);
        var registration = subscriber.RegisterAsync(_ => Task.FromResult(true));
        await Task.Delay(200);
        await Check(FastHealthStatus.Unhealthy, "Starting since", "'queue.name'", "no queue");
        // The broker closes the channel, and the reason must not be lost.
        channel.Setup(c => c.IsOpen).Returns(false);
        await Check(FastHealthStatus.Unhealthy, "Starting since", "channel is closed", "no queue");

        channel.Setup(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("queue.name", 0, 0));
        await registration.WaitAsync(TimeSpan.FromSeconds(8));
        await Check(FastHealthStatus.Healthy, "Consuming.");

        channel.Setup(c => c.IsOpen).Returns(false);
        var lost = (await subscriber.ReportHealthStatusAsync()).Description;
        Assert.StartsWith("Not consuming. The channel is closed.", lost);
        Assert.DoesNotContain("no queue", lost);

        subscriber.Dispose();
        await Check(FastHealthStatus.Unhealthy, "disposed");
    }

    [Fact]
    public async Task Test_TheHealthTellsWhatHappensToTheMessages()
    {
        var (connection, channel) = NewConnection();
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        async Task<string> Describe()
        {
            var report = await subscriber.ReportHealthStatusAsync();
            Assert.Equal(FastHealthStatus.Healthy, report.Status);
            return report.Description!;
        }

        var failing = subscriber.GetAsyncListener(_ => throw new InvalidOperationException("bug"));
        await failing(channel.Object, Delivery(1));
        await failing(channel.Object, Delivery(2));
        Assert.Equal("Consuming. Failures in a row: 2.", await Describe());

        // The oldest is the one that may be stuck.
        TaskCompletionSource<bool> stuck = new(), next = new();
        var first = subscriber.GetAsyncListener(_ => stuck.Task)(channel.Object, Delivery(3));
        var since = await Describe();
        Assert.Contains("Processing a message since", since);
        await Task.Delay(1100);
        var second = subscriber.GetAsyncListener(_ => next.Task)(channel.Object, Delivery(4));
        next.SetResult(true);
        await second;
        Assert.Equal(since.Replace(" Failures in a row: 2.", ""), await Describe());

        stuck.SetResult(true);
        await first;
        Assert.Equal("Consuming.", await Describe());
    }

    [Fact]
    public async Task Test_PausingClosesTheConnectionIfTheConsumerCanNotBeCancelled()
    {
        var (connection, channel) = NewConnection();
        channel.Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("lost"));
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));

        await subscriber.UnSubscribeAsync();
        connection.Verify(c => c.Dispose(), Times.Once);
    }

    [Fact]
    public async Task Test_IsOnlyHealthyWhileConsumingOrPaused()
    {
        var (connection, channel) = NewConnection();
        AsyncEventingBasicConsumer? consumer = null;
        channel.Setup(c => c.BasicConsumeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(i => consumer = (AsyncEventingBasicConsumer?)i.Arguments[6])).ReturnsAsync("tag");
        using var subscriber = new RabbitSubscriber<string>(() => Task.FromResult(connection.Object), new QueueConfig { Name = "queue.name", PrefetchCount = 1 }, loggerFactory);
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        Assert.True(subscriber.IsHealthy);

        // As when the queue is deleted.
        await consumer!.HandleBasicCancelAsync("tag");
        Assert.False(subscriber.IsHealthy);
        Assert.Equal(FastHealthStatus.Unhealthy, (await subscriber.ReportHealthStatusAsync()).Status);

        var lost = consumer;
        await subscriber.ResetAsync();
        Assert.True(subscriber.IsHealthy);
        await lost.HandleBasicCancelOkAsync("tag");
        Assert.True(subscriber.IsHealthy);

        await subscriber.UnSubscribeAsync();
        await consumer.HandleBasicCancelOkAsync("tag");
        Assert.True(subscriber.IsHealthy);
        Assert.Contains("paused", (await subscriber.ReportHealthStatusAsync()).Description);
    }

    [Fact]
    public async Task Test_UnSubscribe()
    {
        var connectionFactory = new Mock<IConnectionFactory>();
        var queue = new QueueConfig()
        {
            Name = "queue.name",
            PrefetchCount = 1,
        };
        var connection = new Mock<IConnection>();
        connectionFactory.Setup(factory => factory.CreateConnectionAsync(CancellationToken.None)).ReturnsAsync(connection.Object);

        var channel = new Mock<IChannel>();
        
        connection.Setup(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

        connection.Setup(conn => conn.IsOpen).Returns(true);
        channel.Setup(_channel => _channel.IsOpen).Returns(true);

        using (var subscriber = new RabbitSubscriber<string>(() => connectionFactory.Object.CreateConnectionAsync(CancellationToken.None), queue, loggerFactory))
        {
            await subscriber.RegisterAsync(async (msg) => await new Task<bool>(() => true));
            await subscriber.UnSubscribeAsync();
        }

        channel.Verify(channel => channel.Dispose(), Times.Once);
        connection.Verify(conn => conn.Dispose(), Times.Once);
        connection.Verify(conn => conn.CreateChannelAsync(null, It.IsAny<CancellationToken>()), Times.Once);
        connectionFactory.Verify(factory => factory.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}

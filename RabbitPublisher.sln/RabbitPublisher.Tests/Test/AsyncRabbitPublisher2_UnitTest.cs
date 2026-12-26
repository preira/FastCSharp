using FastCSharp.Publisher;
using FastCSharp.RabbitPublisher.Impl;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.RabbitCommon;
using FastCSharp.Observability;
using FastCSharp.Pool;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Events;
using RabbitMQ.Client;

namespace FastCSharp.RabbitPublisher.Tests;

public class AsyncRabbitPublisherTests
{
    private readonly Mock<IRabbitConnectionPool> poolMock = new();
    private readonly TestLogger logger = new();
    private readonly TestLoggerFactory loggerFactory;
    private readonly RabbitExchanges exchanges;

    public AsyncRabbitPublisherTests()
    {
        var publisher = new RabbitPublisherConfig
        {
            Timeout = TimeSpan.FromSeconds(1),
            Exchanges = new Dictionary<string, ExchangeConfig>
            {
                { "ex", new ExchangeConfig { Name = "ex", Queues = new Dictionary<string, string?> { { "q", "q" } }, RoutingKeys = new List<string> { "rk" } } }
            }
        };
        exchanges = new RabbitExchanges(new RabbitConfig { Publishers = { publisher } }, _ => poolMock.Object);
        loggerFactory = new(logger);
    }

    [Fact]
    public void Constructor()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        Assert.NotNull(publisher);
    }

    [Fact]
    public void ForExchange_ValidExchange_Succeeds()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var result = publisher.ForExchange("ex");
        Assert.Same(publisher, result);
    }

    [Fact]
    public void ForExchange_InvalidExchange_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        Assert.Throws<KeyNotFoundException>(() => publisher.ForExchange("invalid"));
    }

    [Fact]
    public void ForQueue_ValidQueue_Succeeds()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex");
        var result = publisher.ForQueue("q");
        Assert.Same(publisher, result);
    }

    [Fact]
    public void ForQueue_InvalidQueue_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex");
        Assert.Throws<KeyNotFoundException>(() => publisher.ForQueue("invalid"));
    }

    [Fact]
    public void ForRouting_ValidKey_Succeeds()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex");
        var result = publisher.ForRouting("rk");
        Assert.Same(publisher, result);
    }

    [Fact]
    public void ForRouting_InvalidKey_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex");
        Assert.Throws<ArgumentException>(() => publisher.ForRouting("invalid"));
    }

    [Fact]
    public async Task PublishAsync_WithoutExchange_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync("msg"));
    }

    [Fact]
    public async Task PublishAsync_SingleMessage_Success()
    {
        var channelMock = new Mock<IRabbitChannel>();
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var connMock = new Mock<IRabbitConnection>();
        connMock.Setup(c => c.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(channelMock.Object);
        connMock.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connMock.Object);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync("msg");
        Assert.True(result);
    }

    [Fact]
    public async Task PublishAsync_SingleMessage_ChannelClosed_LogsError()
    {
        var channelMock = new Mock<IRabbitChannel>();
        var shutdownEvent = new ShutdownEventArgs(ShutdownInitiator.Application, 404, "Channel not found", "Channel is closed");
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AlreadyClosedException(shutdownEvent));

        var connMock = new Mock<IRabbitConnection>();
        connMock.Setup(c => c.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(channelMock.Object);
        connMock.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connMock.Object);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync("msg");
        Assert.False(result);
    }

    [Fact]
    public async Task PublishAsync_InvalidMessage_ThrowsBeforePublishing()
    {
        var publisher = new AsyncRabbitPublisher<object>(exchanges, loggerFactory);
        publisher.ForExchange("ex");
        await Assert.ThrowsAsync<NotSupportedException>(() => publisher.PublishAsync([ "valid", new { Invalid = typeof(string) } ]));
        poolMock.Verify(p => p.GetConnectionAsync(It.IsAny<object>()), Times.Never);
    }

    [Fact]
    public async Task PublishAsync_Batch_Success()
    {
        var channelMock = new Mock<IRabbitChannel>();
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        channelMock.Setup(c => c.NextPublishSeqNoAsync(It.IsAny<object>())).ReturnsAsync(1UL);

        var connMock = new Mock<IRabbitConnection>();
        connMock.Setup(c => c.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(channelMock.Object);
        connMock.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connMock.Object);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync(new[] { "a", "b" });
        Assert.True(result);
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        publisher.Dispose();
        publisher.Dispose();
        Assert.True(true); // No exception means success
    }

    [Fact]
    public async Task ReportHealthStatusAsync_HealthyConnection_ReturnsHealthy()
    {
        var connMock = new Mock<IRabbitConnection>();
        connMock.SetupGet(c => c.IsOpen).Returns(true);
        connMock.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connMock.Object);
        poolMock.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new HealthReport("pool", HealthStatus.Healthy));

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var report = await publisher.ReportHealthStatusAsync();
        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    private IAsyncPublisher<int> NewPublisher(Mock<IRabbitChannel> channel)
    {
        var connection = new Mock<IRabbitConnection>();
        connection.Setup(c => c.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(channel.Object);
        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connection.Object);
        return new AsyncRabbitPublisher<int>(exchanges, loggerFactory).ForExchange("ex");
    }

    [Fact]
    public async Task PublishAsync_Batch_SendsAllBeforeWaitingForTheConfirmations()
    {
        List<string> sent = new();
        var confirmed = new TaskCompletionSource();
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((object _, byte[] body, CancellationToken _) => { sent.Add(System.Text.Encoding.UTF8.GetString(body)); return confirmed.Task; });

        var result = NewPublisher(channel).PublishAsync(Enumerable.Range(0, 100));

        Assert.Equal(Enumerable.Range(0, 100).Select(i => $"{i}"), sent);
        await Task.Delay(50);
        Assert.False(result.IsCompleted);
        confirmed.SetResult();
        Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PublishAsync_Batch_FailsIfOneIsNotConfirmedAndLimitsTheUnconfirmed()
    {
        var sent = 0;
        var others = new TaskCompletionSource();
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++sent == 1 ? Task.FromException(new IOException("refused")) : others.Task);

        var result = NewPublisher(channel).PublishAsync(Enumerable.Range(0, 5000));

        Assert.Equal(1000, sent);
        await Task.Delay(50);
        // The channel isn't returned while there are others using it.
        Assert.False(result.IsCompleted);
        others.SetResult();
        Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ALostConnectionIsOnlyKeptIfItRecovers(bool isRecoverable, bool isStalled)
    {
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        var individual = new RabbitConnection(connection.Object, loggerFactory, isRecoverable: isRecoverable);
        Assert.False(individual.IsStalled);
        connection.Setup(c => c.IsOpen).Returns(false);
        Assert.Equal(isStalled, individual.IsStalled);
    }

    [Fact]
    public async Task ConnectionPool_DisposeDoesNotWaitForeverForTheBroker()
    {
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        var pool = new AsyncPool<RabbitConnection, IConnection>(
            () => Task.FromResult(new RabbitConnection(connection.Object, loggerFactory)), loggerFactory, new PoolConfig { MinSize = 1, MaxSize = 1 });
        await (await pool.BorrowAsync(this)).DisposeAsync();

        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        connection.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ReportHealthStatusAsync_NullConnection_ReturnsUnhealthy()
    {
        var connectionMock = new Mock<IRabbitConnection>();
        poolMock.Setup(p => p.GetConnectionAsync(It.IsAny<object>())).ReturnsAsync(connectionMock.Object);
        poolMock.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new HealthReport("pool", HealthStatus.Healthy));

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var report = await publisher.ReportHealthStatusAsync();
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
    }
}


internal class TestLogger : ILogger
{
    public Stack<LogEntry> Stack { get; }
    public bool _isEnabled;
    public TestLogger(bool isEnabled = true)
    {
        _isEnabled = isEnabled;
        Stack = new Stack<LogEntry>();
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        throw new NotImplementedException();
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return _isEnabled;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Stack.Push(new LogEntry(logLevel, formatter(state, exception), exception));
    }
}

internal class LogEntry
{
    public LogLevel LogLevel { get; set; }
    public string Message { get; set; }
    public Exception? Exception { get; set; }
    public object[] Args { get; set; }

    public LogEntry(LogLevel logLevel, string message, Exception? exception, params object[] args)
    {
        LogLevel = logLevel;
        Message = message;
        Exception = exception;
        Args = args;
    }
}

internal class TestLoggerFactory : ILoggerFactory
{
    private readonly ILogger testLogger;

    public TestLoggerFactory(ILogger logger)
    {
        testLogger = logger;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return testLogger;
    }

    public void AddProvider(ILoggerProvider provider)
    {
        // No-op for this test implementation
    }

    public void Dispose()
    {
        // No-op for this test implementation
    }
}
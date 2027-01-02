using System.Text.Json;
using System.Text.Json.Serialization;
using FastCSharp.Publisher;
using FastCSharp.RabbitPublisher.Impl;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.RabbitCommon;
using FastCSharp.Observability;
using FastCSharp.Exceptions;
using FastCSharp.Pool;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Events;
using RabbitMQ.Client;

#pragma warning disable CS0618 // The obsolete ways of choosing a destination must still work.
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
            },
            Destinations =
            {
                ["ex"] = new() { Exchange = "ex" },
                ["TO_ROUTE"] = new() { Exchange = "ex", RoutingKey = "rk" },
                ["TO_QUEUE"] = new() { Exchange = "ex", Queue = "q" },
                ["EVENTS"] = new() { Exchange = "ex", RoutingKey = "order.{what}.{country}" }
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
        Assert.NotSame(publisher, result);
    }

    [Fact]
    public void To_InvalidDestination_TellsTheValidOnes()
    {
        var error = Assert.Throws<ArgumentException>(() => new AsyncRabbitPublisher<string>(exchanges, loggerFactory).To("TO_ROUT"));
        Assert.Contains("'TO_ROUT'", error.Message);
        Assert.Contains("ex, TO_ROUTE, TO_QUEUE, EVENTS", error.Message);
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
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex");
        var result = publisher.ForQueue("q");
        Assert.NotSame(publisher, result);
    }

    [Fact]
    public void ForQueue_InvalidQueue_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex");
        var error = Assert.Throws<ArgumentException>(() => publisher.ForQueue("invalid"));
        Assert.StartsWith("Could not find the queue for 'invalid' in the Queues", error.Message);
    }

    [Fact]
    public void ForRouting_ValidKey_Succeeds()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex");
        var result = publisher.ForRouting("rk");
        Assert.NotSame(publisher, result);
    }

    [Fact]
    public void ForRouting_InvalidKey_Throws()
    {
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex");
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
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        SetChannel(channelMock);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync("msg");
        Assert.True(result);
    }

    [Fact]
    public async Task PublishAsync_SingleMessage_ChannelClosed_LogsError()
    {
        var channelMock = new Mock<IRabbitChannel>();
        var shutdownEvent = new ShutdownEventArgs(ShutdownInitiator.Application, 404, "Channel not found", "Channel is closed");
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AlreadyClosedException(shutdownEvent));

        SetChannel(channelMock);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync("msg");
        Assert.False(result);
    }

    [Fact]
    public async Task PublishAsync_InvalidMessage_ThrowsBeforePublishing()
    {
        var publisher = new AsyncRabbitPublisher<object>(exchanges, loggerFactory).ForExchange("ex");
        await Assert.ThrowsAsync<NotSupportedException>(() => publisher.PublishAsync([ "valid", new { Invalid = typeof(string) } ]));
        poolMock.Verify(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishAsync_Batch_Success()
    {
        var channelMock = new Mock<IRabbitChannel>();
        channelMock.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        SetChannel(channelMock);

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory).ForExchange("ex").ForQueue("q").ForRouting("rk");
        var result = await publisher.PublishAsync(new[] { "a", "b" });
        Assert.True(result);
    }

    [Fact]
    public async Task TheDestinationOfAPublisherNeverChanges()
    {
        string? queue = null;
        List<(string? Queue, string Key)> used = new();
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback((object _, string key, byte[] _, CancellationToken _) => used.Add((queue, key))).Returns(Task.CompletedTask);
        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var exchange = publisher.ForExchange("ex");
        var toQueue = exchange.ForQueue("q");
        var toRoute = toQueue.ForRouting("rk");
        poolMock.Setup(p => p.GetChannelAsync(It.IsAny<object>(), "ex", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((object _, string _, string? chosen, string? _, CancellationToken _) => queue = chosen).ReturnsAsync(channel.Object);

        foreach (var chosen in new[] { toRoute, toQueue, exchange, toRoute.ForQueue("q"), 
            publisher.To("TO_ROUTE"), toRoute.To("TO_QUEUE"), publisher.To("TO_QUEUE").To("ex") }) Assert.True(await chosen.PublishAsync("msg"));

        Assert.Equal([(null, "rk"), ("q", "q"), (null, ""), ("q", "q"), (null, "rk"), ("q", "q"), (null, "")], used);
        // Neither the one that was injected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync("msg"));
        publisher.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => toRoute.PublishAsync("msg"));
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
        poolMock.Setup(p => p.IsConnectedAsync()).ReturnsAsync(true);
        poolMock.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new FastHealthReport("pool", FastHealthStatus.Healthy));

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var report = await publisher.ReportHealthStatusAsync();
        Assert.Equal(FastHealthStatus.Healthy, report.Status);
    }

    [Theory]
    [InlineData(FastHealthStatus.Degraded, true, FastHealthStatus.Degraded)]
    [InlineData(FastHealthStatus.Degraded, false, FastHealthStatus.Unhealthy)]
    [InlineData(FastHealthStatus.Saturated, true, FastHealthStatus.Healthy)]
    public async Task ReportHealthStatusAsync_DependsOnThePool(FastHealthStatus pool, bool isConnected, FastHealthStatus expected)
    {
        poolMock.Setup(p => p.IsConnectedAsync()).ReturnsAsync(isConnected);
        poolMock.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new FastHealthReport("pool", pool, "low on memory"));

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        Assert.Equal(expected, (await publisher.ReportHealthStatusAsync()).Status);
        var report = await publisher.To("TO_ROUTE").ReportHealthStatusAsync();
        Assert.Equal(expected, report.Status);
        if (expected == FastHealthStatus.Degraded) Assert.Equal("low on memory", report.Description);
    }

    private void SetChannel(Mock<IRabbitChannel> channel) => poolMock
        .Setup(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);

    private IAsyncPublisher<int> NewPublisher(Mock<IRabbitChannel> channel)
    {
        SetChannel(channel);
        return new AsyncRabbitPublisher<int>(exchanges, loggerFactory).ForExchange("ex");
    }

    [Fact]
    public async Task PublishAsync_Batch_SendsAllBeforeWaitingForTheConfirmations()
    {
        List<string> sent = new();
        var confirmed = new TaskCompletionSource();
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((object _, string _, byte[] body, CancellationToken _) => { sent.Add(System.Text.Encoding.UTF8.GetString(body)); return confirmed.Task; });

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
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++sent == 1 ? Task.FromException(new IOException("refused")) : others.Task);

        var result = NewPublisher(channel).PublishAsync(Enumerable.Range(0, 5000));

        Assert.Equal(1000, sent);
        await Task.Delay(50);
        // The channel isn't returned while there are others using it.
        Assert.False(result.IsCompleted);
        others.SetResult();
        Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static Mock<IRabbitChannel> Channel(Func<int, CancellationToken, Task> publish)
    {
        var sent = 0;
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((object _, string _, byte[] _, CancellationToken token) => publish(++sent, token));
        return channel;
    }

    private static Task Refuse => Task.FromException(new PublishException(1, isReturn: false));

    [Fact]
    public async Task TheStatusTellsIfPublishingAgainMayDuplicate()
    {
        async Task Verify(PublishStatus expected, int count, Func<int, CancellationToken, Task> publish)
        {
            var result = await NewPublisher(Channel(publish)).PublishAsync(Enumerable.Range(0, count));
            Assert.Equal(expected, result.Status);
            Assert.Equal(expected == PublishStatus.Published, result.Error == null);
        }

        await Verify(PublishStatus.Published, 2, (_, _) => Task.CompletedTask);
        await Verify(PublishStatus.Refused, 1, (_, _) => Refuse);
        await Verify(PublishStatus.Refused, 2, (_, _) => Refuse);
        await Verify(PublishStatus.Unconfirmed, 2, (i, _) => i == 1 ? Refuse : Task.CompletedTask);
        // The first one is no longer waiting when the others are refused.
        await Verify(PublishStatus.Unconfirmed, 1001, (i, _) => i > 1 ? Refuse : Task.CompletedTask);
        await Verify(PublishStatus.Unconfirmed, 1, (_, _) => Task.FromException(new IOException("connection lost")));

        poolMock.Setup(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("no channel"));
        var unavailable = await new AsyncRabbitPublisher<int>(exchanges, loggerFactory).ForExchange("ex").PublishAsync(1);
        Assert.Equal((PublishStatus.Unavailable, "no channel"), (unavailable.Status, unavailable.Error?.Message));
    }

    private static Task Close => Task.FromException(new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED - message size 2 is larger than 1")));

    private async Task<(BatchResult<string> Result, int Sent, bool IsStalled)> PublishBatch(BatchMode mode, Func<int, CancellationToken, Task> publish, CancellationToken token = default)
    {
        var sent = 0;
        var channel = Channel((i, t) => { sent = i; return publish(i, t); });
        channel.SetupProperty(c => c.IsStalled);
        SetChannel(channel);
        var result = await new AsyncRabbitPublisher<string>(exchanges, loggerFactory).To("TO_ROUTE").PublishBatchAsync(["a", "b", "c", "d"], mode, token).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(["a", "b", "c", "d"], result.Messages.Select(m => m.Message));
        Assert.Equal([0, 1, 2, 3], result.Messages.Select(m => m.Index));
        return (result, sent, channel.Object.IsStalled);
    }

    [Theory]
    [InlineData(BatchMode.Fast)]
    [InlineData(BatchMode.OneByOne)]
    public async Task ABatchTellsThatAllWerePublished(BatchMode mode)
    {
        var (result, sent, isStalled) = await PublishBatch(mode, (_, _) => Task.CompletedTask);
        Assert.True(result);
        Assert.Equal((4, false, null), (sent, isStalled, result.Error));
        Assert.Empty(result.NotPublished);
    }

    [Fact]
    public async Task OneByOneStopsAtTheOneThatFails()
    {
        var (result, sent, isStalled) = await PublishBatch(BatchMode.OneByOne, (i, _) => i == 2 ? Refuse : Task.CompletedTask);
        Assert.False(result);
        Assert.Equal((2, false), (sent, isStalled));
        var failed = Assert.Single(result.Failed);
        Assert.Equal((1, "b", PublishStatus.Refused), (failed.Index, failed.Message, failed.Status));
        Assert.IsType<PublishException>(failed.Error);
        Assert.Equal(["c", "d"], result.NotSent);
        Assert.Equal(["b", "c", "d"], result.NotPublished);

        // It is certain that this one closed the channel, and that it wasn't published.
        (result, sent, isStalled) = await PublishBatch(BatchMode.OneByOne, (i, _) => i == 2 ? Close : Task.CompletedTask);
        failed = Assert.Single(result.Failed);
        Assert.Equal((2, true, "b", PublishStatus.Refused), (sent, isStalled, failed.Message, failed.Status));
        Assert.IsType<PermanentFailureException>(failed.Error);
        Assert.IsType<PermanentFailureException>(result.Error);
    }

    [Fact]
    public async Task OneByOneOnlySendsAfterTheConfirmation()
    {
        var confirmed = new TaskCompletionSource();
        var sent = 0;
        var result = PublishBatch(BatchMode.OneByOne, (i, _) => { sent = i; return i == 2 ? confirmed.Task : Task.CompletedTask; });
        await Task.Delay(50);
        Assert.Equal((2, false), (sent, result.IsCompleted));
        confirmed.SetResult();
        Assert.True((await result).Result);
    }

    [Fact]
    public async Task AFastBatchTellsWhatIsKnownOfEachMessage()
    {
        var (result, sent, isStalled) = await PublishBatch(BatchMode.Fast, (i, _) => i == 2 ? Refuse : Task.CompletedTask);
        Assert.Equal((4, false), (sent, isStalled));
        Assert.Equal(["b"], result.NotPublished);

        // Any of them may have closed the channel, so none may be thrown away.
        (result, _, isStalled) = await PublishBatch(BatchMode.Fast, (i, _) => i == 1 ? Task.CompletedTask : Close);
        Assert.True(isStalled);
        Assert.Equal(["b", "c", "d"], result.Failed.Select(m => m.Message));
        Assert.All(result.Failed, m => { Assert.True(m.MayHaveBeenPublished); Assert.IsNotType<PermanentFailureException>(m.Error); });
        Assert.IsType<PermanentFailureException>(result.Error);
    }

    [Fact]
    public async Task ABatchCancelledHalfwayTellsWhatWasPublished()
    {
        using var cancellation = new CancellationTokenSource();
        var (result, _, isStalled) = await PublishBatch(BatchMode.OneByOne, (i, token) =>
        {
            if (i == 1) return Task.CompletedTask;
            cancellation.Cancel();
            return Task.Delay(-1, token);
        }, cancellation.Token);
        Assert.True(isStalled);
        Assert.Equal([PublishStatus.Published, PublishStatus.Unconfirmed, PublishStatus.Unavailable, PublishStatus.Unavailable], result.Messages.Select(m => m.Status));
        Assert.IsType<OperationCanceledException>(result.Error, exactMatch: false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PublishBatch(BatchMode.OneByOne, (_, _) => Task.CompletedTask, cancellation.Token));
    }

    [Fact]
    public async Task ABatchThatCannotBeSentIsInTheResult()
    {
        async Task<BatchResult<int>> Publish(Exception error, params int[] messages)
        {
            poolMock.Setup(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
            return await new AsyncRabbitPublisher<int>(exchanges, loggerFactory).To("TO_ROUTE").PublishBatchAsync(messages);
        }
        var result = await Publish(new TimeoutException("no channel"), 1, 2);
        Assert.Equal("no channel", result.Error?.Message);
        Assert.Empty(result.Failed);
        Assert.Equal([1, 2], result.NotSent);
        result = await Publish(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange 'ex'")), 1, 2);
        Assert.IsType<PermanentFailureException>(result.Error);
        Assert.Equal([1, 2], result.NotSent);
        Assert.True(await Publish(new TimeoutException("not used")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new AsyncRabbitPublisher<int>(exchanges, loggerFactory).To("TO_ROUTE").PublishBatchAsync([1], (BatchMode)9));
    }

    [Fact]
    public async Task TheTimeoutOfABatchStartsAgainWithEachConfirmation()
    {
        var limit = TimeSpan.FromSeconds(1);
        var publisher = (Func<int, CancellationToken, Task> publish) =>
        {
            SetChannel(Channel(publish));
            var slow = new RabbitExchanges(new() { Publishers = [ new() { Timeout = limit, Destinations = new() { ["SLOW"] = new() { Exchange = "ex" } } } ] }, _ => poolMock.Object);
            return new AsyncRabbitPublisher<int>(slow, loggerFactory).To("SLOW");
        };
        // All are queued at once, and each one is confirmed 300 ms after the previous one.
        var result = await publisher((i, token) => Task.Delay(300 * i, token)).PublishAsync(Enumerable.Range(0, 8));
        Assert.Equal(PublishStatus.Published, result.Status);

        // Without progress it is still a timeout, even if one was confirmed or refused.
        foreach (var first in new[] { Task.CompletedTask, Refuse })
        {
            result = await publisher((i, token) => i == 1 ? first : Task.Delay(-1, token)).PublishAsync(Enumerable.Range(0, 3)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PublishStatus.Unconfirmed, result.Status);
        }
    }

    [Fact]
    public async Task NothingIsDoneWhenItIsAlreadyCancelled()
    {
        var handled = 0;
        SetChannel(Channel((_, _) => Task.CompletedTask));
        var publisher = new AsyncRabbitPublisher<int>(exchanges, loggerFactory, [i => { handled++; return Task.FromResult(i); }]).To("TO_ROUTE");
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync(1, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync([1, 2], cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync(Array.Empty<int>(), cancelled));
        Assert.Equal(0, handled);
    }

    [JsonDerivedType(typeof(Declared), "declared")]
    private record Known(int Id);
    private sealed record Declared(int Id, string More) : Known(Id);
    private record Unknown(int Id);
    private sealed record Undeclared(int Id, string More) : Unknown(Id);

    [Fact]
    public async Task ADerivedTypeIsOnlyWholeIfItIsDeclared()
    {
        List<string> sent = new();
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback((object _, string _, byte[] body, CancellationToken _) => sent.Add(System.Text.Encoding.UTF8.GetString(body))).Returns(Task.CompletedTask);
        SetChannel(channel);
        await new AsyncRabbitPublisher<Unknown>(exchanges, loggerFactory).To("TO_ROUTE").PublishAsync(new Undeclared(1, "x"));
        await new AsyncRabbitPublisher<Known>(exchanges, loggerFactory).To("TO_ROUTE").PublishAsync(new Declared(1, "x"));
        // As the README tells.
        Assert.Equal(["""{"Id":1}""", """{"$type":"declared","More":"x","Id":1}"""], sent);
        Assert.Equal(new Declared(1, "x"), JsonSerializer.Deserialize<Known>(sent[1]));
    }

    [Fact]
    public async Task TheHealthOfAllThePoolsIsCheckedAtTheSameTime()
    {
        var bothStarted = new TaskCompletionSource();
        var started = 0;
        IRabbitConnectionPool NewPool()
        {
            var pool = new Mock<IRabbitConnectionPool>();
            pool.Setup(p => p.IsConnectedAsync()).Returns(async () => { if (Interlocked.Increment(ref started) == 2) bothStarted.SetResult(); await bothStarted.Task; return true; });
            pool.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new FastHealthReport("pool", FastHealthStatus.Healthy));
            return pool.Object;
        }
        var several = new RabbitExchanges(new() { Publishers = [ 
            new() { Destinations = new() { ["A"] = new() { Exchange = "ex" } } }, 
            new() { Destinations = new() { ["B"] = new() { Exchange = "ex" } } } ] }, _ => NewPool());
        var publisher = new AsyncRabbitPublisher<int>(several, loggerFactory);
        var report = await publisher.ReportHealthStatusAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("AsyncRabbitPublisher<Int32>", 2), (report.Name, report.Dependencies.Count));
        Assert.Equal("AsyncRabbitPublisher<Int32> [B]", (await publisher.To("B").ReportHealthStatusAsync()).Name);
    }

    [Fact]
    public async Task AChannelWithUnconfirmedMessagesIsNotUsedAgain()
    {
        async Task Verify(bool isStalled, int count, Func<int, CancellationToken, Task> publish, CancellationToken token = default)
        {
            var channel = Channel(publish);
            channel.SetupProperty(c => c.IsStalled);
            try { await NewPublisher(channel).PublishAsync(Enumerable.Range(0, count), token); }
            catch (OperationCanceledException) { Assert.True(token.IsCancellationRequested); }
            Assert.Equal(isStalled, channel.Object.IsStalled);
        }

        using var cancellation = new CancellationTokenSource();
        await Verify(false, 2, (_, _) => Task.CompletedTask);
        await Verify(false, 2, (_, _) => Refuse);
        // The first error isn't the only one.
        await Verify(true, 2, (i, _) => i == 1 ? Refuse : Task.FromCanceled(new(true)));
        await Verify(true, 1, (_, _) => Task.FromException(new IOException("connection lost")));
        await Verify(true, 1, (_, token) => { cancellation.Cancel(); return Task.Delay(-1, token); }, cancellation.Token);
    }

    [Fact]
    public async Task TheErrorsTellTheDestinationTheExchangeAndTheQueue()
    {
        var error = new Exception("temporary");
        SetChannel(Channel((_, _) => Task.FromException(error)));
        var publisher = new AsyncRabbitPublisher<int>(exchanges, loggerFactory);
        foreach (var (chosen, target) in new[]
        {
            (publisher.To("TO_QUEUE"), "destination 'TO_QUEUE', exchange 'ex', queue 'q'"),
            (publisher.To("TO_ROUTE"), "destination 'TO_ROUTE', exchange 'ex'"),
            (publisher.To("EVENTS", new() { ["what"] = "paid", ["country"] = "pt" }), "destination 'EVENTS', exchange 'ex', routing key 'order.paid.pt'"),
            (publisher.ForExchange("ex").ForQueue("q"), "exchange 'ex', queue 'q'"),
            (publisher.ForExchange("ex"), "exchange 'ex'")
        })
        {
            error = new Exception("temporary");
            Assert.False(await chosen.PublishAsync(1));
            Assert.Equal($"[ERROR PUBLISHING] Unconfirmed, {target}. System.Exception: temporary", logger.Stack.Peek().Message);

            error = new PublishException(1, isReturn: true);
            var permanent = await Assert.ThrowsAsync<PermanentFailureException>(() => chosen.PublishAsync(1));
            Assert.StartsWith($"Could not publish to {target}: ", permanent.Message);
        }
    }

    [Fact]
    public async Task WithoutConfirmationTheErrorIsATimeout()
    {
        var result = await NewPublisher(Channel((_, token) => Task.Delay(-1, token))).PublishAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(result.MayHaveBeenPublished);
        Assert.IsType<TimeoutException>(result.Error);
    }

    [Fact]
    public async Task CancellingThrows()
    {
        using var cancellation = new CancellationTokenSource();
        var channel = Channel((_, token) => Task.Delay(-1, token));
        var publishing = NewPublisher(channel).PublishAsync(1, cancellation.Token);
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        channel.Verify(c => c.DisposeAsync(), Times.Once);
        Assert.Empty(logger.Stack);
    }

    [Fact]
    public async Task PublishAsync_Batch_EmptyOrNull()
    {
        var publisher = new AsyncRabbitPublisher<int>(exchanges, loggerFactory).ForExchange("ex");
        Assert.True(await publisher.PublishAsync([]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => publisher.PublishAsync((IEnumerable<int>)null!));
        poolMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReportHealthStatusAsync_NotConnected_ReturnsUnhealthy()
    {
        poolMock.Setup(p => p.IsConnectedAsync()).ReturnsAsync(false);
        poolMock.Setup(p => p.ReportHealthStatusAsync()).ReturnsAsync(new FastHealthReport("pool", FastHealthStatus.Healthy));

        var publisher = new AsyncRabbitPublisher<string>(exchanges, loggerFactory);
        var report = await publisher.ReportHealthStatusAsync();
        Assert.Equal(FastHealthStatus.Unhealthy, report.Status);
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
using FastCSharp.Exceptions;
using FastCSharp.Observability;
using FastCSharp.Pool;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace FastCSharp.RabbitPublisher.Tests;

public class RabbitConnectionPoolTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly FakeTimeProvider time = new();
    private readonly List<Mock<IConnection>> connections = new();
    private readonly List<Mock<IChannel>> channels = new();
    private ushort brokerChannelMax;
    private Func<Task> connecting = () => Task.CompletedTask;
    private Func<string, Task> checkExchange = _ => Task.CompletedTask;

    private Task<IConnection> Connect()
    {
        var connection = new Mock<IConnection>();
        var isOpen = true;
        connection.Setup(c => c.IsOpen).Returns(() => isOpen);
        connection.Setup(c => c.ChannelMax).Returns(brokerChannelMax);
        connection.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(() => { isOpen = false; return Task.CompletedTask; });
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var channel = new Mock<IChannel>();
            channel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns((string name, CancellationToken _) => checkExchange(name));
            lock (channels) channels.Add(channel);
            return channel.Object;
        });
        lock (connections) connections.Add(connection);
        return Wait();

        async Task<IConnection> Wait() { await connecting(); return connection.Object; }
    }

    private RabbitConnectionPool NewPool(int max, int maxChannels, int min = 1, bool isRecoverable = true, PoolShrinkConfig? shrink = null, TimeSpan? closeTimeout = null, bool isEager = false, int? channelMax = null) => new(
        "test", new RabbitPoolConfig { Initialize = isEager, MinSize = min, MaxSize = max, MaxChannels = maxChannels, Shrink = shrink ?? new() { Strategy = "Unused" }, CloseTimeout = closeTimeout,
            // The first mocks take long to create in a busy machine.
            DefaultWaitTimeout = TimeSpan.FromSeconds(10) }, 
        new(Connect, isRecoverable, channelMax), NullLoggerFactory.Instance, timeProvider: time);

    private static async Task<List<IRabbitChannel>> Use(RabbitConnectionPool pool, int count)
    {
        List<IRabbitChannel> used = new();
        for (var i = 0; i < count; i++) used.Add(await pool.GetChannelAsync(new object(), "ex"));
        return used;
    }

    private static async Task Return(IEnumerable<IRabbitChannel> used)
    {
        foreach (var channel in used) await channel.DisposeAsync();
    }

    private async Task PassPeriod()
    {
        time.Advance(TimeSpan.FromSeconds(60));
        // The pool is reduced in the background.
        await Task.Delay(100);
    }

    /// <summary>
    /// A channel is closed in the background after being returned.
    /// </summary>
    private static async Task ClosesUntil(RabbitConnectionPool pool, int connections, int channels)
    {
        for (var i = 0; i < 500 && (pool.Connections, pool.Channels) != (connections, channels); i++) await Task.Delay(10);
        Assert.Equal((connections, channels), (pool.Connections, pool.Channels));
    }

    private static void VerifyClosed(Mock<IConnection> connection, Times times) => connection.Verify(c => c.DisposeAsync(), times);

    [Theory]
    [InlineData(2, 2)]
    [InlineData(10, 1)]
    [InlineData(null, 1)]
    public async Task TheChannelMaxOfTheConnectionLimitsTheChannels(int? channelMax, int expectedConnections)
    {
        await using var pool = NewPool(max: 3, maxChannels: 4, channelMax: channelMax);
        var used = await Use(pool, 4);
        Assert.Equal((expectedConnections, 4), (pool.Connections, pool.Channels));
        await Return(used);
    }

    [Fact]
    public async Task TheLimitOfTheBrokerOpensAnotherConnectionAndThenTheRequestsWait()
    {
        brokerChannelMax = 2;
        await using var pool = NewPool(max: 2, maxChannels: 5);
        // All at the same time, before the limit is known.
        var requests = Enumerable.Range(0, 7).Select(_ => pool.GetChannelAsync(new object(), "ex")).ToList();
        for (var i = 0; i < 500 && requests.Count(r => r.IsCompleted) < 4; i++) await Task.Delay(10);
        await Task.Delay(100);

        var served = requests.Where(r => r.IsCompleted).ToList();
        Assert.Equal((4, 2, 4), (served.Count, connections.Count, channels.Count));
        // The others get the ones that are returned, or a new one in the place of a broken one.
        (await served[0]).IsStalled = true;
        await Return(await Task.WhenAll(served));
        await Return(await Task.WhenAll(requests.Except(served)).WaitAsync(Limit));
        Assert.Equal(2, connections.Count);
    }

    [Fact]
    public async Task DisposingDoesNotWaitForTheRequestsWithoutRoom()
    {
        brokerChannelMax = 1;
        var pool = NewPool(max: 1, maxChannels: 5);
        var used = await Use(pool, 1);
        var waiting = pool.GetChannelAsync(new object(), "ex");
        await Task.Delay(100);
        var disposing = pool.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Limit));
        await Return(used);
        await disposing.WaitAsync(Limit);
        VerifyClosed(connections[0], Times.Once());
    }

    [Fact]
    public async Task TheHealthDoesNotNeedAChannel()
    {
        await using var pool = NewPool(max: 1, maxChannels: 1);
        // Opens a connection if there is none, and only one.
        Assert.True(await pool.IsConnectedAsync().WaitAsync(Limit));
        var used = await Use(pool, 1);
        Assert.True(await pool.IsConnectedAsync().WaitAsync(Limit));
        Assert.Equal(FastHealthStatus.Saturated, (await pool.ReportHealthStatusAsync()).Status);
        Assert.Single(connections);

        connections[0].Setup(c => c.IsOpen).Returns(false);
        Assert.False(await pool.IsConnectedAsync().WaitAsync(Limit));
        await Return(used);
    }

    [Fact]
    public async Task TheHealthTellsThatTheConnectionFailed()
    {
        connecting = () => throw new IOException("broker down");
        await using var pool = NewPool(max: 1, maxChannels: 1);
        for (var i = 0; i < 3; i++) await Assert.ThrowsAsync<IOException>(() => pool.IsConnectedAsync().WaitAsync(Limit));
        connecting = () => Task.CompletedTask;
        Assert.True(await pool.IsConnectedAsync().WaitAsync(Limit));
        await ClosesUntil(pool, connections: 1, channels: 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingIsSentWhileTheBrokerDoesNotAcceptMessages(bool isLost)
    {
        await using var pool = NewPool(max: 1, maxChannels: 2);
        await Return(await Use(pool, 1));
        await connections[0].RaiseAsync(c => c.ConnectionBlockedAsync += null, new object(), new ConnectionBlockedEventArgs("low on memory"));

        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<ResourceUnavailableException>(() => pool.GetChannelAsync(new object(), "ex"));
            Assert.Contains("low on memory", error.Message);
        }
        var report = await pool.ReportHealthStatusAsync();
        Assert.Equal(FastHealthStatus.Degraded, report.Status);
        Assert.Contains("low on memory", report.Description);

        if (isLost) await connections[0].RaiseAsync(c => c.ConnectionShutdownAsync += null, new object(), new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "lost"));
        else await connections[0].RaiseAsync(c => c.ConnectionUnblockedAsync += null, new object(), new AsyncEventArgs());
        await Return(await Use(pool, 1));
        // The channel was kept.
        Assert.Single(channels);
        Assert.Equal(FastHealthStatus.Healthy, (await pool.ReportHealthStatusAsync()).Status);
    }

    [Fact]
    public async Task AConnectionIsOnlyOpenedWhenTheOthersAreFull()
    {
        await using var pool = NewPool(max: 3, maxChannels: 4);
        var used = await Use(pool, 4);
        Assert.Single(connections);

        used.AddRange(await Use(pool, 1));
        Assert.Equal(2, connections.Count);

        await Return(used);
        await Return(await Use(pool, 5));
        Assert.Equal(2, connections.Count);
        Assert.Equal(5, channels.Count);
    }

    [Fact]
    public async Task RequestsAtTheSameTimeShareTheConnectionThatIsBeingOpened()
    {
        var opened = new TaskCompletionSource();
        connecting = () => opened.Task;
        await using var pool = NewPool(max: 5, maxChannels: 10);
        var requests = Enumerable.Range(0, 15).Select(_ => pool.GetChannelAsync(new object(), "ex")).ToList();
        await Task.Delay(100);
        opened.SetResult();

        await Return(await Task.WhenAll(requests).WaitAsync(Limit));
        Assert.Equal(2, connections.Count);
        Assert.InRange(channels.Count, 11, 15);
    }

    [Fact]
    public async Task ThePoolIsLimitedByTheChannelsOfAllTheConnections()
    {
        await using var pool = NewPool(max: 2, maxChannels: 2);
        var used = await Use(pool, 4);
        var waiting = pool.GetChannelAsync(new object(), "ex");
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        await used[2].DisposeAsync();
        Assert.Same(used[2], await waiting.WaitAsync(Limit));
        await Assert.ThrowsAsync<TimeoutException>(() => pool.GetChannelAsync(new object(), "ex"));
        await Return(used);
    }

    [Fact]
    public async Task AConnectionIsNotClosedWhileItHasAChannelInUse()
    {
        await using var pool = NewPool(max: 2, maxChannels: 2);
        var used = await Use(pool, 4);
        // Only one is needed from now on, but this one belongs to the newest connection.
        var publishing = used[3];
        await Return(used.Take(3));
        await PassPeriod();
        await PassPeriod();

        // The idle channel of the same connection was closed, but neither the one in use nor the connection.
        Assert.Equal(3, pool.Channels);
        VerifyClosed(connections[1], Times.Never());
        channels[3].Verify(c => c.DisposeAsync(), Times.Never);

        await publishing.DisposeAsync();
        await ClosesUntil(pool, connections: 1, channels: 2);
        channels[3].Verify(c => c.DisposeAsync(), Times.Once);
        VerifyClosed(connections[1], Times.Once());
        VerifyClosed(connections[0], Times.Never());
    }

    [Fact]
    public async Task AConnectionThatIsNeededAgainIsKept()
    {
        await using var pool = NewPool(max: 2, maxChannels: 2);
        var used = await Use(pool, 4);
        await Return(used.Take(3));
        await PassPeriod();
        await PassPeriod();

        var others = await Use(pool, 3);
        await used[3].DisposeAsync();

        Assert.Equal(2, connections.Count);
        VerifyClosed(connections[1], Times.Never());
        Assert.Equal((2, 4), (pool.Connections, pool.Channels));
        await Return(others);
    }

    [Fact]
    public async Task ReturnsToTheMinimumAndKeepsTheOldest()
    {
        await using var pool = NewPool(max: 5, maxChannels: 2, min: 2, shrink: new());
        await Return(await Use(pool, 10));
        await PassPeriod();
        Assert.Equal(5, pool.Connections);
        // Low load: less than 80% of the minimum of connections.
        await Return(await Use(pool, 1));
        await PassPeriod();

        Assert.Equal((2, 4), (pool.Connections, pool.Channels));
        Assert.All(connections.Take(2), c => VerifyClosed(c, Times.Never()));
        Assert.All(connections.Skip(2), c => VerifyClosed(c, Times.Once()));
        await PassPeriod();
        Assert.Equal(2, pool.Connections);
    }

    [Fact]
    public async Task ALostConnectionIsReplacedIfItDoesNotRecover()
    {
        await using var pool = NewPool(max: 1, maxChannels: 2, isRecoverable: false);
        var used = await Use(pool, 2);
        await used[0].DisposeAsync();
        connections[0].Setup(c => c.IsOpen).Returns(false);

        var other = await pool.GetChannelAsync(new object(), "ex").WaitAsync(Limit);
        Assert.Equal(2, connections.Count);
        VerifyClosed(connections[0], Times.Never());

        await used[1].DisposeAsync();
        await ClosesUntil(pool, connections: 1, channels: 1);
        VerifyClosed(connections[0], Times.Once());
        await other.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnectionThatCannotRecoverIsReplaced(bool isPermanent)
    {
        await using var pool = NewPool(max: 1, maxChannels: 2);
        var used = await Use(pool, 2);
        await used[0].DisposeAsync();
        connections[0].Setup(c => c.IsOpen).Returns(false);
        Exception error = isPermanent ? new AuthenticationFailureException("ACCESS_REFUSED") : new BrokerUnreachableException(new TimeoutException());
        await connections[0].RaiseAsync(c => c.ConnectionRecoveryErrorAsync += null, new object(), new ConnectionRecoveryErrorEventArgs(error));

        await Return(await Use(pool, 1));
        Assert.Equal(isPermanent ? 2 : 1, connections.Count);
        // It is only closed after its last channel is returned.
        VerifyClosed(connections[0], Times.Never());
        await used[1].DisposeAsync();
        await ClosesUntil(pool, connections: 1, channels: isPermanent ? 1 : 2);
        VerifyClosed(connections[0], isPermanent ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task AFailureToConnectIsThrownAndTheNextRequestTriesAgain()
    {
        connecting = () => throw new IOException("broker down");
        await using var pool = NewPool(max: 1, maxChannels: 1);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("broker down", (await Assert.ThrowsAsync<IOException>(() => pool.GetChannelAsync(this, "ex"))).Message);
            Assert.Equal((0, 0), (pool.Connections, pool.Channels));
        }
        connecting = () => Task.CompletedTask;
        await (await pool.GetChannelAsync(this, "ex")).DisposeAsync();
    }

    [Fact]
    public async Task ADestinationIsCheckedOncePerConnectionAndAgainAfterAFailure()
    {
        List<string> checks = new();
        var isMissing = false;
        checkExchange = name => { checks.Add(name); return isMissing ? Task.FromException(new IOException("no exchange")) : Task.CompletedTask; };
        await using var pool = NewPool(max: 1, maxChannels: 3);
        await Return(await Use(pool, 3));
        await (await pool.GetChannelAsync(this, "other", "q")).DisposeAsync();
        await (await pool.GetChannelAsync(this, "other", "q")).DisposeAsync();
        Assert.Equal(["ex", "other"], checks);

        // As when publishing to an exchange that was deleted.
        var channel = await pool.GetChannelAsync(this, "ex");
        channel.IsStalled = true;
        await channel.DisposeAsync();
        isMissing = true;
        await Assert.ThrowsAsync<IOException>(() => pool.GetChannelAsync(this, "ex"));
        Assert.Equal(["ex", "other", "ex"], checks);
        // The channels that failed were closed, but the connection is good.
        await ClosesUntil(pool, connections: 1, channels: 1);
        VerifyClosed(connections[0], Times.Never());
    }

    [Fact]
    public async Task TheRequestAfterAFailureChecksTheDestinationAgain()
    {
        var checks = 0;
        checkExchange = _ => { Interlocked.Increment(ref checks); return Task.CompletedTask; };
        await using var pool = NewPool(max: 1, maxChannels: 3);
        for (var i = 1; i <= 200; i++)
        {
            await Return(await Use(pool, 2));
            Assert.Equal(i, checks);
            var channel = await pool.GetChannelAsync(this, "ex");
            channel.IsStalled = true;
            await channel.DisposeAsync();
        }
    }

    [Fact]
    public async Task EachMessageHasItsOwnPropertiesAndIsOnlyMandatoryForAQueue()
    {
        await using var pool = NewPool(max: 1, maxChannels: 1);
        await Return(await Use(pool, 1));
        List<(string Key, bool Mandatory, BasicProperties Properties)> published = new();
        channels[0].Setup(c => c.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string key, bool mandatory, BasicProperties properties, ReadOnlyMemory<byte> _, CancellationToken _) => published.Add((key, mandatory, properties)))
            .Returns(ValueTask.CompletedTask);

        foreach (var (queue, key) in new (string?, string?)[] { ("q", null), (null, "k"), (null, null) })
        {
            // Both ways of giving the routing key, until the next major version.
            await using (var channel = await pool.GetChannelAsync(this, "ex", queue)) await channel.BasicPublishAsync(this, queue ?? key ?? "", [1]);
            await using var old = await pool.GetChannelAsync(this, "ex", queue, key);
#pragma warning disable CS0618
            await old.BasicPublishAsync(this, [1]);
#pragma warning restore CS0618
        }

        Assert.Equal([("q", true), ("q", true), ("k", false), ("k", false), ("", false), ("", false)], published.Select(p => (p.Key, p.Mandatory)));
        Assert.All(published, p => Assert.True(p.Properties.Persistent));
        Assert.All(published, p => Assert.Equal("application/json", p.Properties.ContentType));
        // The client writes in them.
        Assert.Equal(6, published.Select(p => p.Properties).Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Fact]
    public async Task TheCheckOfADestinationHasATimeout()
    {
        await using var pool = new RabbitConnectionPool("test", new() { DefaultWaitTimeout = TimeSpan.FromMilliseconds(100) }, new(async () =>
        {
            var connection = Mock.Get(await Connect());
            var channel = new Mock<IChannel>();
            channel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns((string _, CancellationToken token) => Task.Delay(-1, token));
            connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
            return connection.Object;
        }, true), NullLoggerFactory.Instance);
        await Assert.ThrowsAsync<TimeoutException>(() => pool.GetChannelAsync(this, "ex")).WaitAsync(Limit);
    }

    [Fact]
    public async Task CancellingTheCheckOfADestinationIsNotATimeout()
    {
        using var cancellation = new CancellationTokenSource();
        await using var pool = NewPool(max: 1, maxChannels: 1);
        checkExchange = async _ => { cancellation.Cancel(); await Task.Delay(-1, cancellation.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.GetChannelAsync(this, "ex", cancellationToken: cancellation.Token)).WaitAsync(Limit);
    }

    [Fact]
    public async Task AChannelClosedWithItsConnectionFailsBeforePublishing()
    {
        await using var pool = NewPool(max: 1, maxChannels: 1);
        await Return(await Use(pool, 1));
        connections[0].Setup(c => c.IsOpen).Returns(false);
        // Even if the reason would be permanent for the message that caused it.
        channels[0].Setup(c => c.CloseReason).Returns(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange 'other'"));
        var error = await Assert.ThrowsAsync<ResourceUnavailableException>(() => pool.GetChannelAsync(this, "ex"));
        Assert.Null(RabbitErrors.AsPermanent(error, ""));
        connections[0].Setup(c => c.IsOpen).Returns(true);
        // It is replaced.
        await Return(await Use(pool, 1));
        Assert.Equal(2, channels.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChannelThatTheBrokerClosedIsReplaced(bool isInUse)
    {
        await using var pool = NewPool(max: 1, maxChannels: 1);
        var used = await Use(pool, 1);
        if (!isInUse) await Return(used);
        channels[0].Setup(c => c.CloseReason).Returns(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED - message size 2 is larger than 1"));
        // Whoever used it didn't set IsStalled.
        if (isInUse) await Return(used);
        await Return(await Use(pool, 1));
        Assert.Equal(2, channels.Count);
    }

    [Fact]
    public async Task TheDestinationsAreCheckedAgainWhenTheConnectionIsLost()
    {
        var checks = 0;
        checkExchange = _ => { checks++; return Task.CompletedTask; };
        await using var pool = NewPool(max: 1, maxChannels: 1);
        for (var i = 0; i < 2; i++) await Return(await Use(pool, 1));
        Assert.Equal(1, checks);
        await connections[0].RaiseAsync(c => c.ConnectionShutdownAsync += null, new object(), new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "lost"));
        for (var i = 0; i < 2; i++) await Return(await Use(pool, 1));
        Assert.Equal(2, checks);
        Assert.Single(channels);
    }

    [Fact]
    public async Task ABlockedBrokerIsNoticedWithoutWaitingForAChannel()
    {
        await using var pool = NewPool(max: 1, maxChannels: 1);
        var used = await Use(pool, 1);
        await connections[0].RaiseAsync(c => c.ConnectionBlockedAsync += null, new object(), new ConnectionBlockedEventArgs("low on memory"));
        await Assert.ThrowsAsync<ResourceUnavailableException>(() => pool.GetChannelAsync(new object(), "ex")).WaitAsync(Limit);
        await Return(used);
    }

    [Fact]
    public async Task DisposingWaitsForTheChannelsInUse()
    {
        var pool = NewPool(max: 2, maxChannels: 1);
        var used = await Use(pool, 2);
        await used[0].DisposeAsync();
        var disposing = pool.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(disposing.IsCompleted);
        VerifyClosed(connections[0], Times.Once());
        VerifyClosed(connections[1], Times.Never());

        await used[1].DisposeAsync();
        await disposing.WaitAsync(Limit);
        VerifyClosed(connections[1], Times.Once());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.GetChannelAsync(this, "ex"));
    }

    [Fact]
    public async Task DisposingDoesNotWaitForeverForAChannelInUse()
    {
        var pool = NewPool(max: 1, maxChannels: 1, closeTimeout: TimeSpan.FromMilliseconds(200));
        await Use(pool, 1);
        await pool.DisposeAsync().AsTask().WaitAsync(Limit);
        VerifyClosed(connections[0], Times.Once());
    }

    [Fact]
    public async Task DisposingDoesNotWaitForeverForTheBroker()
    {
        var pool = NewPool(max: 1, maxChannels: 1);
        await Return(await Use(pool, 1));
        connections[0].Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        VerifyClosed(connections[0], Times.Once());
    }

    [Fact]
    public async Task InitializeOpensTheMinimum()
    {
        await using var pool = new RabbitConnectionPool("test", new() { MinSize = 3, Initialize = true }, new(Connect, true), NullLoggerFactory.Instance);
        for (var i = 0; i < 50 && connections.Count < 3; i++) await Task.Delay(20);
        Assert.Equal(3, connections.Count);
        await Return(await Use(pool, 1));
        Assert.Equal(3, pool.Connections);
    }

    // How many of these channels belong to each connection, from the oldest to the newest.
    private int[] PerConnection(IEnumerable<IRabbitChannel> used)
    {
        var numbers = used.GroupBy(c => ((RabbitChannel)c).ConnectionNumber).ToDictionary(g => g.Key, g => g.Count());
        return Enumerable.Range(1, connections.Count).Select(n => numbers.GetValueOrDefault(n)).ToArray();
    }

    private async Task<RabbitConnectionPool> NewEagerPool(int size, int maxChannels)
    {
        var pool = NewPool(size, maxChannels, min: size, isEager: true);
        for (var i = 0; i < 100 && connections.Count < size; i++) await Task.Delay(20);
        return pool;
    }

    [Fact]
    public async Task TheChannelsInUseAreSpreadOverTheOpenConnections()
    {
        await using var pool = await NewEagerPool(5, 10);
        var used = await Use(pool, 5);
        Assert.Equal([1, 1, 1, 1, 1], PerConnection(used));
        used.AddRange(await Use(pool, 10));
        Assert.Equal([3, 3, 3, 3, 3], PerConnection(used));

        // The available ones too, whatever the order they were returned in.
        await Return(used.OrderBy(c => ((RabbitChannel)c).ConnectionNumber));
        used = await Use(pool, 5);
        Assert.Equal([1, 1, 1, 1, 1], PerConnection(used));
        Assert.Equal(15, pool.Channels);
        await Return(used);
    }

    [Fact]
    public async Task AChannelOfTheLeastBusyConnectionIsLent()
    {
        await using var pool = NewPool(max: 2, maxChannels: 3);
        var used = await Use(pool, 6);
        Assert.Equal([3, 3], PerConnection(used));
        // Two are in use in the oldest connection, and none in the newest.
        await Return([used[0], used[3], used[4], used[5]]);

        var others = await Use(pool, 2);
        Assert.Equal([0, 2], PerConnection(others));
        others.AddRange(await Use(pool, 2));
        Assert.Equal([1, 3], PerConnection(others));
        await Return([used[1], used[2], .. others]);
    }

    [Fact]
    public async Task OneAtATimeRotatesTheConnections()
    {
        await using var pool = await NewEagerPool(3, 2);
        await Return(await Use(pool, 3));
        List<IRabbitChannel> used = new();
        for (var i = 0; i < 9; i++)
        {
            used.AddRange(await Use(pool, 1));
            await used[^1].DisposeAsync();
        }
        Assert.Equal([3, 3, 3], PerConnection(used));
    }

    [Fact]
    public async Task AConnectionThatIsDownIsTheLastOneToBeUsed()
    {
        await using var pool = await NewEagerPool(2, 4);
        await Return(await Use(pool, 4));
        // It is recovering.
        connections[0].Setup(c => c.IsOpen).Returns(false);

        var used = await Use(pool, 5);
        // Its channels are only lent when there are no others available, and the new ones are created in the other.
        Assert.Equal([true, true, false, false, true], used.Select(c => ((RabbitChannel)c).IsConnected));
        await Return(used);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    public void InvalidLimitsThrow(int max, int maxChannels) =>
        Assert.Throws<ArgumentException>(() => new RabbitConnectionPool("test", new() { MinSize = 0, MaxSize = max, MaxChannels = maxChannels }, new(Connect, true), NullLoggerFactory.Instance));

    [Fact]
    public async Task NoChannelIsInterruptedWhileThePoolGrowsAndShrinks()
    {
        var interrupted = 0;
        await using var pool = NewPool(max: 5, maxChannels: 2);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var shrinking = Task.Run(async () => { while (!stop.IsCancellationRequested) { time.Advance(TimeSpan.FromSeconds(60)); await Task.Delay(3); } });
        await Task.WhenAll(Enumerable.Range(0, 10).Select(n => Task.Run(async () =>
        {
            var random = new Random(n);
            while (!stop.IsCancellationRequested)
            {
                await using (var channel = await pool.GetChannelAsync(new object(), "ex"))
                {
                    await Task.Delay(random.Next(1, 10));
                    if (!((RabbitChannel)channel).IsConnected) Interlocked.Increment(ref interrupted);
                }
                await Task.Delay(random.Next(0, 60));
            }
        })));
        await shrinking;
        Assert.Equal(0, interrupted);
        // It was tested: connections were closed meanwhile.
        Assert.True(connections.Count > 10, $"{connections.Count} connections");
        Assert.InRange(pool.Connections, 1, 5);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using FastCSharp.Circuit.Breaker;
using FastCSharp.Exceptions;
using FastCSharp.Observability;
using FastCSharp.Publisher;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.Subscriber;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace FastCSharp.Integration.Tests;

public record Order(int Id);

public class Rabbit_IntegrationTest
{
    private static ServiceProvider Services(IConfiguration configuration, ICredentialsProvider? credentials = null, ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => { if (logs != null) logging.AddProvider(logs); });
        services.AddRabbitPublisher<Order>(configuration);
        services.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        services.AddRabbitSubscriber<Order>(configuration, "BILLING_Q");
        if (credentials != null) services.AddKeyedSingleton("token", credentials);
        return services.BuildServiceProvider();
    }

    private static async Task<bool> Publish(IServiceProvider services, string destination, params int[] ids)
    {
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>().To(destination);
        return ids.Length == 1 ? await publisher.PublishAsync(new Order(ids[0])) : await publisher.PublishAsync(ids.Select(id => new Order(id)));
    }

    private static async Task<ConcurrentQueue<int>> Consume(ISubscriber<Order> subscriber)
    {
        ConcurrentQueue<int> received = new();
        await subscriber.RegisterAsync(order => { received.Enqueue(order!.Id); return Task.FromResult(true); });
        return received;
    }

    private static Task Received(ConcurrentQueue<int> received, params int[] ids) =>
        Broker.Eventually(() => Task.FromResult(ids.All(received.Contains)), $"{string.Join(",", ids)} are received");

    [IntegrationFact]
    public async Task EachVirtualHostGetsItsOwnMessages()
    {
        await Broker.DeclareAsync("vhosts");
        await using var services = Services(Broker.Configuration("vhosts"));
        var sales = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));
        var billing = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("BILLING_Q"));

        Assert.True(await Publish(services, "SALES", 1));
        Assert.True(await Publish(services, "BILLING", 2));
        Assert.True(await Publish(services, "SALES", Enumerable.Range(100, 200).ToArray()));

        // One at a time, which in a busy machine takes long.
        await Broker.Eventually(() => Task.FromResult(sales.Count >= 201), "every message is received", seconds: 60);
        Assert.Equal([1, .. Enumerable.Range(100, 200)], sales.Order());
        await Received(billing, 2);
        Assert.Equal(201, sales.Count);
        Assert.Single(billing);
        await Broker.Eventually(async () => await Broker.MessagesAsync("vhosts") == 0, "every message is acknowledged");
    }

    [IntegrationFact]
    public async Task AConnectionSlowerThanTheTimeoutServesTheNextMessage()
    {
        await Broker.DeclareAsync("first");
        var configuration = Broker.Configuration("first");
        // Much less than it takes to connect.
        configuration["RabbitConfig:Publishers:0:Pool:DefaultWaitTimeout"] = "00:00:00.001";
        await using var services = Services(configuration);
        Assert.False(await Publish(services, "SALES", 1));
        // The connection is still created and stays in the pool.
        await Broker.Eventually(() => Publish(services, "SALES", 2), "the connection is available");
    }

    [IntegrationFact]
    public async Task AMissingExchangeIsReportedAtOnce()
    {
        await Broker.DeclareAsync("missing");
        var configuration = Broker.Configuration("missing");
        configuration["RabbitConfig:Publishers:0:Destinations:SALES:Exchange"] = "no-such-exchange";
        await using var services = Services(configuration);
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<PermanentFailureException>(() => Publish(services, "SALES", 1));
            Assert.Contains("no exchange 'no-such-exchange'", error.Message);
        }
        // The other exchanges aren't affected.
        Assert.True(await Publish(services, "BILLING", 1));
    }

    [IntegrationFact]
    public async Task AnExchangeDeletedMeanwhileIsReportedAndRecovers()
    {
        await Broker.DeclareAsync("deleted");
        await using var services = Services(Broker.Configuration("deleted"));
        Assert.True(await Publish(services, "SALES", 1));

        await Broker.DeleteExchangeAsync("deleted");
        await Assert.ThrowsAsync<PermanentFailureException>(() => Publish(services, "SALES", 2));

        await Broker.DeclareAsync("deleted");
        Assert.True(await Publish(services, "SALES", 3));
    }

    [IntegrationTheory]
    [InlineData("Connections:MAIN:Password", "wrong", "Login was refused")]
    [InlineData("Publishers:0:VHost", "no-such-vhost", "vhost no-such-vhost not found")]
    public async Task AWrongConfigurationIsReported(string key, string value, string message)
    {
        var configuration = Broker.Configuration("wrong");
        configuration[$"RabbitConfig:{key}"] = value;
        await using var services = Services(configuration);
        Assert.Contains(message, (await Assert.ThrowsAsync<PermanentFailureException>(() => Publish(services, "SALES", 1))).Message);
    }

    private static IConfiguration TlsConfiguration(string name, string serverName, string acceptable = "RemoteCertificateChainErrors", int port = 45671)
    {
        var ssl = $$""" "Ssl": { "Enabled": true, "ServerName": "{{serverName}}", "AcceptablePolicyErrors": "{{acceptable}}" } """;
        var configuration = Broker.Configuration(name, auth: $"\"UserName\": \"guest\", \"Password\": \"guest\", {ssl}");
        configuration["RabbitConfig:Connections:MAIN:Hosts:0:Port"] = $"{port}";
        // Checking the certificate may take long in a busy machine.
        configuration["RabbitConfig:Publishers:0:Pool:DefaultWaitTimeout"] = "00:00:30";
        return configuration;
    }

    [IntegrationFact]
    public async Task MessagesArePublishedAndReceivedWithTls()
    {
        await Broker.DeclareAsync("tls");
        await using var services = Services(TlsConfiguration("tls", "localhost"));
        var received = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));
        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
    }

    [IntegrationTheory]
    [InlineData("another-name", "RemoteCertificateChainErrors", 45671)]
    [InlineData("localhost", "None", 45671)]
    [InlineData("localhost", "RemoteCertificateChainErrors", 45672)]
    public async Task ATlsErrorIsReported(string serverName, string acceptable, int port)
    {
        await using var services = Services(TlsConfiguration("tlserror", serverName, acceptable, port));
        var error = await Assert.ThrowsAsync<PermanentFailureException>(() => Publish(services, "SALES", 1));
        Assert.Contains("The TLS connection failed", error.Message);
    }

    [IntegrationFact]
    public async Task ATemporaryFailureIsNotPermanent()
    {
        await Broker.DeclareAsync("temporary");
        var configuration = Broker.Configuration("temporary");
        configuration["RabbitConfig:Publishers:0:VHost"] = await Broker.DeclareFullVirtualHostAsync();
        // Nothing is listening there.
        configuration["RabbitConfig:Connections:DOWN:HostName"] = "127.0.0.1";
        configuration["RabbitConfig:Connections:DOWN:Port"] = "1";
        configuration["RabbitConfig:Publishers:1:Connection"] = "DOWN";
        await using var services = Services(configuration);
        Assert.False(await Publish(services, "SALES", 1));
        Assert.False(await Publish(services, "BILLING", 1));
    }

    [IntegrationFact]
    public async Task ASubscriberWaitsForItsQueueToBeDeclared()
    {
        await Broker.DeclareAsync("late");
        await Broker.DeleteQueueAsync("late");
        await using var services = Services(Broker.Configuration("late"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var starting = Consume(subscriber);
        await Task.Delay(1000);
        Assert.False(starting.IsCompleted);

        await Broker.DeclareAsync("late");
        var received = await starting.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
    }

    [IntegrationFact]
    public async Task ALargeBatchIsFastAndKeepsTheOrder()
    {
        await Broker.DeclareAsync("batch");
        var configuration = Broker.Configuration("batch");
        // Much less than it would take to wait for the confirmation of each message.
        configuration["RabbitConfig:Publishers:0:Timeout"] = "00:00:05";
        await using var services = Services(configuration);
        Assert.True(await Publish(services, "SALES", Enumerable.Range(0, 20000).ToArray()));

        await using var connection = await new ConnectionFactory { HostName = "127.0.0.1", Port = 45672, VirtualHost = Broker.Sales }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        List<int> received = new();
        var all = new TaskCompletionSource();
        var consumer = new RabbitMQ.Client.Events.AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) =>
        {
            received.Add(System.Text.Json.JsonSerializer.Deserialize<Order>(message.Body.Span)!.Id);
            if (received.Count == 20000) all.SetResult();
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync("batch.q", autoAck: true, consumer);
        await all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(Enumerable.Range(0, 20000), received);
    }

    [IntegrationFact]
    public async Task ALostConnectionThatDoesNotRecoverIsReplaced()
    {
        await Broker.DeclareAsync("dead");
        var configuration = Broker.Configuration("dead");
        configuration["RabbitConfig:Connections:MAIN:AutomaticRecoveryEnabled"] = "false";
        await using var services = Services(configuration);
        Assert.True(await Publish(services, "SALES", 1));
        await Broker.CloseConnectionsAsync("dead-pub");
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("dead-pub")).Length == 0, "the connection is closed");

        Assert.True(await Publish(services, "SALES", 2));
    }

    [IntegrationFact]
    public async Task AChannelThatIsNotReturnedIsClosed()
    {
        await Broker.DeclareAsync("lost");
        await using var services = Services(Broker.Configuration("lost"));
        var pool = services.GetRequiredKeyedService<IRabbitConnectionPool>("SALES");
        await Task.Run(() => Lose(pool));

        await Broker.Eventually(async () =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return await Broker.ChannelsAsync("lost-pub") == 0;
        }, "both channels are closed");
        Assert.True(await Publish(services, "SALES", 1));

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task Lose(IRabbitConnectionPool pool)
        {
            var channels = new List<object>();
            for (var i = 0; i < 2; i++) channels.Add(await pool.GetChannelAsync(new object(), "lost.ex"));
            // The broker may list the connection some seconds before it counts the channels.
            await Broker.Eventually(async () => await Broker.ChannelsAsync("lost-pub") == 2, "both channels are listed");
            Assert.Single(await Broker.ConnectionsAsync("lost-pub"));
            GC.KeepAlive(channels);
        }
    }

    [IntegrationFact]
    public async Task NoMessageIsLostWhileTheConnectionsGrowAndShrink()
    {
        await Broker.DeclareAsync("ramp");
        var configuration = Broker.Configuration("ramp");
        var pool = "RabbitConfig:Publishers:0:Pool:";
        configuration[pool + "MaxSize"] = "5";
        configuration[pool + "MaxChannels"] = "2";
        configuration[pool + "Shrink:Strategy"] = "Unused";
        configuration[pool + "Shrink:Period"] = "00:00:00.2";
        var logs = new LogCollector();
        await using var services = Services(configuration, logs: logs);
        var received = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));

        var published = 0;
        var end = DateTime.UtcNow.AddSeconds(15);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async caller =>
        {
            while (DateTime.UtcNow < end)
            {
                // The load goes up to 10 at the same time and down to 1, every 2 seconds.
                if (caller > 0 && DateTime.UtcNow.Second % 2 == 0) { await Task.Delay(20); continue; }
                Assert.True(await Publish(services, "SALES", Interlocked.Increment(ref published)));
            }
        }));

        // It was tested: there were more connections than the maximum, because some were closed and others opened.
        var opened = logs.Information.Count(message => message.StartsWith("Created RabbitConnection"));
        Assert.True(opened > 10, $"{opened} connections");
        await Broker.Eventually(() => Task.FromResult(received.Distinct().Count() == published), "every message is received", seconds: 60);
        Assert.Empty(logs.Warnings);
    }

    [IntegrationFact]
    public async Task MessagesAreSpreadOverTheConnectionsThatAreOpen()
    {
        await Broker.DeclareAsync("spread");
        var configuration = Broker.Configuration("spread");
        var pool = "RabbitConfig:Publishers:0:Pool:";
        configuration[pool + "MinSize"] = configuration[pool + "MaxSize"] = "5";
        configuration[pool + "Initialize"] = "true";
        await using var services = Services(configuration);

        var channels = services.GetRequiredKeyedService<IRabbitConnectionPool>("SALES");
        var used = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => channels.GetChannelAsync(new object(), "spread.ex")));
        await Broker.Eventually(async () => (await Broker.ChannelsPerConnectionAsync("spread-pub")).SequenceEqual([2, 2, 2, 2, 2]), "each connection has 2 channels");
        foreach (var channel in used) await channel.DisposeAsync();
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 10).Select(n => Publish(services, "SALES", n))), Assert.True);
    }

    [IntegrationFact]
    public async Task ConnectionsAreReusedUntilTheyAreNotNeeded()
    {
        await Broker.DeclareAsync("shrink");
        var configuration = Broker.Configuration("shrink");
        configuration["RabbitConfig:Publishers:0:Pool:MaxSize"] = "5";
        configuration["RabbitConfig:Publishers:0:Pool:MaxChannels"] = "1";
        configuration["RabbitConfig:Publishers:0:Pool:Shrink:Period"] = "00:00:08";
        await using var services = Services(configuration);

        for (var i = 0; i < 20; i++)
        {
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 5).Select(n => Publish(services, "SALES", n))), Assert.True);
        }
        // Several are open but, no matter how many messages, never more than the maximum.
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("shrink-pub")).Length > 1, "the connections are listed");
        var connections = await Broker.ConnectionsAsync("shrink-pub");
        Assert.InRange(connections.Length, 2, 5);
        Assert.True(await Publish(services, "SALES", 1));

        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("shrink-pub")).Length == 1, "a single connection is kept", seconds: 40);
        // It is one of the first ones.
        Assert.Contains(Assert.Single(await Broker.ConnectionsAsync("shrink-pub")), connections);
        Assert.True(await Publish(services, "SALES", 1));
    }

    [IntegrationFact]
    public async Task PublishesDirectlyToAQueueAndReportsHealth()
    {
        await Broker.DeclareAsync("direct");
        await using var services = Services(Broker.Configuration("direct"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>();

        var report = await publisher.ReportHealthStatusAsync();
        Assert.Equal(FastHealthStatus.Healthy, report.Status);
        Assert.Equal(2, report.Dependencies.Count);
        Assert.True(subscriber.IsHealthy);

        Assert.True(await publisher.To("SALES_QUEUE").PublishAsync(new Order(7)));
        await Received(received, 7);
    }

    [IntegrationFact]
    public async Task TheValuesDecideWhoReceivesTheMessage()
    {
        await Broker.DeclareAsync("values");
        var configuration = Broker.Configuration("values");
        configuration["RabbitConfig:Publishers:0:Destinations:SALES:RoutingKey"] = "{what}";
        await using var services = Services(configuration);
        var received = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));
        var publisher = services.GetRequiredService<IAsyncPublisher<Order>>();

        // The queue is only bound to "new", and all use the same channels.
        foreach (var (id, what) in new[] { (1, "new"), (2, "old"), (3, "new"), (4, "old"), (5, "new") })
        {
            Assert.True(await publisher.To("SALES", new() { ["what"] = what }).PublishAsync(new Order(id)));
        }
        await Received(received, 1, 3, 5);
        Assert.Equal(3, received.Count);

        // In the same batch, and so in the same channel.
        Assert.True(await publisher.To("SALES").PublishWithRoutingAsync(
            Enumerable.Range(10, 6).Select(id => new Routed<Order>(new What(id % 2 == 0 ? "new" : "old"), new(id)))));
        Assert.True(await publisher.To("SALES").PublishWithRoutingAsync(new What("old"), new(20)));
        Assert.True(await publisher.To("SALES").PublishWithRoutingAsync(new What("new"), new(21)));
        await Received(received, 10, 12, 14, 21);
        Assert.Equal(7, received.Count);
    }

    private sealed record What(string Value) : IRoutingValues
    {
        public Dictionary<string, string> Values => new() { ["what"] = Value };
    }

    [IntegrationFact]
    public async Task TheObsoleteConfigurationAndMethodsStillWork()
    {
        await Broker.DeclareAsync("obsolete");
        var configuration = Broker.Configuration("obsolete");
        configuration["RabbitConfig:Publishers:0:Exchanges:SALES:Name"] = "obsolete.ex";
        configuration["RabbitConfig:Publishers:0:Exchanges:SALES:RoutingKeys:0"] = "new";
        configuration["RabbitConfig:Publishers:0:Exchanges:SALES:Queues:Q"] = "obsolete.q";
        await using var services = Services(configuration);
        using var scope = services.CreateScope();
#pragma warning disable CS0618
        var exchange = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>().ForExchange("SALES");
        Assert.True(await exchange.ForRouting("new").PublishAsync(new Order(1)));
        Assert.True(await exchange.ForQueue("Q").PublishAsync(new Order(2)));
#pragma warning restore CS0618
        await Broker.Eventually(async () => await Broker.MessagesAsync("obsolete") == 2, "both are in the queue");
    }

    [IntegrationFact]
    public async Task FailedMessagesAreRequeuedAndUnparseableOnesDiscarded()
    {
        await Broker.DeclareAsync("nack");
        await using var services = Services(Broker.Configuration("nack"));
        var attempts = 0;
        await services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q").RegisterAsync(order =>
            Interlocked.Increment(ref attempts) switch
            {
                1 => throw new InvalidOperationException("try again"),
                2 => Task.FromResult(false),
                _ => Task.FromResult(true)
            });

        await Broker.PublishRawAsync("nack", "this is not json");
        Assert.True(await Publish(services, "SALES", 1));

        await Broker.Eventually(() => Task.FromResult(attempts == 3), "the message is accepted on the third attempt");
        await Broker.Eventually(async () => await Broker.MessagesAsync("nack") == 0, "the queue is empty");
    }

    [IntegrationFact]
    public async Task AMessageThatIsNotJsonIsRejectedAndTheOnesWithoutContentTypeAreAccepted()
    {
        await Broker.DeclareAsync("format");
        await using var services = Services(Broker.Configuration("format"));
        var received = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));

        await Broker.PublishRawAsync("format", """{"Id":1}""", "application/xml");
        await Broker.PublishRawAsync("format", """{"Id":2}""");
        await Broker.PublishRawAsync("format", """{"Id":4}""", "text/plain");
        Assert.True(await Publish(services, "SALES", 3));

        await Received(received, 2, 3, 4);
        await Broker.Eventually(async () => await Broker.MessagesAsync("format") == 0, "the queue is empty");
        Assert.DoesNotContain(1, received);
    }

    [IntegrationTheory]
    [InlineData("stopped", false)]
    [InlineData("stoppedpaused", true)]
    public async Task StoppingAcknowledgesTheMessageBeingProcessedAndReturnsTheOthers(string name, bool isPaused)
    {
        await Broker.DeclareAsync(name);
        var configuration = Broker.Configuration(name);
        configuration["RabbitConfig:Subscribers:0:Queues:SALES_Q:PrefetchCount"] = "10";
        var services = Services(configuration);
        Assert.True(await Publish(services, "SALES", 1, 2, 3, 4, 5));
        ConcurrentQueue<int> started = new();
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        await subscriber.RegisterAsync(async order =>
        {
            started.Enqueue(order!.Id);
            await Task.Delay(2000);
            return true;
        });
        await Broker.Eventually(() => Task.FromResult(!started.IsEmpty), "the first message is received");

        if (isPaused) await subscriber.UnSubscribeAsync();
        await services.DisposeAsync();
        Assert.Single(started);
        await Broker.Eventually(async () => await Broker.MessagesAsync(name) == 4, "only that message is removed from the queue");
        await Task.Delay(2500);
        Assert.Single(started);
    }

    [IntegrationFact]
    public async Task TheSubscriberRecoversWhenTheBrokerClosesOnlyTheChannel()
    {
        await Broker.DeclareAsync("channelclosed");
        await using var services = Services(Broker.Configuration("channelclosed"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);

        // As when a message isn't acknowledged in time, which takes the broker longer to notice.
        var field = subscriber.GetType().GetField("channel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        await ((IChannel)field!.GetValue(subscriber)!).BasicAckAsync(999, multiple: false);
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");

        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
        Assert.True(subscriber.IsHealthy);
    }

    [IntegrationFact]
    public async Task InjectedHandlersRunBeforeTheCallback()
    {
        await Broker.DeclareAsync("handlers");
        var configuration = Broker.Configuration("handlers");
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddRabbitPublisher<Order>(configuration);
        collection.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        collection.AddSingleton<MessageHandler<Order>>(async (order, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken);
            return new Order(order!.Id + 10);
        });
        collection.AddSingleton<MessageHandler<Order>>((order, _) => Task.FromResult<Order?>(new Order(order!.Id * 2)));
        await using var services = collection.BuildServiceProvider();
        // Before the subscriber starts.
        Assert.True(await Publish(services, "SALES", 1));

        var received = await Consume(services.GetRequiredService<ISubscriber<Order>>());
        await Received(received, 22);
    }

    [IntegrationFact]
    public async Task ACancelledSubscriberDoesNotConsumeWhenTheQueueAppears()
    {
        await Broker.DeclareAsync("cancelledsub");
        await Broker.DeleteQueueAsync("cancelledsub");
        await using var services = Services(Broker.Configuration("cancelledsub"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        ConcurrentQueue<int> received = new();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscriber.RegisterAsync(
            order => { received.Enqueue(order!.Id); return Task.FromResult(true); }, cancellation.Token));

        await Broker.DeclareAsync("cancelledsub");
        Assert.True(await Publish(services, "SALES", 1));
        // It would try again after 5 seconds.
        await Task.Delay(7000);
        Assert.Empty(received);

        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Received(received, 1);
    }

    [IntegrationFact]
    public async Task ConcurrentResetsAfterAConnectionLossReconnectOnce()
    {
        await Broker.DeclareAsync("reset");
        await using var services = Services(Broker.Configuration("reset"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);

        await Broker.CloseConnectionsAsync("reset-sub");
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => subscriber.ResetAsync())).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("reset-sub")).Length > 0, "the new connection is listed");
        // Give the management API the time to show any other connection.
        await Task.Delay(3000);
        Assert.Single(await Broker.ConnectionsAsync("reset-sub"));
    }

    [IntegrationFact]
    public async Task ResetWhileConsumingIsHarmless()
    {
        await Broker.DeclareAsync("active");
        await using var services = Services(Broker.Configuration("active"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("active-sub")).Length == 1, "the connection is listed");
        var before = await Broker.ConnectionsAsync("active-sub");

        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
        await Task.Delay(3000);
        Assert.Equal(before, await Broker.ConnectionsAsync("active-sub"));
    }

    [IntegrationFact]
    public async Task MessageInProgressDuringAReconnectionDoesNotBreakTheNewChannel()
    {
        await Broker.DeclareAsync("inflight");
        await using var services = Services(Broker.Configuration("inflight"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        ConcurrentQueue<int> done = new();
        TaskCompletionSource started = new(), release = new();
        var calls = 0;
        await subscriber.RegisterAsync(async order =>
        {
            // Accept a few messages first, so that delivery tags differ between channels.
            if (order!.Id == 10 && Interlocked.Increment(ref calls) == 1)
            {
                started.SetResult();
                await release.Task;
            }
            done.Enqueue(order.Id);
            return true;
        });
        Assert.True(await Publish(services, "SALES", 1, 2, 3, 10));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Broker.CloseConnectionsAsync("inflight-sub");
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");
        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Received(done, 10);
        release.SetResult();
        await Task.Delay(1000);

        Assert.True(await Publish(services, "SALES", 11));
        await Received(done, 11);
        Assert.True(subscriber.IsHealthy);
    }

    [IntegrationFact]
    public async Task PublisherRecoversFromAConnectionLoss()
    {
        await Broker.DeclareAsync("recover");
        await using var services = Services(Broker.Configuration("recover"));
        Assert.True(await Publish(services, "SALES", 1));

        await Broker.CloseConnectionsAsync("recover-pub");

        await Broker.Eventually(() => Publish(services, "SALES", 2), "publishing works again", seconds: 30);
    }

    [IntegrationFact]
    public async Task TheResultTellsIfTheMessageMayHaveBeenPublished()
    {
        await Broker.DeclareAsync("result");
        await Broker.DeclareFullQueueAsync("result");
        await using var services = Services(Broker.Configuration("result"));
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>();

        Assert.Equal(PublishStatus.Published, (await publisher.To("SALES").PublishAsync(new Order(1))).Status);
        Assert.Equal(PublishStatus.Refused, (await publisher.To("SALES_NOBODY").PublishAsync(new Order(2))).Status);
        Assert.Equal(PublishStatus.Refused, (await publisher.To("SALES_NOBODY").PublishAsync([new Order(3), new Order(4)])).Status);

        // The channels that were available are closed: nothing is sent until the connection recovers, after 5 seconds.
        // Only a message sent just when it is lost may be unconfirmed.
        await Broker.CloseConnectionsAsync("result-pub");
        await Broker.Eventually(async () => (await publisher.To("SALES").PublishAsync(new Order(5))).Status == PublishStatus.Unavailable, "nothing is sent", seconds: 4);
    }

    [IntegrationFact]
    public async Task TheLimitOfChannelsOfTheBrokerIsRespected()
    {
        await Broker.DeclareAsync("limit");
        var configuration = Broker.Configuration("limit");
        // More than the 256 channels per connection that the broker accepts.
        configuration["RabbitConfig:Publishers:0:Pool:MaxChannels"] = "300";
        using var logs = new LogCollector();
        await using var services = Services(configuration, logs: logs);
        var pool = services.GetRequiredKeyedService<IRabbitConnectionPool>("SALES");
        var used = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => pool.GetChannelAsync(new object(), "limit.ex")));
        // With all in use in one connection, the health has no channel available.
        Assert.True(await pool.IsConnectedAsync());
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("limit-pub")).Length == 2, "there are two connections");
        Assert.Single(logs.Warnings, w => w.Contains("up to 256 channels"));
        foreach (var channel in used) await channel.DisposeAsync();
    }

    [IntegrationFact]
    public async Task AMessageNeverGetsTheErrorOfAnother()
    {
        await Broker.DeclareAsync("others");
        var configuration = Broker.Configuration("others");
        configuration["RabbitConfig:Publishers:0:Pool:MaxSize"] = "1";
        configuration["RabbitConfig:Publishers:0:Pool:MaxChannels"] = "1";
        await using var services = Services(configuration);
        var pool = services.GetRequiredKeyedService<IRabbitConnectionPool>("SALES");
        await using (var channel = await pool.GetChannelAsync(this, "others.ex"))
        {
            // Larger than the broker accepts, so it closes the channel. Returned without setting IsStalled.
            await Assert.ThrowsAnyAsync<OperationInterruptedException>(() => channel.BasicPublishAsync(this, "new", new byte[20_000_000]));
        }
        Assert.True(await Publish(services, "SALES", 1));
    }

    [IntegrationFact]
    public async Task ABatchGoesOnAfterTheMessageThatFailed()
    {
        await Broker.DeclareAsync("batchfailed");
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddRabbitPublisher<string>(Broker.Configuration("batchfailed"));
        await using var services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<string>>().To("SALES");
        // The third one is larger than the broker accepts.
        string[] messages = ["1", "2", new('x', 20_000_000), "4", "5"];

        var result = await publisher.PublishBatchAsync(messages, BatchMode.OneByOne);
        Assert.False(result);
        var failed = Assert.Single(result.Failed);
        Assert.Equal((2, PublishStatus.Refused), (failed.Index, failed.Status));
        Assert.IsType<PermanentFailureException>(failed.Error);
        Assert.True(await publisher.PublishBatchAsync(result.NotSent, BatchMode.OneByOne));
        await Broker.Eventually(async () => await Broker.MessagesAsync("batchfailed") == 4, "only the others are in the queue, once");

        // The broker closed the channel, and doesn't tell because of which one.
        result = await publisher.PublishBatchAsync(messages);
        Assert.IsType<PermanentFailureException>(result.Error);
        Assert.Contains(result.Failed, m => m.Index == 2 && m.MayHaveBeenPublished);
        Assert.True(await publisher.PublishBatchAsync(["1", "2"]));
    }

    [IntegrationFact]
    public async Task ACancelledMessageDoesNotAffectTheNextOnes()
    {
        await Broker.DeclareAsync("cancelled");
        await using var services = Services(Broker.Configuration("cancelled"));
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>().To("SALES");
        Assert.True(await publisher.PublishAsync(new Order(0)));

        var cancelled = 0;
        await Task.WhenAll(Enumerable.Range(1, 300).Select(async i =>
        {
            // At any moment: before being sent, while it is sent, or while waiting for the confirmation.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMicroseconds(i * 100));
            try { await publisher.PublishAsync(new Order(i), cancellation.Token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref cancelled); }
        }));
        Assert.InRange(cancelled, 1, 300);
        for (var i = 0; i < 50; i++) Assert.Equal(new PublishResult(PublishStatus.Published), await publisher.PublishAsync(new Order(1000 + i)));
    }

    [IntegrationFact]
    public async Task ThePublisherReportsWhyTheConnectionDoesNotRecover()
    {
        await Broker.DeclareAsync("rotated");
        await Broker.DeclareUserAsync("it-rotated", "old");
        var configuration = Broker.Configuration("rotated", "\"UserName\": \"it-rotated\", \"Password\": \"old\", \"NetworkRecoveryInterval\": \"00:00:01\"");
        using var logs = new LogCollector();
        await using var services = Services(configuration, logs: logs);
        Assert.True(await Publish(services, "SALES", 1));

        await Broker.DeclareUserAsync("it-rotated", "new");
        await Broker.CloseConnectionsAsync("rotated-pub");
        await Broker.Eventually(async () =>
        {
            try { return await Publish(services, "SALES", 2) && false; }
            catch (PermanentFailureException e) { return e.Message.Contains("Login was refused"); }
        }, "the wrong password is reported");
        Assert.Contains(logs.Warnings, w => w.StartsWith("Could not recover the connection 'rotated-pub"));

        await Broker.DeclareUserAsync("it-rotated", "old");
        Assert.True(await Publish(services, "SALES", 3));
        // The lost connection doesn't come back.
        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.Single(await Broker.ConnectionsAsync("rotated-pub"));
    }

    [IntegrationFact]
    public async Task SubscriberRecoversFromAConnectionLoss()
    {
        await Broker.DeclareAsync("subrecover");
        await using var services = Services(Broker.Configuration("subrecover"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);

        await Broker.CloseConnectionsAsync("subrecover-sub");
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");

        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
        Assert.True(subscriber.IsHealthy);
    }

    [IntegrationTheory]
    [InlineData("pausedbefore", true)]
    [InlineData("pausedafter", false)]
    public async Task PausedSubscriberStaysPausedAfterAConnectionLoss(string name, bool isPausedBefore)
    {
        await Broker.DeclareAsync(name);
        await using var services = Services(Broker.Configuration(name));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);

        if (isPausedBefore) await subscriber.UnSubscribeAsync();
        await Broker.CloseConnectionsAsync($"{name}-sub");
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");
        if (!isPausedBefore) await subscriber.UnSubscribeAsync();

        Assert.True(await Publish(services, "SALES", 1));
        // The client recovers after 5 seconds.
        await Task.Delay(8000);
        Assert.Empty(received);

        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Received(received, 1);
    }

    [IntegrationFact]
    public async Task SubscriberPausedBeforeTheQueueExistsStaysPaused()
    {
        await Broker.DeclareAsync("pausedearly");
        await Broker.DeleteQueueAsync("pausedearly");
        await using var services = Services(Broker.Configuration("pausedearly"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        ConcurrentQueue<int> received = new();
        var registration = subscriber.RegisterAsync(order => { received.Enqueue(order!.Id); return Task.FromResult(true); });
        await Task.Delay(1000);
        Assert.False(registration.IsCompleted);

        await subscriber.UnSubscribeAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await registration.WaitAsync(TimeSpan.FromSeconds(10));
        await Broker.DeclareAsync("pausedearly");
        Assert.True(await Publish(services, "SALES", 1));
        // It would try again after 5 seconds.
        await Task.Delay(7000);
        Assert.Empty(received);

        await subscriber.ResetAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Received(received, 1);
    }

    [IntegrationFact]
    public async Task ADeletedQueueIsNoticedByThePublisherAndTheSubscriber()
    {
        await Broker.DeclareAsync("deletedqueue");
        await using var services = Services(Broker.Configuration("deletedqueue"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>();
        Assert.True(await publisher.To("SALES_QUEUE").PublishAsync(new Order(1)));
        await Received(received, 1);
        Assert.True(subscriber.IsHealthy);

        await Broker.DeleteQueueAsync("deletedqueue");
        await Broker.Eventually(() => Task.FromResult(!subscriber.IsHealthy), "the subscriber notices");
        // The connection is the same, and knew the queue.
        for (var i = 0; i < 2; i++) await Assert.ThrowsAsync<PermanentFailureException>(() => publisher.To("SALES_QUEUE").PublishAsync(new Order(2)));
        await Assert.ThrowsAsync<PermanentFailureException>(() => publisher.To("SALES_QUEUE").PublishAsync([new Order(2), new Order(3)]));
        // It doesn't matter for the others.
        Assert.True(await publisher.To("SALES_NOBODY").PublishAsync(new Order(2)));

        await Broker.DeclareAsync("deletedqueue");
        Assert.True(await publisher.To("SALES_QUEUE").PublishAsync(new Order(4)));
        // The subscriber tries again every 5 seconds.
        await Received(received, 4);
        Assert.True(subscriber.IsHealthy);
    }

    [IntegrationFact]
    public async Task ADestinationWithAQueueOnlyGuaranteesThatSomeQueueGetsTheMessage()
    {
        await Broker.DeclareAsync("twin");
        await Broker.DeclareTwinQueueAsync("twin");
        await using var services = Services(Broker.Configuration("twin"));
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>().To("SALES_QUEUE");
        Assert.True(await publisher.PublishAsync(new Order(1)));

        await Broker.DeleteQueueAsync("twin");
        // It is up to the topology: the other queue has the same binding.
        Assert.True(await publisher.PublishAsync(new Order(2)));

        // The queue is checked again when the connection recovers, even if nothing was published meanwhile.
        await Broker.CloseConnectionsAsync("twin-pub");
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("twin-pub")).Length == 0, "the connection is closed");
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("twin-pub")).Length > 0, "the connection recovers");
        await Assert.ThrowsAsync<PermanentFailureException>(() => publisher.PublishAsync(new Order(2)));

        await Broker.DeleteTwinQueueAsync("twin");
        await Assert.ThrowsAsync<PermanentFailureException>(() => publisher.PublishAsync(new Order(3)));
    }

    [IntegrationFact]
    public async Task EachMessageKeepsItsOwnTrace()
    {
        await Broker.DeclareAsync("trace");
        var configuration = Broker.Configuration("trace");
        configuration["RabbitConfig:Publishers:0:Pool:MaxSize"] = "5";
        await using var services = Services(configuration);
        using var source = new ActivitySource("test");
        using var listener = new ActivityListener { ShouldListenTo = _ => true, Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(listener);

        ConcurrentDictionary<int, string> sent = new();
        var id = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                using var activity = source.StartActivity("publish", ActivityKind.Internal, default(ActivityContext));
                var order = Interlocked.Increment(ref id);
                sent[order] = activity!.TraceId.ToString();
                Assert.True(await Publish(services, "SALES", order));
            }
        })));

        var traces = await Broker.TracesAsync("trace");
        Assert.Equal(2000, traces.Count);
        Assert.All(traces, trace => Assert.Contains(sent[trace.Id], trace.Parent));
    }

    [IntegrationFact]
    public async Task RepeatedRedeliveriesAreLogged()
    {
        await Broker.DeclareAsync("poison");
        using var logs = new LogCollector();
        await using var services = Services(Broker.Configuration("poison"), logs: logs);
        var attempts = 0;
        await services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q").RegisterAsync(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(false);
        });

        Assert.True(await Publish(services, "SALES", 1));

        // The default delivery limit of the broker: the message is delivered once and then again 20 times.
        await Broker.Eventually(async () => attempts >= 21 && await Broker.MessagesAsync("poison") == 0, "the broker gives up");
        Assert.Equal(21, attempts);
        Assert.Equal([5, 10, 15, 20], logs.Warnings.Where(w => w.Contains("delivered again")).Select(w => int.Parse(w.Split("again ")[1].Split(' ')[0])));
    }

    [IntegrationFact]
    public async Task MessagesArePersistentAndMayHaveNoDestination()
    {
        await Broker.DeclareAsync("persistent");
        await using var services = Services(Broker.Configuration("persistent"));
        using var scope = services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IAsyncPublisher<Order>>();

        Assert.True(await publisher.To("SALES_NOBODY").PublishAsync(new Order(1)));
        Assert.True(await publisher.To("SALES").PublishAsync(new Order(2)));

        await using var connection = await new ConnectionFactory { HostName = "127.0.0.1", Port = 45672, VirtualHost = Broker.Sales }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        var message = await channel.BasicGetAsync("persistent.q", autoAck: true);
        Assert.Equal(new Order(2), System.Text.Json.JsonSerializer.Deserialize<Order>(message!.Body.Span));
        Assert.True(message.BasicProperties.Persistent);
        Assert.Null(await channel.BasicGetAsync("persistent.q", autoAck: true));
    }

    [IntegrationFact]
    public async Task ConnectionsAreClosedGracefully()
    {
        await Broker.DeclareAsync("close");
        await using var warnings = await BrokerWarnings.ListenAsync();

        for (var i = 0; i < 20; i++)
        {
            var services = Services(Broker.Configuration("close"));
            var received = await Consume(services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q"));
            Assert.True(await Publish(services, "SALES", i));
            await Received(received, i);
            // Both ways of stopping an application.
            if (i % 2 == 0) await services.DisposeAsync(); else services.Dispose();
        }

        await Task.Delay(1000);
        Assert.DoesNotContain(warnings.Messages, m => m.Contains("unexpectedly closed") || m.Contains("close-"));
    }

    [IntegrationTheory]
    [InlineData("waitcircuit", true)]
    [InlineData("waitresource", false)]
    public async Task ASubscriberWaitsForTheResourceByItself(string name, bool hasCircuit)
    {
        await Broker.DeclareAsync(name);
        var configuration = Broker.Configuration(name, extra: """
            , "CircuitBreaker": { "Strategy": { "Threshold": 0 }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:02" } }
            """);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddRabbitPublisher<Order>(configuration);
        collection.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        collection.AddCircuitBreaker(configuration);
        await using var services = collection.BuildServiceProvider();
        int deliveries = 0;
        var isWorking = false;
        OnMessageCallback<Order> process = _ => Volatile.Read(ref isWorking) ? Task.FromResult(true) : throw new ResourceUnavailableException("resource is down")
        {
            // Without a circuit, it is up to the application.
            RetryAfter = hasCircuit ? null : TimeSpan.FromSeconds(1)
        };
        var wrapped = services.GetRequiredService<ICircuitBreaker>().WrapAsync<bool, Order?>(order => process(order));
        await services.GetRequiredService<ISubscriber<Order>>().RegisterAsync(order =>
        {
            Interlocked.Increment(ref deliveries);
            return hasCircuit ? wrapped(order) : process(order);
        });

        Assert.True(await Publish(services, "SALES", 1));
        await Task.Delay(5000);
        // Without waiting there were about 150 each second.
        Assert.InRange(deliveries, 2, 10);
        Volatile.Write(ref isWorking, true);
        await Broker.Eventually(async () => await Broker.MessagesAsync(name) == 0, "the message is processed");
    }

    [IntegrationFact]
    public async Task AnInvalidMessageIsDeliveredOnlyOnce()
    {
        await Broker.DeclareAsync("invalid");
        await using var services = Services(Broker.Configuration("invalid"));
        ConcurrentQueue<int> received = new();
        await services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q").RegisterAsync(order =>
        {
            received.Enqueue(order!.Id);
            return order.Id == 1 ? throw new InvalidMessageException("no lines") : Task.FromResult(true);
        });
        Assert.True(await Publish(services, "SALES", 1));
        Assert.True(await Publish(services, "SALES", 2));
        await Broker.Eventually(async () => received.Contains(2) && await Broker.MessagesAsync("invalid") == 0, "the queue is empty");
        Assert.Equal([1, 2], received);
    }

    [IntegrationFact]
    public async Task CircuitBreakerPausesAndResumesTheSubscriber()
    {
        await Broker.DeclareAsync("breaker");
        var configuration = Broker.Configuration("breaker", extra: """
            , "CircuitBreaker": { 
                "Type": "EventDrivenCircuitBreaker", 
                "Strategy": { "Threshold": 1 }, 
                "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } 
            }
            """);
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddRabbitPublisher<Order>(configuration);
        serviceCollection.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        serviceCollection.AddCircuitBreaker(configuration);
        await using var services = serviceCollection.BuildServiceProvider();

        var subscriber = services.GetRequiredService<ISubscriber<Order>>();
        var circuit = services.GetRequiredService<IEventDrivenCircuitBreaker>();
        int opened = 0, reset = 0, attempts = 0;
        // As an alert, which is only sent once.
        ConcurrentQueue<string> alerts = new();
        circuit.OnOpen += opened => { if (!opened.IsReopening) alerts.Enqueue("down"); return Task.CompletedTask; };
        circuit.OnClose += _ => { alerts.Enqueue(Volatile.Read(ref attempts) > 2 ? "back" : "too soon"); return Task.CompletedTask; };
        var isWorking = false;
        circuit.OnOpen += async _ => { Interlocked.Increment(ref opened); await subscriber.UnSubscribeAsync(); };
        circuit.OnReset += async _ => { await subscriber.ResetAsync(); Interlocked.Increment(ref reset); };
        var onMessage = circuit.WrapAsync<bool, Order?>(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Volatile.Read(ref isWorking) ? Task.FromResult(true) : throw new InvalidOperationException("resource is down");
        });
        await subscriber.RegisterAsync(order => onMessage(order));

        Assert.True(await Publish(services, "SALES", 1));
        await Broker.Eventually(() => Task.FromResult(reset >= 2), "the circuit opens and resets twice");
        Assert.InRange(attempts, 2, 20);
        Assert.Equal(["down"], alerts);
        Volatile.Write(ref isWorking, true);

        await Broker.Eventually(async () => !circuit.IsOpen && await Broker.MessagesAsync("breaker") == 0, "the message is processed");
        Assert.True(opened >= 2);
        Assert.Equal(["down", "back"], alerts);
    }

    [IntegrationTheory]
    [InlineData("configured", "CircuitBreaker", false)]
    [InlineData("configuredevent", "EventDrivenCircuitBreaker", false)]
    // Who chooses it in the configuration may forget to remove it from the code.
    [InlineData("configuredtwice", "CircuitBreaker", true)]
    public async Task TheCircuitBreakerOfAQueueIsChosenInTheConfiguration(string name, string type, bool isWrapped)
    {
        await Broker.DeclareAsync(name);
        var configuration = Broker.Configuration(name, queueExtra: """, "CircuitBreaker": "OrdersApi" """, extra: $$"""
            , "OrdersApi": { "Type": "{{type}}", "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:02" } }
            """);
        await using var services = new ServiceCollection().AddLogging().AddRabbitPublisher<Order>(configuration)
            .AddRabbitSubscriber<Order>(configuration, "SALES_Q").AddCircuitBreaker(configuration, "OrdersApi").BuildServiceProvider();
        var subscriber = services.GetRequiredService<ISubscriber<Order>>();
        var circuit = services.GetRequiredKeyedService<ICircuitBreaker>("OrdersApi");
        int attempts = 0, isWorking = 0;
        Task<bool> Process(Order? _)
        {
            Interlocked.Increment(ref attempts);
            return Volatile.Read(ref isWorking) == 1 ? Task.FromResult(true) : throw new CircuitException("the API is down");
        }
        var wrapped = circuit.WrapAsync<bool, Order?>(Process);
        await subscriber.RegisterAsync(order => isWrapped ? wrapped(order) : Process(order));

        Assert.True(await Publish(services, "SALES", 1));
        await Broker.Eventually(async () => (await subscriber.ReportHealthStatusAsync()).Status == FastHealthStatus.Degraded, "the subscriber waits for the circuit");
        Assert.Equal(2, Volatile.Read(ref attempts));
        Volatile.Write(ref isWorking, 1);
        // The statistics of the broker are late, and may not have the message yet.
        await Broker.Eventually(async () => Volatile.Read(ref attempts) >= 3 && !circuit.IsOpen && await Broker.MessagesAsync(name) == 0, "the message is processed");
        Assert.Equal(3, attempts);
    }

    [IntegrationTheory]
    [InlineData("missingfirst", true)]
    [InlineData("missinglast", false)]
    public async Task ASubscriberWithoutAQueueDoesNotAffectTheOthersOfTheSameCircuit(string name, bool isFirst)
    {
        await Broker.DeclareAsync(name);
        var configuration = Broker.Configuration(name, extra: """
            , "CircuitBreaker": { 
                "Type": "EventDrivenCircuitBreaker", 
                "Strategy": { "Threshold": 1 }, 
                "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } 
            }
            """);
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddRabbitPublisher<Order>(configuration);
        serviceCollection.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        serviceCollection.AddRabbitSubscriber<Order>(configuration, "BILLING_Q");
        serviceCollection.AddCircuitBreaker(configuration);
        await using var services = serviceCollection.BuildServiceProvider();

        var sales = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var billing = services.GetRequiredKeyedService<ISubscriber<Order>>("BILLING_Q");
        var circuit = services.GetRequiredService<IEventDrivenCircuitBreaker>();
        foreach (var subscriber in isFirst ? new[] { sales, billing } : [billing, sales])
        {
            circuit.OnOpen += async _ => await subscriber.UnSubscribeAsync();
            circuit.OnReset += async _ => await subscriber.ResetAsync();
        }
        var deliveries = 0;
        ConcurrentQueue<int> processed = new();
        var onMessage = circuit.WrapAsync<bool, Order?>(order => { processed.Enqueue(order!.Id); return Task.FromResult(true); });
        foreach (var subscriber in new[] { sales, billing })
        {
            await subscriber.RegisterAsync(order => { Interlocked.Increment(ref deliveries); return onMessage(order); });
        }

        ((AbstractBreaker)circuit).Open(TimeSpan.FromSeconds(1));
        await Broker.DeleteQueueAsync(name);
        Assert.True(await Publish(services, "BILLING", 1));
        await Received(processed, 1);

        // Opens again while the other one is still waiting for its queue, which is then declared.
        ((AbstractBreaker)circuit).Open(TimeSpan.FromMinutes(5));
        await Broker.Eventually(async () => (await billing.ReportHealthStatusAsync()).Description!.Contains("paused"), "the subscriber is paused");
        await Task.Delay(500);
        Volatile.Write(ref deliveries, 0);
        await Broker.DeclareAsync(name);
        Assert.True(await Publish(services, "BILLING", 2));
        Assert.True(await Publish(services, "SALES", 3));
        // It would try again after 5 seconds.
        await Task.Delay(7000);
        Assert.Equal(0, deliveries);

        circuit.CancelBackoff();
        await Received(processed, 2, 3);
        Assert.Equal(3, processed.Count);
    }

    private sealed class OrdersContext : IDisposable
    {
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    /// <summary>
    /// As in the examples of the README files: a worker with several subscribers of a queue, and a scope for each message.
    /// </summary>
    private sealed class OrdersWorker(IServiceProvider services, IServiceScopeFactory scopes, Func<OrdersContext, Task> process) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            for (var i = 0; i < 4; i++)
            {
                await services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q").RegisterAsync(async (order, cancellationToken) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await process(scope.ServiceProvider.GetRequiredService<OrdersContext>());
                    return true;
                }, stoppingToken);
            }
        }
    }

    [IntegrationFact]
    public async Task AWorkerProcessesSeveralMessagesAtTheSameTimeEachWithItsScope()
    {
        await Broker.DeclareAsync("worker");
        var configuration = Broker.Configuration("worker");
        ConcurrentQueue<OrdersContext> contexts = new();
        var all = new TaskCompletionSource();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddRabbitPublisher<Order>(configuration)
            .AddRabbitSubscriber<Order>(configuration, "SALES_Q")
            .AddScoped<OrdersContext>()
            .AddSingleton<Func<OrdersContext, Task>>(async context =>
            {
                contexts.Enqueue(context);
                if (contexts.Count == 4) all.SetResult();
                // No one ends before the four have started.
                await all.Task;
            })
            .AddSingleton<OrdersWorker>()
            .BuildServiceProvider(validateScopes: true);
        var worker = services.GetRequiredService<OrdersWorker>();
        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(await Publish(services, "SALES", 1, 2, 3, 4));
        await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, contexts.Distinct().Count());
        await Broker.Eventually(() => Task.FromResult(contexts.All(c => c.IsDisposed)), "the scopes end");
    }

    [IntegrationFact]
    public async Task TheHealthChecksOfDotNetReportTheComponents()
    {
        await Broker.DeclareAsync("checks");
        var configuration = Broker.Configuration("checks");
        ISubscriber<Order>? consuming = null;
        var services = new ServiceCollection().AddLogging().AddRabbitPublisher<Order>(configuration).AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        services.AddHealthChecks()
            .AddFastCSharp("publisher", s => s.GetRequiredService<IAsyncPublisher<Order>>())
            .AddFastCSharp("subscriber", _ => consuming!)
            .AddFastCSharp("another", s => s.GetRequiredService<ISubscriber<Order>>());
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        consuming = provider.GetRequiredService<ISubscriber<Order>>();
        await consuming.RegisterAsync(_ => Task.FromResult(true));
        var checks = provider.GetRequiredService<HealthCheckService>();

        var report = await checks.CheckHealthAsync();
        Assert.Equal(HealthStatus.Healthy, report.Entries["publisher"].Status);
        Assert.NotEmpty(report.Entries["publisher"].Data);
        Assert.Equal(HealthStatus.Healthy, report.Entries["subscriber"].Status);
        // Each injected subscriber is a new one.
        Assert.Equal(HealthStatus.Unhealthy, report.Entries["another"].Status);
        Assert.Contains("RegisterAsync wasn't called", report.Entries["another"].Description);

        await Broker.DeleteQueueAsync("checks");
        await Broker.Eventually(async () => (await checks.CheckHealthAsync()).Entries["subscriber"].Status == HealthStatus.Unhealthy, "the subscriber lost its queue");
    }

    [IntegrationFact]
    public async Task TheHealthTellsWhyTheSubscriberIsNotConsuming()
    {
        await Broker.DeclareAsync("health");
        await using var services = Services(Broker.Configuration("health"));
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        async Task Until(FastHealthStatus status, params string[] texts) => await Broker.Eventually(async () =>
        {
            var report = await subscriber.ReportHealthStatusAsync();
            return report.Name == "RabbitSubscriber<Order> [SALES_Q]" && report.Status == status && texts.All(report.Description!.Contains);
        }, $"it is {status}: {string.Join(", ", texts)}");

        await Until(FastHealthStatus.Unhealthy, "RegisterAsync wasn't called");
        await Broker.DeleteQueueAsync("health");
        var registration = subscriber.RegisterAsync(_ => throw new ResourceUnavailableException("the database is down") { RetryAfter = TimeSpan.FromMinutes(1) });
        await Until(FastHealthStatus.Unhealthy, "Starting since", "no queue");

        await Broker.DeclareAsync("health");
        await registration.WaitAsync(TimeSpan.FromSeconds(30));
        await Until(FastHealthStatus.Healthy, "Consuming.");

        Assert.True(await Publish(services, "SALES", 1));
        await Until(FastHealthStatus.Degraded, "the database is down", "Failures in a row: 1.");
        await subscriber.UnSubscribeAsync();
        await Until(FastHealthStatus.Healthy, "paused");
    }

    [IntegrationFact]
    public async Task AMessageOutlivesALongFailureOfTheResource()
    {
        await Broker.DeclareAsync("outage");
        var configuration = Broker.Configuration("outage", extra: """
            , "CircuitBreaker": { 
                "Type": "EventDrivenCircuitBreaker", 
                "Strategy": { "Threshold": 0 }, 
                "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:00.050" } 
            }
            """);
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddRabbitPublisher<Order>(configuration);
        serviceCollection.AddRabbitSubscriber<Order>(configuration, "SALES_Q");
        serviceCollection.AddCircuitBreaker(configuration);
        await using var services = serviceCollection.BuildServiceProvider();

        var subscriber = services.GetRequiredService<ISubscriber<Order>>();
        var circuit = services.GetRequiredService<IEventDrivenCircuitBreaker>();
        circuit.OnOpen += async _ => await subscriber.UnSubscribeAsync();
        circuit.OnReset += async _ => await subscriber.ResetAsync();
        // Many more than the delivery limit of the queue, which is 20.
        const int Failures = 40;
        int attempts = 0;
        ConcurrentQueue<int> processed = new();
        var onMessage = circuit.WrapAsync<bool, Order?>(order =>
        {
            if (Interlocked.Increment(ref attempts) <= Failures) throw new CircuitException("resource is down");
            processed.Enqueue(order!.Id);
            return Task.FromResult(true);
        });
        await subscriber.RegisterAsync(order => onMessage(order));

        Assert.True(await Publish(services, "SALES", 1));

        await Broker.Eventually(() => Task.FromResult(!processed.IsEmpty), "the message is processed", seconds: 40);
        Assert.Equal([1], processed);
        Assert.Equal(Failures + 1, attempts);
        await Broker.Eventually(async () => await Broker.MessagesAsync("outage") == 0, "the queue is empty");
    }

    [IntegrationFact]
    public async Task AConnectionDoesNotKeepTheContextOfWhoOpenedIt()
    {
        await Broker.DeclareAsync("context");
        await using var services = Services(Broker.Configuration("context", auth: "\"Credential\": \"token\""), new TokenProvider(TimeSpan.FromHours(1)));
        var (connection, context) = await Task.Run(OpenAsync);
        await Broker.Eventually(() => { GC.Collect(); return Task.FromResult(!context.IsAlive); }, "the context is collected");
        Assert.True(connection.IsOpen);
        await connection.DisposeAsync();

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<(IConnection, WeakReference)> OpenAsync()
        {
            var context = new object();
            new AsyncLocal<object>().Value = context;
            var client = services.GetRequiredService<IOptions<RabbitConfig>>().Value.Publishers[0];
            return (await services.GetRequiredService<RabbitConnector>().ConnectAsync(client, "context"), new(context));
        }
    }

    [IntegrationFact]
    public async Task TokensAreRenewedWhileTheConnectionIsOpen()
    {
        await Broker.DeclareAsync("token");
        LogCollector logs = new();
        var tokens = new TokenProvider(TimeSpan.FromSeconds(12));
        await using var services = Services(Broker.Configuration("token", auth: "\"Credential\": \"token\""), tokens, logs);
        var subscriber = services.GetRequiredKeyedService<ISubscriber<Order>>("SALES_Q");
        var received = await Consume(subscriber);
        Assert.True(await Publish(services, "SALES", 1));
        await Received(received, 1);
        await Broker.Eventually(async () => (await Broker.ConnectionsAsync("token-sub")).Length == 1, "the connection is listed");
        var before = await Broker.ConnectionsAsync("token-sub");

        // After the expiration of the first token. It is renewed after 8 seconds, so there is time for that even in a busy machine.
        await Task.Delay(TimeSpan.FromSeconds(15));

        Assert.True(subscriber.IsHealthy, string.Join("\n", logs.Errors.Concat(logs.Warnings)));
        var after = await Broker.ConnectionsAsync("token-sub");
        Assert.True(before.SequenceEqual(after), $"The connection was lost. {tokens.Issued} tokens.\n{string.Join("\n", logs.Errors.Concat(logs.Warnings))}");
        Assert.True(await Publish(services, "SALES", 2), string.Join("\n", logs.Errors.Concat(logs.Warnings)));
        await Received(received, 2);
        // Two to open each connection, and at least one to renew it.
        Assert.True(tokens.Issued >= 6);
    }
}

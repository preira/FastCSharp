using FastCSharp.Exceptions;
using FastCSharp.Publisher;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.RabbitPublisher.Impl;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace FastCSharp.RabbitPublisher.Tests;

public class RoutingKeyTemplateTests
{
    private const string Template = "order.{what}.{country}";

    private static string Error(string template, Dictionary<string, string> values) =>
        Assert.Throws<ArgumentException>(() => new RoutingKeyTemplate("EVENTS", template).Build(values)).Message;

    [Theory]
    [InlineData(Template, "order.paid.pt")]
    [InlineData("{what}", "paid")]
    [InlineData("{country}.{what}", "pt.paid")]
    [InlineData("{what}-{country}.x", "paid-pt.x")]
    public void TheValuesReplaceTheNames(string template, string expected)
    {
        Dictionary<string, string> values = new() { ["what"] = "paid", ["country"] = "pt" };
        if (!template.Contains("country")) values.Remove("country");
        Assert.Equal(expected, new RoutingKeyTemplate("EVENTS", template).Build(values));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("order.new")]
    public void WithoutNamesItOnlyAcceptsNoValues(string? routingKey)
    {
        var template = new RoutingKeyTemplate("EVENTS", routingKey);
        Assert.Equal(routingKey, template.Build([]));
        Assert.Contains("'what' isn't expected", Assert.Throws<ArgumentException>(() => template.Build(new() { ["what"] = "paid" })).Message);
    }

    [Theory]
    [InlineData("order.{country", "without its pair")]
    [InlineData("order.country}", "without its pair")]
    [InlineData("order.{{country}}", "without its pair")]
    [InlineData("order.{}", "the name ''")]
    [InlineData("order.{a b}", "the name 'a b'")]
    [InlineData("order.{a.b}", "the name 'a.b'")]
    [InlineData("order.{1st}", "the name '1st'")]
    [InlineData("order.{country\n}", "the name 'country\n'")]
    [InlineData("{country}.{country}", "the name 'country' is repeated")]
    public void AWrongTemplateIsRejected(string template, string message)
    {
        var error = Assert.Throws<IncorrectInitializationException>(() => new RoutingKeyTemplate("EVENTS", template)).Message;
        Assert.Contains("'EVENTS'", error);
        Assert.Contains(message, error);
    }

    [Theory]
    [InlineData(null, "The value of 'what' is empty")]
    [InlineData("", "The value of 'what' is empty")]
    [InlineData(" ", "The value of 'what' is empty")]
    [InlineData("paid.late", "The value of 'what', 'paid.late', has a dot")]
    [InlineData("*", "The value of 'what' is '*', which only works as a wildcard")]
    [InlineData("#", "The value of 'what' is '#', which only works as a wildcard")]
    public void AValueThatWouldBeRoutedWronglyIsRejected(string? value, string message) =>
        Assert.Contains(message, Error(Template, new() { ["what"] = value!, ["country"] = "pt" }));

    [Fact]
    public void AllTheProblemsAreToldAtOnce()
    {
        var error = Error(Template, new() { ["what"] = "paid.late", ["Country"] = "pt" });
        Assert.Equal("""
            Could not build the routing key of the destination 'EVENTS', 'order.{what}.{country}':
            - The value of 'what', 'paid.late', has a dot, which would add a word to the routing key.
            - 'country' is missing: give its value to To, or publish with PublishWithRoutingAsync.
            - 'Country' isn't in the template. The names are: what, country. The letter case matters.
            """.ReplaceLineEndings("\n"), error);
    }

    [Fact]
    public void TheDictionaryMayIgnoreTheLetterCase() => Assert.Equal("order.paid.pt", new RoutingKeyTemplate("EVENTS", Template)
        .Build(new(StringComparer.OrdinalIgnoreCase) { ["WHAT"] = "paid", ["Country"] = "pt" }));

    [Fact]
    public void AValueIsNotATemplate() =>
        Assert.Equal("order.{country}.pt", new RoutingKeyTemplate("EVENTS", Template).Build(new() { ["what"] = "{country}", ["country"] = "pt" }));

    [Fact]
    public void TheLimitIsInBytes()
    {
        Assert.Equal(255, new RoutingKeyTemplate("EVENTS", "{x}").Build(new() { ["x"] = new('a', 255) })!.Length);
        Assert.Contains("256 bytes", Error("{x}", new() { ["x"] = new('a', 256) }));
        Assert.Contains("256 bytes", Error("{x}", new() { ["x"] = new('é', 128) }));
    }

    private sealed record Route(string What, string Country) : IRoutingValues
    {
        public Dictionary<string, string> Values => new() { ["what"] = What, ["country"] = Country };
    }

    [Fact]
    public async Task EachPublisherKeepsItsValues()
    {
        var (publisher, sent, _) = Publisher();

        Dictionary<string, string> values = new() { ["what"] = "paid", ["country"] = "pt" };
        var portugal = publisher.To("EVENTS", values);

        // Changing the dictionary later doesn't change a publisher that may be shared.
        values["country"] = "es";
        var spain = publisher.To("EVENTS", values);
        var france = publisher.To("EVENTS", new Route("paid", "fr"));
        foreach (var chosen in new[] { portugal, spain, portugal, france }) Assert.True(await chosen.PublishAsync(1));

        Assert.Equal(["order.paid.pt 1", "order.paid.es 1", "order.paid.pt 1", "order.paid.fr 1"], sent);
        Assert.Contains("has a dot", Assert.Throws<ArgumentException>(() => publisher.To("EVENTS", new Route("paid.late", "fr"))).Message);
        Assert.Contains("'NOPE'", Assert.Throws<ArgumentException>(() => publisher.To("NOPE", values)).Message);
        Assert.Throws<ArgumentNullException>(() => publisher.To("EVENTS", null!));
    }

    /// <summary>
    /// A publisher whose pool has a single channel, which keeps what is published. The ones with the routing key "order.late.pt" are refused.
    /// </summary>
    private static (IAsyncPublisher<int> Publisher, List<string> Sent, Mock<IRabbitConnectionPool> Pool) Publisher()
    {
        List<string> sent = [];
        var channel = new Mock<IRabbitChannel>();
        channel.Setup(c => c.BasicPublishAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((object _, string key, byte[] body, CancellationToken _) =>
            {
                sent.Add($"{key} {System.Text.Encoding.UTF8.GetString(body)}");
                return key == "order.late.pt" ? Task.FromException(new PublishException(1, false)) : Task.CompletedTask;
            });
        var pool = new Mock<IRabbitConnectionPool>();
        pool.Setup(p => p.GetChannelAsync(It.IsAny<object>(), "ex", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        var config = new RabbitConfig { Publishers = { new() { Destinations = { 
            ["EVENTS"] = new() { Exchange = "ex", RoutingKey = Template }, 
            ["FIXED"] = new() { Exchange = "ex", RoutingKey = "order.new" }, 
            ["QUEUE"] = new() { Exchange = "ex", Queue = "q" } } } } };
        return (new AsyncRabbitPublisher<int>(new RabbitExchanges(config, _ => pool.Object), NullLoggerFactory.Instance), sent, pool);
    }

    [Theory]
    [InlineData(BatchMode.Fast)]
    [InlineData(BatchMode.OneByOne)]
    public async Task EachMessageOfABatchMayHaveItsValues(BatchMode mode)
    {
        var (publisher, sent, pool) = Publisher();
        var result = await publisher.To("EVENTS").PublishWithRoutingAsync([new(new Route("paid", "pt"), 1), new(new Route("paid", "es"), 2), new(new Route("paid", "pt"), 3)], mode);

        Assert.True(result);
        Assert.Equal(["order.paid.pt 1", "order.paid.es 2", "order.paid.pt 3"], sent);
        pool.Verify(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABatchWithValuesIsResumedWithWhatWasNotPublished()
    {
        var (publisher, sent, _) = Publisher();
        var events = publisher.To("EVENTS");
        var result = await events.PublishWithRoutingAsync(new[] { 1, 2, 3 }.Select(i => new Routed<int>(new Route(i == 2 ? "late" : "paid", "pt"), i)), BatchMode.OneByOne);

        Assert.Equal(new(new Route("late", "pt"), 2), Assert.Single(result.Failed).Message);
        Assert.Equal(["order.paid.pt 1", "order.late.pt 2"], sent);
        sent.Clear();
        Assert.True(await events.PublishWithRoutingAsync(result.NotSent));
        Assert.Equal(["order.paid.pt 3"], sent);
        await events.PublishWithRoutingAsync(result.NotPublished);
        Assert.Equal(["order.paid.pt 3", "order.late.pt 2", "order.paid.pt 3"], sent);
    }

    [Fact]
    public async Task ABatchWithWrongValuesIsNotPublishedAtAll()
    {
        var (publisher, sent, pool) = Publisher();
        var events = publisher.To("EVENTS");
        var error = (await Assert.ThrowsAsync<ArgumentException>(() => events.PublishWithRoutingAsync([new(new Route("paid", "pt"), 1), new(new Route("a.b", "pt"), 2)]))).Message;
        Assert.Contains("the index 1", error);
        Assert.Contains("has a dot", error);
        Assert.Contains("It has no routing values", (await Assert.ThrowsAsync<ArgumentException>(() => events.PublishWithRoutingAsync([new(null!, 1)]))).Message);
        Assert.Contains("isn't expected", (await Assert.ThrowsAsync<ArgumentException>(() => publisher.To("FIXED").PublishWithRoutingAsync([new(new Route("paid", "pt"), 1)]))).Message);

        // To already has the values of all the messages.
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.To("EVENTS", new Route("paid", "pt")).PublishWithRoutingAsync([new(new Route("paid", "es"), 1)]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => events.PublishWithRoutingAsync(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => events.PublishWithRoutingAsync([new(new Route("paid", "es"), 1)], (BatchMode)9));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.PublishWithRoutingAsync([new(new Route("paid", "es"), 1)], cancellationToken: new(true)));
        Assert.True(await events.PublishWithRoutingAsync([]));
        Assert.Empty(sent);
        pool.Verify(p => p.GetChannelAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed record Empty(Dictionary<string, string> Values) : IRoutingValues;

    [Fact]
    public async Task AMessageMayHaveItsValues()
    {
        var (publisher, sent, _) = Publisher();
        var events = publisher.To("EVENTS");
        Assert.True(await events.PublishWithRoutingAsync(new Route("paid", "pt"), 1));
        Assert.True(await events.PublishWithRoutingAsync(new Route("paid", "es"), 2));
        Assert.Equal(PublishStatus.Refused, (await events.PublishWithRoutingAsync(new Route("late", "pt"), 3)).Status);

        // Without names there are no values, and it is the same as PublishAsync.
        Assert.True(await publisher.To("FIXED").PublishWithRoutingAsync(new Empty([]), 4));
        Assert.True(await publisher.To("QUEUE").PublishWithRoutingAsync(new Empty([]), 5));
        Assert.Equal(["order.paid.pt 1", "order.paid.es 2", "order.late.pt 3", "order.new 4", "q 5"], sent);

        Assert.Contains("has a dot", (await Assert.ThrowsAsync<ArgumentException>(() => events.PublishWithRoutingAsync(new Route("a.b", "pt"), 6))).Message);
        Assert.Contains("It has no routing values", (await Assert.ThrowsAsync<ArgumentException>(() => events.PublishWithRoutingAsync(new Empty(null!), 6))).Message);
        await Assert.ThrowsAsync<ArgumentNullException>(() => events.PublishWithRoutingAsync(null!, 6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishWithRoutingAsync(new Route("paid", "pt"), 6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.To("EVENTS", new Route("paid", "pt")).PublishWithRoutingAsync(new Route("paid", "pt"), 6));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.PublishWithRoutingAsync(new Route("paid", "pt"), 6, new(true)));
        Assert.Equal(5, sent.Count);
    }

    /// <summary>
    /// What an implementation of version 3.1 has. It must still compile.
    /// </summary>
    private sealed class OldChannel : IRabbitChannel
    {
        public bool IsStalled { get; set; }
        public Task BasicPublishAsync(object owner, byte[] body, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AnOldChannelSaysWhatItDoesNotSupport()
    {
        await using IRabbitChannel channel = new OldChannel();
        Assert.Contains("OldChannel must implement", (await Assert.ThrowsAsync<NotSupportedException>(() => channel.BasicPublishAsync(this, "key", [1]))).Message);
    }

    [Fact]
    public async Task PublishingWithoutTheValuesTellsWhatIsMissing()
    {
        var events = Publisher().Publisher.To("EVENTS");
        foreach (var publish in new Func<Task>[] { () => events.PublishAsync(1), () => events.PublishAsync([1, 2]), () => events.PublishBatchAsync([1, 2]) })
        {
            Assert.Contains("'what' is missing", (await Assert.ThrowsAsync<ArgumentException>(publish)).Message);
        }
    }

    [Fact]
    public void AWrongTemplateIsNoticedBeforeCreatingAnyPool()
    {
        var created = 0;
        var config = new RabbitConfig { Publishers = { 
            new() { Destinations = { ["GOOD"] = new() { Exchange = "ex" } } }, 
            new() { Destinations = { ["WRONG"] = new() { Exchange = "ex", RoutingKey = "{" } } } } };
        Assert.Throws<IncorrectInitializationException>(() => new RabbitExchanges(config, _ => { created++; return Mock.Of<IRabbitConnectionPool>(); }));
        Assert.Equal(0, created);
    }
}

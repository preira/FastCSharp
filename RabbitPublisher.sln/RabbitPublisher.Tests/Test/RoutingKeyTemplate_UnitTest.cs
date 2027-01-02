using FastCSharp.Exceptions;
using FastCSharp.Publisher;
using FastCSharp.RabbitCommon;
using FastCSharp.RabbitPublisher.Common;
using FastCSharp.RabbitPublisher.Impl;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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
            - 'country' is missing: give its value to To.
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
        List<string?> keys = [];
        var pool = new Mock<IRabbitConnectionPool>();
        pool.Setup(p => p.GetChannelAsync(It.IsAny<object>(), "ex", null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((object _, string _, string? _, string? key, CancellationToken _) => keys.Add(key)).ReturnsAsync(Mock.Of<IRabbitChannel>());
        var config = new RabbitConfig { Publishers = { new() { Destinations = { ["EVENTS"] = new() { Exchange = "ex", RoutingKey = Template } } } } };
        var publisher = new AsyncRabbitPublisher<int>(new RabbitExchanges(config, _ => pool.Object), NullLoggerFactory.Instance);

        Dictionary<string, string> values = new() { ["what"] = "paid", ["country"] = "pt" };
        var portugal = publisher.To("EVENTS", values);

        // Changing the dictionary later doesn't change a publisher that may be shared.
        values["country"] = "es";
        var spain = publisher.To("EVENTS", values);
        var france = publisher.To("EVENTS", new Route("paid", "fr"));
        foreach (var chosen in new[] { portugal, spain, portugal, france }) Assert.True(await chosen.PublishAsync(1));

        Assert.Equal(["order.paid.pt", "order.paid.es", "order.paid.pt", "order.paid.fr"], keys);
        Assert.Contains("has a dot", Assert.Throws<ArgumentException>(() => publisher.To("EVENTS", new Route("paid.late", "fr"))).Message);
        Assert.Contains("'what' is missing", Assert.Throws<ArgumentException>(() => publisher.To("EVENTS")).Message);
        Assert.Contains("'NOPE'", Assert.Throws<ArgumentException>(() => publisher.To("NOPE", values)).Message);
        Assert.Throws<ArgumentNullException>(() => publisher.To("EVENTS", null!));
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

using System.Text;
using FastCSharp.Circuit.Breaker;
using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Circuit_Breaker.Tests;

public class Injection_UnitTest
{
    private const string Fixed = """{ "Type": "FixedBackoff", "Duration": "00:00:10" }""";

    private static string Breaker(string type, int threshold = 0, string backoff = Fixed, string extra = "") =>
        $$"""{ "Type": "{{type}}", "Strategy": { "Threshold": {{threshold}} {{extra}} }, "Backoff": {{backoff}} }""";

    private static ServiceProvider Services(string json, params string[] sections)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        var services = new ServiceCollection();
        foreach (var section in sections) services.AddCircuitBreaker(configuration, section);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider Services(string breaker) => Services($$"""{ "CB": {{breaker}} }""", "CB");

    private static void Fail(ICircuitBreaker breaker, Exception? e = null) =>
        Assert.ThrowsAny<Exception>(() => breaker.Wrap(() => throw e ?? new CircuitException("fail"))());

    [Fact]
    public void DefaultSectionAndType()
    {
        var json = $$"""{ "CircuitBreaker": { "Strategy": { "Threshold": 1 }, "Backoff": {{Fixed}} } }""";
        var services = new ServiceCollection();
        services.AddCircuitBreaker(new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build());
        using var provider = services.BuildServiceProvider();
        Assert.IsType<CircuitBreaker>(provider.GetRequiredService<ICircuitBreaker>());
    }

    [Theory]
    [InlineData("CircuitBreaker")]
    [InlineData("EventDrivenCircuitBreaker")]
    public void OpensAfterTheThresholdForEveryoneSharingIt(string type)
    {
        using var services = Services(Breaker(type, threshold: 1));
        var breaker = services.GetRequiredService<ICircuitBreaker>();
        Fail(breaker);
        Assert.False(breaker.IsOpen);
        Fail(breaker);

        var other = services.GetRequiredService<ICircuitBreaker>();
        Assert.True(other.IsOpen);
        Assert.Throws<OpenCircuitException>(() => other.Wrap(() => { })());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenImmediatelyOnUncontrolledExceptions(bool openImmediately)
    {
        using var services = Services(Breaker("CircuitBreaker", 5, Fixed, $", \"OpenImmediately\": {openImmediately.ToString().ToLower()}"));
        var breaker = services.GetRequiredService<ICircuitBreaker>();
        Fail(breaker, new NotImplementedException());
        Assert.Equal(openImmediately, breaker.IsOpen);
    }

    [Fact]
    public void EventsAreRaisedOnTheSameInstance()
    {
        using var services = Services(Breaker("EventDrivenCircuitBreaker"));
        var events = services.GetRequiredService<IEventDrivenCircuitBreaker>();
        Assert.Same(services.GetRequiredService<ICircuitBreaker>(), events);
        var opened = 0;
        using var reset = new ManualResetEventSlim();
        events.OnOpen += _ => { opened++; return Task.CompletedTask; };
        events.OnReset += _ => { reset.Set(); return Task.CompletedTask; };

        Fail(events);
        Assert.Equal(1, opened);
        Assert.True(events.CancelBackoff());
        Assert.True(reset.Wait(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("""{ "Enabled": false, "Type": "EventDrivenCircuitBreaker" }""")]
    [InlineData("""{ "Enabled": false, "Type": "EventDrivenCircuitBreaker", "Strategy": { "Threshold": 0, "OpenImmediately": true }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:10" } }""")]
    public void DisabledBreakerNeverOpens(string json)
    {
        using var services = Services(json);
        var breaker = services.GetRequiredService<IEventDrivenCircuitBreaker>();
        var opened = false;
        breaker.OnOpen += _ => { opened = true; return Task.CompletedTask; };
        for (var i = 0; i < 10; i++) Fail(breaker, new NotImplementedException("mine"));
        Assert.False(opened);
        Assert.False(breaker.IsOpen);
        Assert.True(breaker.Wrap(() => { })());
    }

    [Fact]
    public void EventsRequireAnEventDrivenBreaker()
    {
        using var services = Services(Breaker("BlockingCircuitBreaker"));
        Assert.IsType<BlockingCircuitBreaker>(services.GetRequiredService<ICircuitBreaker>());
        Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<IEventDrivenCircuitBreaker>());
    }

    [Fact]
    public void SeveralBreakersAreIndependentAndInjectedByKey()
    {
        using var services = Services($$"""{ "A": {{Breaker("CircuitBreaker")}}, "B": {{Breaker("CircuitBreaker")}} }""", "A", "B", "A");
        Fail(services.GetRequiredKeyedService<ICircuitBreaker>("A"));
        Assert.True(services.GetRequiredKeyedService<ICircuitBreaker>("A").IsOpen);
        Assert.False(services.GetRequiredKeyedService<ICircuitBreaker>("B").IsOpen);
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<ICircuitBreaker>());
    }

    [Theory]
    [InlineData("FixedBackoff", typeof(FixedBackoff))]
    [InlineData("IncrementalBackoff", typeof(IncrementalBackoff))]
    [InlineData("RandomBackoff", typeof(RandomBackoff))]
    [InlineData("RandomIncrementalBackoff", typeof(RandomIncrementalBackoff))]
    public void AllBackoffTypes(string type, Type expected)
    {
        var second = TimeSpan.FromSeconds(1);
        var backoff = new BackoffStrategyConfig { Type = type, Duration = second, MinBackoff = second, Increment = second }.NewBackoff();
        Assert.IsType(expected, backoff);
        Assert.InRange(backoff.Duration, second, 2 * second);
    }

    [Fact]
    public void ZeroIsAccepted()
    {
        using var services = Services(Breaker("CircuitBreaker", threshold: 0, """{ "Type": "IncrementalBackoff", "MinBackoff": "00:00:00", "Increment": "00:00:00", "MaxIncrements": 0 }"""));
        Assert.NotNull(services.GetRequiredService<ICircuitBreaker>());
    }

    [Fact]
    public void CustomTypesAreChosenInTheConfiguration()
    {
        var json = """
        {
          "A": { "Type": "Counting", "Strategy": { "Type": "Any", "Options": { "Max": 2 } }, "Backoff": { "Type": "Minutes", "Options": { "Value": 3 } } },
          "B": { "Strategy": { "Type": "Any", "Options": { "Max": 1 } }, "Backoff": { "Type": "Minutes", "Options": { "Value": 3 } } }
        }
        """;
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        var services = new ServiceCollection();
        services.AddCircuitBreakerType("Counting", (_, strategy) => new CountingBreaker(strategy));
        services.AddBreakerStrategy("Any", (_, config, backoff) => new AnyFailureStrategy(int.Parse(config.Options!["Max"]!), backoff));
        services.AddBackoffStrategy("Minutes", (_, config) => new FixedBackoff(TimeSpan.FromMinutes(int.Parse(config.Options!["Value"]!))));
        services.AddCircuitBreaker(configuration, "A");
        services.AddCircuitBreaker(configuration, "B");
        using var provider = services.BuildServiceProvider();
        var breaker = Assert.IsType<CountingBreaker>(provider.GetRequiredKeyedService<ICircuitBreaker>("A"));
        var other = provider.GetRequiredKeyedService<ICircuitBreaker>("B");

        Fail(breaker);
        Assert.False(breaker.IsOpen);
        Fail(breaker);
        Assert.True(breaker.IsOpen);
        Fail(breaker);

        Assert.Equal(1, breaker.Rejected);
        Assert.InRange(breaker.Remaining, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        // Each circuit breaker has its own strategy.
        Assert.False(other.IsOpen);
        Fail(other);
        Assert.True(other.IsOpen);
    }

    private sealed class CountingBreaker(BreakerStrategy strategy) : CircuitBreaker(strategy)
    {
        public int Rejected;
        public TimeSpan Remaining => RemainingBackoff;
        protected override void OnRejected() => Rejected++;
    }

    private sealed class AnyFailureStrategy(int max, IBackoffStrategy backoff) : BreakerStrategy
    {
        private int failures;
        public override void RegisterFailure() { if (++failures >= max) Breaker!.Open(backoff.Duration); }
        public override void RegisterUncontrolledFailure() => RegisterFailure();
        public override void RegisterSucess() => Breaker!.Close();
    }

    [Theory]
    [InlineData("null", "CB")]
    [InlineData("""{ "Type": "Nope", "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } }""", "Nope")]
    [InlineData("""{ "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } }""", "Strategy")]
    [InlineData("""{ "Strategy": { "Threshold": 1 } }""", "Backoff")]
    [InlineData("""{ "Strategy": { "Type": "Nope" }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } }""", "Nope")]
    [InlineData("""{ "Strategy": { "OpenImmediately": true }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } }""", "Threshold")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "Nope" } }""", "Nope")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "IncrementalBackoff", "MinBackoff": "00:00:01" } }""", "Increment")]
    [InlineData("""{ "Strategy": { "Threshold": -1 }, "Backoff": { "Type": "FixedBackoff", "Duration": "00:00:01" } }""", "Threshold")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "FixedBackoff", "Duration": "-00:00:01" } }""", "Duration")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "RandomBackoff", "MinBackoff": "-00:00:01", "Increment": "00:00:01" } }""", "MinBackoff")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "RandomBackoff", "MinBackoff": "00:00:01", "Increment": "-00:00:01" } }""", "Increment")]
    [InlineData("""{ "Strategy": { "Threshold": 1 }, "Backoff": { "Type": "IncrementalBackoff", "MinBackoff": "00:00:01", "Increment": "00:00:01", "MaxIncrements": -1 } }""", "MaxIncrements")]
    public void InconsistentConfigurationThrows(string breaker, string message)
    {
        using var services = Services(breaker);
        var error = Assert.Throws<IncorrectInitializationException>(() => services.GetRequiredService<ICircuitBreaker>());
        Assert.Contains(message, error.Message);
    }
}

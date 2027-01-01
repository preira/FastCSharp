using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FastCSharp.Circuit.Breaker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Circuit_Breaker.Tests;

/// <summary>
/// The example of the README about custom types, with its configuration, so that it always compiles and does what it says.
/// To change it, change both: a test compares them.
/// </summary>
public class Readme_UnitTest
{
    // Opens when too many of the last calls failed.
    public class FailureRateStrategy(int calls, double maxRate, IBackoffStrategy backoff) : BreakerStrategy
    {
        private readonly Queue<bool> results = new();
        private bool isRecovering;

        public override void RegisterSucess()
        {
            isRecovering = false;
            Register(isFailure: false);
            backoff.Reset();
            Breaker?.Close();
        }
        public override void RegisterFailure()
        {
            // While recovering, it is the test after the backoff that failed.
            if (!Register(isFailure: true) && !isRecovering) return;
            isRecovering = true;
            // Otherwise a single failure would open it again after the recovery.
            results.Clear();
            Breaker?.Open(backoff.Duration);
        }
        public override void RegisterUncontrolledFailure() => RegisterFailure();

        private bool Register(bool isFailure)
        {
            results.Enqueue(isFailure);
            if (results.Count > calls) results.Dequeue();
            return results.Count == calls && results.Count(failed => failed) > calls * maxRate;
        }
    }

    // Doubles each time, up to a maximum.
    public class DoublingBackoff(TimeSpan min, TimeSpan max) : IBackoffStrategy
    {
        private int times;

        // Read once each time the circuit opens.
        public TimeSpan Duration
        {
            get
            {
                var duration = min * Math.Pow(2, times);
                if (duration >= max) return max;
                times++;
                return duration;
            }
        }
        public void Reset() => times = 0;
    }

    // Counts the calls that weren't allowed.
    public class CountingBreaker(BreakerStrategy strategy) : CircuitBreaker(strategy)
    {
        private int rejected;
        public int Rejected => rejected;

        protected override void OnRejected() => Interlocked.Increment(ref rejected);
    }

    private static string Block(string language)
    {
        var section = File.ReadAllText("README.md").Split("## Your own strategies")[1].Split("\n## ")[0];
        return Regex.Match(section, $"```{language}\\s*\\n(.*?)```", RegexOptions.Singleline, TimeSpan.FromSeconds(5)).Groups[1].Value;
    }

    private static CountingBreaker NewBreaker()
    {
        var builder = new
        {
            Services = new ServiceCollection(),
            Configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Block("json")))).Build()
        };
        builder.Services.AddBreakerStrategy("FailureRate", (services, config, backoff) => 
            new FailureRateStrategy(config.Options!.GetValue<int>("Calls"), config.Options!.GetValue<double>("MaxRate"), backoff));
        builder.Services.AddBackoffStrategy("Doubling", (services, config) => 
            new DoublingBackoff(config.MinBackoff!.Value, config.Options!.GetValue<TimeSpan>("Max")));
        builder.Services.AddCircuitBreakerType("Counting", (services, strategy) => new CountingBreaker(strategy));
        builder.Services.AddCircuitBreaker(builder.Configuration);
        return (CountingBreaker)builder.Services.BuildServiceProvider().GetRequiredService<ICircuitBreaker>();
    }

    private static void Call(ICircuitBreaker breaker, int times, bool fail)
    {
        for (var i = 0; i < times; i++)
        {
            if (fail) Assert.Throws<CircuitException>(() => breaker.Wrap(() => throw new CircuitException("fail"))());
            else breaker.Wrap(() => { })();
        }
    }

    // Protected in AbstractBreaker, and the example has no need for them.
    private static TimeSpan Remaining(AbstractBreaker breaker) => 
        (TimeSpan)typeof(AbstractBreaker).GetProperty("RemainingBackoff", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(breaker)!;
    private static void EndBackoff(AbstractBreaker breaker) => 
        typeof(AbstractBreaker).GetMethod("EndBackoff", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(breaker, null);

    [Fact]
    public void TheReadmeHasThisCode()
    {
        static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l != "");
        var here = Lines(File.ReadAllText("Readme_UnitTest.cs")).ToHashSet();
        var readme = Lines(Block("csharp")).ToList();
        Assert.NotEmpty(readme);
        Assert.All(readme, line => Assert.Contains(line, here));
    }

    [Fact]
    public void OpensAboveTheRateAndRejectsTheCalls()
    {
        var breaker = NewBreaker();
        Call(breaker, 9, fail: false);
        Call(breaker, 10, fail: true);
        Assert.False(breaker.IsOpen);
        Call(breaker, 1, fail: true);
        Assert.True(breaker.IsOpen);
        Assert.Throws<OpenCircuitException>(() => breaker.Wrap(() => { })());
        Assert.Equal(1, breaker.Rejected);
    }

    [Fact]
    public void BackoffDoublesWhileTheTestFailsAndIsResetByASuccess()
    {
        var breaker = NewBreaker();
        Call(breaker, 20, fail: true);
        foreach (var expected in new[] { 5, 10, 20, 40, 60, 60 })
        {
            Assert.InRange(Remaining(breaker).TotalSeconds, expected - 2, expected);
            EndBackoff(breaker);
            Call(breaker, 1, fail: true);
        }
        EndBackoff(breaker);
        Call(breaker, 1, fail: false);
        // A single failure doesn't open it again.
        Call(breaker, 1, fail: true);
        Assert.False(breaker.IsOpen);
        Call(breaker, 18, fail: true);
        Assert.InRange(Remaining(breaker).TotalSeconds, 3, 5);
    }
}

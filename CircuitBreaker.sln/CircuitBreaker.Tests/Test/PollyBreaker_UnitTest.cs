using System.Runtime.CompilerServices;
using FastCSharp.Circuit.Breaker;
using FastCSharp.Observability;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.CircuitBreaker;
using Xunit;

namespace Circuit_Breaker.Tests;

// The example of the README about other libraries. To change it, change both: a test compares them.
#region README
public class PollyBreaker(string name, ResiliencePipeline pipeline, CircuitBreakerStateProvider state) : ICircuitBreaker
{
    public bool IsOpen => state.CircuitState is CircuitState.Open or CircuitState.Isolated;

    public Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback) => async input =>
    {
        try { return await pipeline.ExecuteAsync(async _ => await callback(input)); }
        catch (BrokenCircuitException e) { throw Rejected(e); }
    };

    public Func<Task<TResult>> WrapAsync<TResult>(Func<Task<TResult>> callback)
    {
        var wrapped = WrapAsync<TResult, object?>(_ => callback());
        return () => wrapped(null);
    }

    public Func<TResult> Wrap<TResult>(Func<TResult> callback) => () =>
    {
        try { return pipeline.Execute(callback); }
        catch (BrokenCircuitException e) { throw Rejected(e); }
    };

    public Func<bool> Wrap(Action callback) => Wrap(() => { callback(); return true; });

    public Task<IHealthReport> ReportHealthStatusAsync() => Task.FromResult<IHealthReport>(
        new FastHealthReport(name, IsOpen ? FastHealthStatus.Unhealthy : FastHealthStatus.Healthy, $"Circuit is {state.CircuitState}"));

    // With RetryAfter, the subscribers stop receiving messages meanwhile.
    private OpenCircuitException Rejected(BrokenCircuitException e) => new($"The circuit '{name}' is open.", e) { RetryAfter = e.RetryAfter };
}
#endregion

public class PollyBreaker_UnitTest
{
    private static string ReadmePath([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "CircuitBreaker", "README.md");
    private static string ThisFile([CallerFilePath] string path = "") => path;
    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    [Fact]
    public void TheExampleIsTheOneOfTheReadme()
    {
        var example = Read(ThisFile()).Split("#region README\n")[1].Split("#endregion")[0];
        Assert.Contains(example, Read(ReadmePath()));
    }

    [Fact]
    public async Task ItOpensTellsHowLongToWaitAndCloses()
    {
        var state = new CircuitBreakerStateProvider();
        var pipeline = new ResiliencePipelineBuilder().AddCircuitBreaker(new()
        {
            MinimumThroughput = 5, FailureRatio = 0.5, BreakDuration = TimeSpan.FromSeconds(1), StateProvider = state
        }).Build();
        await using var services = new ServiceCollection().AddKeyedSingleton<ICircuitBreaker>("OrdersApi", new PollyBreaker("OrdersApi", pipeline, state)).BuildServiceProvider();
        var circuit = services.GetRequiredKeyedService<ICircuitBreaker>("OrdersApi");
        var isDown = true;
        var call = circuit.WrapAsync(() => isDown ? throw new InvalidOperationException("down") : Task.FromResult(1));

        for (var i = 0; i < 5; i++) await Assert.ThrowsAsync<InvalidOperationException>(call);
        var error = await Assert.ThrowsAsync<OpenCircuitException>(call);
        Assert.InRange(error.RetryAfter!.Value, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1));
        Assert.Equal(FastHealthStatus.Unhealthy, (await circuit.ReportHealthStatusAsync()).Status);

        isDown = false;
        await Task.Delay(1200);
        Assert.Equal(1, await call());
        Assert.False(circuit.IsOpen);
        Assert.True(circuit.Wrap(() => { })());
    }
}

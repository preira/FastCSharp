using FastCSharp.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FastCSharp.HealthChecks.Tests;

public class HealthChecks_UnitTest
{
    private sealed class Reporter(Func<Task<IHealthReport>> report) : IHealthReporter
    {
        public Task<IHealthReport> ReportHealthStatusAsync() => report();
    }

    private static Reporter Of(IHealthReport report) => new(() => Task.FromResult(report));

    private static async Task<HealthReportEntry> Check(Action<IHealthChecksBuilder> add)
    {
        var services = new ServiceCollection().AddLogging();
        add(services.AddHealthChecks());
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        return report.Entries["orders"];
    }

    [Theory]
    [InlineData(FastHealthStatus.Healthy, HealthStatus.Healthy)]
    [InlineData(FastHealthStatus.Degraded, HealthStatus.Degraded)]
    [InlineData(FastHealthStatus.Saturated, HealthStatus.Degraded)]
    [InlineData(FastHealthStatus.Unhealthy, HealthStatus.Unhealthy)]
    [InlineData(FastHealthStatus.Inexistent, HealthStatus.Unhealthy)]
    public async Task TheStatusAndTheDescriptionAreTheOnesOfTheComponent(FastHealthStatus status, HealthStatus expected)
    {
        var entry = await Check(checks => checks.AddFastCSharp("orders", _ => Of(new FastHealthReport("publisher", status, "the reason"))));

        Assert.Equal(expected, entry.Status);
        Assert.Equal("the reason", entry.Description);
        Assert.Empty(entry.Data);
    }

    private static FastHealthReport Tree()
    {
        var connections = new FastHealthReport("connections", FastHealthStatus.Healthy);
        var pool = new FastHealthReport("pool", FastHealthStatus.Saturated, "10 of 10 in use");
        pool.AddDependency(connections);
        var publisher = new FastHealthReport("publisher", FastHealthStatus.Healthy);
        publisher.AddDependency(pool);
        return publisher;
    }

    [Fact]
    public async Task TheDependenciesAreInTheDataAndDoNotChangeTheStatus()
    {
        var entry = await Check(checks => checks.AddFastCSharp("orders", _ => Of(Tree())));

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal(2, entry.Data.Count);
        Assert.Equal("Saturated: 10 of 10 in use", entry.Data["pool"]);
        Assert.Equal("Healthy", entry.Data["pool / connections"]);
    }

    [Fact]
    public async Task TheApplicationChoosesTheStatus()
    {
        var entry = await Check(checks => checks.AddFastCSharp("orders", _ => Of(Tree()),
            report => report.Dependencies.Values.Any(d => d.Status == FastHealthStatus.Saturated) ? HealthStatus.Unhealthy : HealthStatus.Healthy));

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
    }

    [Fact]
    public async Task TheFailureStatusReplacesUnhealthyAndTheTagsAreKept()
    {
        var entry = await Check(checks => checks.AddFastCSharp("orders", _ => Of(new FastHealthReport("subscriber", FastHealthStatus.Unhealthy)),
            failureStatus: HealthStatus.Degraded, tags: ["ready"]));

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal(["ready"], entry.Tags);
    }

    [Fact]
    public async Task AReportThatTakesTooLongOrFailsIsAFailure()
    {
        var late = await Check(checks => checks.AddFastCSharp("orders", 
            _ => new Reporter(() => new TaskCompletionSource<IHealthReport>().Task), timeout: TimeSpan.FromMilliseconds(100))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HealthStatus.Unhealthy, late.Status);

        var failed = await Check(checks => checks.AddFastCSharp("orders", _ => new Reporter(() => throw new InvalidOperationException("bug"))));
        Assert.Equal(HealthStatus.Unhealthy, failed.Status);
        Assert.Equal("bug", failed.Exception?.Message);
    }

    [Fact]
    public void AReporterIsRequired()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddHealthChecks().AddFastCSharp("orders", null!));
    }
}

using FastCSharp.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FastCSharp.HealthChecks;

/// <summary>
/// Presents an <see cref="IHealthReporter"/> as an <see cref="IHealthCheck"/>.
/// </summary>
internal sealed class HealthReporterCheck(IHealthReporter reporter, Func<IHealthReport, HealthStatus> status) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        // The report can't be cancelled, only ignored.
        var report = await reporter.ReportHealthStatusAsync().WaitAsync(cancellationToken);
        var health = status(report);
        var data = new Dictionary<string, object>();
        AddDependencies(data, report, "");
        return new(health == HealthStatus.Unhealthy ? context.Registration.FailureStatus : health, report.Description, data: data);
    }

    /// <summary>
    /// The status of a dependency doesn't change the one of who depends on it. See <see cref="FastHealthReport.AddDependency"/>.
    /// </summary>
    public static HealthStatus DefaultStatus(IHealthReport report) => report.Status switch
    {
        FastHealthStatus.Healthy => HealthStatus.Healthy,
        // It still works, but the next ones have to wait.
        FastHealthStatus.Degraded or FastHealthStatus.Saturated => HealthStatus.Degraded,
        _ => HealthStatus.Unhealthy
    };

    // A result has no dependencies, so the tree is flattened.
    private static void AddDependencies(Dictionary<string, object> data, IHealthReport report, string path)
    {
        foreach (var (name, dependency) in report.Dependencies)
        {
            data[path + name] = string.IsNullOrEmpty(dependency.Description) ? $"{dependency.Status}" : $"{dependency.Status}: {dependency.Description}";
            AddDependencies(data, dependency, $"{path}{name} / ");
        }
    }
}

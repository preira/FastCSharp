using FastCSharp.HealthChecks;
using FastCSharp.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for adding FastCSharp components to the health checks.
/// </summary>
public static class HealthChecksBuilderExtension
{
    /// <summary>
    /// Adds a health check with the report of a publisher, subscriber, circuit breaker, pool or any other <see cref="IHealthReporter"/>.
    /// </summary>
    /// <param name="builder">The one returned by AddHealthChecks.</param>
    /// <param name="name">The name of the health check.</param>
    /// <param name="reporter">Returns the component to check, each time it is checked. Each injected ISubscriber is a new one, 
    /// which isn't consuming: return the one of your worker.</param>
    /// <param name="status">Chooses the status from the report. By default it is the one of the component, whatever the ones of 
    /// its dependencies, where Saturated is Degraded and Inexistent is Unhealthy.</param>
    /// <param name="failureStatus">What to report instead of Unhealthy, such as when the application works without this component.</param>
    /// <param name="tags">To choose the health checks of each endpoint.</param>
    /// <param name="timeout">How long to wait for the report. By default, there is no limit besides the ones of the component.</param>
    public static IHealthChecksBuilder AddFastCSharp(
        this IHealthChecksBuilder builder,
        string name,
        Func<IServiceProvider, IHealthReporter> reporter,
        Func<IHealthReport, HealthStatus>? status = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(reporter);
        return builder.Add(new HealthCheckRegistration(
            name, services => new HealthReporterCheck(reporter(services), status ?? HealthReporterCheck.DefaultStatus), failureStatus, tags, timeout));
    }
}

namespace FastCSharp.Observability;

/// <summary>
/// A component that tells how healthy it is.
/// </summary>
public interface IHealthReporter
{
    /// <summary>
    /// Obtains a health report for the resource.
    /// </summary>
    /// <returns>IHealthReport with the state of the resource.</returns>
    public Task<IHealthReport> ReportHealthStatusAsync();
}


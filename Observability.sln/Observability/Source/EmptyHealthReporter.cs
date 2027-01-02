namespace FastCSharp.Observability;

/// <summary>
/// Reports the health of something that doesn't exist, such as an optional dependency that wasn't configured. It is always <see cref="FastHealthStatus.Inexistent"/>.
/// </summary>
public class EmptyHealthReporter : IHealthReporter
{
    /// <summary>The name in the report.</summary>
    public string Name { get; }
    /// <summary>The description in the report.</summary>
    public string Message { get; }
    /// <summary>Creates the reporter.</summary>
    /// <param name="name">The name in the report.</param>
    /// <param name="message">The description in the report.</param>
    public EmptyHealthReporter(string name, string message)
    {
        this.Name = name;
        this.Message = message;
    }
    /// <inheritdoc/>
    public Task<IHealthReport> ReportHealthStatusAsync() => Task.FromResult((IHealthReport) new FastHealthReport(Name, FastHealthStatus.Inexistent, Message));
}


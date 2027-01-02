using System.Collections.Immutable;

namespace FastCSharp.Observability;

/// <summary>
/// The health of a component, and of what it depends on.
/// </summary>
public interface IHealthReport
{
    /// <summary>The reports of what it depends on, by name.</summary>
    public ImmutableDictionary<string, IHealthReport> Dependencies { get; }

    /// <summary>What the report is about.</summary>
    public string Name { get; }

    /// <summary>The status of the component itself, whatever the ones of its dependencies.</summary>
    public FastHealthStatus Status { get; }

    /// <summary>The reason for the status.</summary>
    public string? Description { get; }

    /// <summary>The whole report, with the dependencies.</summary>
    public string ToString();

    /// <summary>A shorter report, for logs and alerts.</summary>
    public string Summarize();
}


namespace FastCSharp.Observability;

/// <summary>
/// The health of a component.
/// </summary>
public enum FastHealthStatus
{
    /// <summary>It works.</summary>
    Healthy,
    /// <summary>It works with limitations, or is waiting for something to recover by itself.</summary>
    Degraded,
    /// <summary>It doesn't work.</summary>
    Unhealthy,
    /// <summary>There is nothing to report about, such as a component that wasn't configured.</summary>
    Inexistent,
    /// <summary>It works, but is at its limit: the next requests have to wait.</summary>
    Saturated
}


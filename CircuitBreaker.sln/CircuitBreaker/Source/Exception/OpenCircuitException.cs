using FastCSharp.Exceptions;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The wrapped code wasn't executed, because the circuit is open.
/// </summary>
public class OpenCircuitException : ResourceUnavailableException
{
    /// <summary>Creates the exception with a default message.</summary>
    public OpenCircuitException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public OpenCircuitException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
    public OpenCircuitException(string? message, Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

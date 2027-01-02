using FastCSharp.Exceptions;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// To be thrown by the wrapped code when the protected resource fails.
/// </summary>
public class CircuitException : ResourceUnavailableException
{
    /// <summary>Creates the exception with a default message.</summary>
    public CircuitException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public CircuitException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
    public CircuitException(string? message, Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

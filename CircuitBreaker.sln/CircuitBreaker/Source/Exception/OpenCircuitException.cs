using FastCSharp.Exceptions;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The wrapped code wasn't executed, because the circuit is open.
/// </summary>
[Serializable]
public class OpenCircuitException : ResourceUnavailableException
{
    public OpenCircuitException() : base()
    {
        // intentionally empty
    }
    public OpenCircuitException(string? message) : base(message)
    {
        // intentionally empty
    }
    public OpenCircuitException(string? message, Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

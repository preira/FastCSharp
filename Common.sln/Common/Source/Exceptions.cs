namespace FastCSharp.Exceptions;

public class IncorrectInitializationException : Exception
{
    public IncorrectInitializationException() : base()
    {
        // intentionally empty
    }
    public IncorrectInitializationException(string? message) : base(message)
    {
        // intentionally empty
    }
    public IncorrectInitializationException(string? message, System.Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }

}

/// <summary>
/// The work couldn't be done because of a resource it needs, and not because of its input: the same input may succeed later.
/// </summary>
public class ResourceUnavailableException : Exception
{
    /// <summary>
    /// How long to wait before trying again, if it is known. The subscribers only wait if it is set.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    public ResourceUnavailableException() : base()
    {
        // intentionally empty
    }
    public ResourceUnavailableException(string? message) : base(message)
    {
        // intentionally empty
    }
    public ResourceUnavailableException(string? message, System.Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

/// <summary>
/// To be thrown when processing a message that will never be accepted, such as one that fails a validation of its content or of its context. 
/// It is rejected for good, instead of being delivered again.
/// </summary>
public class InvalidMessageException : Exception
{
    public InvalidMessageException() : base()
    {
        // intentionally empty
    }
    public InvalidMessageException(string? message) : base(message)
    {
        // intentionally empty
    }
    public InvalidMessageException(string? message, System.Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

/// <summary>
/// Trying again is useless: it will fail until the configuration, the infrastructure or the input is changed.
/// </summary>
public class PermanentFailureException : Exception
{
    public PermanentFailureException() : base()
    {
        // intentionally empty
    }
    public PermanentFailureException(string? message) : base(message)
    {
        // intentionally empty
    }
    public PermanentFailureException(string? message, System.Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

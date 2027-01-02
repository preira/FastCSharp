namespace FastCSharp.Exceptions;

/// <summary>
/// The configuration, or the way a component was created, is wrong. The message tells what to correct.
/// </summary>
public class IncorrectInitializationException : Exception
{
    /// <summary>Creates the exception with a default message.</summary>
    public IncorrectInitializationException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public IncorrectInitializationException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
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

    /// <summary>Creates the exception with a default message.</summary>
    public ResourceUnavailableException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public ResourceUnavailableException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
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
    /// <summary>Creates the exception with a default message.</summary>
    public InvalidMessageException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public InvalidMessageException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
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
    /// <summary>Creates the exception with a default message.</summary>
    public PermanentFailureException() : base()
    {
        // intentionally empty
    }
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public PermanentFailureException(string? message) : base(message)
    {
        // intentionally empty
    }
    /// <summary>Creates the exception, with the one that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="inner">The cause.</param>
    public PermanentFailureException(string? message, System.Exception? inner) : base(message, inner)
    {
        // intentionally empty
    }
}

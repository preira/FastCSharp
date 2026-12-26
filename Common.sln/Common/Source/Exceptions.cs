namespace FastCSharp.Exceptions;

[Serializable]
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
[Serializable]
public class ResourceUnavailableException : Exception
{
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

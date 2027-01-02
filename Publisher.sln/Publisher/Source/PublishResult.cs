using System.Text.Json.Serialization;

namespace FastCSharp.Publisher;

/// <summary>
/// What happened to a message, or to a batch of messages.
/// </summary>
public enum PublishStatus
{
    /// <summary>It wasn't sent, e.g. because the broker can't be reached. Publishing it again doesn't duplicate it.</summary>
    Unavailable,
    /// <summary>The broker refused it, e.g. because a queue is full. Publishing it again doesn't duplicate it.</summary>
    Refused,
    /// <summary>
    /// It may have been published, but the broker didn't confirm it. Publishing it again may duplicate it. 
    /// Also when only some messages of a batch were published.
    /// </summary>
    Unconfirmed,
    /// <summary>The broker accepted it.</summary>
    Published
}

/// <summary>
/// The result of publishing, which may be used as a <c>bool</c>: <c>if (await publisher.PublishAsync(message))</c>.
/// </summary>
/// <param name="Status">What happened.</param>
/// <param name="Error">What went wrong. Its type depends on the broker that is used.</param>
public readonly record struct PublishResult(PublishStatus Status, [property: JsonIgnore] Exception? Error = null)
{
    /// <summary>
    /// It wasn't confirmed, but may have been published anyway: publishing it again may duplicate it.
    /// </summary>
    public bool MayHaveBeenPublished => Status == PublishStatus.Unconfirmed;

    /// <summary>Whether it was published.</summary>
    public static implicit operator bool(PublishResult result) => result.Status == PublishStatus.Published;
}

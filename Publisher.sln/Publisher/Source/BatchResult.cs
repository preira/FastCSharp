using System.Text.Json.Serialization;

namespace FastCSharp.Publisher;

/// <summary>
/// How to publish a batch, always in order.
/// </summary>
public enum BatchMode
{
    /// <summary>
    /// Sends the messages without waiting for the confirmation of the previous ones. It is much faster, but when one fails 
    /// others were already sent, and it may not be possible to tell which one caused it.
    /// </summary>
    Fast,
    /// <summary>
    /// Waits for the confirmation of each message before sending the next one, and stops at the first that fails. 
    /// It is much slower, but no message is sent after the one that failed, which is known.
    /// </summary>
    OneByOne
}

/// <summary>
/// What happened to a message of a batch.
/// </summary>
/// <param name="Index">Its position in the batch, starting at 0.</param>
/// <param name="Message">The object that was given to the publisher.</param>
/// <param name="Status">It is <see cref="PublishStatus.Unavailable"/> if it wasn't sent.</param>
/// <param name="Error">
/// What went wrong. Null if it was published, or not sent. It is a <see cref="FastCSharp.Exceptions.PermanentFailureException"/> 
/// if publishing this message again is useless.
/// </param>
public sealed record MessageResult<T>(int Index, T Message, PublishStatus Status, [property: JsonIgnore] Exception? Error = null)
{
    /// <summary>
    /// It wasn't confirmed, but may have been published anyway: publishing it again may duplicate it.
    /// </summary>
    public bool MayHaveBeenPublished => Status == PublishStatus.Unconfirmed;
}

/// <summary>
/// The result of publishing a batch, with what happened to each message. It may be used as a <c>bool</c>, which is only true if all were published.
/// </summary>
/// <param name="messages">All the messages of the batch, in order.</param>
/// <param name="error">Why the batch stopped.</param>
public sealed class BatchResult<T>(IReadOnlyList<MessageResult<T>> messages, Exception? error = null)
{
    /// <summary>All the messages of the batch, in order.</summary>
    public IReadOnlyList<MessageResult<T>> Messages => messages;

    /// <summary>
    /// Why the batch stopped, or null if all were published. It is a <see cref="FastCSharp.Exceptions.PermanentFailureException"/> 
    /// if publishing the same batch again is useless. Then see which messages failed, if any.
    /// </summary>
    [JsonIgnore]
    public Exception? Error => error;

    /// <summary>The messages that were sent and refused, or not confirmed.</summary>
    [JsonIgnore]
    public IEnumerable<MessageResult<T>> Failed => messages.Where(m => m.Status is PublishStatus.Refused or PublishStatus.Unconfirmed);

    /// <summary>The messages that weren't sent. Publish them to go on without the ones that failed.</summary>
    [JsonIgnore]
    public IEnumerable<T> NotSent => messages.Where(m => m.Status == PublishStatus.Unavailable).Select(m => m.Message);

    /// <summary>The messages that failed and the ones that weren't sent, in order. Publish them to resume the batch.</summary>
    [JsonIgnore]
    public IEnumerable<T> NotPublished => messages.Where(m => m.Status != PublishStatus.Published).Select(m => m.Message);

    /// <summary>Whether all were published. An empty batch is.</summary>
    public bool IsPublished { get; } = messages.All(m => m.Status == PublishStatus.Published);

    /// <summary>Whether all were published.</summary>
    public static implicit operator bool(BatchResult<T> result) => result.IsPublished;
}

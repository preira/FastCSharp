using System.Text.RegularExpressions;
using FastCSharp.Exceptions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FastCSharp.RabbitCommon;

/// <summary>
/// Tells the errors that will happen again, until someone changes the configuration, the topology or the message, 
/// from the ones that may be gone in the next attempt.
/// </summary>
public static class RabbitErrors
{
    /// <summary>
    /// Returns the exception to throw if the error is permanent, or null if it is worth trying again.
    /// When in doubt, the error isn't permanent.
    /// </summary>
    public static PermanentFailureException? AsPermanent(Exception error, string context)
    {
        var reason = Causes(error).Select(PermanentReason).FirstOrDefault(r => r != null);
        return reason == null ? null : new PermanentFailureException($"{context}: {reason}", error);
    }

    private static IEnumerable<Exception> Causes(Exception error)
    {
        yield return error;
        IEnumerable<Exception> inner = error switch
        {
            AggregateException several => several.InnerExceptions,
            { InnerException: { } one } => [one],
            _ => []
        };
        foreach (var cause in inner.SelectMany(Causes)) yield return cause;
    }

    private static string? PermanentReason(Exception error) => error switch
    {
        AuthenticationFailureException => error.Message,
        // No queue received the message, and it was published as mandatory.
        PublishException { IsReturn: true } => error.Message,
        OperationInterruptedException { ShutdownReason: { } reason } when IsPermanent(reason.ReplyCode, reason.ReplyText) => reason.ReplyText,
        _ => null
    };

    // The code isn't enough. For example, NOT_ALLOWED is used for a virtual host that doesn't exist, but also for too many connections, 
    // and ACCESS_REFUSED for the lack of permissions, but also for a queue that has an exclusive consumer.
    private static bool IsPermanent(ushort code, string text) => code switch
    {
        Constants.NotFound => text.Contains("no exchange '") || text.Contains("no queue '"),
        Constants.AccessRefused => text.Contains("refused for user") || text.Contains("internal exchange"),
        Constants.NotAllowed => text.EndsWith("not found") || (text.Contains("refused for user") && !WithoutNames(text).Contains("limit")),
        Constants.PreconditionFailed => text.Contains("larger than"),
        _ => false
    };

    // The names of users and virtual hosts may have any word.
    private static string WithoutNames(string text) => Regex.Replace(text, "'[^']*'", "''", RegexOptions.None, TimeSpan.FromSeconds(1));
}

using FastCSharp.Observability;

namespace FastCSharp.Pool;

/// <summary>
/// Lends objects that are expensive to create, instead of creating one each time.
/// </summary>
/// <typeparam name="T">The type of the individuals.</typeparam>
public interface IAsyncPool<T> : IHealthReporter
{
    /// <summary>
    /// Borrows an individual of type <c>T</c> from the pool. 
    /// If none is available and the pool may still grow, a new one is created, and the caller gets the error if the creation fails.
    /// Waits, without blocking the thread, until one is available or the timeout is reached. A creation that takes longer goes on,
    /// and the individual stays in the pool for the next requests.
    /// The individual object will be locked for the given caller until it is returned to the pool through <c>DisposeAsync()</c>. 
    /// The caller is an object, not a thread: it may use the individual in any thread. 
    /// But the pool doesn't prevent it from using the same individual in several tasks at the same time, which most don't support: borrow one for each.
    /// <br/>
    /// The recommended approach is to use the <c>await using</c> statement to ensure that the individual is returned to the pool:
    /// <example><code>await using var item = await pool.BorrowAsync(this);</code></example>
    /// Otherwise, you must call <c>DisposeAsync()</c> on the individual to return it to the pool.
    /// </summary>
    /// <param name="caller">The owner of the individual until it is returned, usually <c>this</c>.</param>
    /// <param name="timeoutInMilliseconds">Time to wait until an individual is available, including the time to create one. 
    /// By default, -1, it is the DefaultWaitTimeout of the pool.</param>
    /// <param name="cancellationToken">Gives up waiting. As with the timeout, a creation that was started goes on.</param>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    /// <exception cref="TimeoutException">No individual was available in time.</exception>
    /// <exception cref="Exception">The error of the creation, if it failed.</exception>
    Task<T> BorrowAsync(object caller, double timeoutInMilliseconds = -1, CancellationToken cancellationToken = default);

}

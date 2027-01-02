using System.Diagnostics.CodeAnalysis;

namespace FastCSharp.Pool;

/// <summary>
/// Provides safe access to the value ot type T. Guarantees that the value will be returned to the queue when disposed by the caller.
/// When extending this class you must never give control of the value to the caller.
/// In this way we can ensure that after disposing the value the caller will not be able to use it.
/// This is important because the value is returned to the pool and may be used by another caller.
/// If the caller is able to use the value after disposing it, it may cause unexpected behavior.
/// <br/>
/// The recommended approach is to use the <c>await using</c> statement to ensure that the individual is returned to the pool:
/// <example><code>await using var item = await pool.BorrowAsync(this);</code></example>
/// Otherwise, you must call <c>DisposeAsync()</c> on the individual to return it to the pool.
/// <br/>
/// You should implement your own logic to determine if the individual is stalled and set this flag accordingly.
/// </summary>
/// <typeparam name="T">The type of the value.</typeparam>
public class Individual<T> : IAsyncDisposable
where T : class, IDisposable
{

    private WeakReference? owner;
    private int isValueDisposed = 0;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Whether the value was closed, or is being closed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>
    /// A Stalled individual is not working properly and will not be reclaimed to the pool.
    /// It will be disposed instead.
    /// You should implement your own logic to determine if the individual is stalled and set this flag accordingly. 
    /// If you implement your own logic to determine if the individual is stalled, you should reduce this method visibility.
    /// </summary>
    /// <value></value>
    public virtual bool IsStalled { get; set;}

    /// <summary>
    /// The available individuals with the lowest value are lent first, and the oldest return first among equals. 
    /// It is read each time an individual is lent, so it may change, but must be fast to calculate. 
    /// If it throws, the error is logged and it is the last one to be lent.
    /// </summary>
    protected internal virtual long Priority => 0;

    /// <summary>
    /// Called when it becomes available to be lent, and when it no longer is because it was lent or will be closed. 
    /// Must be fast, since the pool is locked meanwhile. If it throws, the error is logged and the individual is still lent: 
    /// set <see cref="IsStalled"/> if it must be closed instead.
    /// </summary>
    protected internal virtual void OnAvailabilityChanged(bool isAvailable) { }

    /// <summary>
    /// It was garbage collected without being returned to the pool.
    /// </summary>
    internal bool IsLost { get; private set; }

    internal object? Owner { 
        get => owner?.Target; 
        set => owner = value == null ? null : new WeakReference(value);
    }

    internal int Id { get; set; }
    internal IReturnable<T>? ReturnAddress { get; set; }
    /// <summary>The value. To give access to it use GetValue, which checks the owner.</summary>
    protected T value;

    /// <summary>Creates an individual with its value.</summary>
    /// <param name="value">The value, which the individual closes at the end.</param>
    public Individual(T value)
    {
        this.value = value;
    }

    /// <summary>
    /// The value, but only for the owner: the object that was given to BorrowAsync, whatever the thread, until it returns the individual.
    /// </summary>
    protected T GetValue(object owner)
    {
        var current = Owner;
        if (current == null || current != owner) 
            throw new InvalidOperationException("This individual is not owned by the caller. It may have already been returned to the pool.");

        ObjectDisposedException.ThrowIf(IsDisposed, this);

        return value;
    }

    /// <summary>
    /// Ends when the value is closed, even if it failed. DisposeValueAsync only waits for that the first time.
    /// </summary>
    internal Task Closed => closed.Task;

    /// <summary>
    /// Ends the life of this individual, instead of returning it to the pool.
    /// </summary>
    protected internal async ValueTask DisposeValueAsync()
    {
        if (Interlocked.Exchange(ref isValueDisposed, 1) == 1) return;
        IsDisposed = true;
        try
        {
            await CloseValueAsync();
        }
        finally
        {
            closed.SetResult();
        }
    }

    /// <summary>
    /// The value may keep using resources without any reference to it, as a connection does, so it must be closed.
    /// </summary>
    ~Individual()
    {
        // One that was closed but not returned still takes a place in the pool.
        if (ReturnAddress == null || (isValueDisposed == 1 && owner == null)) return;
        IsLost = true;
        // Not in the thread that finalizes, which must not wait nor get errors.
        _ = Task.Run(async () => await ReturnAddress.ReturnAsync(this));
    }

    /// <summary>
    /// Disposes the value. Override it if the value needs something else to be closed gracefully. It is called only once, 
    /// maybe in the background after the owner has returned it, so it must not use anything that belongs to the owner or to its scope.
    /// </summary>
    protected virtual async ValueTask CloseValueAsync()
    {
        if (value is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
        else value?.Dispose();
    }

    /// <summary>
    /// Returns this individual to the pool. If it is stalled, the pool closes it in the background. Does nothing if it was already returned, but must not be called again later:
    /// the pool may have lent the same object to another owner, and would take it from them.
    /// </summary>
    [SuppressMessage("Usage", "CA1816:Dispose methods should call SuppressFinalize", 
        Justification = "It goes on living in the pool, and the finalizer is what finds out that it was lost the next time it is lent.")]
    public async ValueTask DisposeAsync()
    {
        if (ReturnAddress != null) await ReturnAddress.ReturnAsync(this);
        else await DisposeValueAsync();
    }
}

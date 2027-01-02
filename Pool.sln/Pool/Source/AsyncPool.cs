using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FastCSharp.Observability;
using Microsoft.Extensions.Logging;

namespace FastCSharp.Pool;

/// <summary>
/// Creates an individual for a pool. It should have its own time limit, since the next requests wait for it.
/// </summary>
/// <typeparam name="T">The type of the individual.</typeparam>
public delegate Task<T> CreateAsync<T>();

/// <summary>
/// Lends individuals, each one to a single owner at a time, and creates them when needed up to a maximum.
/// </summary>
/// <typeparam name="T">The type of the individuals, which gives access to the value.</typeparam>
/// <typeparam name="K">The type of the value that is expensive to create.</typeparam>
public sealed class AsyncPool<T, K>  : IReturnable<K>, IAsyncPool<T>, IDisposable, IAsyncDisposable
where T : Individual<K>, IAsyncDisposable
where K : class, IDisposable
{
    /// <summary>How long a request waits for an individual, when it doesn't tell.</summary>
    public TimeSpan DefaultTimeout { get; private set;}
    /// <summary>The statistics since the pool was created. Null if they aren't being gathered.</summary>
    public IPoolStats? Stats { get => stats?.Total; }
    /// <summary>The statistics in total and by period. Null if they aren't being gathered.</summary>
    public JsonDocument? FullStatsReport => stats?.ToJson();
     
    /// <summary>How many individuals to keep when reducing the pool. There may be fewer.</summary>
    public int MinSize { get; private set; }
    /// <summary>How many individuals there may be at most.</summary>
    public int MaxSize { get; private set;}

    private int count;
    /// <summary>How many individuals there are, including the ones that are being created or closed.</summary>
    public int Count { get => Volatile.Read(ref count); }

    private CreateAsync<T> IndividualFactoryAsync { get; set; }
    // By order of return. Only accessed with the lock.
    private readonly List<Individual<K>> available;
    private readonly ConcurrentDictionary<int, WeakReference<Individual<K>>> inUse;
    private readonly ILogger logger;
    private readonly string name;

    private bool disposed;
    /// <summary>Ends when everything is closed.</summary>
    private Task disposal = Task.CompletedTask;
    /// <summary>After being disposed, nothing is being created nor closed.</summary>
    private readonly TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool isIgnoringCreations;
    private readonly PoolStats? stats;
    private readonly PoolStatsLog? statsLog;
    private readonly SemaphoreSlim _lock = new (1, 1);

    /// <summary>The requests that weren't served yet, by order of arrival, which is the order to serve them. Only accessed with the lock.</summary>
    private readonly LinkedList<Request> requests = new();
    /// <summary>How many individuals, already included in Count, are still being created. Only accessed with the lock.</summary>
    private int creating = 0;
    /// <summary>How many individuals, still included in Count, are being closed. Only accessed with the lock.</summary>
    private int closing = 0;

    private readonly TimeProvider timeProvider;
    private readonly TimeSpan closeTimeout;
    private readonly IPoolShrinkStrategy shrinkStrategy;
    private readonly TimeSpan shrinkPeriod;
    private ITimer? shrinkTimer;
    private bool isObserving = false;
    private int peakInUse = 0;
    private Task shrinking = Task.CompletedTask;

    private readonly object _idxLock = new();
    private int idx = 0;
    private int Index
    {
        get
        {
            lock (_idxLock)
            {
                idx = ++idx % int.MaxValue;
                return idx;
            }
        }
    }
    
    /// <summary>Creates a pool, which is empty unless Initialize is set in its configuration.</summary>
    /// <param name="createIndividualAsync">Creates an individual.</param>
    /// <param name="loggerFactory">Creates the log.</param>
    /// <param name="poolConfig">The settings. The ones that are missing have default values.</param>
    /// <param name="timeProvider">The clock, which the tests may replace. By default, the one of the system.</param>
    /// <param name="shrinkStrategy">When to reduce the pool. By default, the one in the settings.</param>
    /// <exception cref="ArgumentException">A setting is out of range.</exception>
    public AsyncPool(
        CreateAsync<T> createIndividualAsync,
        ILoggerFactory loggerFactory,
        PoolConfig? poolConfig = null,
        TimeProvider? timeProvider = null,
        IPoolShrinkStrategy? shrinkStrategy = null)
    {
        logger = loggerFactory.CreateLogger<AsyncPool<T, K>>();
        name = poolConfig?.Name ?? GetType().Name;

        ArgumentNullException.ThrowIfNull(createIndividualAsync);
        IndividualFactoryAsync = createIndividualAsync;

        int minSize = poolConfig?.MinSize ?? 0;
        int maxSize = poolConfig?.MaxSize ?? 5;
        bool initialize = poolConfig?.Initialize ?? false;
        bool registerStats = poolConfig?.GatherStats ?? true;

        // avoiding problematic configurations
        MinSize = minSize > 0 ? minSize : 0;
        MaxSize = minSize < maxSize ? maxSize : minSize;
        if (MaxSize < 1) throw new ArgumentException("MaxSize must be greater than 0.");

        DefaultTimeout = poolConfig?.DefaultWaitTimeout ?? TimeSpan.FromMilliseconds(1000);

        available = new();
        inUse = new();

        this.timeProvider = timeProvider ??= TimeProvider.System;
        closeTimeout = poolConfig?.CloseTimeout ?? TimeSpan.FromSeconds(10);
        if (closeTimeout <= TimeSpan.Zero) throw new ArgumentException("CloseTimeout must be positive.");
        var shrink = poolConfig?.Shrink ?? new();
        this.shrinkStrategy = shrinkStrategy ?? shrink.NewStrategy();
        shrinkPeriod = shrink.Period;

        if (registerStats)
        {
            stats = new PoolStats(timeProvider);
            var log = poolConfig?.StatsLog ?? new();
            if (log.Enabled) statsLog = WithoutContext(() => new PoolStatsLog(stats, poolConfig?.Name ?? typeof(T).Name, log.Schedule, loggerFactory, timeProvider));
        }
        if (initialize)
        {
            // All the places are reserved before starting, since the creations change these values.
            count = creating = MinSize;
            for (var i = 0; i < MinSize; i++) StartCreation(null);
        }
    }

    /// <inheritdoc/>
    public async Task<T> BorrowAsync(object caller, double timeoutInMilliseconds = -1, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // -1 signals to use default
        var timeout = timeoutInMilliseconds > -1 ? TimeSpan.FromMilliseconds(timeoutInMilliseconds) : DefaultTimeout;
        var start = Stopwatch.GetTimestamp();
        var request = new LinkedListNode<Request>(new());

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var isHit = available.Count > requests.Count;
            stats?.AddRequest(isHit);
            if (!isHit && count >= MaxSize) stats?.Add(PoolEvent.Wait);
            requests.AddLast(request);

            while (true)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();

                if (TryLend(caller, request, out var individual)) return individual;
                CreateIfNeeded(request.Value);

                var remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw TimedOut(timeout);

                await WaitForPulseAsync(request.Value, remaining, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            requests.Remove(request);
            // The next one may also have an individual available.
            Pulse();
            _lock.Release();
        }
    }

    /// <summary>
    /// A request that wasn't served yet. Only accessed with the lock.
    /// </summary>
    private sealed class Request
    {
        /// <summary>Creates an individual for this request, but the first one available will do.</summary>
        public Creation? Creation;
        /// <summary>Wakes it up.</summary>
        public TaskCompletionSource Signal = new();
    }

    /// <summary>
    /// The creation started by a request. Only accessed with the lock.
    /// </summary>
    private sealed class Creation
    {
        public bool IsDone;
        public Exception? Error;
    }

    /// <summary>
    /// Lends an available individual, if there is one for this request.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private bool TryLend(object caller, LinkedListNode<Request> request, [NotNullWhen(true)] out T? lent)
    {
        while (Next().Contains(request.Value) && TryTake(out var individual))
        {
            if (IsWorking(individual))
            {
                PutInUse(caller, individual);
                lent = (T)individual;
                return true;
            }
            // It stopped working while it was available. It gives its place to another one after closing.
            StartClosing(individual);
        }
        lent = null;
        return false;
    }

    /// <summary>
    /// The requests for which there is an individual available: the oldest ones. Whoever arrives later must not overtake them.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private IEnumerable<Request> Next() => requests.Take(available.Count);

    /// <summary>
    /// Starts creating an individual, if there is room and the ones that are coming aren't enough. 
    /// Throws the error of the creation that this request had started, if it failed.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void CreateIfNeeded(Request request)
    {
        if (request.Creation is { IsDone: true })
        {
            if (request.Creation.Error != null) ExceptionDispatchInfo.Throw(request.Creation.Error);
            // It was for an older request.
            request.Creation = null;
        }

        // The ones being created, maybe by requests that were already served, may be enough for all the requests.
        if (request.Creation != null || count >= MaxSize || creating + available.Count >= requests.Count) return;

        Interlocked.Increment(ref count);
        creating++;
        ObserveUsage();
        request.Creation = new();
        StartCreation(request.Creation);
    }

    /// <summary>
    /// Creates in another task, which goes on if the request gives up. The place must be already reserved.
    /// </summary>
    private void StartCreation(Creation? creation) => WithoutContext(() => Task.Run(() => CreateReservedAsync(creation)));

    /// <summary>
    /// What outlives a request must not keep its context: its scope of the log, its trace and everything else in an AsyncLocal.
    /// </summary>
    private static TResult WithoutContext<TResult>(Func<TResult> start)
    {
        if (ExecutionContext.IsFlowSuppressed()) return start();
        using (ExecutionContext.SuppressFlow()) return start();
    }

    /// <summary>
    /// Creates an individual in a place that was reserved, and makes it available. It doesn't hold the lock while creating, 
    /// so several can be created at the same time. If it fails, the place is given to another request.
    /// </summary>
    /// <param name="creation">Null during the initialization, when there is no request to tell the result to.</param>
    private async Task CreateReservedAsync(Creation? creation)
    {
        T? individual = null;
        Exception? error = null;
        try
        {
            individual = await IndividualFactoryAsync().ConfigureAwait(false);
            individual.Id = Index;
            individual.ReturnAddress = this;
        }
        catch (Exception ex)
        {
            // Always logged: the request that started it, which gets the error, may have already given up.
            stats?.Add(PoolEvent.Error);
            var level = creation == null ? LogLevel.Critical : LogLevel.Warning;
            if (logger.IsEnabled(level)) logger.Log(level, ex, "Could not create a {Type} for the pool '{Name}'.", typeof(T).Name, name);
            error = ex;
        }

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            creating--;
            if (error != null)
            {
                Interlocked.Decrement(ref count);
                // Another one may have ended meanwhile, and counted this place.
                stats?.UpdateSize(Count);
                EndIfIdle();
            }
            else if (disposed)
            {
                StartClosing(individual!);
            }
            else
            {
                MakeAvailable(individual!);
                stats?.UpdateSize(Count);
            }
            if (creation != null)
            {
                creation.Error = error;
                creation.IsDone = true;
            }
            // The request that started it must know, even if another one gets the individual.
            PulseAll();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Releases the lock and sleeps until there is a change in the pool the time runs out or it is cancelled. Then, gets the lock back.
    /// The caller must check the pool again, and how much time is left.
    /// </summary>
    private async Task WaitForPulseAsync(Request request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // The continuation can't run inside Pulse, which has the lock.
        request.Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = request.Signal.Task;
        _lock.Release();
        // Rounded up, since a delay is truncated at milliseconds, and within what a timer accepts.
        var limit = TimeSpan.FromMilliseconds(Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue));
        await signal.WaitAsync(limit, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // Even if it was cancelled: the caller, which checks it next, relies on having the lock, and releases it.
        await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Wakes up the requests for which there is an individual available.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void Pulse()
    {
        foreach (var request in Next()) request.Signal.TrySetResult();
    }

    /// <summary>
    /// Wakes up all the waiting requests.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void PulseAll()
    {
        foreach (var request in requests) request.Signal.TrySetResult();
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private TimeoutException TimedOut(TimeSpan timeout)
    {
        stats?.Add(PoolEvent.Timeout);
        var error = new TimeoutException($"Could not get a {typeof(T)} from the pool '{name}' within the {timeout.TotalMilliseconds} ms timeout. " +
            $"Of {MaxSize}, {inUse.Count} are in use, {creating} being created and {closing} being closed. There are {requests.Count - 1} other requests waiting.");
        // The pool may be exhausted by individuals that were closed without being returned.
        _PurgeInUse();
        return error;
    }

    /// <summary>
    /// Only called by the individual, since another pool may have one with the same Id.
    /// </summary>
    async Task IReturnable<K>.ReturnAsync(Individual<K> individual)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var isFromPool = !disposed && inUse.Remove(individual.Id, out _);
            // It was already returned: it may be available, or closing.
            if (!isFromPool && !disposed && !individual.IsLost) return;
            // From now on, whoever returned it can't use it.
            individual.Owner = null;

            if (isFromPool)
            {
                if (individual.IsLost) ReportLost(1);
                // To reduce the pool is up to the strategy: closing here would mean to create it again in the next request.
                if (!individual.IsLost && IsWorking(individual))
                {
                    MakeAvailable(individual);
                    stats?.Add(PoolEvent.Return);
                    Pulse();
                }
                // Whoever returned it doesn't wait.
                else StartClosing(individual);
                return;
            }
        }
        finally
        {
            _lock.Release();
        }

        // The pool was disposed, or already gave its place to another one. No one else waits for it to close.
        await CloseAsync(individual).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes, in the background, an individual that was already removed from the pool.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void StartClosing(Individual<K> individual)
    {
        closing++;
        _ = WithoutContext(() => Task.Run(() => CloseAndFreePlaceAsync(individual)));
    }

    /// <summary>
    /// The place is only given to another one after closing, and it must be already counted as closing. 
    /// </summary>
    /// <returns>False if it didn't close within the limit.</returns>
    private async Task<bool> CloseAndFreePlaceAsync(Individual<K> individual)
    {
        var isClosed = await CloseAsync(individual).ConfigureAwait(false);

        await _lock.WaitAsync().ConfigureAwait(false);
        closing--;
        Interlocked.Decrement(ref count);
        stats?.UpdateSize(Count);
        stats?.Add(PoolEvent.Disposed);
        // There is room, which a request that is already creating doesn't use.
        PulseAll();
        EndIfIdle();
        _lock.Release();
        return isClosed;
    }

    /// <summary>
    /// Closes an individual, up to a limit: if closing hangs, the pool must not run out of places, nor prevent the application from stopping.
    /// </summary>
    /// <returns>False if it didn't close within the limit.</returns>
    private async Task<bool> CloseAsync(Individual<K> individual)
    {
        // In another task, since disposing may block.
        var close = Task.Run(async () =>
        {
            await individual.DisposeValueAsync().ConfigureAwait(false);
            // It may have already started to close by itself.
            await individual.Closed.ConfigureAwait(false);
        });
        await close.WaitAsync(closeTimeout, timeProvider).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!close.IsCompleted)
        {
            logger.LogWarning("A {Type} did not close in {Timeout}. It may still be using resources.", typeof(T).Name, closeTimeout);
            // If it fails later, no one else will observe the error.
            _ = close.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }
        if (close.IsFaulted) logger.LogWarning(close.Exception, "Error closing a {Type}.", typeof(T).Name);
        return true;
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void EndIfIdle()
    {
        if (disposed && closing == 0 && (creating == 0 || isIgnoringCreations)) idle.TrySetResult();
    }

    /// <summary>
    /// Records the use of the pool, and starts observing it once it grows beyond the minimum size.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void ObserveUsage()
    {
        peakInUse = Math.Max(peakInUse, inUse.Count + creating);
        if (isObserving || count <= MinSize || disposed) return;

        isObserving = true;
        peakInUse = inUse.Count + creating;
        shrinkTimer ??= WithoutContext(() => timeProvider.CreateTimer(_ => shrinking = ShrinkAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        shrinkTimer.Change(shrinkPeriod, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Closes the individuals that the strategy finds unnecessary, one at a time: 
    /// if closing hangs, it only affects one and the others stay available.
    /// </summary>
    private async Task ShrinkAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        var usage = new PoolUsage(MinSize, MaxSize, count - closing, peakInUse);
        peakInUse = inUse.Count + creating;
        _lock.Release();

        var excess = 0;
        List<Individual<K>> stalled;
        try
        {
            excess = shrinkStrategy.GetExcess(usage);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The strategy to shrink the pool failed.");
        }

        // The ones that stopped being useful while they were available, maybe because of this strategy.
        await _lock.WaitAsync().ConfigureAwait(false);
        stalled = TakeStalled();
        closing += stalled.Count;
        _lock.Release();
        await Task.WhenAll(stalled.Select(individual => CloseAndFreePlaceAsync(individual))).ConfigureAwait(false);

        for (var isClosed = true; isClosed && excess > 0; excess--)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            Individual<K>? individual = null;
            // The load may have risen since the strategy decided, because closing takes time.
            if (!disposed && count - closing > Math.Max(MinSize, peakInUse) && TryTake(out individual, isToClose: true)) closing++;
            _lock.Release();

            if (individual == null) break;
            isClosed = await CloseAndFreePlaceAsync(individual).ConfigureAwait(false);
        }

        await _lock.WaitAsync().ConfigureAwait(false);
        isObserving = false;
        ObserveUsage();
        _lock.Release();
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void MakeAvailable(Individual<K> individual)
    {
        available.Add(individual);
        TellAvailability(individual, true);
    }

    // What the individuals override must not break the pool, which calls it with the lock. 

    /// <summary>
    /// When it can't tell, it isn't: it will be closed instead of lent.
    /// </summary>
    private bool IsWorking(Individual<K> individual)
    {
        try
        {
            return !individual.IsDisposed && !individual.IsStalled;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not tell whether a {Type} is stalled. It will be closed.", typeof(T).Name);
            return false;
        }
    }

    private long PriorityOf(Individual<K> individual)
    {
        try
        {
            return individual.Priority;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not get the priority of a {Type}. It will be the last one to be lent.", typeof(T).Name);
            return long.MaxValue;
        }
    }

    private void TellAvailability(Individual<K> individual, bool isAvailable)
    {
        try
        {
            individual.OnAvailabilityChanged(isAvailable);
        }
        catch (Exception e)
        {
            logger.LogError(e, "A {Type} failed to handle the change of its availability.", typeof(T).Name);
        }
    }

    /// <summary>
    /// Takes the one to be lent first or, to close it, the one that would be lent last. Among equals, always the oldest return.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private bool TryTake([NotNullWhen(true)] out Individual<K>? individual, bool isToClose = false)
    {
        individual = isToClose ? available.MaxBy(PriorityOf) : available.MinBy(PriorityOf);
        if (individual == null) return false;

        available.Remove(individual);
        TellAvailability(individual, false);
        return true;
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private List<Individual<K>> TakeStalled()
    {
        var stalled = available.Where(individual => !IsWorking(individual)).ToList();
        foreach (var individual in stalled)
        {
            available.Remove(individual);
            TellAvailability(individual, false);
        }
        return stalled;
    }

    /// <summary>
    /// Gives the places of the individuals that were closed, but not returned, to others. The pool does it by itself when a request reaches the timeout.
    /// The ones that were garbage collected return themselves, and only give their places after closing.
    /// </summary>
    internal async Task PurgeInUse()
    {
        if (disposed) return;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            _PurgeInUse();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void _PurgeInUse()
    {
        var lost = inUse.Where(e => e.Value.TryGetTarget(out var individual) && individual.IsDisposed).ToList();
        foreach (var (id, reference) in lost)
        {
            inUse.TryRemove(id, out _);
            // It only gives its place after closing.
            if (reference.TryGetTarget(out var individual) && !individual.Closed.IsCompleted) StartClosing(individual);
        }
        Interlocked.Exchange(ref count, inUse.Count + available.Count + creating + closing);
        stats?.UpdateSize(Count);
        if (lost.Count > 0)
        {
            ReportLost(lost.Count);
            PulseAll();
        }
    }

    private void ReportLost(int count)
    {
        stats?.Add(PoolEvent.Purge, count);
        logger.LogWarning("{Count} {Type} were not returned to the pool and will be replaced. Make sure that they are always disposed.", count, typeof(T).Name);
    }

    private void PutInUse(object caller, Individual<K> individual)
    {
        individual.Owner = caller;
        // Allow the individual to be disposed and not returned to the pool.
        inUse[individual.Id] = new WeakReference<Individual<K>>(individual);
        ObserveUsage();
    }

    /// <summary>
    /// Closes the available individuals, and waits for them and for everything that was already being created or closed. 
    /// The ones in use are closed when their owners return them.
    /// Each individual has up to the CloseTimeout to close, and so do the creations to end.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // Without a time limit: the lock is only held to update the state, and never while creating or closing.
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!disposed)
            {
                disposed = true;
                while (TryTake(out var individual)) StartClosing(individual);
                inUse.Clear();
                PulseAll();
                EndIfIdle();
                disposal = Task.Run(EndAsync);
            }
        }
        finally
        {
            _lock.Release();
        }
        // Whoever calls it again also waits.
        await disposal.ConfigureAwait(false);
    }

    private async Task EndAsync()
    {
        shrinkTimer?.Dispose();
        await shrinking.ConfigureAwait(false);

        await idle.Task.WaitAsync(closeTimeout, timeProvider).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!idle.Task.IsCompleted)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            var unfinished = creating;
            isIgnoringCreations = true;
            EndIfIdle();
            _lock.Release();
            if (unfinished > 0) logger.LogWarning("{Count} {Type} were still being created {Timeout} after disposing the pool. They will be closed after that.", unfinished, typeof(T).Name, closeTimeout);
            // Only what is still closing, which has its own limit.
            await idle.Task.ConfigureAwait(false);
        }
        statsLog?.Dispose();
    }

    /// <summary>
    /// Prefer DisposeAsync: this blocks the thread until everything is closed.
    /// </summary>
    public void Dispose()
    {
        // In another thread, to avoid a deadlock if the caller has a synchronization context.
        Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var status = inUse.Count >= MaxSize ? FastHealthStatus.Saturated : FastHealthStatus.Healthy;
            return new FastHealthReport(name, status, $"There are {count} individuals of a maximum of {MaxSize}: {inUse.Count} in use, {available.Count} available, " +
                $"{creating} being created and {closing} being closed.");
        }
        finally
        {
            _lock.Release();
        }
    }
}

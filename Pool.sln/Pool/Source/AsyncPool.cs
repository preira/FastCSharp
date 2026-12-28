using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FastCSharp.Observability;
using Microsoft.Extensions.Logging;

namespace FastCSharp.Pool;

public delegate Task<T> CreateAsync<T>();

public class AsyncPool<T, K>  : IReturnable<K>, IAsyncPool<T>, IDisposable, IAsyncDisposable
where T : Individual<K>, IAsyncDisposable
where K : class, IDisposable
{
    public TimeSpan DefaultTimeout { get; private set;}
    public IPoolStats? Stats { get => stats?.Total; }
    public JsonDocument? FullStatsReport => stats?.ToJson();
     
    public int MinSize { get; private set; }
    public int MaxSize { get; private set;}

    private int count;
    public int Count { get => Volatile.Read(ref count); }

    private CreateAsync<T> IndividualFactoryAsync { get; set; }
    // By order of return. Only accessed with the lock.
    private readonly List<Individual<K>> available;
    private readonly ConcurrentDictionary<int, WeakReference<Individual<K>>> inUse;
    private readonly ILogger logger;
    private readonly string name;

    private bool disposed;
    private readonly PoolStats? stats;
    private readonly PoolStatsLog? statsLog;
    private readonly SemaphoreSlim _lock = new (1, 1);

    /// <summary>
    /// Wakes up the requests that are waiting for an individual, as Monitor.Pulse does, which can't be used with await.
    /// </summary>
    private readonly SemaphoreSlim _signal = new (0);
    /// <summary>How many requests are waiting. Only accessed with the lock.</summary>
    private int waiting = 0;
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
    
    // TODO: change to:
    // - [ ] accept a CancelationToken 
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
            if (log.Enabled) statsLog = new PoolStatsLog(stats, poolConfig?.Name ?? typeof(T).Name, log.Schedule, loggerFactory, timeProvider);
        }
        if (initialize)
        {
            _ = DefferedInitializationAsync(minSize);
        }
    }

    private async Task DefferedInitializationAsync(int minSize)
    {
        List<ConfiguredTaskAwaitable> tasks = new List<ConfiguredTaskAwaitable>(minSize);
        for (int i = 0; i < minSize; i++)
        {
            tasks.Add(
                Task.Run(async () =>
                {
                    await AddIndividualAsync().ConfigureAwait(false);
                }).ConfigureAwait(false)
            );
        }
        foreach (var task in tasks)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Error during pool initialization.");
            }            
        }
    }

    /// <summary>
    /// Adds an individual during the initialization. The pool may be used meanwhile, so it is only needed if the minimum size wasn't reached.
    /// </summary>
    private async Task AddIndividualAsync()
    {
        var individual = await CreateIndividualAsync().ConfigureAwait(false);

        bool isAdded;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            isAdded = !disposed && count < MinSize;
            if (isAdded)
            {
                MakeAvailable(individual);
                Interlocked.Increment(ref count);
                stats?.UpdateSize(Count);
                Pulse();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (!isAdded) await CloseAsync(individual, hasPlace: false).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<T> BorrowAsync(object caller, double timeoutInMilliseconds = -1)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        // -1 signals to use default
        var timeoutSpan = timeoutInMilliseconds > -1 ? TimeSpan.FromMilliseconds(timeoutInMilliseconds) : DefaultTimeout;

        var timeLimit = DateTime.UtcNow.Add(timeoutSpan);
        // Creates an individual for this request, but the first one available will do.
        Creation? creation = null;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            stats?.AddRequest(isHit: available.Count > 0);
            if (available.Count == 0 && count >= MaxSize) stats?.Add(PoolEvent.Wait);

            while (true)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                if (TryTake(out var individual))
                {
                    if (!IsWorking(individual))
                    {
                        // It stopped working while it was available. It gives its place to another one after closing.
                        closing++;
                        _ = CloseAsync(individual, hasPlace: true);
                        continue;
                    }
                    PutInUse(caller, individual);
                    // The next request may also have an individual available.
                    Pulse();
                    return (T)individual;
                }

                if (creation is { IsDone: true })
                {
                    if (creation.Error != null) ExceptionDispatchInfo.Throw(creation.Error);
                    // Another request was faster to get it.
                    creation = null;
                }

                // Unless the ones being created, maybe by requests that were already served, are enough for all the requests.
                if (creation == null && count < MaxSize && creating <= waiting)
                {
                    Interlocked.Increment(ref count);
                    creating++;
                    ObserveUsage();
                    // In another task, which goes on if this request gives up.
                    var started = creation = new();
                    _ = Task.Run(() => CreateReservedAsync(started));
                }

                var remaining = GetRemainingTime(timeLimit);
                if (remaining == TimeSpan.Zero)
                {
                    // The pool may be exhausted by individuals that were lost, instead of being returned.
                    _PurgeInUse();
                    throw TimedOut(timeoutSpan);
                }

                await WaitForPulseAsync(remaining).ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }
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
    /// Creates an individual in a place that was reserved, and makes it available. It doesn't hold the lock while creating, 
    /// so several can be created at the same time. If it fails, the place is given to another request.
    /// </summary>
    private async Task CreateReservedAsync(Creation creation)
    {
        T? individual = null;
        Exception? error = null;
        try
        {
            individual = await CreateIndividualAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // For the request that started it, unless it has already given up. It was logged in any case.
            error = ex;
        }

        bool isAdded;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            creating--;
            isAdded = individual != null && !disposed;
            if (isAdded)
            {
                MakeAvailable(individual!);
                stats?.UpdateSize(Count);
            }
            else
            {
                Interlocked.Decrement(ref count);
            }
            creation.Error = error;
            creation.IsDone = true;
            // The request that started it must know, even if another one gets the individual.
            PulseAll();
        }
        finally
        {
            _lock.Release();
        }

        if (!isAdded && individual != null) await CloseAsync(individual, hasPlace: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases the lock and sleeps until there is a change in the pool or the time runs out. Then, gets the lock back.
    /// The caller must check the pool again: another request may have been faster.
    /// </summary>
    private async Task WaitForPulseAsync(TimeSpan timeout)
    {
        waiting++;
        _lock.Release();
        await _signal.WaitAsync(timeout).ConfigureAwait(false);
        await _lock.WaitAsync().ConfigureAwait(false);
        waiting--;
    }

    /// <summary>
    /// Wakes up one of the waiting requests.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void Pulse()
    {
        // Signals aren't kept for later: with no one waiting, there is no one to wake up.
        if (_signal.CurrentCount < waiting) _signal.Release();
    }

    /// <summary>
    /// Wakes up all the waiting requests.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private void PulseAll()
    {
        var asleep = waiting - _signal.CurrentCount;
        if (asleep > 0) _signal.Release(asleep);
    }

    /// <summary>
    /// Calculates the remaining time until the time limit is reached.
    /// If the remaining time is negative, it returns TimeSpan.Zero.
    /// </summary>
    /// <param name="timeLimit"></param>
    /// <returns></returns>
    private static TimeSpan GetRemainingTime(DateTime timeLimit)
    {
        TimeSpan remaining = timeLimit - DateTime.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private TimeoutException TimedOut(TimeSpan timeout)
    {
        stats?.Add(PoolEvent.Timeout);
        return new TimeoutException($"Could not get a {typeof(T)} from the pool within the {timeout.TotalMilliseconds} ms timeout.");
    }

    public async Task<bool> ReturnAsync(Individual<K> individual)
    {
        bool isFromPool, isKept;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Otherwise it isn't from this pool anymore, and is closed without updating the counters.
            isFromPool = !disposed && inUse.Remove(individual.Id, out _);
            // It was already returned: it may be available, or closing.
            if (!isFromPool && !disposed && !individual.IsLost) return true;
            // From now on, whoever returned it can't use it.
            individual.Owner = null;

            // To reduce the pool is up to the strategy: closing here would mean to create it again in the next request.
            isKept = isFromPool && !individual.IsLost && IsWorking(individual);
            if (isKept)
            {
                MakeAvailable(individual);
                stats?.Add(PoolEvent.Return);
                Pulse();
            }
            else if (isFromPool)
            {
                closing++;
                if (individual.IsLost) ReportLost(1);
            }
        }
        finally
        {
            _lock.Release();
        }

        if (!isKept) await CloseAsync(individual, isFromPool).ConfigureAwait(false);
        return isKept;
    }

    /// <summary>
    /// Closes an individual, which was already removed from the pool. If it has a place, it is only given to another one after closing. 
    /// But there is a limit: if closing hangs, the pool must not run out of places.
    /// </summary>
    /// <returns>False if it didn't close within the limit.</returns>
    private async Task<bool> CloseAsync(Individual<K> individual, bool hasPlace)
    {
        // In another task, since disposing may block.
        var close = Task.Run(async () => await individual.DisposeValueAsync().ConfigureAwait(false));
        await close.WaitAsync(closeTimeout, timeProvider).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var isClosed = close.IsCompleted;
        if (!isClosed)
        {
            logger.LogWarning("A {Type} did not close in {Timeout}. It may still be using resources.", typeof(T).Name, closeTimeout);
            // If it fails later, no one else will observe the error.
            _ = close.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        else if (close.IsFaulted)
        {
            logger.LogWarning(close.Exception, "Error closing a {Type}.", typeof(T).Name);
        }
        if (!hasPlace) return isClosed;

        await _lock.WaitAsync().ConfigureAwait(false);
        closing--;
        Interlocked.Decrement(ref count);
        stats?.UpdateSize(Count);
        stats?.Add(PoolEvent.Disposed);
        // There is room, which a request that is already creating doesn't use.
        PulseAll();
        _lock.Release();
        return isClosed;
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
        shrinkTimer ??= timeProvider.CreateTimer(_ => shrinking = ShrinkAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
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
        await Task.WhenAll(stalled.Select(individual => CloseAsync(individual, hasPlace: true))).ConfigureAwait(false);

        for (var isClosed = true; isClosed && excess > 0; excess--)
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            Individual<K>? individual = null;
            if (!disposed && count - closing > MinSize && TryTake(out individual)) closing++;
            _lock.Release();

            if (individual == null) break;
            isClosed = await CloseAsync(individual, hasPlace: true).ConfigureAwait(false);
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
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    private bool TryTake([NotNullWhen(true)] out Individual<K>? individual)
    {
        // The first one with the lowest value.
        individual = available.MinBy(PriorityOf);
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
    /// Removes all individuals that are not in use from the inUse list.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    public async Task PurgeInUse()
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

    private void _PurgeInUse()
    {
        var lost = inUse.Where(e => !e.Value.TryGetTarget(out var individual) || individual.IsDisposed).ToList();
        lost.ForEach(e => inUse.TryRemove(e.Key, out _));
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
        stats?.Add(PoolEvent.Purge);
        logger.LogWarning("{Count} {Type} were not returned to the pool and will be replaced. Make sure that they are always disposed.", count, typeof(T).Name);
    }

    private void PutInUse(object caller, Individual<K> individual)
    {
        individual.Owner = caller;
        // Allow the individual to be disposed and not returned to the pool.
        inUse[individual.Id] = new WeakReference<Individual<K>>(individual);
        ObserveUsage();
    }

    private async Task<T> CreateIndividualAsync()
    {
        try
        {
            var individual = await IndividualFactoryAsync().ConfigureAwait(false);
            individual.Id = Index;
            individual.ReturnAddress = this;
            return individual;
        }
        catch (Exception ex)
        {
            stats?.Add(PoolEvent.Error);
            logger.LogWarning(ex, "The AsyncPool got an Error from IndividualFactoryAsync while attempting to create an individual.");
            throw;
        }
    }

    /// <summary>
    /// Disposes the available individuals and waits for them to close, up to the CloseTimeout. 
    /// The ones in use are disposed when their owners return them.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<Individual<K>> individuals = new();
        // Without a time limit: the lock is only held to update the state, and never while creating or closing.
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            while (TryTake(out var individual)) individuals.Add(individual);
            inUse.Clear();
            PulseAll();
        }
        finally
        {
            _lock.Release();
        }

        shrinkTimer?.Dispose();
        await shrinking.ConfigureAwait(false);
        await Task.WhenAll(individuals.Select(individual => CloseAsync(individual, hasPlace: false))).ConfigureAwait(false);
        statsLog?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Prefer DisposeAsync: this blocks the thread until all the available individuals are closed.
    /// </summary>
    public void Dispose()
    {
        // In another thread, to avoid a deadlock if the caller has a synchronization context.
        Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public Task<IHealthReport> ReportHealthStatusAsync()
    {
        return Task.Run(
            () => {

                int currentlyAvailable = available.Count;
                int currentlyInUse = inUse.Count;
                HealthStatus status = HealthStatus.Healthy;

                if (currentlyInUse >= MaxSize)
                {
                    status = HealthStatus.Saturated;
                }
                return (IHealthReport) new HealthReport(name, status, $"Pool size is {Count} and has {currentlyAvailable} available individuals and can grow by {MaxSize - currentlyInUse} individuals.");
            });
    }
}
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
    private readonly ConcurrentQueue<Individual<K>> available;
    private readonly ConcurrentDictionary<int, WeakReference<Individual<K>>> inUse;
    private readonly ILogger logger;

    private bool disposed;
    private readonly PoolStats? stats;
    private readonly PoolStatsLog? statsLog;
    private readonly SemaphoreSlim _lock = new (1, 1);
    private readonly TimeSpan lockDefaultTimeout = TimeSpan.FromMilliseconds(60000);

    /// <summary>
    /// Wakes up the requests that are waiting for an individual, as Monitor.Pulse does, which can't be used with await.
    /// </summary>
    private readonly SemaphoreSlim _signal = new (0);
    /// <summary>How many requests are waiting. Only accessed with the lock.</summary>
    private int waiting = 0;
    /// <summary>How many individuals, already included in Count, are still being created. Only accessed with the lock.</summary>
    private int creating = 0;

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
        TimeProvider? timeProvider = null)
    {
        logger = loggerFactory.CreateLogger<AsyncPool<T, K>>();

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

        if (registerStats)
        {
            timeProvider ??= TimeProvider.System;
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

        await _lock.WaitAsync().ConfigureAwait(false);
        var isAdded = !disposed && count < MinSize;
        if (isAdded)
        {
            available.Enqueue(individual);
            Interlocked.Increment(ref count);
            stats?.UpdateSize(Count);
            Pulse();
        }
        _lock.Release();

        if (!isAdded) await individual.DisposeValueAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<T> BorrowAsync(object caller, double timeoutInMilliseconds = -1)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        // -1 signals to use default
        var timeoutSpan = timeoutInMilliseconds > -1 ? TimeSpan.FromMilliseconds(timeoutInMilliseconds) : DefaultTimeout;

        return await GetAvailableOrReserveAsync(caller, timeoutSpan).ConfigureAwait(false) 
            // The timeout is for waiting for the others. How long a creation may take is up to who creates.
            ?? await CreateReservedAsync(caller).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until there is an individual available, or room for a new one.
    /// </summary>
    /// <returns>Null if there is room for a new one. The place is reserved and must be filled with CreateReservedAsync.</returns>
    private async Task<T?> GetAvailableOrReserveAsync(object caller, TimeSpan timeout)
    {
        var timeLimit = DateTime.UtcNow.Add(timeout);
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            stats?.AddRequest(isHit: !available.IsEmpty);
            if (available.IsEmpty && count >= MaxSize) stats?.Add(PoolEvent.Wait);

            while (true)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                if (available.TryDequeue(out var individual))
                {
                    PutInUse(caller, individual);
                    // The next request may also have an individual available, or room for a new one.
                    Pulse();
                    return (T)individual;
                }

                if (count < MaxSize)
                {
                    Interlocked.Increment(ref count);
                    creating++;
                    Pulse();
                    return null;
                }

                var remaining = GetRemainingTime(timeLimit);
                if (remaining == TimeSpan.Zero)
                {
                    // The pool may be exhausted by individuals that were lost, instead of being returned.
                    _PurgeInUse();
                    throw TimedOut(timeout);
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
    /// Creates an individual for the caller, in the place that was reserved. It doesn't hold the lock, so several can be created at the same time.
    /// If it fails, the caller gets the error and the place is given to another request.
    /// </summary>
    private async Task<T> CreateReservedAsync(object caller)
    {
        T? individual = null;
        var isInUse = false;
        try
        {
            individual = await CreateIndividualAsync().ConfigureAwait(false);
        }
        finally
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            creating--;
            if (individual != null && !disposed)
            {
                PutInUse(caller, individual);
                stats?.UpdateSize(Count);
                isInUse = true;
            }
            else
            {
                Interlocked.Decrement(ref count);
                Pulse();
            }
            _lock.Release();
        }
        if (isInUse) return individual;

        await individual.DisposeValueAsync().ConfigureAwait(false);
        throw new ObjectDisposedException(GetType().FullName);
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
        if (waiting > 0) _signal.Release(waiting);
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
        if (disposed) return false;
        var isLockAcquired = false;
        try
        {
            isLockAcquired = await _lock.WaitAsync(lockDefaultTimeout);

            var removed = inUse.Remove(individual.Id, out _);
            // If the available count is greater than 80% of the minimum size, we can dispose this individual.
            if (!removed || individual.IsStalled || available.Count > (MinSize * 0.8) && Count > MinSize || Count > MaxSize)
            {
                if (removed)
                {
                    Interlocked.Decrement(ref count);
                }
                // Else it is not in the inUse list, it is not a valid connection and should be terminated without updating counters.
                // In both cases it isn't returned, and disposes its value outside of this lock.

                stats?.UpdateSize(Count);
                stats?.Add(PoolEvent.Disposed);

                // There is room for a new one.
                Pulse();
                return false;
            }

            available.Enqueue(individual);
            stats?.Add(PoolEvent.Return);
            Pulse();

            return true;
        }
        finally
        {
            if (isLockAcquired)
            {
                _lock.Release();
            }
        }
    }

    /// <summary>
    /// Removes all individuals that are not in use from the inUse list.
    /// Calls to this method <b>MUST</b> come with a lock on the pool.
    /// </summary>
    public async Task PurgeInUse()
    {
        if (disposed) return;
        var isLockAcquired = false;
        try
        {
            isLockAcquired = await _lock.WaitAsync(lockDefaultTimeout);
            _PurgeInUse();
        }
        finally
        {
            if (isLockAcquired)
            {
                _lock.Release();
            }
        }
    }

    private void _PurgeInUse()
    {
        var lost = inUse.Where(e => !e.Value.TryGetTarget(out var individual) || individual.IsDisposed).ToList();
        lost.ForEach(e => inUse.TryRemove(e.Key, out _));
        Interlocked.Exchange(ref count, inUse.Count + available.Count + creating);
        stats?.UpdateSize(Count);
        if (lost.Count > 0)
        {
            stats?.Add(PoolEvent.Purge);
            Pulse();
            logger.LogWarning("{Count} {Type} were not returned to the pool and will be replaced. Make sure that they are always disposed.", lost.Count, typeof(T).Name);
        }
    }

    private void PutInUse(object caller, Individual<K> individual)
    {
        individual.Owner = caller;
        // Allow the individual to be disposed and not returned to the pool.
        inUse[individual.Id] = new WeakReference<Individual<K>>(individual);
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
        catch 
        {
            stats?.Add(PoolEvent.Error);
            logger.LogWarning("The AsyncPool got an Error from IndividualFactoryAsync while attempting to create an individual.");
            throw;
        }
    }

    /// <summary>
    /// Disposes the available individuals and waits for them to close. 
    /// The ones in use are disposed when their owners return them.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<Individual<K>> individuals = new();
        var isLockAcquired = await _lock.WaitAsync(lockDefaultTimeout);
        try
        {
            if (disposed) return;
            disposed = true;
            while (available.TryDequeue(out var individual)) individuals.Add(individual);
            inUse.Clear();
            PulseAll();
        }
        finally
        {
            if (isLockAcquired)
            {
                _lock.Release();
            }
        }

        await Task.WhenAll(individuals.Select(async individual =>
        {
            try
            {
                await individual.DisposeValueAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing an individual.");
            }
        }));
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
                string name = GetType().Name;
                HealthStatus status = HealthStatus.Healthy;

                if (currentlyInUse >= MaxSize)
                {
                    status = HealthStatus.Saturated;
                }
                return (IHealthReport) new HealthReport(name, status, $"Pool size is {Count} and has {currentlyAvailable} available individuals and can grow by {MaxSize - currentlyInUse} individuals.");
            });
    }
}
using FastCSharp.Observability;

namespace FastCSharp.Circuit.Breaker;

internal abstract class AbstractBreaker : Breaker, ICircuitBreaker
{
    protected CircuitStatus Status { get; set; }
    protected DateTime lastOpenTimestamp;
    protected DateTime closeTimestamp;
    protected SemaphoreSlim semaphoreSlim = new SemaphoreSlim(1, 1);
    protected AbstractBreaker(BreakerStrategy strategy) : base(strategy)
    {
        Status = CircuitStatus.CLOSED;
    }

    public override bool Open(TimeSpan duration)
    {
        return WithLock(() =>
        {
            var previousStatus = Status;
            lastOpenTimestamp = DateTime.Now;
            closeTimestamp = lastOpenTimestamp + duration;
            Status = CircuitStatus.OPEN;
            return previousStatus != Status;
        });
    }
    public override bool Close() 
    {
        return WithLock(() =>
        {
            var previousStatus = Status;
            Status = CircuitStatus.CLOSED;
            return previousStatus != Status;
        });
    } 

    public override bool Closing()
    {
        var previousStatus = Status;
        Status = CircuitStatus.HALF_CLOSED;
        return previousStatus != Status;
    } 

    public bool IsOpen => IsItStillOpen() && Status == CircuitStatus.OPEN;
    public bool IsClosed => !IsItStillOpen() && Status == CircuitStatus.CLOSED;
    public bool IsHalfclosed => Status == CircuitStatus.HALF_CLOSED;

    bool IsItStillOpen()
    {
        if (Status == CircuitStatus.OPEN && DateTime.Now > closeTimestamp)
        {
            // closing will allow for one attempt to be performed.
            Closing();
            return false;
        }
        return Status == CircuitStatus.OPEN;
    }

    public Func<TResult> Wrap<TResult>(Func<TResult> callback)
    {
        return () =>
        {
            ThrowIfOpen();
            try
            {
                var result = callback();
                Strategy.RegisterSucess();
                return result;
            }
            catch (Exception e)
            {
                RegisterFailure(e);
                throw;
            }
        };
    }

    public Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback)
    {
        return async (input) =>
        {
            ThrowIfOpen();
            try
            {
                var result = await callback(input);
                Strategy.RegisterSucess();
                return result;
            }
            catch (Exception e)
            {
                RegisterFailure(e);
                throw;
            }
        };
    }

    public Func<Task<TResult>> WrapAsync<TResult>(Func<Task<TResult>> callback)
    {
        var wrapped = WrapAsync<TResult, object?>(_ => callback());
        return () => wrapped(null);
    }

    public Func<bool> Wrap(Action callback)
    {
        return Wrap(() =>
        {
            callback();
            return true;
        });
    }

    /// <summary>
    /// What to do with a call made while the circuit is open, before throwing the OpenCircuitException.
    /// </summary>
    protected virtual void OnRejected() { /* fail fast */ }

    private void ThrowIfOpen()
    {
        if (IsOpen)
        {
            OnRejected();
            throw new OpenCircuitException();
        }
    }

    private void RegisterFailure(Exception e)
    {
        if (e is CircuitException)
        {
            Strategy.RegisterFailure();
        }
        else
        {
            Strategy.RegisterUncontrolledFailure();
        }
    }

    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        return await Task.Run(() => 
        {
            var status = IsOpen ? HealthStatus.Unhealthy : HealthStatus.Healthy;
            var report = new HealthReport(GetType().Name, status)
            {
                Description = $"Circuit is {(IsOpen ? "open" : "closed")}"
            };
            return report;
        });
    }

    protected T WithLock<T>(Func<T> action)
    {
        bool isLockAcquired = false;
        try
        {
            isLockAcquired = semaphoreSlim.Wait(TimeSpan.FromMilliseconds(100));
            return action();
        }
        finally
        {
            if (isLockAcquired)
            {
                semaphoreSlim.Release();
            }
        }
    }
}

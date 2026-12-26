using FastCSharp.Observability;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The behaviour shared by all the circuit breakers. Extend it to do something when the circuit changes or a call is rejected.
/// </summary>
public abstract class AbstractBreaker : Breaker, ICircuitBreaker
{
    // Protects the fields below. Never held while calling callbacks or event listeners.
    private readonly object stateLock = new();
    private CircuitStatus status = CircuitStatus.CLOSED;
    private DateTime closeTimestamp;
    private TimeSpan backoff;
    // How many times the circuit opened. Tells which calls started before the last time it did.
    private long openings;
    // The attempt that decides whether a half closed circuit closes or opens again.
    private TaskCompletionSource? probe;
    private DateTime probeDeadline;

    protected AbstractBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    public override bool Open(TimeSpan duration)
    {
        lock (stateLock)
        {
            backoff = duration;
            closeTimestamp = DateTime.UtcNow + duration;
            if (!ChangeStatus(CircuitStatus.OPEN)) return false;
            openings++;
            return true;
        }
    }

    public override bool Close() => ChangeStatus(CircuitStatus.CLOSED);

    public override bool Closing()
    {
        var hasChanged = ChangeStatus(CircuitStatus.HALF_CLOSED);
        if (hasChanged) OnHalfClosed();
        return hasChanged;
    }

    /// <summary>
    /// After the backoff, half closing allows for one attempt to be performed.
    /// </summary>
    protected void HalfCloseIfBackoffIsOver()
    {
        lock (stateLock)
        {
            if (status != CircuitStatus.OPEN || DateTime.UtcNow < closeTimestamp) return;
            status = CircuitStatus.HALF_CLOSED;
        }
        OnHalfClosed();
    }

    /// <summary>
    /// The backoff is over. Called once each time, by the timer or by the call that noticed it.
    /// </summary>
    protected virtual void OnHalfClosed() { /* no one to notify */ }

    private bool ChangeStatus(CircuitStatus newStatus)
    {
        lock (stateLock)
        {
            var hasChanged = status != newStatus;
            status = newStatus;
            return hasChanged;
        }
    }

    public bool IsOpen
    {
        get
        {
            HalfCloseIfBackoffIsOver();
            return Status == CircuitStatus.OPEN;
        }
    }
    public bool IsClosed => !IsOpen && Status == CircuitStatus.CLOSED;
    public bool IsHalfclosed => Status == CircuitStatus.HALF_CLOSED;

    protected CircuitStatus Status { get { lock (stateLock) return status; } }

    protected TimeSpan RemainingBackoff
    {
        get
        {
            lock (stateLock)
            {
                var remaining = closeTimestamp - DateTime.UtcNow;
                return status == CircuitStatus.OPEN && remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    protected void EndBackoff()
    {
        lock (stateLock) closeTimestamp = DateTime.UtcNow;
    }

    public Func<TResult> Wrap<TResult>(Func<TResult> callback)
    {
        return () =>
        {
            var call = Enter() ?? throw Rejected();
            try
            {
                var result = callback();
                Register(call, null);
                return result;
            }
            catch (Exception e) when (!call.IsRegistered)
            {
                Register(call, e);
                throw;
            }
        };
    }

    public Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback)
    {
        return async (input) =>
        {
            var call = await EnterAsync() ?? throw Rejected();
            try
            {
                var result = await callback(input);
                Register(call, null);
                return result;
            }
            catch (Exception e) when (!call.IsRegistered)
            {
                Register(call, e);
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
    /// What to do with a call that isn't allowed, before throwing the OpenCircuitException.
    /// </summary>
    protected virtual void OnRejected() { /* fail fast */ }

    /// <summary>
    /// Returns null if the call isn't allowed.
    /// </summary>
    private protected virtual ValueTask<Call?> EnterAsync() => ValueTask.FromResult(Enter());

    private protected sealed class Call(long openings, TaskCompletionSource? probe)
    {
        public long Openings => openings;
        public TaskCompletionSource? Probe => probe;
        public bool IsRegistered { get; set; }
    }

    private protected Call? Enter()
    {
        if (IsOpen) return null;
        lock (stateLock)
        {
            if (status == CircuitStatus.OPEN) return null;
            if (status == CircuitStatus.CLOSED) return new(openings, null);
            if (IsProbing) return null;

            probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
            probeDeadline = DateTime.UtcNow + backoff;
            return new(openings, probe);
        }
    }

    // A probe that never ends must not block the circuit forever: after another backoff, a new one is allowed.
    private bool IsProbing => status == CircuitStatus.HALF_CLOSED && probe?.Task.IsCompleted == false && DateTime.UtcNow < probeDeadline;

    /// <summary>
    /// Waits for the current attempt to close a half closed circuit.
    /// </summary>
    /// <returns>False if there is none.</returns>
    private protected async Task<bool> WaitForProbeAsync()
    {
        Task current;
        TimeSpan limit;
        lock (stateLock)
        {
            if (!IsProbing) return false;
            current = probe!.Task;
            limit = probeDeadline - DateTime.UtcNow;
        }
        await Task.WhenAny(current, Delay(limit));
        return true;
    }

    // Rounded up, since a delay is truncated at milliseconds and would end too soon.
    private protected static Task Delay(TimeSpan interval, CancellationToken cancellationToken = default) => 
        Task.Delay((int)Math.Clamp(Math.Ceiling(interval.TotalMilliseconds), 0, int.MaxValue), cancellationToken);

    private OpenCircuitException Rejected()
    {
        OnRejected();
        return new OpenCircuitException();
    }

    private void Register(Call call, Exception? failure)
    {
        call.IsRegistered = true;
        try
        {
            // The circuit opened after this call started, so its result says nothing about the current state of the resource.
            bool isOutdated;
            lock (stateLock) isOutdated = call.Openings != openings;
            if (isOutdated) return;

            if (failure == null) Strategy.RegisterSucess();
            else if (failure is CircuitException) Strategy.RegisterFailure();
            else Strategy.RegisterUncontrolledFailure();
        }
        finally
        {
            call.Probe?.TrySetResult();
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
}

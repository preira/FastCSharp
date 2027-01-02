using FastCSharp.Exceptions;
using FastCSharp.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The behaviour shared by all the circuit breakers. Extend it to do something when the circuit changes or a call is rejected.
/// </summary>
public abstract class AbstractBreaker : Breaker, ICircuitBreaker
{
    // Protects the fields below, and the strategy. Never held while calling callbacks or event listeners.
    private readonly object stateLock = new();
    // What is to be done about each change, by order.
    private readonly Queue<(CircuitStatus Status, Func<Task> Handle)> changes = new();
    private bool isNotifying;
    // The strategy is being called, with the lock.
    private bool isRegistering;
    private CircuitStatus status = CircuitStatus.CLOSED;
    private TimeSpan backoffEnd;
    private TimeSpan backoff;
    // When it first opened since it was last closed. Null if it is closed.
    private (DateTime Time, TimeSpan Elapsed)? openSince;
    // How many times the circuit opened. Tells which calls started before the last time it did.
    private long openings;
    // The attempt that decides whether a half closed circuit closes or opens again.
    private TaskCompletionSource? probe;
    private TimeSpan probeDeadline;
    // The call in progress where this code is running, if any.
    private readonly AsyncLocal<Call?> callInProgress = new();

    /// <summary>Creates a closed circuit.</summary>
    /// <param name="strategy">Decides when to open and close the circuit. Each circuit breaker must have its own.</param>
    protected AbstractBreaker(BreakerStrategy strategy) : base(strategy)
    {
    }

    /// <summary>Where the changes of the circuit are written.</summary>
    protected internal ILogger Logger { get; internal set; } = NullLogger.Instance;

    /// <summary>
    /// The configuration section of this circuit breaker, which tells it apart from the others in the logs and in the health report.
    /// </summary>
    protected internal string Name { get => name ?? GetType().Name; internal set => name = value; }
    private string? name;

    internal bool CountCancellations { get; set; }

    internal TimeProvider Time { get; set; } = TimeProvider.System;

    // Only moves forward, at a constant pace. The time of day doesn't: when the clock is corrected, a backoff could last for hours, or end at once.
    private TimeSpan Elapsed => Time.GetElapsedTime(0);

    /// <inheritdoc/>
    public override bool Open(TimeSpan duration)
    {
        lock (stateLock)
        {
            backoff = duration;
            backoffEnd = Elapsed + duration;
            if (!ChangeStatus(CircuitStatus.OPEN)) return false;
            openings++;
        }
        Notify();
        return true;
    }

    /// <inheritdoc/>
    public override bool Close()
    {
        var hasChanged = ChangeStatus(CircuitStatus.CLOSED);
        Notify();
        return hasChanged;
    }

    /// <inheritdoc/>
    public override bool Closing()
    {
        var hasChanged = ChangeStatus(CircuitStatus.HALF_CLOSED);
        Notify();
        return hasChanged;
    }

    /// <summary>
    /// After the backoff, half closing allows for one attempt to be performed.
    /// </summary>
    protected void HalfCloseIfBackoffIsOver()
    {
        lock (stateLock)
        {
            if (status != CircuitStatus.OPEN || Elapsed < backoffEnd) return;
            ChangeStatus(CircuitStatus.HALF_CLOSED);
        }
        Notify();
    }

    /// <summary>
    /// The circuit opened, or opened again. Called once each time. The next change is only handled after the task ends.
    /// </summary>
    protected virtual Task OnOpenedAsync(CircuitOpened opened) => Task.CompletedTask;

    /// <summary>
    /// The backoff is over. Called once each time, whether it was noticed by the timer or by a call. 
    /// The next change is only handled after the task ends.
    /// </summary>
    protected virtual Task OnHalfClosedAsync() => Task.CompletedTask;

    /// <summary>
    /// The resource is back. Called once each time, after being open. The next change is only handled after the task ends.
    /// </summary>
    protected virtual Task OnClosedAsync(CircuitClosed closed) => Task.CompletedTask;

    /// <summary>
    /// Starts notifying the changes, unless someone already is. Does nothing when it is the strategy that changes the circuit, 
    /// since the lock must be released first.
    /// </summary>
    private void Notify()
    {
        lock (stateLock)
        {
            if (isRegistering || isNotifying || changes.Count == 0) return;
            isNotifying = true;
        }
        _ = NotifyAsync();
    }

    // One at a time, so that they are always handled by order.
    private async Task NotifyAsync()
    {
        while (true)
        {
            (CircuitStatus Status, Func<Task> Handle) change;
            lock (stateLock)
            {
                if (!changes.TryDequeue(out change))
                {
                    isNotifying = false;
                    return;
                }
            }
            try
            {
                await change.Handle().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Failed to handle the change of the circuit {CircuitBreaker} to {Status}.", Name, change.Status);
            }
        }
    }

    private bool ChangeStatus(CircuitStatus newStatus)
    {
        lock (stateLock)
        {
            var hasChanged = status != newStatus;
            status = newStatus;
            if (hasChanged && NewHandler(newStatus) is { } handle) changes.Enqueue((newStatus, handle));
            return hasChanged;
        }
    }

    // With the lock, since it may have changed again when the handler is called.
    private Func<Task>? NewHandler(CircuitStatus newStatus)
    {
        var now = (Time: Time.GetUtcNow().UtcDateTime, Elapsed);
        switch (newStatus)
        {
            case CircuitStatus.OPEN:
                var opened = new CircuitOpened(Name, openSince != null, (openSince ?? now).Time, backoff);
                openSince ??= now;
                return () => HandleOpenedAsync(opened);
            case CircuitStatus.CLOSED when openSince is { } since:
                openSince = null;
                return () => HandleClosedAsync(new CircuitClosed(Name, since.Time, now.Elapsed - since.Elapsed));
            case CircuitStatus.HALF_CLOSED:
                return OnHalfClosedAsync;
            default:
                // It was never open.
                return null;
        }
    }

    private Task HandleOpenedAsync(CircuitOpened opened)
    {
        if (opened.IsReopening)
        {
            Logger.LogWarning("The circuit {CircuitBreaker} is still open, since {Since:u}. The resource will be tested again in {Backoff}.", opened.CircuitBreaker, opened.Since, opened.Backoff);
        }
        else
        {
            Logger.LogWarning("The circuit {CircuitBreaker} opened. The resource will be tested in {Backoff}.", opened.CircuitBreaker, opened.Backoff);
        }
        return OnOpenedAsync(opened);
    }

    private Task HandleClosedAsync(CircuitClosed closed)
    {
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("The circuit {CircuitBreaker} closed: the resource is back after {Duration}.", closed.CircuitBreaker, closed.Duration);
        }
        return OnClosedAsync(closed);
    }

    /// <inheritdoc/>
    public bool IsOpen
    {
        get
        {
            HalfCloseIfBackoffIsOver();
            return Status == CircuitStatus.OPEN;
        }
    }
    /// <summary>Whether the calls are being executed normally.</summary>
    public bool IsClosed => !IsOpen && Status == CircuitStatus.CLOSED;
    /// <summary>Whether the backoff is over and the resource is waiting to be tested, or being tested.</summary>
    public bool IsHalfclosed => Status == CircuitStatus.HALF_CLOSED;

    /// <summary>The current status. Unlike IsOpen, reading it doesn't check whether the backoff is over.</summary>
    protected CircuitStatus Status { get { lock (stateLock) return status; } }

    /// <summary>How long until the resource may be tested. Zero if the circuit isn't open.</summary>
    protected TimeSpan RemainingBackoff
    {
        get
        {
            lock (stateLock)
            {
                var remaining = backoffEnd - Elapsed;
                return status == CircuitStatus.OPEN && remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    /// <summary>Ends the backoff now. The circuit only changes when that is noticed: see HalfCloseIfBackoffIsOver.</summary>
    protected void EndBackoff()
    {
        lock (stateLock) backoffEnd = Elapsed;
    }

    private OpenCircuitException NewOpenCircuitException() =>
        new($"The circuit '{Name}' is open.") { RetryAfter = RemainingBackoff };

    /// <inheritdoc/>
    public Func<TResult> Wrap<TResult>(Func<TResult> callback)
    {
        return () =>
        {
            var outer = callInProgress.Value;
            var call = EnterInside(outer) ?? TryEnter();
            if (call == null)
            {
                OnRejected();
                throw NewOpenCircuitException();
            }
            try
            {
                callInProgress.Value = call;
                var result = callback();
                if (call.IsToRegister) Register(call, null);
                return result;
            }
            catch (Exception e) when (call.IsToRegister)
            {
                Register(call, e);
                throw;
            }
            finally
            {
                callInProgress.Value = outer;
            }
        };
    }

    /// <inheritdoc/>
    public Func<bool> Wrap(Action callback)
    {
        return Wrap(() =>
        {
            callback();
            return true;
        });
    }

    /// <inheritdoc/>
    public Func<TInput, Task<TResult>> WrapAsync<TResult, TInput>(Func<TInput, Task<TResult>> callback)
    {
        return async (input) =>
        {
            var call = EnterInside(callInProgress.Value) ?? await EnterAsync();
            if (call == null)
            {
                await OnRejectedAsync();
                throw NewOpenCircuitException();
            }
            try
            {
                // Only for what is called from here: it ends with this method.
                callInProgress.Value = call;
                var result = await callback(input);
                if (call.IsToRegister) Register(call, null);
                return result;
            }
            catch (Exception e) when (call.IsToRegister)
            {
                Register(call, e);
                throw;
            }
        };
    }

    /// <inheritdoc/>
    public Func<Task<TResult>> WrapAsync<TResult>(Func<Task<TResult>> callback)
    {
        var wrapped = WrapAsync<TResult, object?>(_ => callback());
        return () => wrapped(null);
    }

    /// <summary>
    /// What to do with a call that isn't allowed, before throwing the OpenCircuitException.
    /// </summary>
    protected virtual void OnRejected() { /* fail fast */ }

    /// <summary>
    /// The same for asynchronous calls. Override it as well if OnRejected waits, so that it doesn't block a thread.
    /// </summary>
    protected virtual Task OnRejectedAsync()
    {
        OnRejected();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns null if the call isn't allowed.
    /// </summary>
    private protected virtual ValueTask<Call?> EnterAsync() => ValueTask.FromResult(TryEnter());

    private protected sealed class Call(long openings, TaskCompletionSource? probe)
    {
        public long Openings => openings;
        public TaskCompletionSource? Probe => probe;
        public bool IsRegistered { get; set; }

        private int replaced;
        /// <summary>
        /// Lets another call, made inside this one, tell the result instead. Only the first one may.
        /// </summary>
        public bool TryReplace() => !IsRegistered && Interlocked.Exchange(ref replaced, 1) == 0;
        public bool IsToRegister => !IsRegistered && Volatile.Read(ref replaced) == 0;
    }

    /// <summary>
    /// The same circuit may be wrapped twice, such as in the configuration of a queue and in the callback. It is a single call, 
    /// and the inner one, which is closer to the resource, tells the result. Otherwise, the test of a half closed circuit 
    /// would reject itself, and the circuit would never close.
    /// </summary>
    private static Call? EnterInside(Call? outer) => outer?.TryReplace() == true ? new(outer.Openings, outer.Probe) : null;

    /// <summary>
    /// Never waits. Returns null if the call isn't allowed.
    /// </summary>
    private protected Call? TryEnter()
    {
        if (IsOpen) return null;
        lock (stateLock)
        {
            if (status == CircuitStatus.OPEN) return null;
            if (status == CircuitStatus.CLOSED) return new(openings, null);
            if (IsProbing) return null;

            probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
            probeDeadline = Elapsed + backoff;
            return new(openings, probe);
        }
    }

    // A probe that never ends must not block the circuit forever: after another backoff, a new one is allowed.
    private bool IsProbing => status == CircuitStatus.HALF_CLOSED && probe?.Task.IsCompleted == false && Elapsed < probeDeadline;

    /// <summary>
    /// While a half closed circuit is being tested, waits for the result instead of failing.
    /// </summary>
    private protected async ValueTask<Call?> EnterAfterProbeAsync()
    {
        Call? call;
        while ((call = TryEnter()) == null && await WaitForProbeAsync()) { /* try again */ }
        return call;
    }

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
            limit = probeDeadline - Elapsed;
        }
        await Task.WhenAny(current, Delay(limit));
        return true;
    }

    // Rounded up, since a delay is truncated at milliseconds and would end too soon.
    private protected Task Delay(TimeSpan interval, CancellationToken cancellationToken = default) => 
        Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(interval.TotalMilliseconds), 0, int.MaxValue)), Time, cancellationToken);

    private void Register(Call call, Exception? failure)
    {
        call.IsRegistered = true;
        try
        {
            // With the lock until the state changes. Otherwise, the circuit could open meanwhile and an old success would close it.
            lock (stateLock)
            {
                // The circuit opened after this call started, so its result says nothing about the current state of the resource.
                if (call.Openings != openings) return;
                // It took too long and was replaced by another probe, which is the one that decides.
                if (call.Probe != null && call.Probe != probe) return;
                // Whoever made the call gave up, or the input is to blame, which says nothing about the resource. 
                // If it was the test, the next call is another one.
                if ((!CountCancellations && IsCancellation(failure)) || failure is InvalidMessageException) return;

                isRegistering = true;
                try
                {
                    if (failure == null) Strategy.RegisterSucess();
                    else if (failure is CircuitException) Strategy.RegisterFailure();
                    else Strategy.RegisterUncontrolledFailure();

                    // The test failed, even if it isn't enough for the strategy to open the circuit.
                    if (failure != null && call.Probe != null && status == CircuitStatus.HALF_CLOSED) Open(backoff);
                }
                finally
                {
                    isRegistering = false;
                }
            }
        }
        finally
        {
            call.Probe?.TrySetResult();
            Notify();
        }
    }

    // HttpClient also throws a cancellation when it times out, but with a TimeoutException inside.
    private static bool IsCancellation(Exception? failure) => 
        failure is OperationCanceledException && failure.InnerException is not TimeoutException;

    /// <inheritdoc/>
    public async Task<IHealthReport> ReportHealthStatusAsync()
    {
        return await Task.Run(() => 
        {
            HalfCloseIfBackoffIsOver();
            // Read once: it may change meanwhile.
            var (health, state) = Status switch
            {
                CircuitStatus.OPEN => (FastHealthStatus.Unhealthy, "open"),
                CircuitStatus.HALF_CLOSED => (FastHealthStatus.Degraded, "half closed"),
                _ => (FastHealthStatus.Healthy, "closed")
            };
            return new FastHealthReport(Name, health) { Description = $"Circuit is {state}" };
        });
    }
}

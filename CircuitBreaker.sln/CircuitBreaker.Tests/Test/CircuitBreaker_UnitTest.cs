using FastCSharp.Exceptions;
using FastCSharp.Observability;
using Xunit;
using FastCSharp.Circuit.Breaker;
using System.Text.Json;

namespace Circuit_Breaker.Tests;

internal static class Util
{
    static TimeSpan increment = new TimeSpan(1000); // 1000 x 100 nano = 100 micro 
    public readonly static TimeSpan _millisec_backoff = TimeSpan.FromMilliseconds(5);
    public readonly static TimeSpan _10_sec_backoff = TimeSpan.FromSeconds(10);
    public readonly static TimeSpan _half_sec_backoff = TimeSpan.FromMilliseconds(500);
    public readonly static TimeSpan _1_sec_backoff = TimeSpan.FromSeconds(1);
    public readonly static TimeSpan _1_day_backoff = TimeSpan.FromDays(10);
    public static bool ExecuteThrowNotImplementedException(AbstractBreaker circuit, bool Success)
    {
        var wrappedFunction = circuit.Wrap(
            () =>
            {
                Success = true;
                throw new NotImplementedException();
            });
        Assert.Throws<NotImplementedException>(() => wrappedFunction());
        return Success;
    }

    public static bool ExecuteThrowingCircuitException(AbstractBreaker circuit, bool Success)
    {
        var wrappedFunction = circuit.Wrap(
            () =>
            {
                Success = true;
                throw new CircuitException("Test Exception");
            });
        Assert.Throws<CircuitException>(() => wrappedFunction());
        return Success;
    }
}

/// <summary>
/// The time of day and the elapsed time change separately, as when the clock of the machine is corrected.
/// </summary>
internal sealed class CorrectedClock : TimeProvider
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public TimeSpan Elapsed { get; set; }
    public TimeSpan Correction { get; set; }
    public override DateTimeOffset GetUtcNow() => Start + Elapsed + Correction;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Elapsed.Ticks;
}

/// <summary>
/// The same circuit wraps the same code twice, such as in the configuration of a queue and in the callback.
/// </summary>
public class WrappedTwice_UnitTest
{
    private const int Threshold = 5;
    private readonly CorrectedClock clock = new();

    private AbstractBreaker New(string type)
    {
        var strategy = new FailuresThresholdBreakerStrategy(Threshold, new FixedBackoff(TimeSpan.FromSeconds(5)));
        return type switch
        {
            nameof(CircuitBreaker) => new CircuitBreaker(strategy) { Time = clock },
            nameof(BlockingCircuitBreaker) => new BlockingCircuitBreaker(strategy) { Time = clock },
            _ => new EventDrivenCircuitBreaker(strategy) { Time = clock }
        };
    }

    [Theory]
    [InlineData(nameof(CircuitBreaker))]
    [InlineData(nameof(BlockingCircuitBreaker))]
    [InlineData(nameof(EventDrivenCircuitBreaker))]
    public async Task EachCallCountsOnceAndTheCircuitCloses(string type)
    {
        foreach (var isAsync in new[] { true, false })
        {
            clock.Elapsed = TimeSpan.Zero;
            var circuit = New(type);
            var isDown = true;
            bool Callback() => isDown ? throw new CircuitException("down") : true;
            var sync = circuit.Wrap(circuit.Wrap(circuit.Wrap(Callback)));
            var call = isAsync ? circuit.WrapAsync(circuit.WrapAsync(circuit.WrapAsync(() => Task.FromResult(Callback())))) : () => Task.Run(sync);

            for (var i = 0; i < Threshold; i++) await Assert.ThrowsAsync<CircuitException>(call);
            Assert.False(circuit.IsOpen);
            await Assert.ThrowsAsync<CircuitException>(call);
            Assert.True(circuit.IsOpen);

            isDown = false;
            clock.Elapsed = TimeSpan.FromSeconds(6);
            Assert.True(await call().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(circuit.IsClosed);
        }
    }

    [Fact]
    public async Task TheInnerCallTellsTheResult()
    {
        var circuit = New(nameof(CircuitBreaker));
        var request = circuit.WrapAsync<bool>(() => throw new CircuitException("down"));
        // The callback hides the failure.
        var call = circuit.WrapAsync(async () =>
        {
            try { return await request(); }
            catch (CircuitException) { return false; }
        });
        for (var i = 0; i <= Threshold; i++) Assert.False(await call());
        Assert.True(circuit.IsOpen);
    }

    [Fact]
    public async Task OtherInnerCallsCountAsUsual()
    {
        var circuit = New(nameof(CircuitBreaker));
        var request = circuit.WrapAsync<bool>(() => throw new CircuitException("down"));
        var call = circuit.WrapAsync(async () =>
        {
            for (var i = 0; i <= Threshold; i++) await Assert.ThrowsAsync<CircuitException>(request);
            return true;
        });
        Assert.True(await call());
        Assert.True(circuit.IsOpen);
    }

    [Fact]
    public async Task WhatOutlivesTheCallIsAnotherCall()
    {
        var circuit = New(nameof(CircuitBreaker));
        var request = circuit.WrapAsync(() => Task.FromResult(true));
        var isOver = new TaskCompletionSource();
        Task<bool>? later = null;
        await circuit.WrapAsync(() =>
        {
            later = Task.Run(async () => { await isOver.Task; return await request(); });
            return Task.FromResult(true);
        })();
        circuit.Open(TimeSpan.FromSeconds(5));
        isOver.SetResult();
        await Assert.ThrowsAsync<OpenCircuitException>(() => later!);
    }
}

public class CircuitBreaker_UnitTest
{
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task CorrectingTheClockOfTheMachineDoesNotChangeTheBackoff(int hours)
    {
        var clock = new CorrectedClock();
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(TimeSpan.FromSeconds(5)))) { Time = clock };
        var closed = new TaskCompletionSource<CircuitClosed>();
        circuit.OnClose += change => { closed.SetResult(change); return Task.CompletedTask; };
        Util.ExecuteThrowingCircuitException(circuit, false);

        clock.Correction = TimeSpan.FromHours(hours);
        clock.Elapsed = TimeSpan.FromSeconds(4);
        Assert.True(circuit.IsOpen);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => true)()).RetryAfter);

        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.False(circuit.IsOpen);
        Assert.True(circuit.Wrap(() => true)());
        Assert.Equal(TimeSpan.FromSeconds(5), (await closed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Duration);
    }

    [Fact]
    public void CreateNonNullCircuit()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        circuit.Wrap(() => { /*no need to implement*/ });
        Assert.NotNull(circuit);
    }

    [Fact]
    public void IsHalfClosed_Coverage()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        Assert.NotNull(circuit);
        Assert.False(circuit.IsHalfclosed);
        circuit.Closing();
        Assert.True(circuit.IsHalfclosed);
        circuit.Open(Util._millisec_backoff);
        Assert.False(circuit.IsHalfclosed);
    }

    [Fact]
    public void SuccessfulExecutionCircuit()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();

        Assert.True(result);
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public async Task SuccessfulExecutionCircuitParameterlessAsync()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var Success = false;

        var wrappedFunction = circuit.WrapAsync(async () => { Success = true; await Task.Yield(); return true; });
        var result = await wrappedFunction();

        Assert.True(result);
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public async Task SuccessfulExecutionCircuitAsync()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var Success = false;
        var wrappedFunction = circuit.WrapAsync<bool, object>(async (obj) => { Success = true; await Task.Yield(); return true; });
        var result = await wrappedFunction(new object());

        Assert.True(result);
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void ControlledFailureExecutionCircuit()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void UnControlledFailureExecutionCircuit()
    {
        TimeSpan timeout = new TimeSpan(0, 0, 10);
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout), true)
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be Open.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void UnControlledFailureExecutionCircuitWithByPass()
    {
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        for (var i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public async Task ControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => Success = false)());
        Assert.True(Success, "Function executed and shouldn't!");
        await Task.Delay(timeout + timeout);

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute after timeout!");
    }

    [Fact]
    public async Task UnControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        var circuit =
            new CircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => Success = false)());
        Assert.True(Success, "Function executed and shouldn't!");

        await Task.Delay(timeout + timeout);

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute after timeout!");
    }
}

public class BlockingCircuitBreaker_Tests
{
    /// <summary>
    /// The delays end, but a backoff never does. So a slow machine doesn't let another test of the circuit start.
    /// </summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    private static (BlockingCircuitBreaker, Func<Task<bool>>) HalfClosed(TimeSpan backoff, Func<Task<bool>> callback, TimeProvider? clock = null)
    {
        var circuit = new BlockingCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(backoff))) { Time = clock ?? TimeProvider.System };
        circuit.Open(TimeSpan.FromDays(1));
        circuit.Closing();
        return (circuit, circuit.WrapAsync(callback));
    }

    [Fact]
    public async Task AsyncCallWaitsForTheBackoffWithoutBlockingTheThread()
    {
        var backoff = TimeSpan.FromMilliseconds(500);
        var circuit = new BlockingCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(backoff)));
        var isExecuted = false;
        var wrapped = circuit.WrapAsync(() => { isExecuted = true; return Task.FromResult(true); });
        circuit.Open(backoff);

        var call = wrapped();

        Assert.False(call.IsCompleted);
        await Assert.ThrowsAsync<OpenCircuitException>(() => call);
        Assert.False(isExecuted);
    }

    [Fact]
    public async Task AsyncCallsWaitForTheTestAndProceedIfItSucceeds()
    {
        var test = new TaskCompletionSource<bool>();
        var (circuit, wrapped) = HalfClosed(TimeSpan.FromDays(1), () => test.Task);

        var first = wrapped();
        var second = wrapped();
        Assert.False(second.IsCompleted);
        test.SetResult(true);

        Assert.True(await first);
        Assert.True(await second);
        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public async Task AsyncCallsWaitForTheTestAndFailAfterTheNextBackoffIfItFails()
    {
        var test = new TaskCompletionSource<bool>();
        var executed = 0;
        var (_, wrapped) = HalfClosed(TimeSpan.FromMilliseconds(100), () => { executed++; return test.Task; }, new StoppedClock());

        var first = wrapped();
        var second = wrapped();
        Assert.False(second.IsCompleted);
        test.SetException(new CircuitException("Test Exception"));

        await Assert.ThrowsAsync<CircuitException>(() => first);
        await Assert.ThrowsAsync<OpenCircuitException>(() => second);
        Assert.Equal(1, executed);
    }


    static TimeSpan increment = new TimeSpan(1000); // 1000 x 100 nano = 100 micro
    [Fact]
    public void CreateNonNullCircuit()
    {
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        circuit.Wrap(() => { /*no need to implement*/ });
        Assert.NotNull(circuit);
    }

    [Fact]
    public void SuccessfulExecutionCircuit()
    {
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void ControlledFailureExecutionCircuit()
    {
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void UnControlledFailureExecutionCircuit()
    {
        TimeSpan timeout = new TimeSpan(0, 0, 10);
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout), true)
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be Open.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void UnControlledFailureExecutionCircuitWithByPass()
    {
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public async Task ControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        DateTime startTime = DateTime.Now;
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        await Task.Delay(timeout + timeout);

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);

        TimeSpan elapsedTime = DateTime.Now - startTime;
        Assert.True(elapsedTime > timeout, $"Elapsed Time {elapsedTime} > backoff {timeout}");
        Assert.True(Success, "Function didn't execute after timeout!");
    }

    [Fact]
    public async Task UnControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        DateTime startTime = DateTime.Now;
        var circuit =
            new BlockingCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (var i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => Success = true)());

        await Task.Delay(timeout + timeout);
        TimeSpan elapsedTime = DateTime.Now - startTime;
        Assert.True(elapsedTime > timeout, $"Elapsed Time {elapsedTime} > backoff {timeout}");

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute after timeout!");
    }
}


public class EventDrivenCircuitBreaker_UnitTest
{
    [Fact]
    public void CreateNonNullCircuit()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var wrappedFunction = circuit.Wrap(() => { /*no need to implement*/ });
        var result = wrappedFunction();
        Assert.True(result, "Circuit function should return true.");
        Assert.NotNull(circuit);
    }

    [Fact]
    public void IsHalfClosed_Coverage()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        Assert.NotNull(circuit);
        Assert.False(circuit.IsHalfclosed);
        circuit.Closing();
        Assert.True(circuit.IsHalfclosed);
        circuit.Open(Util._millisec_backoff);
        Assert.False(circuit.IsHalfclosed);
    }

    [Fact]
    public void Circuit_OnClose()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var closing = false;
        circuit.OnReset += (sender) => { closing = true; return Task.CompletedTask; };
        Assert.False(closing);
        circuit.Closing();
        Assert.True(closing);
    }

    [Fact]
    public void CircuitOnClose_MultipleListenners()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        bool[] closed = { false, false, false };
        for (int i = 0; i < closed.Length; i++)
        {
            int index = i;
            circuit.OnReset += (sender) => { closed[index] = true; return Task.CompletedTask; };
            Assert.False(closed[index]);
        }
        circuit.Closing();
        Array.ForEach(closed, elem => Assert.True(elem));
    }

    [Fact]
    public void Circuit_OnOpen()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var opened = false;
        circuit.OnOpen += (sender) => { opened = true; return Task.CompletedTask; };
        Assert.False(opened);
        Assert.False(circuit.IsOpen);
        circuit.Open(Util._millisec_backoff);
        Assert.True(opened);
    }

    [Fact]
    public async Task AttemptRecovery_Test()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var opened = false;
        var reseted = false;
        circuit.OnOpen += (sender) => { opened = true; return Task.CompletedTask; };
        circuit.OnReset += (sender) => { reseted = true; return Task.CompletedTask; };
        Assert.False(opened);

        circuit.Open(new TimeSpan(0));
        Assert.True(opened);
        await Task.Delay(1);
        Assert.True(reseted);
    }

    [Fact]
    public async Task HealthReportDescribesTheCircuit()
    {
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(2, new FixedBackoff(TimeSpan.FromDays(1))));
        var closed = await circuit.ReportHealthStatusAsync();
        circuit.Open(TimeSpan.FromDays(1));
        var open = await circuit.ReportHealthStatusAsync();

        Assert.Equal((FastHealthStatus.Healthy, "Circuit is closed"), (closed.Status, closed.Description));
        Assert.Equal((FastHealthStatus.Unhealthy, "Circuit is open"), (open.Status, open.Description));
    }

    [Fact]
    public async Task HealthReportTellsThatTheCircuitIsHalfClosed()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(2, new FixedBackoff(TimeSpan.FromDays(1))));
        circuit.Open(TimeSpan.FromDays(1));
        circuit.CancelBackoff();
        var halfClosed = await circuit.ReportHealthStatusAsync();
        circuit.Wrap(() => true)();
        var closed = await circuit.ReportHealthStatusAsync();

        Assert.Equal((FastHealthStatus.Degraded, "Circuit is half closed"), (halfClosed.Status, halfClosed.Description));
        Assert.Equal((FastHealthStatus.Healthy, "Circuit is closed"), (closed.Status, closed.Description));
    }

    [Fact]
    public void FailedTestReopensTheCircuitBelowTheThreshold()
    {
        var circuit = new EventDrivenCircuitBreaker(
            new FailuresThresholdBreakerStrategy(5, new FixedBackoff(TimeSpan.FromDays(1)), isShouldOpenImmediately: true));
        var opened = 0;
        circuit.OnOpen += _ => { opened++; return Task.CompletedTask; };

        Util.ExecuteThrowNotImplementedException(circuit, false);
        Assert.True(circuit.IsOpen);

        circuit.CancelBackoff();
        Util.ExecuteThrowingCircuitException(circuit, false);
        Assert.True(circuit.IsOpen);
        Assert.Equal(2, opened);

        circuit.CancelBackoff();
        circuit.Wrap(() => true)();
        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public async Task CancelledCallsDoNotCountAsFailures()
    {
        var circuit = new CircuitBreaker(
            new FailuresThresholdBreakerStrategy(0, new FixedBackoff(TimeSpan.FromDays(1)), isShouldOpenImmediately: true));
        var cancelled = circuit.WrapAsync<bool>(() => Task.FromCanceled<bool>(new CancellationToken(canceled: true)));

        await Assert.ThrowsAsync<TaskCanceledException>(() => cancelled());
        Assert.Throws<OperationCanceledException>(() => circuit.Wrap<bool>(() => throw new OperationCanceledException())());

        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public async Task InvalidMessagesCountNeitherAsFailuresNorAsSuccesses()
    {
        var circuit = new CircuitBreaker(
            new FailuresThresholdBreakerStrategy(1, new FixedBackoff(TimeSpan.FromDays(1)), isShouldOpenImmediately: true));
        var invalid = circuit.WrapAsync<bool>(() => throw new InvalidMessageException("no lines"));

        Util.ExecuteThrowingCircuitException(circuit, false);
        await Assert.ThrowsAsync<InvalidMessageException>(() => invalid());
        Assert.True(circuit.IsClosed);
        // Otherwise the consecutive failures would start again from 0.
        Util.ExecuteThrowingCircuitException(circuit, false);
        Assert.True(circuit.IsOpen);

        circuit.Closing();
        await Assert.ThrowsAsync<InvalidMessageException>(() => invalid());
        Assert.True(circuit.IsHalfclosed);
    }

    [Fact]
    public async Task HttpClientTimeoutCountsAsFailure()
    {
        // Accepts the connection and never answers.
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) };
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(TimeSpan.FromDays(1))));
        var get = circuit.WrapAsync(() => client.GetStringAsync($"http://{server.LocalEndpoint}"));

        await Assert.ThrowsAsync<TaskCanceledException>(() => get());

        Assert.True(circuit.IsOpen);
    }

    [Fact]
    public void CancelledTestLeavesTheDecisionToTheNextCall()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(2, new FixedBackoff(TimeSpan.FromDays(1))));
        circuit.Open(TimeSpan.FromDays(1));
        circuit.CancelBackoff();

        Assert.Throws<OperationCanceledException>(() => circuit.Wrap<bool>(() => throw new OperationCanceledException())());
        Assert.True(circuit.IsHalfclosed);

        circuit.Wrap(() => true)();
        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public void FailuresBelowTheThresholdDoNotOpenAClosedCircuit()
    {
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(2, new FixedBackoff(TimeSpan.FromDays(1))));
        Util.ExecuteThrowingCircuitException(circuit, false);
        Util.ExecuteThrowingCircuitException(circuit, false);
        Assert.True(circuit.IsClosed);
        Util.ExecuteThrowingCircuitException(circuit, false);
        Assert.True(circuit.IsOpen);
    }

    [Fact]
    public async Task AttemptRecovery_FailBeforeRecovering_Test()
    {
        // huge timeout to control recovery through CancelBackoff
        var _backoff = TimeSpan.FromDays(1);
        var minimalDelay = TimeSpan.FromMilliseconds(200);
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(2, new FixedBackoff(_backoff))
            );
        var healtStatusRask = await circuit.ReportHealthStatusAsync();
        var report = JsonSerializer.Serialize(healtStatusRask);
        
        var opened = false;
        circuit.OnOpen += (sender) => { opened = true; return Task.CompletedTask; };
        Assert.False(opened);

        bool[] attemptRecoveries = [false, false, false];

        var recoveryScript = new List<Func<bool>>()
        {
            () => { attemptRecoveries[0] = true; throw new Exception("Test Exception 4");  },
            () => { attemptRecoveries[1] = true; throw new Exception("Test Exception 5"); },
            () => { attemptRecoveries[2] = true; return true; }
        };
        var attemptStep = recoveryScript.GetEnumerator();
        circuit.OnReset += (sender) =>
        {
            try
            {
                var wrappedFunction = circuit.Wrap(() => attemptStep.MoveNext() ? attemptStep.Current() : false);
                wrappedFunction();
            }
            catch (Exception) { }
            return Task.CompletedTask;
        };
        // increment breaker counter
        try
        {
            var cf1 = circuit.Wrap<bool>(() => throw new Exception("Test Exception 1"));
            cf1();
        }
        catch { }
        Assert.True(circuit.IsClosed);

        try
        {
            var cf2 = circuit.Wrap<bool>(() => throw new Exception("Test Exception 2"));
            cf2();
        }
        catch { }
        Assert.True(circuit.IsClosed);

        AssertAttemptRecoveries(attemptRecoveries, [false, false, false]);

        // Open the circuit
        try
        {
            var cf3 = circuit.Wrap<bool>(() => throw new Exception("Test Exception 3"));
            cf3();
        }
        catch { }
        Assert.True(circuit.IsOpen);
        // circuit.Open(new TimeSpan(10000000000));
        AssertAttemptRecoveries(attemptRecoveries, [false, false, false]);

        var isCanceled = circuit.CancelBackoff();
        await Task.Delay(minimalDelay);
        Assert.True(opened);
        AssertAttemptRecoveries(attemptRecoveries, [true, false, false]);

        circuit.CancelBackoff();
        await Task.Delay(minimalDelay);
        Assert.True(opened);
        AssertAttemptRecoveries(attemptRecoveries, [true, true, false]);

        // Finally succeeds
        circuit.CancelBackoff();
        await Task.Delay(minimalDelay);
        AssertAttemptRecoveries(attemptRecoveries, [true, true, true]);

        Assert.True(circuit.IsClosed);

        static void AssertAttemptRecoveries(bool[] actual, bool[] expected)
        {
            Assert.Equal(expected[0], actual[0]);
            Assert.Equal(expected[1], actual[1]);
            Assert.Equal(expected[2], actual[2]);
        }
    }

    [Fact]
    public void SuccessfulExecutionCircuit()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        var Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void ControlledFailureExecutionCircuit()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._1_day_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void UnControlledFailureExecutionCircuit()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._1_day_backoff), true)
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be Open.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public void Test_RemoveListeners()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );

        var opened = false;
        var reseted = false;
        Func<object, Task> onOpenListener = (sender) => { opened = true; return Task.CompletedTask; };
        Func<object, Task> onResetListener = (sender) => { reseted = true; return Task.CompletedTask; };
        circuit.OnOpen += onOpenListener;
        circuit.OnReset += onResetListener;
        Assert.False(opened);
        Assert.False(reseted);

        var hasOpened = circuit.Open(Util._10_sec_backoff);
        Assert.True(hasOpened, "Circuit should open.");
        Assert.True(opened);
        Assert.False(reseted);

        var isClosing = circuit.Closing();
        Assert.True(isClosing, "Circuit should be closing.");
        Assert.True(opened);
        Assert.True(reseted);

        opened = false;
        reseted = false;

        circuit.OnOpen -= onOpenListener;
        circuit.OnReset -= onResetListener;

        hasOpened = circuit.Open(Util._10_sec_backoff);
        Assert.True(hasOpened, "Circuit should open.");
        Assert.False(opened);
        Assert.False(reseted);

        isClosing = circuit.Close();
        Assert.True(isClosing, "Circuit should be closing.");
        Assert.False(opened);
        Assert.False(reseted);

        _ = circuit.Closing();
        Assert.False(opened);
        Assert.False(reseted);
    }

    [Fact]
    public void UnControlledFailureExecutionCircuitWithByPass()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._10_sec_backoff))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");

        var Success = false;
        for (var i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");
    }

    [Fact]
    public async Task ControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowingCircuitException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => Success = false)());
        Assert.True(Success, "Function executed and shouldn't!");

        await Task.Delay(timeout + timeout);

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute after timeout!");
    }

    [Fact]
    public async Task UnControlledFailureRecovery()
    {
        TimeSpan timeout = Util._half_sec_backoff;
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(timeout))
            );

        Assert.True(circuit.IsClosed, "Circuit should start Closed.");
        var Success = false;
        for (int i = 0; i < 5; ++i)
        {
            Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        }
        Assert.True(circuit.IsClosed, "Circuit should remain Closed.");

        Success = Util.ExecuteThrowNotImplementedException(circuit, Success);
        Assert.True(circuit.IsOpen, "Circuit should be open now.");
        Assert.True(Success, "Function dind't execute!");

        Assert.Throws<OpenCircuitException>(() => circuit.Wrap(() => Success = false)());
        Assert.True(Success, "Function executed and shouldn't!");

        await Task.Delay(timeout + timeout);

        Success = false;
        var wrappedFunction = circuit.Wrap(() => Success = true);
        var result = wrappedFunction();
        Assert.True(result);
        Assert.True(Success, "Function dind't execute after timeout!");
    }

    [Fact]
    public void Test_SecondOpen()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );
        Assert.True(circuit.Open(new TimeSpan(0, 0, 0, 0, 1)), "Circuit should open.");
        Assert.False(circuit.Open(new TimeSpan(0, 0, 0, 0, 1)), "Circuit should already be open.");
    }

    [Fact]
    public void Test_CancelBackoffWhenClosed()
    {
        var circuit =
            new EventDrivenCircuitBreaker(
                new FailuresThresholdBreakerStrategy(5, new FixedBackoff(Util._millisec_backoff))
            );
        Assert.False(circuit.CancelBackoff(), "Should not have canceled backoff.");

    }
}

public class HalfClosedCircuit_UnitTest
{
    private static readonly TimeSpan Backoff = TimeSpan.FromMilliseconds(200);

    private static void Fail(AbstractBreaker circuit) => Util.ExecuteThrowNotImplementedException(circuit, false);

    [Fact]
    public async Task OnlyOneCallTestsTheResource()
    {
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff)));
        Fail(circuit);
        circuit.Closing();

        TaskCompletionSource<bool> resource = new();
        var call = circuit.WrapAsync(() => resource.Task);
        var probe = call();
        for (var i = 0; i < 5; i++) await Assert.ThrowsAsync<OpenCircuitException>(call);

        resource.SetResult(true);
        Assert.True(await probe);
        Assert.True(circuit.IsClosed);
        Assert.True(await call());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EventDrivenCallsWaitForTheTest(bool isWorking)
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Util._10_sec_backoff)));
        Fail(circuit);
        circuit.CancelBackoff();
        Assert.True(circuit.IsHalfclosed);

        TaskCompletionSource<bool> resource = new();
        var executed = 0;
        var call = circuit.WrapAsync(() => { Interlocked.Increment(ref executed); return resource.Task; });
        var probe = call();
        var others = Enumerable.Range(0, 5).Select(_ => call()).ToList();
        await Task.Delay(50);
        Assert.Equal(1, executed);
        Assert.DoesNotContain(others, o => o.IsCompleted);

        if (isWorking)
        {
            resource.SetResult(true);
            await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(6, executed);
        }
        else
        {
            resource.SetException(new NotImplementedException());
            await Assert.ThrowsAsync<NotImplementedException>(() => probe);
            foreach (var other in others) await Assert.ThrowsAsync<OpenCircuitException>(() => other.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, executed);
        }
    }

    [Fact]
    public async Task ATestThatNeverEndsDoesNotBlockTheCircuit()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff)));
        Fail(circuit);
        circuit.CancelBackoff();
        _ = circuit.WrapAsync(() => new TaskCompletionSource<bool>().Task)();

        Assert.True(await circuit.WrapAsync(() => Task.FromResult(true))().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public async Task CancellingABackoffKeepsTheNextOne()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff)));
        var resets = 0;
        TaskCompletionSource second = new();
        circuit.OnReset += _ =>
        {
            if (++resets == 1) Fail(circuit);
            else second.TrySetResult();
            return Task.CompletedTask;
        };
        Fail(circuit);

        circuit.CancelBackoff();
        // It may take long in a slow machine, but it isn't lost.
        await second.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(circuit.IsHalfclosed);
    }

    /// <summary>
    /// Does something right before the second time that the clock is read after a given moment.
    /// </summary>
    private sealed class InterruptedClock : TimeProvider
    {
        private readonly Lock sync = new();
        private (TimeSpan After, Action Interrupt)? planned;
        private int reads;

        public void InterruptSecondRead(TimeSpan after, Action interrupt)
        {
            lock (sync) planned = (GetElapsedTime(0, base.GetTimestamp()) + after, interrupt);
        }

        public override long GetTimestamp()
        {
            Action? interrupt = null;
            lock (sync)
            {
                if (planned is { } plan && GetElapsedTime(0, base.GetTimestamp()) >= plan.After && ++reads == 2)
                {
                    interrupt = plan.Interrupt;
                    planned = null;
                }
            }
            interrupt?.Invoke();
            return base.GetTimestamp();
        }
    }

    [Theory]
    [InlineData("when it ends")]
    [InlineData("while it is cancelled")]
    [InlineData("to end sooner")]
    public async Task ChangingABackoffDoesNotLoseTheReset(string change)
    {
        var clock = new InterruptedClock();
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff))) { Time = clock };
        TaskCompletionSource reset = new();
        circuit.OnReset += _ => { reset.TrySetResult(); return Task.CompletedTask; };
        var isChanged = false;
        void Change() { Assert.False(circuit.Open(Backoff)); isChanged = true; }

        circuit.Open(change == "when it ends" ? Backoff : TimeSpan.FromDays(1));
        if (change == "when it ends") clock.InterruptSecondRead(Backoff, Change);
        if (change == "while it is cancelled")
        {
            clock.InterruptSecondRead(TimeSpan.Zero, Change);
            circuit.CancelBackoff();
        }
        if (change == "to end sooner") Change();

        // Without calls, which would also notice that the backoff is over.
        await reset.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(isChanged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallsStartedBeforeOpeningAreIgnored(bool succeeds)
    {
        var backoff = new IncrementalBackoff(Util._10_sec_backoff, Util._10_sec_backoff);
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(0, backoff));
        TaskCompletionSource<bool> resource = new();
        var older = circuit.WrapAsync(() => resource.Task)();
        Fail(circuit);

        if (succeeds) resource.SetResult(true); else resource.SetException(new NotImplementedException());
        await Task.WhenAny(older);

        Assert.True(circuit.IsOpen);
        // It didn't count as another incident either.
        Assert.Equal(Util._10_sec_backoff * 2, backoff.Duration);
    }

    /// <summary>Stops in the middle of registering a success.</summary>
    private sealed class PausingBackoff : IBackoffStrategy
    {
        public readonly ManualResetEventSlim Reached = new(), Continue = new();
        public TimeSpan Duration => Util._10_sec_backoff;
        public void Reset() { Reached.Set(); Continue.Wait(); }
    }

    [Fact]
    public async Task ASuccessCanNotCloseACircuitThatOpenedMeanwhile()
    {
        var backoff = new PausingBackoff();
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, backoff));
        var success = Task.Run(circuit.WrapAsync(() => Task.FromResult(true)));
        Assert.True(backoff.Reached.Wait(TimeSpan.FromSeconds(5)));

        // Whichever comes first, it is decided before the other.
        var failure = Task.Run(() => Fail(circuit));
        await Task.WhenAny(failure, Task.Delay(100));
        backoff.Continue.Set();
        await Task.WhenAll(success, failure).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(circuit.IsOpen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATestThatWasReplacedIsIgnored(bool succeeds)
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff)));
        Fail(circuit);
        circuit.CancelBackoff();
        TaskCompletionSource<bool> first = new(), second = new();
        var older = circuit.WrapAsync(() => first.Task)();
        await Task.Delay(Backoff * 1.5);
        var newer = circuit.WrapAsync(() => second.Task)();

        // The second one decides, whether it ends before or after the first.
        if (succeeds)
        {
            first.SetResult(true);
            await older;
            Assert.True(circuit.IsHalfclosed);
            second.SetResult(true);
            await newer;
        }
        else
        {
            second.SetResult(true);
            await newer;
            first.SetException(new NotImplementedException());
            await Assert.ThrowsAsync<NotImplementedException>(() => older);
        }
        Assert.True(circuit.IsClosed);
    }

    [Fact]
    public async Task AListenerThatFailsDoesNotPreventTheRecovery()
    {
        var logger = new ErrorCounter();
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Backoff))) { Logger = logger };
        TaskCompletionSource reset = new();
        List<string> called = new();
        circuit.OnOpen += _ => throw new InvalidOperationException("listener");
        circuit.OnOpen += async _ => { await Task.Yield(); throw new InvalidOperationException("listener"); };
        circuit.OnOpen += _ => { called.Add("open"); return Task.CompletedTask; };
        circuit.OnReset += _ => { called.Add("reset"); reset.SetResult(); return Task.CompletedTask; };

        // The caller gets the error of the resource, and not of the listeners.
        Fail(circuit);

        await reset.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["open", "reset"], called);
        Assert.Equal(2, logger.Errors);
    }

    [Fact]
    public void TheEventsTellANewProblemFromTheSameOneAndWhenItEnds()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(1, new FixedBackoff(Util._10_sec_backoff)));
        List<CircuitOpened> opened = new();
        List<CircuitClosed> closed = new();
        circuit.OnOpen += o => { opened.Add(o); return Task.CompletedTask; };
        circuit.OnClose += c => { closed.Add(c); return Task.CompletedTask; };
        var succeed = circuit.Wrap(() => true);

        // Closed all along.
        succeed();
        Fail(circuit);
        succeed();
        Assert.Empty(opened);
        Fail(circuit);
        Fail(circuit);
        circuit.CancelBackoff();
        Assert.Empty(closed);
        // The test fails.
        Fail(circuit);
        circuit.CancelBackoff();
        Assert.Empty(closed);
        succeed();
        succeed();
        Assert.Equal([false, true], opened.Select(o => o.IsReopening));
        Assert.Equal(opened[0].Since, opened[1].Since);
        Assert.Equal(Util._10_sec_backoff, opened[1].Backoff);
        var end = Assert.Single(closed);
        Assert.Equal(opened[0].Since, end.Since);
        Assert.InRange(end.Duration, TimeSpan.Zero, TimeSpan.FromSeconds(10));

        // Another problem.
        Fail(circuit);
        Fail(circuit);
        Assert.False(opened[2].IsReopening);
        Assert.True(opened[2].Since >= end.Since + end.Duration);
    }

    [Fact]
    public void ACircuitThatNeverOpenedDoesNotTellThatItClosed()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(1, new FixedBackoff(Util._10_sec_backoff)));
        var closed = 0;
        circuit.OnClose += _ => { closed++; return Task.CompletedTask; };
        circuit.Closing();
        circuit.Wrap(() => true)();
        Assert.True(circuit.IsClosed);
        Assert.Equal(0, closed);
    }

    [Fact]
    public void AListenerMayAcceptAnyObject()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Util._10_sec_backoff)));
        List<object> called = new();
        Func<object, Task> general = o => { called.Add(o); return Task.CompletedTask; };
        Func<CircuitOpened, Task> specific = o => { called.Add(o); return Task.CompletedTask; };
        circuit.OnOpen += specific;
        circuit.OnOpen += general;
        circuit.OnOpen += general;
        circuit.OnOpen -= general;
        Fail(circuit);
        Assert.Equal(2, called.Count);
        Assert.All(called, o => Assert.IsType<CircuitOpened>(o));
    }

    [Fact]
    public async Task AListenerOfCloseMayOpenTheCircuitAgain()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(Util._10_sec_backoff)));
        List<string> events = new();
        circuit.OnOpen += o => { events.Add(o.IsReopening ? "reopen" : "open"); return Task.CompletedTask; };
        circuit.OnReset += _ => { events.Add("reset"); return Task.CompletedTask; };
        circuit.OnClose += _ => { events.Add("close"); circuit.Open(Util._10_sec_backoff); return Task.CompletedTask; };
        Fail(circuit);
        circuit.CancelBackoff();
        Assert.True(await circuit.WrapAsync(() => Task.FromResult(true))());
        Assert.Equal(["open", "reset", "close", "open"], events);
        Assert.True(circuit.IsOpen);
    }

    private sealed class ErrorCounter : Microsoft.Extensions.Logging.ILogger
    {
        public int Errors;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error) Errors++;
        }
    }

    [Fact]
    public async Task AListenerThatDoesNotEndDoesNotDelayTheOthers()
    {
        var circuit = new EventDrivenCircuitBreaker(new FailuresThresholdBreakerStrategy(0, new FixedBackoff(TimeSpan.FromMilliseconds(20))));
        System.Collections.Concurrent.ConcurrentQueue<string> events = new();
        TaskCompletionSource never = new(), openedAgain = new();
        circuit.OnOpen += async _ => { events.Enqueue("open 1"); await never.Task; };
        circuit.OnOpen += _ => { events.Enqueue("open 2"); if (events.Count > 4) openedAgain.SetResult(); return Task.CompletedTask; };
        circuit.OnReset += async _ => { events.Enqueue("reset 1"); await never.Task; };
        // The circuit opens again while the first one is still resetting.
        circuit.OnReset += _ => { events.Enqueue("reset 2"); if (events.Count == 4) circuit.Open(Util._10_sec_backoff); return Task.CompletedTask; };

        Fail(circuit);
        await openedAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["open 1", "open 2", "reset 1", "reset 2", "open 1", "open 2"], events);
    }

    [Fact]
    public void BackoffGrowsUntilTheResourceRecovers()
    {
        var backoff = new IncrementalBackoff(Util._10_sec_backoff, Util._10_sec_backoff);
        var circuit = new CircuitBreaker(new FailuresThresholdBreakerStrategy(0, backoff));
        Fail(circuit);
        circuit.Closing();
        Fail(circuit);
        Assert.Equal(Util._10_sec_backoff * 3, backoff.Duration);

        circuit.Closing();
        circuit.Wrap(() => true)();
        Assert.Equal(Util._10_sec_backoff, backoff.Duration);
    }
}

public class CircuitException_Tests
{
    [Fact]
    public void Test_CircuitException()
    {
        var exception = new CircuitException();
        Assert.NotNull(exception);
    }

    [Fact]
    public void Test_CircuitException_WithInnerException()
    {
        var innerException = new Exception("Inner");
        var exception = new CircuitException("Test", innerException);
        Assert.Equal("Test", exception.Message);
        Assert.Equal("Inner", exception.InnerException?.Message);
    }

    [Fact]
    public void Test_CircuitExceptionWithMessage()
    {
        var exception = new CircuitException("Test");
        Assert.Equal("Test", exception.Message);
    }
}

public class OpenCircuitException_Tests
{
    [Fact]
    public void Test_OpenCircuitException()
    {
        var exception = new OpenCircuitException();
        Assert.NotNull(exception);
    }

    [Fact]
    public void Test_OpenCircuitException_WithInnerException()
    {
        var innerException = new Exception("Inner");
        var exception = new OpenCircuitException("Test", innerException);
        Assert.Equal("Test", exception.Message);
        Assert.Equal("Inner", exception.InnerException?.Message);
    }

    [Fact]
    public void Test_OpenCircuitExceptionWithMessage()
    {
        var exception = new OpenCircuitException("Test");
        Assert.Equal("Test", exception.Message);
    }
}
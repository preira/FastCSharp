# EventDrivenCircuitBreaker: concurrency

The state of the circuit may be changed in three ways: by a protected call, by `CancelBackoff()` and by the task that waits for the end of the backoff.

```mermaid
stateDiagram-v2
    [*] --> CLOSED
    CLOSED --> OPEN: too many failures (OnOpen)
    OPEN --> HALF_CLOSED: end of the backoff, or CancelBackoff (OnReset)
    HALF_CLOSED --> CLOSED: the test call succeeded (OnClose)
    HALF_CLOSED --> OPEN: the test call failed (OnOpen, with IsReopening)
```

Guarantees:

- **Each change of state is atomic** and raises its events only once, even when several of these happen at the same time.
- **The result of a call is evaluated and applied with the lock**, so the circuit can't open halfway and be closed by an earlier success.
- **The events are raised outside the lock**, so they may use the circuit, and even open it again.
- **The events are raised in order, without waiting for them to end.** A slow listener, such as a subscriber waiting for its queue, doesn't delay the others, and `OnReset` may be called before the listeners of `OnOpen` end. A listener that fails is logged, and affects neither the others nor the recovery.
- **`OnClose` is only raised after the circuit has opened**, and tells since when. The argument of each event is created with the lock, so it describes the change that caused it, even if the circuit has changed again meanwhile.
- **Each opening has its own backoff.** The task of an earlier opening doesn't interrupt the backoff of the next one.
- **A single call tests the resource** in `HALF_CLOSED`. The other asynchronous calls wait for the result. If the test takes longer than the backoff, it is replaced by another one and its result is ignored.
- **A call that started before the circuit opened is ignored**, because its result tells nothing about the current state of the resource.

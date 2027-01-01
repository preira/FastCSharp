namespace FastCSharp.Circuit.Breaker;

/// <summary>
/// The circuit opened, or opened again because the resource is still down.
/// </summary>
/// <param name="CircuitBreaker">The name of the circuit breaker, which is its section in the configuration.</param>
/// <param name="IsReopening">False if it was closed before. True if it was being tested after a backoff, so this isn't a new problem.</param>
/// <param name="Since">When it first opened since it was last closed, in UTC.</param>
/// <param name="Backoff">How long until the resource is tested again.</param>
public sealed record CircuitOpened(string CircuitBreaker, bool IsReopening, DateTime Since, TimeSpan Backoff);

/// <summary>
/// The circuit closed, because a call to the resource succeeded after the backoff.
/// </summary>
/// <param name="CircuitBreaker">The name of the circuit breaker, which is its section in the configuration.</param>
/// <param name="Since">When it first opened since it was last closed, in UTC.</param>
/// <param name="Duration">How long it took to close since then, including the times it was being tested.</param>
public sealed record CircuitClosed(string CircuitBreaker, DateTime Since, TimeSpan Duration);

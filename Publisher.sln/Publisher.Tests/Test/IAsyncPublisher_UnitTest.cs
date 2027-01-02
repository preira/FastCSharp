using FastCSharp.Observability;
using FastCSharp.Publisher;
using Xunit;

namespace Publisher.Tests;

public class IAsyncPublisher_UnitTest
{
    /// <summary>
    /// What an implementation of version 4.0 has. It must still compile.
    /// </summary>
    private sealed class Old : IAsyncPublisher<string>
    {
        public Task<PublishResult> PublishAsync(string? message, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PublishResult> PublishAsync(IEnumerable<string> messages, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<BatchResult<string>> PublishBatchAsync(IEnumerable<string> messages, BatchMode mode = BatchMode.Fast, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncPublisher<string> To(string destination) => this;
        public IAsyncPublisher<string> ForExchange(string exchange) => this;
        public IAsyncPublisher<string> ForQueue(string queue) => this;
        public IAsyncPublisher<string> ForRouting(string key) => this;
        public Task<IHealthReport> ReportHealthStatusAsync() => throw new NotImplementedException();
        public void Dispose() { /* nothing to dispose */ }
    }

    [Fact]
    public void AnImplementationThatDoesNotSupportValuesSaysSo()
    {
        IAsyncPublisher<string> publisher = new Old();
        Assert.Contains("Old doesn't support", Assert.Throws<NotSupportedException>(() => publisher.To("X", new() { ["a"] = "b" })).Message);
    }
}

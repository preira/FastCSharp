using FastCSharp.Observability;
using FastCSharp.Publisher;
using Xunit;

namespace Publisher.Tests;

public class IAsyncPublisher_UnitTest
{
    /// <summary>
    /// What an implementation of version 4.0 has. It must still compile.
    /// </summary>
    private class Old : IAsyncPublisher<string>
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
    public async Task AnImplementationThatDoesNotSupportValuesSaysSo()
    {
        IAsyncPublisher<string> publisher = new Old();
        Assert.Contains("Old doesn't support", Assert.Throws<NotSupportedException>(() => publisher.To("X", new() { ["a"] = "b" })).Message);
        Assert.Throws<NotSupportedException>(() => publisher.To("X", new Route(1)));
        Assert.Contains("Old doesn't support", (await Assert.ThrowsAsync<NotSupportedException>(() => publisher.PublishWithRoutingAsync(new Route(1), "a"))).Message);
        Assert.Contains("Old doesn't support", (await Assert.ThrowsAsync<NotSupportedException>(() => publisher.PublishWithRoutingAsync([new(new Route(1), "a")]))).Message);
    }

    [Fact]
    public void AResultWithRoutingIsWrittenInJson()
    {
        var result = new BatchResult<Routed<string>>([new(0, new(new Route(7), "a"), PublishStatus.Published)]);
        Assert.Contains("""{"Routing":{"Values":{"store":"7"}},"Message":"a"}""", System.Text.Json.JsonSerializer.Serialize(result));
    }

    private sealed class WithValues : Old, IAsyncPublisher<string>
    {
        public List<string> Chosen { get; } = [];
        public IAsyncPublisher<string> To(string destination, Dictionary<string, string> values)
        {
            Chosen.Add($"{destination} {string.Join(",", values.Select(v => $"{v.Key}={v.Value}"))}");
            return this;
        }
    }

    private sealed record Route(int Store) : IRoutingValues
    {
        public Dictionary<string, string> Values => new() { ["store"] = $"{Store}" };
    }

    [Fact]
    public void RoutingValuesAreTheSameAsADictionary()
    {
        var publisher = new WithValues();

        // Both must compile, without telling which one it is.
        IAsyncPublisher<string> injected = publisher;
        injected.To("X", new() { ["store"] = "7" });
        injected.To("X", new Route(8));
        Assert.Equal(["X store=7", "X store=8"], publisher.Chosen);

        IRoutingValues? none = null;
        Assert.Equal("values", Assert.Throws<ArgumentNullException>(() => injected.To("X", none!)).ParamName);
    }
}

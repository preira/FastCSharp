using Xunit;
using FastCSharp.SDK.Subscriber;
using FastCSharp.Subscriber;
using Microsoft.Extensions.Configuration;
using FastCSharp.Observability;

namespace Subscriber.Tests;

class TestSubscriber : AbstractSubscriber<string>
{
    protected override void Dispose(bool disposing)
    {
    }

    public TestSubscriber(params MessageHandler<string>[] handlers) : base(handlers)
    {
    }

    private OnCancellableMessageCallback<string>? _callback;

    public override IConfigurationSection? Options { get; }

    public override bool IsHealthy => throw new NotImplementedException();

    public CancellationToken Registering { get; private set; }

    public async Task Call(CancellationToken stopping = default)
    {
        if(_callback != null)
        {
            await _callback("ok", stopping);
        }
    }

    protected override Task _RegisterAsync(OnCancellableMessageCallback<string> callback, CancellationToken cancellationToken)
    {
        Registering = cancellationToken;
        _callback = callback;
        return Task.CompletedTask;
    }  

    public override Task ResetAsync()
    {
        return Task.CompletedTask;
    }

    public override Task UnSubscribeAsync()
    {
        return Task.CompletedTask;
    }

    public override Task<IHealthReport> ReportHealthStatusAsync()
    {
        throw new NotImplementedException();
    }
}

public class Subscriber_UnitTest
{
    [Fact]
    public async Task ShouldCallCallback()
    {
        bool success = false;
        using var testImplementation = new TestSubscriber();

        await testImplementation.RegisterAsync(
            async (msg) =>
            {
                var task = new Task<bool>(() => success = true);
                task.Start();
                return await task;
            }
        );
        await testImplementation.Call();
        Assert.True(success, "Should have executed callback.");
    }

    [Fact]
    public async Task ShouldAddHandler()
    {
        bool success = false;
        bool isHandlerOk = false;
        var testImplementation = new TestSubscriber();
        testImplementation.AddMsgHandler((s, _) => { isHandlerOk = true; return Task.FromResult(s); });
        Assert.False(isHandlerOk, "Shouldn't have executed handler yet.");

        await testImplementation.RegisterAsync(
            async (msg) =>
            {
                var task = new Task<bool>(() => success = true);
                task.Start();
                return await task;
            }
        );
        await testImplementation.Call();
        Assert.True(success, "Should have executed callback.");
        Assert.True(isHandlerOk, "Should have executed handler.");
    }

    [Fact]
    public async Task ShouldAddHandlers()
    {
        bool success = false;
        bool isHandler1Ok = false;
        bool isHandler2Ok = false;
        var testImplementation = new TestSubscriber();
        testImplementation.AddMsgHandler((s, _) => { isHandler1Ok = true; return Task.FromResult(s); });
        testImplementation.AddMsgHandler((s, _) => { isHandler2Ok = true; return Task.FromResult(s); });
        // Reset and unsubscribe to do nothing here. Just to test that the handlers are called for coverage.
        await testImplementation.ResetAsync();
        await testImplementation.UnSubscribeAsync();

        await testImplementation.RegisterAsync(
            async (msg) =>
            {
                var task = new Task<bool>(() => success = true);
                task.Start();
                return await task;
            }
        );
        Assert.False(isHandler1Ok, "Shouldn't have executed handler 1 yet.");
        Assert.False(isHandler2Ok, "Shouldn't have executed handler 2 yet.");
        await testImplementation.Call();
        Assert.True(success, "Should have executed callback.");
        Assert.True(isHandler1Ok, "Should have executed handler 1.");
        Assert.True(isHandler2Ok, "Should have executed handler 2.");
    }

    [Fact]
    public async Task HandlersRunInOrderAndTheInjectedOnesFirst()
    {
        using var subscriber = new TestSubscriber((s, _) => Task.FromResult<string?>(s + " injected"));
        subscriber.AddMsgHandler(async (s, _) => { await Task.Yield(); return s + " async"; });
#pragma warning disable CS0618 // It must still work
        subscriber.AddMsgHandler(s => s + " old");
#pragma warning restore CS0618
        string? received = null;
        await subscriber.RegisterAsync(message => { received = message; return Task.FromResult(true); });
        await subscriber.Call();
        Assert.Equal("ok injected async old", received);
    }

    [Fact]
    public async Task HandlersCanNotBeAddedAfterRegistering()
    {
        using var subscriber = new TestSubscriber();
        await subscriber.RegisterAsync(_ => Task.FromResult(true));
        var error = Assert.Throws<InvalidOperationException>(() => subscriber.AddMsgHandler((s, _) => Task.FromResult(s)));
        Assert.Contains("before calling RegisterAsync", error.Message);
    }

    [Fact]
    public async Task TokensAreGivenToTheHandlersAndToTheCallback()
    {
        using var registering = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var received = new List<CancellationToken>();
        using var subscriber = new TestSubscriber((s, token) => { received.Add(token); return Task.FromResult(s); });
        await subscriber.RegisterAsync((_, token) => { received.Add(token); return Task.FromResult(true); }, registering.Token);
        await subscriber.Call(stopping.Token);
        Assert.Equal([stopping.Token, stopping.Token], received);
        Assert.Equal(registering.Token, subscriber.Registering);
    }

    [Fact]
    public async Task ACancelledRegistrationDoesNothing()
    {
        using var subscriber = new TestSubscriber();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscriber.RegisterAsync(_ => Task.FromResult(true), new CancellationToken(true)));
        subscriber.AddMsgHandler((s, _) => Task.FromResult(s));
    }
}
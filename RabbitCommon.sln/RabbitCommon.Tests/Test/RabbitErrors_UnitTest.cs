using System.Net.Sockets;
using System.Security.Authentication;
using FastCSharp.Exceptions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace FastCSharp.RabbitCommon.Tests;

public class RabbitErrors_UnitTest
{
    // The texts were taken from RabbitMQ 4.
    [Theory]
    [InlineData(404, "NOT_FOUND - no exchange 'x' in vhost '/'", true)]
    [InlineData(404, "NOT_FOUND - no queue 'x' in vhost '/'", true)]
    [InlineData(403, "ACCESS_REFUSED - write access to exchange 'x' in vhost '/' refused for user 'u'", true)]
    [InlineData(403, "ACCESS_REFUSED - write access to exchange 'a-very-long-name' in vhos...", true)]
    [InlineData(403, "ACCESS_REFUSED - cannot publish to internal exchange 'x' in vhost '/'", true)]
    [InlineData(530, "NOT_ALLOWED - vhost x not found", true)]
    [InlineData(530, "NOT_ALLOWED - access to vhost '/' refused for user 'u'", true)]
    [InlineData(530, "NOT_ALLOWED - vhost limited-sales not found", true)]
    [InlineData(530, "NOT_ALLOWED - access to vhost 'limited' refused for user 'no-limits'", true)]
    [InlineData(530, "NOT_ALLOWED - access to vhost 'limited' refused for user 'u': connection limit (10) is reached", false)]
    [InlineData(406, "PRECONDITION_FAILED - message size 20000000 is larger than configured max size 16777216", true)]
    [InlineData(530, "NOT_ALLOWED - access to vhost '/' refused for user 'u': connection limit (10) is reached", false)]
    [InlineData(403, "ACCESS_REFUSED - queue 'x' in vhost '/' in exclusive use", false)]
    [InlineData(406, "PRECONDITION_FAILED - unknown delivery tag 1", false)]
    [InlineData(320, "CONNECTION_FORCED - broker forced connection closure with reason 'shutdown'", false)]
    [InlineData(541, "INTERNAL_ERROR", false)]
    public void TheBrokerTellsWhetherItIsWorthTryingAgain(ushort code, string text, bool isPermanent)
    {
        var error = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, code, text));
        // As thrown when opening a connection.
        var wrapped = new BrokerUnreachableException(new AggregateException(new SocketException(), error));

        foreach (var e in new Exception[] { error, wrapped })
        {
            var failure = RabbitErrors.AsPermanent(e, "context");
            Assert.Equal(isPermanent, failure != null);
            if (failure == null) continue;
            Assert.Equal($"context: {text}", failure.Message);
            Assert.Same(e, failure.InnerException);
        }
    }

    [Fact]
    public void AWrongCertificateIsPermanent()
    {
        var tls = new AuthenticationException("The remote certificate was rejected");
        var failure = RabbitErrors.AsPermanent(new BrokerUnreachableException(new AggregateException(tls, tls)), "context");
        Assert.StartsWith("context: The TLS connection failed. Check the certificate", failure?.Message);
        Assert.EndsWith(tls.Message, failure?.Message);

        // Another host may work later.
        Assert.Null(RabbitErrors.AsPermanent(new BrokerUnreachableException(new AggregateException(tls, new SocketException())), ""));
        // It comes from the provider of the credentials.
        Assert.Null(RabbitErrors.AsPermanent(new BrokerUnreachableException(tls), ""));
        Assert.Null(RabbitErrors.AsPermanent(new AggregateException(), ""));
    }

    [Fact]
    public void OnlyWrongCredentialsAndNoDestinationArePermanentAmongTheOthers()
    {
        Assert.IsType<PermanentFailureException>(RabbitErrors.AsPermanent(new BrokerUnreachableException(new AuthenticationFailureException("ACCESS_REFUSED")), ""));
        Assert.IsType<PermanentFailureException>(RabbitErrors.AsPermanent(new PublishReturnException(1, "312 NO_ROUTE"), ""));
        foreach (var e in new Exception[] { new PublishException(1, isReturn: false), new TimeoutException(), new OperationCanceledException(), new BrokerUnreachableException(new SocketException()), new IOException(), new Exception() })
        {
            Assert.Null(RabbitErrors.AsPermanent(e, ""));
        }
    }
}

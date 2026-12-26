using Moq;
using RabbitMQ.Client;
using FastCSharp.Pool;
using FastCSharp.RabbitPublisher.Common;
using Xunit;

namespace FastCSharp.RabbitPublisher.Tests
{
    public class RabbitChannelTest
    {
        private class TestIndividual : Individual<IChannel>
        {
            public TestIndividual(IChannel channel) : base(channel) { }
        }

        [Fact]
        public async Task CreateAsync_ChecksTheExchangeAndTheQueue()
        {
            var mockChannel = new Mock<IChannel>();
            var queueDeclareOk = new QueueDeclareOk("q", 0, 0);
            mockChannel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            mockChannel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.FromResult(queueDeclareOk));

            await RabbitChannel.CreateAsync(mockChannel.Object, "ex", "q", "rk");
            mockChannel.Verify(c => c.DisposeAsync(), Times.Never);
            mockChannel.Verify(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            mockChannel.Verify(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task CreateAsync_ThrowsTheErrorAndClosesTheChannelIfACheckFails()
        {
            var mockChannel = new Mock<IChannel>();
            mockChannel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new System.Exception("fail"));

            mockChannel.Setup(c => c.DisposeAsync()).ThrowsAsync(new System.IO.IOException("while closing"));

            var error = await Assert.ThrowsAsync<System.Exception>(() => RabbitChannel.CreateAsync(mockChannel.Object, "ex", "q", "rk"));
            Assert.Equal("fail", error.Message);
            mockChannel.Verify(c => c.DisposeAsync(), Times.Once);
        }

        [Fact]
        public async Task CreateAsync_DoesNotBlockTheThread()
        {
            var answer = new TaskCompletionSource();
            var mockChannel = new Mock<IChannel>();
            mockChannel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(answer.Task);

            var creation = RabbitChannel.CreateAsync(mockChannel.Object, "ex");
            Assert.False(creation.IsCompleted);
            answer.SetResult();
            Assert.NotNull(await creation);
        }


        [Fact]
        public async Task IsStalled_Property_Works()
        {
            var mockChannel = new Mock<IChannel>();
            var queueDeclareOk = new QueueDeclareOk("q", 0, 0);
            mockChannel.Setup(c => c.ExchangeDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            mockChannel.Setup(c => c.QueueDeclarePassiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.FromResult(queueDeclareOk));

            var channel = await RabbitChannel.CreateAsync(mockChannel.Object, "ex", "q", "rk");
            IRabbitChannel irc = channel;
            irc.IsStalled = true;
            Assert.True(irc.IsStalled);
            irc.IsStalled = false;
            Assert.False(irc.IsStalled);
        }
    }
}
using System;
using System.Linq;
using System.Threading;
using Apache.NMS;
using FakeItEasy;
using Obvs.ActiveMQ.Configuration;
using Xunit;

namespace Obvs.ActiveMQ.Tests
{
    public class TestReconnectingConnection
    {
        [Fact]
        public void ShouldConnectAgainWhenTheBrokerRefusedTheFirstConnection()
        {
            // A service can start before its broker does
            var factory = A.Fake<IConnectionFactory>();
            var connection = A.Fake<IConnection>();
            A.CallTo(() => factory.CreateConnection()).Throws(new NMSConnectionException("Connection refused")).Once()
                .Then.Returns(connection);
            var reconnecting = new ReconnectingConnection(factory);

            Assert.Throws<NMSConnectionException>(() => reconnecting.Get());

            Assert.Same(connection, reconnecting.Get());
            A.CallTo(() => connection.Start()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldOpenOneConnectionWhenManyConnectAtOnce()
        {
            // A service's sources and publishers share a connection, and subscribe at the same time
            var factory = A.Fake<IConnectionFactory>();
            A.CallTo(() => factory.CreateConnection()).ReturnsLazily(() =>
            {
                Thread.Sleep(20);
                return A.Fake<IConnection>();
            });
            var reconnecting = new ReconnectingConnection(factory);

            var connections = Enumerable.Range(0, 8).AsParallel().WithDegreeOfParallelism(8).Select(_ => reconnecting.Get()).ToList();

            Assert.Single(connections.Distinct());
            A.CallTo(() => factory.CreateConnection()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldConnectAgainOnceItsConnectionIsLost()
        {
            // NMS closes a connection whose broker went away, as when it restarts, and tells its exception listeners
            var factory = A.Fake<IConnectionFactory>();
            var lost = A.Fake<IConnection>();
            var replacement = A.Fake<IConnection>();
            A.CallTo(() => factory.CreateConnection()).Returns(lost).Once().Then.Returns(replacement);
            var reconnecting = new ReconnectingConnection(factory);
            Assert.Same(lost, reconnecting.Get());

            lost.ExceptionListener += Raise.FreeForm.With(new NMSConnectionException("Connection reset"));

            Assert.Same(replacement, reconnecting.Get());
            A.CallTo(() => replacement.Start()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldCloseItsConnectionAndNotConnectAgainOnceDisposed()
        {
            var factory = A.Fake<IConnectionFactory>();
            var connection = A.Fake<IConnection>();
            A.CallTo(() => factory.CreateConnection()).Returns(connection);
            A.CallTo(() => connection.IsStarted).Returns(true);
            var reconnecting = new ReconnectingConnection(factory);
            reconnecting.Get();

            reconnecting.Dispose();

            A.CallTo(() => connection.Close()).MustHaveHappened(1, Times.Exactly);
            Assert.Throws<ObjectDisposedException>(() => reconnecting.Get());
        }
    }
}

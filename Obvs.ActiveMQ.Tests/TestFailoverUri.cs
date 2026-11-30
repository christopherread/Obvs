using Obvs.ActiveMQ.Configuration;
using Xunit;

namespace Obvs.ActiveMQ.Tests
{
    public class TestFailoverUri
    {
        [Theory]
        [InlineData("activemq:failover:(tcp://a:61616,tcp://b:61616)", "activemq:failover:(tcp://a:61616,tcp://b:61616)?transport.timeout=5000")]
        [InlineData("failover:(tcp://a:61616)", "failover:(tcp://a:61616)?transport.timeout=5000")]
        [InlineData("activemq:failover:(tcp://a:61616)?randomize=false", "activemq:failover:(tcp://a:61616)?randomize=false&transport.timeout=5000")]
        [InlineData("activemq:failover:(tcp://a:61616?wireFormat.maxInactivityDuration=0)", "activemq:failover:(tcp://a:61616?wireFormat.maxInactivityDuration=0)?transport.timeout=5000")]
        [InlineData("ActiveMQ:Failover:(tcp://a:61616)", "ActiveMQ:Failover:(tcp://a:61616)?transport.timeout=5000")]
        // NMS ignores a failover option without the transport. prefix
        [InlineData("activemq:failover:(tcp://a:61616)?timeout=1000", "activemq:failover:(tcp://a:61616)?timeout=1000&transport.timeout=5000")]
        public void ShouldGiveAFailoverUriATimeoutWhenItHasNone(string brokerUri, string expected)
        {
            // NMS's own default waits for ever, so sends, requests and dispose would wait for as long as no broker is up
            Assert.Equal(expected, FailoverUri.WithDefaultTimeout(brokerUri));
        }

        [Theory]
        [InlineData("activemq:failover:(tcp://a:61616)?transport.timeout=1000")]
        [InlineData("activemq:failover:(tcp://a:61616)?randomize=false&Transport.Timeout=-1")]
        public void ShouldKeepTheTimeoutAFailoverUriSets(string brokerUri)
        {
            Assert.Equal(brokerUri, FailoverUri.WithDefaultTimeout(brokerUri));
        }

        [Theory]
        [InlineData("activemq:tcp://localhost:61616")]
        [InlineData("tcp://localhost:61616?transport.timeout=1000")]
        [InlineData("activemq:tcp://failover:61616")]
        public void ShouldLeaveAUriThatIsntFailoverAsItIs(string brokerUri)
        {
            Assert.Equal(brokerUri, FailoverUri.WithDefaultTimeout(brokerUri));
        }
    }
}

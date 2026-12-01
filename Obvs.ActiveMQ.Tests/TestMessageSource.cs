using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Xml.Serialization;
using Apache.NMS;
using Apache.NMS.Util;
using FakeItEasy;
using Obvs.Transports;
using Obvs.Serialization;
using Xunit;
using IMessage = Obvs.Types.IMessage;

namespace Obvs.ActiveMQ.Tests
{
    public class TestMessageSource
    {
        private IConnection _connection;
        private ISession _session;
        private IMessageConsumer _consumer;
        private IMessageDeserializer<ITestMessage> _deserializer;
        private IObserver<ITestMessage> _observer;
        private IMessageSource<ITestMessage> _source;
        private IDestination _destination;
        private AcknowledgementMode _acknowledgementMode;
        private Lazy<IConnection> _lazyConnection;
        private int _connectAttempts;

        public interface ITestMessage : IMessage
        {
        }

        [XmlRoot]
        public class TestMessage : ITestMessage
        {
        }


        public TestMessageSource()
        {
            A.Fake<IConnectionFactory>();
            _connection = A.Fake<IConnection>();
            _lazyConnection = new Lazy<IConnection>(() =>
            {
                _connection.Start();
                return _connection;
            });
            _session = A.Fake<ISession>();
            _consumer = A.Fake<IMessageConsumer>();
            _deserializer = A.Fake<IMessageDeserializer<ITestMessage>>();
            _observer = A.Fake<IObserver<ITestMessage>>();
            _destination = A.Fake<IDestination>();
            _acknowledgementMode = AcknowledgementMode.AutoAcknowledge;

            A.CallTo(() => _connection.CreateSession(A<Apache.NMS.AcknowledgementMode>.Ignored)).Returns(_session);
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(_consumer);

            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination,
                _acknowledgementMode);
        }

        // Messages reach subscribers on the task pool, so wait for delivery rather than expecting it on the listener's thread
        private void AssertDelivered(ITestMessage message)
        {
            SpinWait.SpinUntil(() => Fake.GetCalls(_observer).Any(call => call.Method.Name == nameof(_observer.OnNext) && ReferenceEquals(call.Arguments[0], message)), TimeSpan.FromSeconds(5));
            A.CallTo(() => _observer.OnNext(message)).MustHaveHappened();
        }

        // As the bus does with a source that fails: report the error and subscribe again at once (CatchAndHandle, in the core)
        private static IObservable<T> WithTheBusErrorHandling<T>(IObservable<T> messages)
        {
            return messages.Catch<T, Exception>(exception => WithTheBusErrorHandling(messages));
        }

        // A connection whose first attempts are refused, as when the service starts before its broker
        private Lazy<IConnection> ConnectionRefusedAtFirst(int refusals)
        {
            return new Lazy<IConnection>(() =>
            {
                if (Interlocked.Increment(ref _connectAttempts) <= refusals)
                {
                    throw new NMSConnectionException("Connection refused");
                }
                _connection.Start();
                return _connection;
            }, LazyThreadSafetyMode.PublicationOnly);
        }

        [Fact]
        public void ShouldReceiveFromATopicOnceItConnectsAfterBeingRefused()
        {
            A.CallTo(() => _destination.DestinationType).Returns(DestinationType.Topic);
            var bytesMessage = A.Fake<IBytesMessage>();
            A.CallTo(() => bytesMessage.Content).Returns(new byte[0]);
            var message = A.Fake<ITestMessage>();
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);
            var source = new MessageSource<ITestMessage>(ConnectionRefusedAtFirst(1), new[] {_deserializer}, _destination, _acknowledgementMode);

            using (WithTheBusErrorHandling(source.Messages).Subscribe(_observer))
            {
                Assert.True(SpinWait.SpinUntil(() => Fake.GetCalls(_consumer).Any(call => call.Method.Name == "add_Listener"), TimeSpan.FromSeconds(5)),
                    "The source didn't listen for messages once it could connect");
                _consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

                AssertDelivered(message);
            }
        }

        [Fact]
        public void ShouldWaitBeforeConnectingAgainAfterBeingRefused()
        {
            // The bus subscribes again as soon as the source fails, so a broker that's down mustn't make it try at once,
            // over and over
            var source = new MessageSource<ITestMessage>(ConnectionRefusedAtFirst(100), new[] {_deserializer}, _destination, _acknowledgementMode);

            using (WithTheBusErrorHandling(source.Messages).Subscribe(_observer))
            {
                Thread.Sleep(200);
            }

            Assert.InRange(Volatile.Read(ref _connectAttempts), 1, 2);
        }

        [Fact]
        public void ShouldReportAnErrorWhenItsConnectionIsLost()
        {
            // NMS closes a connection whose broker went away, and its consumers stop without a word: the bus subscribes
            // again when a source reports an error, and that connects again
            var lost = new NMSConnectionException("Connection reset");
            _source.Messages.Subscribe(_observer);

            _connection.ExceptionListener += Raise.FreeForm.With(lost);

            Assert.True(SpinWait.SpinUntil(() => Fake.GetCalls(_observer).Any(call => call.Method.Name == nameof(_observer.OnError)), TimeSpan.FromSeconds(5)),
                "The source didn't report that its connection was lost");
            A.CallTo(() => _observer.OnError(A<Exception>.That.Matches(exception => exception == lost || exception.InnerException == lost))).MustHaveHappened();
        }

        [Fact]
        public void ShouldReportAnErrorFromEverySourceOnALostConnection()
        {
            // A service's sources share its connection. Closing a lost connection's consumer can fail, and NMS stops calling
            // the connection's exception listeners at the first that throws.
            var commandsDestination = A.Fake<IDestination>();
            var requestsDestination = A.Fake<IDestination>();
            var commandsConsumer = A.Fake<IMessageConsumer>();
            var requestsConsumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(commandsDestination, null, false)).Returns(commandsConsumer);
            A.CallTo(() => _session.CreateConsumer(requestsDestination, null, false)).Returns(requestsConsumer);
            A.CallTo(() => commandsConsumer.Close()).Throws(new NMSException("The connection is already closed!"));
            A.CallTo(() => requestsConsumer.Close()).Throws(new NMSException("The connection is already closed!"));
            var commands = A.Fake<IObserver<ITestMessage>>();
            var requests = A.Fake<IObserver<ITestMessage>>();
            new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, commandsDestination, _acknowledgementMode).Messages.Subscribe(commands);
            new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, requestsDestination, _acknowledgementMode).Messages.Subscribe(requests);

            _connection.ExceptionListener += Raise.FreeForm.With(new NMSConnectionException("Connection reset"));

            foreach (var observer in new[] {commands, requests})
            {
                Assert.True(SpinWait.SpinUntil(() => Fake.GetCalls(observer).Any(call => call.Method.Name == nameof(observer.OnError)), TimeSpan.FromSeconds(5)),
                    "A source didn't report that its connection was lost");
            }
        }

        [Fact]
        public void ShouldConnectToBrokerWhenSubscribedTo()
        {
            _source.Messages.Subscribe(_observer);

            A.CallTo(() => _connection.Start()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldStartListeningToMessagesWhenSubscribedTo()
        {
            _source.Messages.Subscribe(_observer);

            A.CallTo(() => _connection.CreateSession(_acknowledgementMode == AcknowledgementMode.ClientAcknowledge ? Apache.NMS.AcknowledgementMode.ClientAcknowledge : Apache.NMS.AcknowledgementMode.AutoAcknowledge)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).MustHaveHappened(1, Times.Exactly);

            A.CallTo(_consumer).Where(x => x.Method.Name.Equals("add_Listener")).MustHaveHappened();
        }

        [Fact]
        public void ShouldCloseSessionWhenSubscriptionDisposed()
        {
            IDisposable subscription = _source.Messages.Subscribe(_observer);
            subscription.Dispose();

            A.CallTo(() => _consumer.Close()).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _consumer.Dispose()).MustHaveHappened(1, Times.Exactly);

            A.CallTo(() => _session.Close()).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _session.Dispose()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldNotAcknowledgeMessagesIfInvalid()
        {
            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination,
                AcknowledgementMode.ClientAcknowledge);

            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            A.CallTo(() => _deserializer.Deserialize(A<Stream>.Ignored)).Throws<Exception>();

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            A.CallTo(() => bytesMessage.Acknowledge()).MustNotHaveHappened();
        }

        [Fact]
        public void ShouldAcknowledgeMessagesIfValid()
        {
            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination,
                AcknowledgementMode.ClientAcknowledge);

            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);
            
            ITextMessage textMessage = A.Fake<ITextMessage>();

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) textMessage);

            A.CallTo(() => textMessage.Acknowledge()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldDeserializeAndPublishMessageWhenReceived()
        {
            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            ITestMessage message = A.Fake<ITestMessage>();

            const string serializedFixtureString = "<xml>Some fixture XML</xml>";
            var bytes = Encoding.UTF8.GetBytes(serializedFixtureString);

            A.CallTo(() => bytesMessage.Content).Returns(bytes);
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            AssertDelivered(message);
        }

        [Fact]
        public void ShouldDeserializeByteMessagesAndPublishMessageWhenReceived()
        {
            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            ITestMessage message = A.Fake<ITestMessage>();
            byte[] bytes = new byte[0];
            A.CallTo(() => bytesMessage.Content).Returns(bytes);
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            AssertDelivered(message);
        }

        [Fact]
        public void ShouldDeserializeAndPublishMessageOfRightTypeName()
        {
            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            ITestMessage message = A.Fake<ITestMessage>();

            const string serializedFixtureString = "<xml>Some fixture XML</xml>";
            var bytes = Encoding.UTF8.GetBytes(serializedFixtureString);

            A.CallTo(() => bytesMessage.Content).Returns(bytes);
            A.CallTo(() => bytesMessage.Properties.Contains(MessagePropertyNames.TypeName)).Returns(true);
            A.CallTo(() => bytesMessage.Properties.GetString(MessagePropertyNames.TypeName)).Returns("SomeTypeName");
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);
            A.CallTo(() => _deserializer.TypeName).Returns("SomeTypeName");

            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination,
                _acknowledgementMode);

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            AssertDelivered(message);
        }

        [Fact]
        public void ShouldProcessMessagesWithoutTypeNameIfOnlyOneDeserializerSupplied()
        {
            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            ITestMessage message = A.Fake<ITestMessage>();
            
            const string serializedFixtureString = "<xml>Some fixture XML</xml>";
            var bytes = Encoding.UTF8.GetBytes(serializedFixtureString);
            
            A.CallTo(() => bytesMessage.Content).Returns(bytes);
            A.CallTo(() => bytesMessage.Properties).Returns(new PrimitiveMap());
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);
            A.CallTo(() => _deserializer.TypeName).Returns("");

            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination, _acknowledgementMode);

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).MustHaveHappened();
            AssertDelivered(message);
        }

        [Fact]
        public void ShouldProcessMessagesAccordingToFilter()
        {
            const string typeName = "SomeTypeName";

            var consumer = A.Fake<IMessageConsumer>();
            A.CallTo(() => _session.CreateConsumer(_destination, null, false)).Returns(consumer);

            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            ITestMessage message = A.Fake<ITestMessage>();
            Func<IDictionary, bool> filter = properties => (int?) properties["Id"] == 123;
            
            const string serializedFixtureString = "<xml>Some fixture XML</xml>";
            var bytes = Encoding.UTF8.GetBytes(serializedFixtureString);

            var messageProperties = new PrimitiveMap();
            messageProperties.SetString(MessagePropertyNames.TypeName, typeName);
            messageProperties.SetInt("Id", 123);
            
            A.CallTo(() => bytesMessage.Content).Returns(bytes);
            A.CallTo(() => bytesMessage.Properties).Returns(messageProperties);
            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).Returns(message);
            A.CallTo(() => _deserializer.TypeName).Returns(typeName);

            _source = new MessageSource<ITestMessage>(_lazyConnection, new[] {_deserializer}, _destination,
                _acknowledgementMode, null, filter, false);

            _source.Messages.Subscribe(_observer);
            consumer.Listener += Raise.FreeForm.With((Apache.NMS.IMessage) bytesMessage);

            A.CallTo(() => _deserializer.Deserialize(A<Stream>._)).MustHaveHappened();
            AssertDelivered(message);
        }
    }
}
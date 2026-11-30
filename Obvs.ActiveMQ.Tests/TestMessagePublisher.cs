using System;
using System.Collections.Generic;
using System.IO;
using System.Reactive.Concurrency;
using System.Threading.Tasks;
using Apache.NMS;
using Apache.NMS.ActiveMQ;
using Apache.NMS.ActiveMQ.Commands;
using FakeItEasy;
using Obvs.Transports;
using Obvs.Serialization;
using Obvs.Types;
using Xunit;
using IMessage = Obvs.Types.IMessage;

namespace Obvs.ActiveMQ.Tests
{
    public class TestMessagePublisher
    {
        private IConnection _connection;
        private ISession _session;
        private IMessageProducer _producer;
        private IMessageSerializer _serializer;
        private IMessagePublisher<IMessage> _publisher;
        private IDestination _destination;
        private IBytesMessage _message;
        private Func<object, Dictionary<string, object>> _propertyProvider;
        private Lazy<IConnection> _lazyConnection;
        private readonly IScheduler _testScheduler = Scheduler.Immediate;

        private interface ITestMessage : IEvent
        {
        }

        private interface ITestMessage2 : IEvent
        {
        }

        private class TestMessage : ITestMessage
        {
            public int Id { get; set; }

            public override string ToString()
            {
                return "TestMessage " + Id;
            }
        }

        private class TestMessage2 : ITestMessage2
        {
            public int Id { get; set; }

            public override string ToString()
            {
                return "TestMessage2 " + Id;
            }
        }

        public TestMessagePublisher()
        {
        A.Fake<IConnectionFactory>();
            _connection = A.Fake<IConnection>();
            _lazyConnection = new Lazy<IConnection>(() =>
            {
                _connection.Start();
                return _connection;
            });
            _session = A.Fake<ISession>();
            _producer = A.Fake<IMessageProducer>();
            _serializer = A.Fake<IMessageSerializer>();
            _destination = A.Fake<IDestination>();
            _message = A.Fake<IBytesMessage>();

            A.CallTo(() => _connection.CreateSession(A<Apache.NMS.AcknowledgementMode>.Ignored)).Returns(_session);
            A.CallTo(() => _session.CreateProducer(_destination)).Returns(_producer);
            A.CallTo(() => _producer.CreateBytesMessage()).Returns(_message);
        }

        [Fact]
        public async Task ShouldCreateSessionsOnceOnFirstPublish()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _session.CreateProducer(_destination)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _connection.Start()).MustHaveHappened(1, Times.Exactly);

            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);
            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _session.CreateProducer(_destination)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _connection.Start()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldSendOnANewSessionOnceItsConnectionIsReplaced()
        {
            // A service's connection is replaced once the broker it was connected to has gone, as when it restarts
            var connection = _connection;
            var replacement = A.Fake<IConnection>();
            var replacementSession = A.Fake<ISession>();
            var replacementProducer = A.Fake<IMessageProducer>();
            A.CallTo(() => replacement.CreateSession(A<Apache.NMS.AcknowledgementMode>.Ignored)).Returns(replacementSession);
            A.CallTo(() => replacementSession.CreateProducer(_destination)).Returns(replacementProducer);
            A.CallTo(() => replacementProducer.CreateBytesMessage()).Returns(_message);
            _publisher = new MessagePublisher<IMessage>(() => connection, _destination, _serializer, _propertyProvider, _testScheduler);
            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            connection = replacement;
            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => replacementProducer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldNotPublishWhenAlreadyCancelled()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), new System.Threading.CancellationToken(true)));

            A.CallTo(() => _producer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._)).MustNotHaveHappened();
        }

        [Fact]
        public async Task ShouldSendMessageWithPropertiesWhenPublishing()
        {
            _propertyProvider = _ => new Dictionary<string, object>
            {
                {"key1", 1},
                {"key2", "2"},
                {"key3", 3.0},
                {"key4", 4L},
                {"key5", true}
            };

            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            ITestMessage testMessage = new TestMessage();
            

            await _publisher.PublishAsync(testMessage, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(_message, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetInt("key1", 1)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetString("key2", "2")).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetDouble("key3", 3.0)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetLong("key4", 4L)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetBool("key5", true)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldPublishWhenGivenNoScheduler()
        {
            var textMessage = A.Fake<ITextMessage>();
            A.CallTo(() => _producer.CreateTextMessage()).Returns(textMessage);
            _publisher = new TextMessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider);

            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(textMessage, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldSendBytesMessageSerializerReturnsBytes()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            ITestMessage testMessage = new TestMessage();

            byte[] bytes = new byte[0];
            IBytesMessage bytesMessage = A.Fake<IBytesMessage>();
            A.CallTo(() => _serializer.Serialize(A<Stream>._, testMessage)).Invokes(arg => arg.Arguments.Get<Stream>(0).Write(bytes, 0, bytes.Length));
            A.CallTo(() => _producer.CreateBytesMessage()).Returns(bytesMessage);

            await _publisher.PublishAsync(testMessage, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(bytesMessage, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldWriteTheSerializedBytesToTheBytesMessage()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);
            var serialized = new byte[] { 1, 2, 3, 4, 5 };
            A.CallTo(() => _serializer.Serialize(A<Stream>._, A<object>._)).Invokes(call => call.GetArgument<Stream>(0).Write(serialized, 0, serialized.Length));
            byte[] written = null;
            A.CallTo(() => _message.WriteBytes(A<byte[]>._, A<int>._, A<int>._))
                .Invokes((byte[] buffer, int offset, int length) => written = new ArraySegment<byte>(buffer, offset, length).ToArray());

            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            Assert.Equal(serialized, written);
        }

        [Fact]
        public async Task ShouldPublishOneMessageAtATimeInOrderByDefault()
        {
            A.CallTo(() => _session.CreateProducer(A<IDestination>._)).Returns(_producer);
            var publishing = 0;
            var mostAtOnce = 0;
            var sent = new List<int>();
            A.CallTo(() => _serializer.Serialize(A<Stream>._, A<object>._)).Invokes(call =>
            {
                mostAtOnce = Math.Max(mostAtOnce, System.Threading.Interlocked.Increment(ref publishing));
                System.Threading.Thread.Sleep(5);
                lock (sent) sent.Add(((TestMessage)call.GetArgument<object>(1)).Id);
                System.Threading.Interlocked.Decrement(ref publishing);
            });
            var publisher = Configuration.DestinationFactory.CreatePublisher<IMessage>(() => _lazyConnection.Value, "orders", DestinationType.Topic, _serializer, _propertyProvider);

            var publishes = new List<Task>();
            for (var id = 0; id < 20; id++)
            {
                publishes.Add(publisher.PublishAsync(new TestMessage { Id = id }, new Dictionary<string, string>(), TestContext.Current.CancellationToken));
            }
            await Task.WhenAll(publishes);

            Assert.Equal(1, mostAtOnce);
            Assert.Equal(System.Linq.Enumerable.Range(0, 20), sent);
        }

        [Fact]
        public async Task ShouldSendMessageWithTypeNamePropertySet()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            ITestMessage testMessage = new TestMessage();

            await _publisher.PublishAsync(testMessage, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(_message, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _message.Properties.SetString(MessagePropertyNames.TypeName, typeof(TestMessage).Name)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldCloseSessionWhenDisposed()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);
            _publisher.Dispose();

            A.CallTo(() => _session.Close()).MustHaveHappened(1, Times.Exactly);
            A.CallTo(() => _producer.Close()).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public void ShouldThrowExceptionIfPublishAttemptedAfterDisposed()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);
            
            Assert.ThrowsAsync<InvalidOperationException>(async () => 
            {    
                await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>());
                _publisher.Dispose();
                await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>());
            });
        }

        [Fact]
        public async Task ShouldThrowExceptionIfPropertyDictionaryAlreadyContainsTypeName()
        {
            Func<IMessage, Dictionary<string, object>> propertyProvider =
                msg => new Dictionary<string, object> {{MessagePropertyNames.TypeName, "Blah"}};

            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, propertyProvider, _testScheduler);

            try
            {
                await _publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);
            }
            catch (Exception exception)
            {
                Assert.Contains(MessagePropertyNames.TypeName, exception.Message);
            }
        }

        [Fact]
        public async Task ShouldDiscardMessagesThatAreStillQueuedOnSchedulerAfterDispose()
        {
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, _testScheduler);

            var message1 = new TestMessage();
            var message2 = new TestMessage();

            await _publisher.PublishAsync(message1, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(_message, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);

            await _publisher.PublishAsync(message2, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            _publisher.Dispose();

            A.CallTo(() => _producer.Send(_message, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(2, Times.Exactly);
        }

        [Fact]
        public async Task ShouldNotThrowExceptionIfPropertyProviderReturnsNull()
        {
            Func<IMessage, Dictionary<string, object>> propertyProviderWhichReturnsNull = msg => null;
            _publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, propertyProviderWhichReturnsNull, _testScheduler);

            var message = new TestMessage();
            await _publisher.PublishAsync(message, new Dictionary<string, string>(), TestContext.Current.CancellationToken);

            A.CallTo(() => _producer.Send(_message, MsgDeliveryMode.NonPersistent, MsgPriority.Normal, TimeSpan.Zero)).MustHaveHappened(1, Times.Exactly);
        }

        [Fact]
        public async Task ShouldCancelASendThatIsWaitingForTheBroker()
        {
            // As NMS's failover: transport does while no broker is up, until its timeout
            using var broker = new System.Threading.ManualResetEventSlim();
            A.CallTo(() => _producer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._))
                .Invokes(() =>
                {
                    _sending.Release();
                    broker.Wait(TimeSpan.FromSeconds(30));
                });
            A.CallTo(() => _session.CreateProducer(A<IDestination>._)).Returns(_producer);
            var publisher = Configuration.DestinationFactory.CreatePublisher<IMessage>(() => _lazyConnection.Value, "orders", DestinationType.Topic, _serializer, _propertyProvider);
            try
            {
                using var cancellation = new System.Threading.CancellationTokenSource();
                var send = publisher.PublishAsync(new TestMessage(), new Dictionary<string, string>(), cancellation.Token);
                await WaitUntilSendingAsync();

                cancellation.Cancel();

                await AssertCancelledPromptlyAsync(send);
            }
            finally
            {
                broker.Set();
            }
        }

        [Fact]
        public async Task ShouldCancelASendQueuedBehindOneThatIsWaitingForTheBroker()
        {
            using var broker = new System.Threading.ManualResetEventSlim();
            A.CallTo(() => _producer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._))
                .Invokes(() =>
                {
                    _sending.Release();
                    broker.Wait(TimeSpan.FromSeconds(30));
                });
            using var scheduler = new EventLoopScheduler();
            var publisher = new MessagePublisher<IMessage>(_lazyConnection, _destination, _serializer, _propertyProvider, scheduler);
            try
            {
                var first = publisher.PublishAsync(new TestMessage { Id = 1 }, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
                await WaitUntilSendingAsync();
                using var cancellation = new System.Threading.CancellationTokenSource();
                var queued = publisher.PublishAsync(new TestMessage { Id = 2 }, new Dictionary<string, string>(), cancellation.Token);

                cancellation.Cancel();

                await AssertCancelledPromptlyAsync(queued);
                broker.Set();
                await first;
                await publisher.PublishAsync(new TestMessage { Id = 3 }, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
                A.CallTo(() => _producer.Send(A<Apache.NMS.IMessage>._, A<MsgDeliveryMode>._, A<MsgPriority>._, A<TimeSpan>._)).MustHaveHappened(2, Times.Exactly);
            }
            finally
            {
                broker.Set();
            }
        }

        private readonly System.Threading.SemaphoreSlim _sending = new System.Threading.SemaphoreSlim(0);

        private async Task WaitUntilSendingAsync()
        {
            Assert.True(await _sending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "The publisher didn't start sending");
        }

        private static async Task AssertCancelledPromptlyAsync(Task send)
        {
            var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(finished == send, "The cancelled send didn't finish within 5 seconds");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        }

        //[Fact, Trait("Category", "Explicit")]
        //public async Task ShouldCorrectlyPublishAndSubscribeToMulipleMultiplexedTopics()
        //{
        //    const string brokerUri = "tcp://localhost:61616";
        //    const string topicName1 = "Obvs.Tests.ShouldCorrectlyPublishAndSubscribeToMulipleMultiplexedTopics1";
        //    const string topicName2 = "Obvs.Tests.ShouldCorrectlyPublishAndSubscribeToMulipleMultiplexedTopics2";

        //    Func<IMessage, Dictionary<string, object>> getProperties = message => new Dictionary<string, object>();

        //    IConnectionFactory connectionFactory = new ConnectionFactory(brokerUri);
        //    var lazyConnection = new Lazy<IConnection>(() =>
        //    {
        //        var conn = connectionFactory.CreateConnection();
        //        conn.Start();
        //        return conn;
        //    });

        //    IMessagePublisher<IMessage> publisher1 = new MessagePublisher<IMessage>(
        //        lazyConnection,
        //        new ActiveMQTopic(topicName1),
        //        new JsonMessageSerializer(),
        //        getProperties,
        //        _testScheduler);

        //    IMessagePublisher<IMessage> publisher2 = new MessagePublisher<IMessage>(
        //        lazyConnection,
        //        new ActiveMQTopic(topicName2),
        //        new JsonMessageSerializer(),
        //        getProperties,
        //        _testScheduler);

        //    IMessageDeserializer<IMessage>[] deserializers =
        //    {
        //        new JsonMessageDeserializer<TestMessage>(),
        //        new JsonMessageDeserializer<TestMessage2>()
        //    };

        //    IMessageSource<IMessage> source = new MergedMessageSource<IMessage>(new[]
        //    {
        //        new MessageSource<IMessage>(
        //            lazyConnection,
        //            deserializers,
        //            new ActiveMQTopic(topicName1)),

        //        new MessageSource<IMessage>(
        //            lazyConnection,
        //            deserializers,
        //            new ActiveMQTopic(topicName2))
        //    });

        //    source.Messages.Subscribe(Console.WriteLine);

        //    await publisher1.PublishAsync(new TestMessage { Id = 1234 });
        //    await publisher1.PublishAsync(new TestMessage2 { Id = 4567 });
        //    await publisher2.PublishAsync(new TestMessage { Id = 8910 });
        //    await publisher2.PublishAsync(new TestMessage2 { Id = 1112 });

        //    await Task.Delay(TimeSpan.FromSeconds(3));
        //}
    }
}

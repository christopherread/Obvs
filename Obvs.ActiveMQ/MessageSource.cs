using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Apache.NMS;
using Obvs.ActiveMQ.Extensions;
using Obvs.ActiveMQ.Utils;
using Obvs.Hosting;
using Obvs.Transports;
using Obvs.Serialization;

namespace Obvs.ActiveMQ
{
    /// <summary>
    /// Receives bytes messages from an ActiveMQ queue or topic, as v6 did, for an app that builds its own endpoints. A
    /// topic's subscribers share one consumer. Messages of a type with no deserializer are skipped.
    /// </summary>
    /// <typeparam name="TMessage">The type of the messages, such as the service's commands or events</typeparam>
    public class MessageSource<TMessage> : IMessageSource<TMessage>
        where TMessage : class
    {
        private readonly string _selector;
        private readonly Func<IDictionary, bool> _propertyFilter;
        private readonly IDictionary<string, IMessageDeserializer<TMessage>> _deserializers;
        private readonly IDestination _destination;
        private readonly Apache.NMS.AcknowledgementMode _mode;
        private readonly Func<IConnection> _connection;
        private readonly bool _noLocal;
        private readonly object _gate = new object();
        private IObservable<TMessage> _shared;
        private TimeSpan _retryDelay;

        // How long the source waits before connecting again after it couldn't, doubling each time in a row up to the last.
        // The bus subscribes again as soon as a source fails, so a broker that's down would otherwise be tried over and over.
        private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

        /// <summary>Creates a source of the messages sent to <paramref name="destination"/>.</summary>
        /// <param name="lazyConnection">The connection to ActiveMQ, opened on the first subscription</param>
        /// <param name="deserializers">The deserializers, one for each type of message, chosen by the type's name the publisher sends</param>
        /// <param name="destination">The queue or topic</param>
        /// <param name="mode">When messages are acknowledged: as they're delivered, by default, or once deserialized</param>
        /// <param name="selector">An ActiveMQ message selector, which the broker filters messages with. All of them when null</param>
        /// <param name="propertyFilter">Which messages to receive, by their properties, once the broker has delivered them. All of them when null</param>
        /// <param name="noLocal">Whether to skip messages sent on the same connection</param>
        public MessageSource(Lazy<IConnection> lazyConnection,
            IEnumerable<IMessageDeserializer<TMessage>> deserializers,
            IDestination destination,
            AcknowledgementMode mode = AcknowledgementMode.AutoAcknowledge,
            string selector = null,
            Func<IDictionary, bool> propertyFilter = null,
            bool noLocal = false)
            : this(() => lazyConnection.Value, deserializers, destination, mode, selector, propertyFilter, noLocal)
        {
        }

        // A connection that's replaced once it's lost, as a service's is
        internal MessageSource(Func<IConnection> connection,
            IEnumerable<IMessageDeserializer<TMessage>> deserializers,
            IDestination destination,
            AcknowledgementMode mode = AcknowledgementMode.AutoAcknowledge,
            string selector = null,
            Func<IDictionary, bool> propertyFilter = null,
            bool noLocal = false)
        {
            _deserializers = deserializers.ToDictionary(d => d.TypeName);
            _connection = connection;
            _destination = destination;
            _mode = mode == AcknowledgementMode.ClientAcknowledge ? Apache.NMS.AcknowledgementMode.ClientAcknowledge : Apache.NMS.AcknowledgementMode.AutoAcknowledge;
            _selector = selector;
            _propertyFilter = propertyFilter;
            _noLocal = noLocal;

            // A topic's subscribers share one consumer
            Messages = _destination.DestinationType == DestinationType.Topic ? Observable.Defer(Shared) : Receive();
        }

        private IObservable<TMessage> Receive()
        {
            return Observable.Defer(() =>
            {
                var receive = Observable.Create<TMessage>(observer =>
                {
                    IConnection connection;
                    ISession session;
                    try
                    {
                        connection = _connection();
                        session = connection.CreateSession(_mode);
                    }
                    catch
                    {
                        NextRetryDelay();
                        throw;
                    }

                    var subscription = session
                        .ToObservable(_destination, _selector, _noLocal)
                        .Where(PassesFilter)
                        .Select(message => new { message, deserializer = GetDeserializer(message) })
                        .Where(msg => msg.deserializer != null)
                        .Select(msg => DeserializeAndAcknowledge(msg.message, msg.deserializer))
                        // A lost connection's consumer stops without a word, so fail, and the bus subscribes again
                        .Merge(Lost(connection))
                        // Hand messages to subscribers on the task pool, in order. Subscriber code running on the
                        // session's dispatch thread could otherwise deadlock it, for example by disposing the bus,
                        // which stops the connection and waits for that thread.
                        .ObserveOn(TaskPoolScheduler.Default)
                        .Subscribe(observer);
                    ResetRetryDelay();

                    return Disposable.Create(() =>
                    {
                        try
                        {
                            subscription.Dispose();
                            ConnectionClosing.Close(connection, () =>
                            {
                                session.Close();
                                session.Dispose();
                            });
                        }
                        catch (NMSException)
                        {
                            // The connection was lost, and its consumer and session with it
                        }
                    });
                });

                var retryDelay = RetryDelay;
                return retryDelay > TimeSpan.Zero ? receive.DelaySubscription(retryDelay) : receive;
            });
        }

        // Off NMS's thread: failing closes the source's consumer, and NMS stops calling the connection's exception listeners,
        // the other sources' among them, at the first that throws
        private static IObservable<TMessage> Lost(IConnection connection)
        {
            return Observable.Create<TMessage>(observer =>
            {
                ExceptionListener listener = exception => TaskPoolScheduler.Default.Schedule(() => observer.OnError(exception));
                connection.ExceptionListener += listener;
                return Disposable.Create(() => connection.ExceptionListener -= listener);
            });
        }

        // A consumer that failed isn't shared any more: the bus subscribes again as soon as a source fails, and that has to
        // connect again, not wait on a consumer that's gone.
        private IObservable<TMessage> Shared()
        {
            lock (_gate)
            {
                if (_shared != null)
                {
                    return _shared;
                }

                IObservable<TMessage> shared = null;
                shared = Receive()
                    .Do(_ => { }, _ => Forget(shared), () => Forget(shared))
                    .Publish()
                    .RefCount();
                return _shared = shared;
            }
        }

        private void Forget(IObservable<TMessage> shared)
        {
            lock (_gate)
            {
                if (_shared == shared)
                {
                    _shared = null;
                }
            }
        }

        private TimeSpan RetryDelay
        {
            get
            {
                lock (_gate)
                {
                    return _retryDelay;
                }
            }
        }

        private void NextRetryDelay()
        {
            lock (_gate)
            {
                var doubled = TimeSpan.FromTicks(_retryDelay.Ticks * 2);
                _retryDelay = _retryDelay == TimeSpan.Zero ? FirstRetryDelay : doubled < MaxRetryDelay ? doubled : MaxRetryDelay;
            }
        }

        private void ResetRetryDelay()
        {
            lock (_gate)
            {
                _retryDelay = TimeSpan.Zero;
            }
        }

        /// <inheritdoc />
        public IObservable<TMessage> Messages { get; }

        private bool PassesFilter(IMessage message)
        {
            return _propertyFilter == null ||
                   _propertyFilter(new PrimitiveMapDictionary(message.Properties));
        }

        private TMessage DeserializeAndAcknowledge(IMessage message, IMessageDeserializer<TMessage> deserializer)
        {
            var deserializedMessage = DeserializeMessage(message, deserializer);
            SetHeaders(deserializedMessage, message);
            Acknowledge(message);
            return deserializedMessage;
        }

        // Text properties become the message's Obvs headers, apart from the type name Obvs sets itself
        private static void SetHeaders(TMessage deserializedMessage, IMessage message)
        {
            if (deserializedMessage == null)
            {
                return;
            }

            var headers = new Dictionary<string, string>();
            foreach (string key in message.Properties.Keys)
            {
                if (key != MessagePropertyNames.TypeName && message.Properties[key] is string value)
                {
                    headers[key] = value;
                }
            }
            if (headers.Count > 0)
            {
                ObvsReceivedMessage.Attach(deserializedMessage, headers);
            }
        }

        private IMessageDeserializer<TMessage> GetDeserializer(IMessage message)
        {
            string typeName;

            if (!message.Properties.TryGetTypeName(out typeName))
            {
                return _deserializers.Values.SingleOrDefault();
            }

            IMessageDeserializer<TMessage> deserializer;
            return _deserializers.TryGetValue(typeName, out deserializer) ? deserializer : null;
        }

        /// <summary>Reads <paramref name="message"/>, a bytes message unless overridden.</summary>
        /// <param name="message">The ActiveMQ message</param>
        /// <param name="deserializer">The deserializer for the message's type</param>
        /// <returns>The message, or null for one this source can't read, which it skips</returns>
        protected virtual TMessage DeserializeMessage(IMessage message, IMessageDeserializer<TMessage> deserializer)
        {
            var bytesMessage = message as IBytesMessage;

            if (bytesMessage == null)
            {
                return null;
            }

            using (var stream = new MemoryStream(bytesMessage.Content))
            {
                return deserializer.Deserialize(stream);
            }
        }

        private void Acknowledge(IMessage message)
        {
            if (_mode != Apache.NMS.AcknowledgementMode.AutoAcknowledge)
            {
                message.Acknowledge();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
        }
    }
}
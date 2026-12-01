using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Obvs.Hosting;
using Obvs.Serialization.Json;
using Xunit;

namespace Obvs.ActiveMQ.Tests.Hosting
{
    // End to end through AddObvs and UseActiveMq against a real broker (ACTIVEMQ_URI, default activemq:tcp://localhost:61616).
    // Each test uses its own service name, so its topics don't meet the other tests'.
    public class TestActiveMqHosting
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldSendCommandsAndPublishEventsOverActiveMq()
        {
            using var host = await StartHostAsync("obvs-activemq-commands-events");
            var bus = host.Services.GetRequiredService<IServiceBus>();

            var command = bus.Commands.OfType<PlaceOrder>().FirstAsync().ToTask();
            await bus.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);
            Assert.Equal("o-1", (await command.WaitAsync(Timeout, TestContext.Current.CancellationToken)).OrderId);

            var placed = bus.Events.OfType<OrderPlaced>().FirstAsync().ToTask();
            await bus.PublishAsync(new OrderPlaced { OrderId = "o-1" }, TestContext.Current.CancellationToken);
            Assert.Equal("o-1", (await placed.WaitAsync(Timeout, TestContext.Current.CancellationToken)).OrderId);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldReturnResponsesOverActiveMq()
        {
            using var host = await StartHostAsync("obvs-activemq-requests", service => service
                .HandleRequest<GetQuote, Quote>((request, context, ct) => Task.FromResult(new Quote { Price = 9.99m })));

            var quote = await host.Services.GetRequiredService<IServiceBusClient>()
                .RequestAsync(new GetQuote { Sku = "sku-1" }, Timeout, TestContext.Current.CancellationToken);

            Assert.Equal(9.99m, quote.Price);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldDeliverToEveryBusInTheProcess()
        {
            const string serviceName = "obvs-activemq-every-bus";
            using var hostA = await StartHostAsync(serviceName);
            using var hostB = await StartHostAsync(serviceName);
            var busA = hostA.Services.GetRequiredService<IServiceBus>();
            var busB = hostB.Services.GetRequiredService<IServiceBus>();

            var receivedByA = busA.Commands.OfType<PlaceOrder>().FirstAsync().ToTask();
            var receivedByB = busB.Commands.OfType<PlaceOrder>().FirstAsync().ToTask();
            await busA.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);

            Assert.Equal("o-1", (await receivedByA.WaitAsync(Timeout, TestContext.Current.CancellationToken)).OrderId);
            Assert.Equal("o-1", (await receivedByB.WaitAsync(Timeout, TestContext.Current.CancellationToken)).OrderId);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldKeepWorkingWhenAnotherHostInTheProcessStops()
        {
            // Two hosts in one process, as tests have: stopping one mustn't close the other's connection
            using var hostA = await StartHostAsync("obvs-activemq-two-hosts");
            var hostB = await StartHostAsync("obvs-activemq-two-hosts");
            await hostB.StopAsync(TestContext.Current.CancellationToken);
            hostB.Dispose();
            var busA = hostA.Services.GetRequiredService<IServiceBus>();

            var command = busA.Commands.OfType<PlaceOrder>().FirstAsync().ToTask();
            await busA.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);

            Assert.Equal("o-1", (await command.WaitAsync(Timeout, TestContext.Current.CancellationToken)).OrderId);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldNotDeadlockWhenASubscriberDisposesTheBus()
        {
            var host = await StartHostAsync("obvs-activemq-dispose-in-callback");
            var bus = host.Services.GetRequiredService<IServiceBus>();
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = bus.Commands.OfType<PlaceOrder>().Subscribe(_ =>
            {
                host.Dispose();
                disposed.SetResult(true);
            });

            await bus.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);

            Assert.True(await disposed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldNotDeadlockWhenCodeAfterAwaitingAMessageDisposesTheBus()
        {
            // Code after awaiting a message may shut the app down. If messages arrived on the NMS session's
            // dispatch thread, that code would run there too, and stopping the connection would wait for that
            // same thread, forever. (NMS only skips the wait for code in the dispatch's own execution context,
            // which code after an await is not.)
            var host = await StartHostAsync("obvs-activemq-dispose-after-await");
            var bus = host.Services.GetRequiredService<IServiceBus>();
            // Continuations run inline, wherever the message is received
            var received = new TaskCompletionSource<PlaceOrder>();
            using var subscription = bus.Commands.OfType<PlaceOrder>().Subscribe(command => received.TrySetResult(command));

            async Task DisposeOnReceiving()
            {
                await received.Task.ConfigureAwait(false);
                host.Dispose();
            }

            var disposed = DisposeOnReceiving();
            await bus.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);

            await disposed.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldContinueTheSendersTraceAcrossActiveMq()
        {
            const string serviceName = "obvs-activemq-tracing";
            using var activities = new ActivityRecorder();
            using var receiver = await StartHostAsync(serviceName, service => service.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) => Task.CompletedTask));
            using var sender = await StartHostAsync(serviceName, service => service.AsClient());

            await sender.Services.GetRequiredService<IServiceBusClient>().SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);

            var send = await WaitForAsync(() => activities.For(serviceName).SingleOrDefault(activity => activity.DisplayName == $"send {serviceName}"));
            var process = await WaitForAsync(() => activities.For(serviceName).SingleOrDefault(activity => activity.DisplayName == $"process {serviceName}"));
            Assert.Equal(send.TraceId, process.TraceId);
            Assert.Equal(send.SpanId, process.ParentSpanId);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldCarryHeadersTheAppSetsOverActiveMq()
        {
            const string serviceName = "obvs-activemq-headers";
            var received = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var receiver = await StartHostAsync(serviceName, service => service.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.TrySetResult(context.Headers);
                    return Task.CompletedTask;
                }));
            using var sender = await StartHostAsync(serviceName, service => service.AsClient());
            var headers = new Dictionary<string, string> { ["x-tenant"] = "acme" };

            await sender.Services.GetRequiredService<IServiceBusClient>().SendAsync(new PlaceOrder { OrderId = "o-1" }, headers, TestContext.Current.CancellationToken);

            var arrived = await received.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal("acme", arrived["x-tenant"]);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldSendAndReceiveOnceTheBrokerCanBeReachedAfterStarting()
        {
            // The service and its client start before their broker does
            const string serviceName = "obvs-activemq-broker-starts-later";
            using var broker = new BrokerProxy(TestBroker.Uri);
            var received = new TaskCompletionSource<PlaceOrder>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.TrySetResult(command);
                    return Task.CompletedTask;
                }), broker.Uri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), broker.Uri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await Assert.ThrowsAnyAsync<Exception>(() => sender.SendAsync(new PlaceOrder { OrderId = "o-0" }, TestContext.Current.CancellationToken));

            broker.Start();

            // Commands sent before the service is listening again aren't kept, as they go to a topic, so send until one arrives
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!received.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                await sender.SendAsync(new PlaceOrder { OrderId = "o-1" }, TestContext.Current.CancellationToken);
                await Task.WhenAny(received.Task, Task.Delay(500, TestContext.Current.CancellationToken));
            }
            Assert.True(received.Task.IsCompleted, "The service didn't receive a command once it could reach the broker");
            Assert.Equal("o-1", (await received.Task).OrderId);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldSendAndReceiveAgainAfterTheConnectionToTheBrokerIsLost()
        {
            // As when the broker restarts under a running service and its client
            const string serviceName = "obvs-activemq-connection-lost";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            var received = new ConcurrentQueue<string>();
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                })
                .HandleRequest<GetQuote, Quote>((request, context, ct) => Task.FromResult(new Quote { Price = 9.99m })), broker.Uri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), broker.Uri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            broker.DropConnections();

            // Each of the service's sources, which share its connection, connects again
            await SendUntilReceivedAsync(sender, "o-2", received);
            Assert.Equal(9.99m, (await RequestUntilAnsweredAsync(sender)).Price);
        }

        // A failover: URI's transport reconnects by itself, and waits for a broker as long as its timeout, which Obvs gives
        // one, so a service waits no longer for a failover: broker than for a tcp: one before it fails and tries again

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldStartAndReceiveOnceAFailoverBrokerIsUp()
        {
            const string serviceName = "obvs-activemq-failover-starts-later";
            using var broker = new BrokerProxy(TestBroker.Uri);
            var brokerUri = $"activemq:failover:({broker.Address})";
            var received = new ConcurrentQueue<string>();
            // Off the test's thread, as a start that's waiting for the broker blocks its caller
            using var service = await CompletesAsync(Task.Run(() => StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                }), brokerUri), TestContext.Current.CancellationToken), "Starting the service before its failover: broker");
            using var client = await CompletesAsync(Task.Run(() => StartHostAsync(serviceName, s => s.AsClient(), brokerUri), TestContext.Current.CancellationToken),
                "Starting the client before its failover: broker");

            broker.Start();

            await SendUntilReceivedAsync(client.Services.GetRequiredService<IServiceBusClient>(), "o-1", received);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldFailSendsAndRequestsWhileNoFailoverBrokerIsUp()
        {
            const string serviceName = "obvs-activemq-failover-down";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            var brokerUri = $"activemq:failover:({broker.Address})";
            var received = new ConcurrentQueue<string>();
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                })
                .HandleRequest<GetQuote, Quote>((request, context, ct) => Task.FromResult(new Quote { Price = 9.99m })), brokerUri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            broker.Stop();
            try
            {
                await SendUntilOneFailsAsync(sender);
                var request = sender.RequestAsync(new GetQuote { Sku = "sku-1" }, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await FinishesAsync(request, "A request while no failover: broker is up");
                await Assert.ThrowsAnyAsync<Exception>(() => request);
            }
            finally
            {
                // So the hosts can be disposed, whatever happened
                broker.Start();
            }
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldCancelASendWhileNoFailoverBrokerIsUp()
        {
            const string serviceName = "obvs-activemq-failover-cancel-send";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            // Long enough that only cancelling can end a send in time
            var brokerUri = $"activemq:failover:({broker.Address})?transport.timeout=60000";
            var received = new ConcurrentQueue<string>();
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                }), brokerUri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            broker.Stop();
            try
            {
                await SendUntilOneIsCancelledAsync(sender);
            }
            finally
            {
                // So the hosts can be disposed, whatever happened
                broker.Start();
            }
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldCancelARequestWhileNoFailoverBrokerIsUp()
        {
            const string serviceName = "obvs-activemq-failover-cancel-request";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            // Long enough that only cancelling can end the request in time
            var brokerUri = $"activemq:failover:({broker.Address})?transport.timeout=60000";
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleRequest<GetQuote, Quote>((request, context, ct) => Task.FromResult(new Quote { Price = 9.99m })), brokerUri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            Assert.Equal(9.99m, (await RequestUntilAnsweredAsync(sender)).Price);

            broker.Stop();
            try
            {
                // Once NMS has seen the broker go
                await Task.Delay(1000, TestContext.Current.CancellationToken);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                var calling = Task.Factory.StartNew(() => sender.RequestAsync(new GetQuote { Sku = "sku-1" }, TimeSpan.FromMinutes(5), cancellation.Token),
                    TestContext.Current.CancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

                var request = await CompletesAsync(calling, "Calling RequestAsync while no failover: broker is up");
                await FinishesAsync(request, "A cancelled request while no failover: broker is up", TimeSpan.FromSeconds(5));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            }
            finally
            {
                // So the hosts can be disposed, whatever happened
                broker.Start();
            }
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldDisposeWhileNoFailoverBrokerIsUp()
        {
            const string serviceName = "obvs-activemq-failover-dispose";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            var brokerUri = $"activemq:failover:({broker.Address})";
            var received = new ConcurrentQueue<string>();
            var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                }), brokerUri);
            var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            broker.Stop();
            // Once NMS has seen the broker go, with a send waiting for it
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            _ = sender.SendAsync(new PlaceOrder { OrderId = "o-2" }, TestContext.Current.CancellationToken);

            await CompletesAsync(Task.Run(() =>
            {
                client.Dispose();
                service.Dispose();
            }, TestContext.Current.CancellationToken), "Disposing while no failover: broker is up");
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldSendAndReceiveAgainAfterAFailoverBrokerRestarts()
        {
            const string serviceName = "obvs-activemq-failover-restart";
            using var broker = new BrokerProxy(TestBroker.Uri);
            broker.Start();
            var brokerUri = $"activemq:failover:({broker.Address})";
            var received = new ConcurrentQueue<string>();
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                })
                .HandleRequest<GetQuote, Quote>((request, context, ct) => Task.FromResult(new Quote { Price = 9.99m })), brokerUri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            broker.DropConnections();

            await SendUntilReceivedAsync(sender, "o-2", received);
            Assert.Equal(9.99m, (await RequestUntilAnsweredAsync(sender)).Price);
        }

        [Fact, Trait("Category", "Explicit")]
        public async Task ShouldMoveToTheOtherFailoverBrokerAndBack()
        {
            const string serviceName = "obvs-activemq-failover-two-brokers";
            using var first = new BrokerProxy(TestBroker.Uri);
            using var second = new BrokerProxy(TestBroker.Uri);
            first.Start();
            second.Start();
            // Connects to the first broker listed first. NMS ignores failover options without the transport. prefix.
            var brokerUri = $"activemq:failover:({first.Address},{second.Address})?transport.randomize=false";
            var received = new ConcurrentQueue<string>();
            using var service = await StartHostAsync(serviceName, s => s.AsServer()
                .HandleCommand<PlaceOrder>((command, context, ct) =>
                {
                    received.Enqueue(command.OrderId);
                    return Task.CompletedTask;
                }), brokerUri);
            using var client = await StartHostAsync(serviceName, s => s.AsClient(), brokerUri);
            var sender = client.Services.GetRequiredService<IServiceBusClient>();
            await SendUntilReceivedAsync(sender, "o-1", received);

            first.Stop();
            await SendUntilReceivedAsync(sender, "o-2", received);

            first.Start();
            second.Stop();
            await SendUntilReceivedAsync(sender, "o-3", received);
        }

        // A send may go before NMS sees the broker has gone, so send until one fails. Each has to fail, not wait for ever.
        private static async Task SendUntilOneFailsAsync(IServiceBusClient sender)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var send = sender.SendAsync(new PlaceOrder { OrderId = "o-down" }, TestContext.Current.CancellationToken);
                await FinishesAsync(send, "A send while no failover: broker is up");
                try
                {
                    await send;
                }
                catch (Exception exception) when (!(exception is OperationCanceledException))
                {
                    return;
                }
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
            Assert.Fail("Every send succeeded while no failover: broker was up");
        }

        // A send may go before NMS sees the broker has gone, so send until one is cancelled. Each has to finish soon
        // after its token is cancelled, not wait for the failover: transport's timeout.
        private static async Task SendUntilOneIsCancelledAsync(IServiceBusClient sender)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                var send = sender.SendAsync(new PlaceOrder { OrderId = "o-down" }, cancellation.Token);
                await FinishesAsync(send, "A cancelled send while no failover: broker is up", TimeSpan.FromSeconds(5));
                try
                {
                    await send;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
            Assert.Fail("Every send succeeded while no failover: broker was up");
        }

        // Fails, rather than waits for ever, when what it waits for blocks
        private static Task FinishesAsync(Task task, string what)
        {
            return FinishesAsync(task, what, TimeSpan.FromSeconds(20));
        }

        private static async Task FinishesAsync(Task task, string what, TimeSpan within)
        {
            var finished = await Task.WhenAny(task, Task.Delay(within, TestContext.Current.CancellationToken));
            Assert.True(finished == task, $"{what} didn't finish within {within.TotalSeconds} seconds");
        }

        private static async Task CompletesAsync(Task task, string what)
        {
            await FinishesAsync(task, what);
            await task;
        }

        private static async Task<T> CompletesAsync<T>(Task<T> task, string what)
        {
            await CompletesAsync((Task)task, what);
            return await task;
        }

        private static async Task<Quote> RequestUntilAnsweredAsync(IServiceBusClient sender)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (true)
            {
                try
                {
                    return await sender.RequestAsync(new GetQuote { Sku = "sku-1" }, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                }
                catch (Exception exception) when (!(exception is OperationCanceledException) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(500, TestContext.Current.CancellationToken);
                }
            }
        }

        // Commands sent while the service isn't listening aren't kept, as they go to a topic, and sends fail while the
        // client is connecting again, so send until one arrives
        private static async Task SendUntilReceivedAsync(IServiceBusClient sender, string orderId, ConcurrentQueue<string> received)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            Exception lastFailure = null;
            while (!received.Contains(orderId) && DateTime.UtcNow < deadline)
            {
                try
                {
                    await sender.SendAsync(new PlaceOrder { OrderId = orderId }, TestContext.Current.CancellationToken);
                }
                catch (Exception exception) when (!(exception is OperationCanceledException))
                {
                    lastFailure = exception;
                }
                await Task.Delay(500, TestContext.Current.CancellationToken);
            }
            Assert.True(received.Contains(orderId), $"The service didn't receive {orderId}. The last send that failed: {lastFailure?.Message ?? "none"}");
        }

        private static async Task<IHost> StartHostAsync(string serviceName, Action<ObvsServiceBuilder> configure = null, string brokerUri = null)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddObvs(obvs => obvs.AddService<IOrderMessage>(serviceName, service =>
            {
                service
                    .UseActiveMq(options => options.BrokerUri = brokerUri ?? TestBroker.Uri)
                    .SerializedWith(new JsonMessageSerializer(), new JsonMessageDeserializerFactory(typeof(JsonMessageDeserializer<>)));
                configure?.Invoke(service);
            }));
            var host = builder.Build();
            await host.StartAsync(TestContext.Current.CancellationToken);
            return host;
        }

        private static async Task<T> WaitForAsync<T>(Func<T> find) where T : class
        {
            var deadline = DateTime.UtcNow + Timeout;
            T found;
            while ((found = find()) == null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            return found ?? throw new TimeoutException($"The expected {typeof(T).Name} wasn't recorded in time.");
        }

        private sealed class ActivityRecorder : IDisposable
        {
            private readonly ConcurrentQueue<Activity> _stopped = new ConcurrentQueue<Activity>();
            private readonly ActivityListener _listener;

            public ActivityRecorder()
            {
                _listener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == ObvsTelemetry.ActivitySourceName,
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStopped = activity => _stopped.Enqueue(activity),
                };
                ActivitySource.AddActivityListener(_listener);
            }

            public IReadOnlyList<Activity> For(string serviceName)
            {
                return _stopped.Where(activity => (activity.GetTagItem("messaging.destination.name") as string) == serviceName).ToList();
            }

            public void Dispose() => _listener.Dispose();
        }
    }
}

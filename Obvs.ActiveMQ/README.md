# Obvs.ActiveMQ

The ActiveMQ transport for [Obvs](https://github.com/christopherread/Obvs).

```bash
dotnet add package Obvs.ActiveMQ
```

<!-- snippet: activemq-setup -->
```csharp
builder.Services.AddObvs(obvs => obvs
    .AddService<IOrderMessage>("orders", service => service
        .UseActiveMq(builder.Configuration.GetSection("Obvs:Orders:ActiveMq"))));
```

```json
{ "Obvs": { "Orders": { "ActiveMq": { "BrokerUri": "tcp://localhost:61616" } } } }
```

Its settings are in `ActiveMqOptions`: `BrokerUri`, `UserName` and `Password`.

A service can start before its broker, and carries on after its broker restarts: it connects again once the broker accepts connections. Until then it reports each failed attempt to the bus's `Exceptions`, and waits longer before each, up to 5 seconds. A send fails while the broker can't be reached, and the next one connects again. Messages sent to a topic while a service isn't connected don't reach it.

### More than one broker

For brokers in a pair or a network, such as Amazon MQ's active and standby brokers, use a `failover:` URI: `activemq:failover:(tcp://broker-a:61616,tcp://broker-b:61616)`. NMS then connects to whichever broker is up and moves to another when it goes. It keeps the service's consumers and producers when it does, so a broker restarting doesn't interrupt the service.

By default, NMS waits for ever for a broker to come back. While none was up, sends, requests, a host's start and disposing the bus would all wait with it. So unless the URI sets `transport.timeout`, Obvs sets it to 5 seconds. While no broker is up, a host's start waits up to that long, and a send or request fails after it. The service then connects again as it would with a `tcp:` URI.

A send stops waiting as soon as its `CancellationToken` is cancelled, even before `transport.timeout`. NMS can't be interrupted, so the message may still reach a broker that comes back within `transport.timeout`.

A request's token ends it straight away. Its timeout runs from when it's sent, once it has subscribed to its responses. When no other request is waiting, subscribing opens a session with the broker, and while no broker is up that waits up to `transport.timeout`, and then the request fails.

Failover options follow the list of brokers, each with the `transport.` prefix. NMS ignores them without it.

| Option | NMS's default | What it does |
|---|---|---|
| `transport.timeout` | 5000 in Obvs (NMS: -1, for ever) | How many milliseconds a send waits for a broker |
| `transport.maxReconnectDelay` | 30000 | The longest it waits between attempts, in milliseconds |
| `transport.startupMaxReconnectAttempts` | -1, for ever | How many times it tries to connect at first |
| `transport.randomize` | true | Whether it picks a broker at random, rather than in the order listed |

[Obvs](https://github.com/christopherread/Obvs) is a .NET library for messaging between services: commands, events, requests and responses, handled by your code or read as Rx streams. Start with its [README](https://github.com/christopherread/Obvs#readme) and [common tasks](https://github.com/christopherread/Obvs/blob/master/docs/common-tasks.md).

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Obvs.ActiveMQ.Tests.Hosting
{
    // Stands in for a broker that isn't up yet, or goes away: a port nothing listens on until Start, which forwards it to
    // the test broker, DropConnections, which closes the connections it forwarded, as a broker restarting does, and Stop,
    // which does that and stops listening too, as a broker that's down is. Two proxies stand in for two brokers.
    internal sealed class BrokerProxy : IDisposable
    {
        private readonly int _port;
        private readonly Uri _broker;
        private CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly ConcurrentDictionary<TcpClient, bool> _clients = new ConcurrentDictionary<TcpClient, bool>();
        private TcpListener _listener;

        public BrokerProxy(string brokerUri)
        {
            _broker = new Uri(brokerUri.StartsWith("activemq:", StringComparison.Ordinal) ? brokerUri.Substring("activemq:".Length) : brokerUri);
            var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            _port = ((IPEndPoint)free.LocalEndpoint).Port;
            free.Stop();
        }

        public string Uri => $"activemq:{Address}";

        // For a failover: URI
        public string Address => $"tcp://127.0.0.1:{_port}";

        public void Start()
        {
            _stop = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            var listener = _listener;
            var stop = _stop.Token;
            _ = Task.Run(() => AcceptAsync(listener, stop));
        }

        private async Task AcceptAsync(TcpListener listener, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient accepted;
                try
                {
                    accepted = await listener.AcceptTcpClientAsync(stop);
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    return;
                }
                _ = Task.Run(() => ForwardAsync(accepted, stop));
            }
        }

        private async Task ForwardAsync(TcpClient accepted, CancellationToken stop)
        {
            var broker = new TcpClient();
            _clients[accepted] = true;
            _clients[broker] = true;
            try
            {
                await broker.ConnectAsync(_broker.Host, _broker.Port, stop);
                var fromClient = accepted.GetStream().CopyToAsync(broker.GetStream(), stop);
                var fromBroker = broker.GetStream().CopyToAsync(accepted.GetStream(), stop);
                await Task.WhenAny(fromClient, fromBroker);
            }
            catch (Exception)
            {
                // Either end closing ends the connection
            }
            finally
            {
                _clients.TryRemove(accepted, out _);
                _clients.TryRemove(broker, out _);
                accepted.Dispose();
                broker.Dispose();
            }
        }

        public void DropConnections()
        {
            foreach (var client in _clients.Keys)
            {
                client.Dispose();
            }
        }

        public void Stop()
        {
            _stop.Cancel();
            _listener?.Stop();
            _listener = null;
            DropConnections();
        }

        public void Dispose() => Stop();
    }
}

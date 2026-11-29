using System;
using System.Threading.Tasks;
using Apache.NMS;
using Obvs.ActiveMQ.Utils;

namespace Obvs.ActiveMQ.Configuration
{
    // A service's connection to its broker, made on first use, and again on the next use after it couldn't connect, as
    // when the service starts before its broker, or after the connection was lost, as when the broker restarts. NMS closes
    // a connection whose broker went away and tells its exception listeners. Sources fail then too, so the bus subscribes
    // to them again, and publishers make a new session on the next send.
    internal sealed class ReconnectingConnection : IDisposable
    {
        private readonly IConnectionFactory _factory;
        private readonly string _userName;
        private readonly string _password;
        private readonly object _gate = new object();
        private IConnection _connection;
        private bool _disposed;

        public ReconnectingConnection(IConnectionFactory factory, string userName = null, string password = null)
        {
            _factory = factory;
            _userName = userName;
            _password = password;
        }

        public IConnection Get()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(ReconnectingConnection), "The bus has been disposed, so it doesn't connect to ActiveMQ again.");
                }
                if (_connection == null)
                {
                    var connection = !string.IsNullOrEmpty(_userName)
                        ? _factory.CreateConnection(_userName, _password)
                        : _factory.CreateConnection();
                    try
                    {
                        connection.Start();
                    }
                    catch
                    {
                        connection.Dispose();
                        throw;
                    }
                    connection.ExceptionListener += exception => Lost(connection);
                    _connection = connection;
                }
                return _connection;
            }
        }

        private void Lost(IConnection connection)
        {
            lock (_gate)
            {
                if (_connection != connection)
                {
                    return;
                }
                _connection = null;
            }

            // Off NMS's thread, which closing the connection could wait for
            Task.Run(() =>
            {
                try
                {
                    ConnectionClosing.Close(connection, connection.Dispose);
                }
                catch (Exception)
                {
                    // It's closed already
                }
            });
        }

        public void Dispose()
        {
            IConnection connection;
            lock (_gate)
            {
                _disposed = true;
                connection = _connection;
                _connection = null;
            }

            if (connection != null && connection.IsStarted)
            {
                ConnectionClosing.Close(connection, () =>
                {
                    connection.Stop();
                    connection.Close();
                    connection.Dispose();
                });
            }
        }
    }
}

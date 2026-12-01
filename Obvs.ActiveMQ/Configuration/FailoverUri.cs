using System;
using System.Linq;

namespace Obvs.ActiveMQ.Configuration
{
    // NMS's failover: transport waits for a broker for ever by default: a send, a request, or closing a session or
    // connection, blocks for as long as no broker is up, and a service subscribing as its host starts holds up the start.
    // With a timeout, each fails once it's waited that long, as a tcp: URI's does at once, and Obvs connects again.
    internal static class FailoverUri
    {
        // How long the failover: transport waits for a broker when the URI doesn't say
        public const int DefaultTimeoutMilliseconds = 5000;

        private const string TimeoutOption = "transport.timeout";

        public static string WithDefaultTimeout(string brokerUri)
        {
            if (string.IsNullOrEmpty(brokerUri) || !IsFailover(brokerUri))
            {
                return brokerUri;
            }

            // The failover transport's options follow its list of brokers, whose own options are inside the parentheses
            var brokersEnd = brokerUri.LastIndexOf(')');
            var queryStart = brokerUri.IndexOf('?', brokersEnd + 1);
            if (queryStart < 0)
            {
                return $"{brokerUri}?{TimeoutOption}={DefaultTimeoutMilliseconds}";
            }

            var options = brokerUri.Substring(queryStart + 1).Split('&');
            return options.Any(option => option.StartsWith(TimeoutOption + "=", StringComparison.OrdinalIgnoreCase))
                ? brokerUri
                : $"{brokerUri}&{TimeoutOption}={DefaultTimeoutMilliseconds}";
        }

        private static bool IsFailover(string brokerUri)
        {
            const string activeMq = "activemq:";
            var uri = brokerUri.StartsWith(activeMq, StringComparison.OrdinalIgnoreCase) ? brokerUri.Substring(activeMq.Length) : brokerUri;
            return uri.StartsWith("failover:", StringComparison.OrdinalIgnoreCase);
        }
    }
}

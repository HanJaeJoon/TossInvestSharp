using System.Net.WebSockets;
using TossInvestSharp.Realtime;

namespace TossInvestSharp.Realtime
{
    /// <summary>Opens the WebSocket with the bearer token. Throws <see cref="RealtimeHandshakeException"/> when the handshake fails.</summary>
    internal delegate Task<WebSocket> RealtimeConnector(Uri address, string accessToken, CancellationToken cancellationToken);

    internal static class ClientWebSocketConnector
    {
        internal static async Task<WebSocket> ConnectAsync(Uri address, string accessToken, CancellationToken cancellationToken)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
#if NET8_0_OR_GREATER
            socket.Options.CollectHttpResponseDetails = true;
#endif
            try
            {
                await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                int? status = null;
#if NET8_0_OR_GREATER
                status = (int)socket.HttpStatusCode;
#endif
                socket.Dispose();
                throw new RealtimeHandshakeException(status, ex);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}

namespace TossInvestSharp
{
    public sealed partial class TossInvestClient
    {
        /// <summary>
        /// Creates a realtime (WebSocket) client that shares this client's access token and account. It connects on the first
        /// <see cref="TossRealtimeClient.SetSubscriptionsAsync"/>. An account allows 2 connections at a time (a third one
        /// closes the oldest), so keep one realtime client per process. Dispose it before this client.
        /// </summary>
        public TossRealtimeClient CreateRealtime(TossRealtimeOptions? options = null) =>
            new TossRealtimeClient(Transport, options ?? new TossRealtimeOptions(), ClientWebSocketConnector.ConnectAsync);
    }
}

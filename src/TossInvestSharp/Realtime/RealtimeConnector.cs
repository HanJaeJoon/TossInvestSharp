using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using TossInvestSharp.Realtime;

namespace TossInvestSharp.Realtime
{
    /// <summary>Opens the WebSocket with the bearer token. Throws <see cref="RealtimeHandshakeException"/> when the handshake fails.</summary>
    internal delegate Task<WebSocket> RealtimeConnector(Uri address, string accessToken, CancellationToken cancellationToken);

    internal static class ClientWebSocketConnector
    {
        // .NET Core 3.1 to 7 do not localize this message.
        private static readonly Regex StatusMessage = new Regex(@"status code '(\d{3})'", RegexOptions.CultureInvariant);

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
#else
                status = StatusOf(ex);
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

        /// <summary>
        /// The handshake status where the runtime exposes it without <c>CollectHttpResponseDetails</c>: the
        /// <see cref="HttpWebResponse"/> of an inner <see cref="WebException"/> (.NET Framework) or the
        /// <see cref="WebSocketException"/> message (.NET Core 3.1 to 7). Null otherwise.
        /// </summary>
        internal static int? StatusOf(Exception error)
        {
            for (var e = error; e is not null; e = e.InnerException)
            {
                if (e is WebException web && web.Response is HttpWebResponse response)
                {
                    try
                    {
                        return (int)response.StatusCode;
                    }
                    catch (ObjectDisposedException)
                    {
                        return null;
                    }
                }
                if (e is WebSocketException && StatusMessage.Match(e.Message) is { Success: true } match)
                    return int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            return null;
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
        /// closes the oldest), so keep one realtime client per process: with more than two realtime clients on one account the
        /// server keeps closing the oldest, so they reconnect in a loop. Dispose it before this client.
        /// </summary>
        /// <exception cref="ObjectDisposedException">This client is disposed.</exception>
        public TossRealtimeClient CreateRealtime(TossRealtimeOptions? options = null)
        {
            Transport.ThrowIfDisposed();
            return new TossRealtimeClient(Transport, options ?? new TossRealtimeOptions(), ClientWebSocketConnector.ConnectAsync);
        }
    }
}

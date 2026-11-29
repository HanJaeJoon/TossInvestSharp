using TossInvestSharp.Models;

namespace TossInvestSharp.Realtime
{
    /// <summary>Settings for <see cref="TossRealtimeClient"/>. The client copies them when it is created.</summary>
    public sealed class TossRealtimeOptions
    {
        /// <summary>The WebSocket endpoint. Default <c>wss://openapi-ws.tossinvest.com/ws/v1</c>.</summary>
        public Uri Address { get; set; } = new Uri("wss://openapi-ws.tossinvest.com/ws/v1");

        /// <summary>
        /// How often the keepalive <c>PING</c> is sent, starting with one as soon as each connection is up. Default 60 seconds;
        /// the server closes a connection that sends nothing for 180 seconds. Once the server has answered a <c>PING</c> with a pong at least once, a connection that receives
        /// nothing at all within <see cref="AckTimeout"/> of a <c>PING</c> is treated as lost: it ends with a
        /// <see cref="TimeoutException"/> and the client reconnects.
        /// </summary>
        public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// How long to wait for the server's answer to a subscription declaration, for the WebSocket handshake, and for any
        /// frame after a <c>PING</c> (see <see cref="PingInterval"/>). Default 10 seconds.
        /// </summary>
        public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The longest wait between reconnect attempts (they back off 1 s, 2 s, 4 s ...). Default 30 seconds.</summary>
        public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How many trade and orderbook events wait for the reader at most; past that the oldest one is dropped.
        /// Order and conditional-order events are never dropped. Default 10000.
        /// </summary>
        public int MarketDataBufferSize { get; set; } = 10000;

        internal TossRealtimeOptions Validated()
        {
            if (Address is null || !Address.IsAbsoluteUri || (Address.Scheme != "wss" && Address.Scheme != "ws"))
                throw new ArgumentException("TossRealtimeOptions.Address must be an absolute ws or wss URI.", "options");
            if (PingInterval <= TimeSpan.Zero)
                throw new ArgumentException("TossRealtimeOptions.PingInterval must be positive.", "options");
            if (AckTimeout <= TimeSpan.Zero)
                throw new ArgumentException("TossRealtimeOptions.AckTimeout must be positive.", "options");
            if (MaxReconnectDelay <= TimeSpan.Zero)
                throw new ArgumentException("TossRealtimeOptions.MaxReconnectDelay must be positive.", "options");
            if (MarketDataBufferSize < 1)
                throw new ArgumentException("TossRealtimeOptions.MarketDataBufferSize must be at least 1.", "options");
            return new TossRealtimeOptions
            {
                Address = Address,
                PingInterval = PingInterval,
                AckTimeout = AckTimeout,
                MaxReconnectDelay = MaxReconnectDelay,
                MarketDataBufferSize = MarketDataBufferSize,
            };
        }
    }

    /// <summary>One entry of the subscription set passed to <see cref="TossRealtimeClient.SetSubscriptionsAsync"/>.</summary>
    public sealed class RealtimeSubscription
    {
        private RealtimeSubscription(string type, IReadOnlyList<string>? codes)
        {
            Type = type;
            Codes = codes;
        }

        /// <summary>The wire type, for example <c>trade:us</c>.</summary>
        internal string Type { get; }

        /// <summary>The symbols, or null for the client's account.</summary>
        internal IReadOnlyList<string>? Codes { get; }

        /// <summary>Trades (price and volume of each fill) of <paramref name="symbols"/> on <paramref name="market"/>.</summary>
        public static RealtimeSubscription Trades(MarketCountry market, params string[] symbols) => Market("trade", market, symbols);

        /// <summary>The orderbook (asks and bids) of <paramref name="symbols"/> on <paramref name="market"/>.</summary>
        public static RealtimeSubscription Orderbook(MarketCountry market, params string[] symbols) => Market("orderbook", market, symbols);

        /// <summary>Order events of the client's configured account.</summary>
        public static RealtimeSubscription Orders() => new RealtimeSubscription("personal:order", null);

        /// <summary>Conditional-order events of the client's configured account.</summary>
        public static RealtimeSubscription ConditionalOrders() => new RealtimeSubscription("personal:conditional-order", null);

        private static RealtimeSubscription Market(string kind, MarketCountry market, string[] symbols)
        {
            if (market.Value.Length == 0)
                throw new ArgumentException("A market is required.", nameof(market));
            if (symbols is null || symbols.Length == 0)
                throw new ArgumentException("At least one symbol is required.", nameof(symbols));
            if (symbols.Any(string.IsNullOrEmpty))
                throw new ArgumentException("Symbols must not be null or empty.", nameof(symbols));
            return new RealtimeSubscription(kind + ":" + market.Value.ToLowerInvariant(), symbols.ToArray());
        }
    }

    /// <summary>The server's answer to a subscription declaration.</summary>
    public sealed class SubscriptionResult
    {
        /// <summary>Creates a result, for example to test a handler without a server.</summary>
        /// <param name="subscribed">The topics now subscribed.</param>
        /// <param name="rejected">The targets the server refused.</param>
        public SubscriptionResult(IReadOnlyList<string> subscribed, IReadOnlyList<SubscriptionRejection> rejected)
        {
            Subscribed = subscribed;
            Rejected = rejected;
        }

        /// <summary>The topics now subscribed, for example <c>trade:us:AAPL</c> or <c>personal:order:3</c>.</summary>
        public IReadOnlyList<string> Subscribed { get; }

        /// <summary>
        /// The targets the server refused. They are left out of later re-declarations (after a reconnect), since the server
        /// would refuse them again.
        /// </summary>
        public IReadOnlyList<SubscriptionRejection> Rejected { get; }
    }

    /// <summary>A subscription target the server refused.</summary>
    public sealed class SubscriptionRejection
    {
        /// <summary>Creates a rejection, for example to test a handler without a server.</summary>
        /// <param name="target">The refused topic, for example <c>trade:us:NOPE</c>.</param>
        /// <param name="code">The reason code.</param>
        /// <param name="message">The server's message.</param>
        public SubscriptionRejection(string target, string code, string message)
        {
            Target = target;
            Code = code;
            Message = message;
        }

        /// <summary>The refused topic, for example <c>trade:us:NOPE</c>.</summary>
        public string Target { get; }

        /// <summary>The reason code, for example <c>stock-not-found</c>, <c>symbol-market-mismatch</c> or <c>account-not-found</c>.</summary>
        public string Code { get; }

        /// <summary>The message, as the server wrote it.</summary>
        public string Message { get; }
    }

    /// <summary>
    /// A realtime failure. <see cref="Code"/> is the server's error code (for example <c>too-many-topics</c>,
    /// <c>rate-limit-exceeded</c>, <c>server-shutdown</c>, <c>auth-revoked</c>) or one of the client's own:
    /// <c>forbidden</c> (the handshake was refused with 403, so the client stopped), <c>token-failed</c> (token issuance
    /// failed for good, for example wrong credentials, so the client stopped; the inner exception is the
    /// <see cref="TossTokenException"/>), <c>client-disposed</c> (the <see cref="TossInvestClient"/> the realtime client
    /// was created from was disposed, so the client stopped), <c>account-failed</c> (the account for the personal
    /// subscriptions cannot be chosen, for example several accounts and none configured, so the client stopped),
    /// <c>connect-failed</c> (a connection
    /// attempt failed; the client keeps retrying), <c>connection-closed</c> (the connection closed before the server answered)
    /// or <c>internal-error</c> (an unexpected failure stopped the client).
    /// </summary>
    public sealed class TossRealtimeException : TossInvestException
    {
        /// <summary>Creates a realtime error, for example to test a handler without a server.</summary>
        /// <param name="code">The error code, for example <c>auth-revoked</c>.</param>
        /// <param name="message">The detail, appended to the exception message when not empty.</param>
        /// <param name="innerException">The underlying failure, if any.</param>
        public TossRealtimeException(string code, string message, Exception? innerException = null)
            : base(message.Length == 0 ? $"Realtime error {code}." : $"Realtime error {code}: {message}", innerException)
        {
            Code = code;
        }

        /// <summary>The error code.</summary>
        public string Code { get; }
    }

    /// <summary>The handshake failed. <see cref="StatusCode"/> is null when the runtime does not expose it (netstandard).</summary>
    internal sealed class RealtimeHandshakeException : Exception
    {
        internal RealtimeHandshakeException(int? statusCode, Exception innerException)
            : base(statusCode is int status && status != 0
                ? $"The WebSocket handshake failed with HTTP {status}: {innerException.Message}"
                : $"The WebSocket handshake failed: {innerException.Message}", innerException)
        {
            StatusCode = statusCode;
        }

        /// <summary>The HTTP status, 0 when no HTTP response was received, null when unknown.</summary>
        internal int? StatusCode { get; }
    }
}

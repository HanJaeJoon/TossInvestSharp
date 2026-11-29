using System.Text.Json;
using System.Text.Json.Serialization;
using TossInvestSharp.Models;

namespace TossInvestSharp.Realtime
{
    /// <summary>An item of <see cref="TossRealtimeClient.ReadAllAsync"/>.</summary>
    public abstract class RealtimeEvent
    {
        internal RealtimeEvent()
        {
        }
    }

    /// <summary>A trade (fill) of a subscribed symbol. Market data is lossy: the server may skip frames when the reader lags.</summary>
    public sealed class TradeEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="market">The market of the subscription.</param>
        /// <param name="symbol">The symbol.</param>
        /// <param name="trade">The trade.</param>
        public TradeEvent(MarketCountry market, string symbol, Trade trade)
        {
            Market = market;
            Symbol = symbol;
            Trade = trade;
        }

        /// <summary>The market of the subscription.</summary>
        public MarketCountry Market { get; }

        /// <summary>The symbol, for example <c>AAPL</c> or <c>005930</c>.</summary>
        public string Symbol { get; }

        /// <summary>The trade.</summary>
        public Trade Trade { get; }
    }

    /// <summary>The orderbook of a subscribed symbol. Market data is lossy: the server may skip frames when the reader lags.</summary>
    public sealed class OrderbookEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="market">The market of the subscription.</param>
        /// <param name="symbol">The symbol.</param>
        /// <param name="orderbook">The orderbook.</param>
        public OrderbookEvent(MarketCountry market, string symbol, OrderbookResponse orderbook)
        {
            Market = market;
            Symbol = symbol;
            Orderbook = orderbook;
        }

        /// <summary>The market of the subscription.</summary>
        public MarketCountry Market { get; }

        /// <summary>The symbol, for example <c>AAPL</c> or <c>005930</c>.</summary>
        public string Symbol { get; }

        /// <summary>The orderbook.</summary>
        public OrderbookResponse Orderbook { get; }
    }

    /// <summary>A change of an order of the account. Never dropped within a connection; see <see cref="ConnectionEvent"/>.</summary>
    public sealed class OrderEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="event">What happened to the order.</param>
        /// <param name="accountSeq">The account of the order.</param>
        /// <param name="order">The order after the change.</param>
        public OrderEvent(OrderEventType @event, long accountSeq, Order order)
        {
            Event = @event;
            AccountSeq = accountSeq;
            Order = order;
        }

        /// <summary>What happened to the order.</summary>
        public OrderEventType Event { get; }

        /// <summary>The account of the order.</summary>
        public long AccountSeq { get; }

        /// <summary>The order after the change, as <c>GET /api/v1/orders/{orderId}</c> returns it, without <c>execution.filledAt</c>.</summary>
        public Order Order { get; }
    }

    /// <summary>A change of a conditional order of the account. Never dropped within a connection; see <see cref="ConnectionEvent"/>.</summary>
    public sealed class ConditionalOrderEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="event">What happened to the conditional order.</param>
        /// <param name="accountSeq">The account of the conditional order.</param>
        /// <param name="conditionalOrder">The conditional order after the change.</param>
        public ConditionalOrderEvent(ConditionalOrderEventType @event, long accountSeq, ConditionalOrderDetailResponse conditionalOrder)
        {
            Event = @event;
            AccountSeq = accountSeq;
            ConditionalOrder = conditionalOrder;
        }

        /// <summary>What happened to the conditional order.</summary>
        public ConditionalOrderEventType Event { get; }

        /// <summary>The account of the conditional order.</summary>
        public long AccountSeq { get; }

        /// <summary>
        /// The conditional order after the change, as <c>GET /api/v1/conditional-orders/{id}</c> returns it. Its status can
        /// also be <see cref="ConditionalOrderStatus.Canceled"/> here.
        /// </summary>
        public ConditionalOrderDetailResponse ConditionalOrder { get; }
    }

    /// <summary>The state of the connection of a <see cref="ConnectionEvent"/>.</summary>
    public enum RealtimeConnectionState
    {
        /// <summary>The first connection is up.</summary>
        Connected,

        /// <summary>The connection was lost; the client is reconnecting.</summary>
        Disconnected,

        /// <summary>A new connection is up and the subscription set was declared again.</summary>
        Reconnected,

        /// <summary>
        /// A connection attempt failed (handshake, retryable token failure or declaring the subscription set); the client
        /// retries with backoff. Sent before the first connection and while reconnecting. Not sent for the one immediate
        /// retry with a re-issued token after a handshake was refused with the old one.
        /// </summary>
        ConnectFailed,
    }

    /// <summary>
    /// The connection went up or down. Events that happen while the client is disconnected are not delivered later: on
    /// <see cref="RealtimeConnectionState.Reconnected"/>, resynchronize orders and conditional orders over REST
    /// (<c>GET /api/v1/orders</c> and <c>GET /api/v1/conditional-orders</c>, open and closed). Events of the new connection
    /// may already precede this event.
    /// </summary>
    public sealed class ConnectionEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="state">The new state.</param>
        /// <param name="error">Why the connection was lost or the attempt failed, or null.</param>
        public ConnectionEvent(RealtimeConnectionState state, Exception? error)
        {
            State = state;
            Error = error;
        }

        /// <summary>The new state.</summary>
        public RealtimeConnectionState State { get; }

        /// <summary>
        /// Why the connection was lost: a <see cref="TossRealtimeException"/> for <c>server-shutdown</c> and
        /// <c>auth-revoked</c>, a <see cref="TimeoutException"/> when nothing answered a <c>PING</c>, a socket error, or null
        /// when the server closed the connection without a reason. For <see cref="RealtimeConnectionState.ConnectFailed"/>,
        /// the <see cref="TossRealtimeException"/> (<c>connect-failed</c> and so on) that pending
        /// <see cref="TossRealtimeClient.SetSubscriptionsAsync"/> calls get.
        /// </summary>
        public Exception? Error { get; }
    }

    /// <summary>A frame this version does not know (a new frame type or topic) or cannot read, kept as received.</summary>
    public sealed class UnknownEvent : RealtimeEvent
    {
        /// <summary>Creates the event, for example to test a handler without a server.</summary>
        /// <param name="json">The frame text.</param>
        public UnknownEvent(string json)
        {
            Json = json;
        }

        /// <summary>The frame text.</summary>
        public string Json { get; }
    }

    /// <summary>The kind of an <see cref="OrderEvent"/>. Keeps values this version does not know.</summary>
    [JsonConverter(typeof(Converter))]
    public readonly struct OrderEventType : IEquatable<OrderEventType>
    {
        private readonly string? value;

        /// <summary>Wraps a raw value.</summary>
        public OrderEventType(string value)
        {
            this.value = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>The raw value.</summary>
        public string Value => value ?? "";

        /// <summary><c>PENDING</c>: the order was accepted.</summary>
        public static OrderEventType Pending { get; } = new OrderEventType("PENDING");

        /// <summary><c>PARTIAL_FILL</c>.</summary>
        public static OrderEventType PartialFill { get; } = new OrderEventType("PARTIAL_FILL");

        /// <summary><c>FILL</c>: the whole quantity is filled.</summary>
        public static OrderEventType Fill { get; } = new OrderEventType("FILL");

        /// <summary><c>CANCELING</c>.</summary>
        public static OrderEventType Canceling { get; } = new OrderEventType("CANCELING");

        /// <summary><c>CANCELED</c>.</summary>
        public static OrderEventType Canceled { get; } = new OrderEventType("CANCELED");

        /// <summary><c>REPLACING</c>.</summary>
        public static OrderEventType Replacing { get; } = new OrderEventType("REPLACING");

        /// <summary><c>REPLACED</c>.</summary>
        public static OrderEventType Replaced { get; } = new OrderEventType("REPLACED");

        /// <summary><c>REJECTED</c>.</summary>
        public static OrderEventType Rejected { get; } = new OrderEventType("REJECTED");

        /// <summary><c>CANCEL_REJECTED</c>.</summary>
        public static OrderEventType CancelRejected { get; } = new OrderEventType("CANCEL_REJECTED");

        /// <summary><c>REPLACE_REJECTED</c>.</summary>
        public static OrderEventType ReplaceRejected { get; } = new OrderEventType("REPLACE_REJECTED");

        /// <summary>Compares the raw values.</summary>
        public static bool operator ==(OrderEventType left, OrderEventType right) => left.Equals(right);

        /// <summary>Compares the raw values.</summary>
        public static bool operator !=(OrderEventType left, OrderEventType right) => !left.Equals(right);

        /// <summary>Compares the raw values.</summary>
        public bool Equals(OrderEventType other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is OrderEventType other && Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

        /// <summary>The raw value.</summary>
        public override string ToString() => Value;

        internal sealed class Converter : JsonConverter<OrderEventType>
        {
            public override OrderEventType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                reader.TokenType == JsonTokenType.String
                    ? new OrderEventType(reader.GetString()!)
                    : throw new JsonException("Expected a string for OrderEventType.");

            public override void Write(Utf8JsonWriter writer, OrderEventType value, JsonSerializerOptions options) =>
                writer.WriteStringValue(value.Value);
        }
    }

    /// <summary>The kind of a <see cref="ConditionalOrderEvent"/>. Keeps values this version does not know.</summary>
    [JsonConverter(typeof(Converter))]
    public readonly struct ConditionalOrderEventType : IEquatable<ConditionalOrderEventType>
    {
        private readonly string? value;

        /// <summary>Wraps a raw value.</summary>
        public ConditionalOrderEventType(string value)
        {
            this.value = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>The raw value.</summary>
        public string Value => value ?? "";

        /// <summary><c>WATCHING</c>: the condition is being watched.</summary>
        public static ConditionalOrderEventType Watching { get; } = new ConditionalOrderEventType("WATCHING");

        /// <summary><c>ORDERING</c>: the condition was met and the order is being placed.</summary>
        public static ConditionalOrderEventType Ordering { get; } = new ConditionalOrderEventType("ORDERING");

        /// <summary><c>ORDERED</c>: the order was placed.</summary>
        public static ConditionalOrderEventType Ordered { get; } = new ConditionalOrderEventType("ORDERED");

        /// <summary><c>COMPLETED</c>.</summary>
        public static ConditionalOrderEventType Completed { get; } = new ConditionalOrderEventType("COMPLETED");

        /// <summary><c>PAUSED</c>.</summary>
        public static ConditionalOrderEventType Paused { get; } = new ConditionalOrderEventType("PAUSED");

        /// <summary><c>EXPIRED</c>.</summary>
        public static ConditionalOrderEventType Expired { get; } = new ConditionalOrderEventType("EXPIRED");

        /// <summary><c>CANCELED</c>.</summary>
        public static ConditionalOrderEventType Canceled { get; } = new ConditionalOrderEventType("CANCELED");

        /// <summary><c>MODIFIED</c>.</summary>
        public static ConditionalOrderEventType Modified { get; } = new ConditionalOrderEventType("MODIFIED");

        /// <summary>Compares the raw values.</summary>
        public static bool operator ==(ConditionalOrderEventType left, ConditionalOrderEventType right) => left.Equals(right);

        /// <summary>Compares the raw values.</summary>
        public static bool operator !=(ConditionalOrderEventType left, ConditionalOrderEventType right) => !left.Equals(right);

        /// <summary>Compares the raw values.</summary>
        public bool Equals(ConditionalOrderEventType other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is ConditionalOrderEventType other && Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

        /// <summary>The raw value.</summary>
        public override string ToString() => Value;

        internal sealed class Converter : JsonConverter<ConditionalOrderEventType>
        {
            public override ConditionalOrderEventType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                reader.TokenType == JsonTokenType.String
                    ? new ConditionalOrderEventType(reader.GetString()!)
                    : throw new JsonException("Expected a string for ConditionalOrderEventType.");

            public override void Write(Utf8JsonWriter writer, ConditionalOrderEventType value, JsonSerializerOptions options) =>
                writer.WriteStringValue(value.Value);
        }
    }
}

namespace TossInvestSharp.Models
{
    public readonly partial struct ConditionalOrderStatus
    {
        /// <summary><c>CANCELED</c>. Only the realtime conditional-order events report it; REST lists do not.</summary>
        public static ConditionalOrderStatus Canceled { get; } = new ConditionalOrderStatus("CANCELED");
    }
}

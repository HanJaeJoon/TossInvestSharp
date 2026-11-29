using System.Net;
using System.Net.WebSockets;
using TossInvestSharp.Models;
using TossInvestSharp.Realtime;
using TossInvestSharp.Tests.Fakes;
using static TossInvestSharp.Realtime.RealtimeSubscription;

namespace TossInvestSharp.Tests.Realtime
{
    public class DogfoodRound1RealtimeTests
    {
        private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(10);

        private const string Pong = "{\"type\":\"pong\"}";

        private const string TradeFrame =
            "{\"type\":\"message\",\"topic\":\"trade:us:AAPL\",\"data\":{\"price\":\"1\",\"volume\":\"1\",\"timestamp\":\"2026-06-18T23:30:00+09:00\",\"currency\":\"USD\"}}";

        [Fact]
        public async Task Bot1_an_unanswered_ping_ends_the_session_once_a_pong_was_seen_on_any_session()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var first = h.Connector.Sockets[0];

            await first.WaitForSentAsync(s => s == "PING", "the PING");
            first.Push(Pong);
            await first.WaitForIdleAsync();
            await h.Time.FireAsync(AckTimeout); // answered: the session stays
            await Task.Delay(200);
            first.ServerClose();
            Assert.Null((await h.NextConnectionAsync(RealtimeConnectionState.Disconnected)).Error);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            var second = h.Connector.Sockets[1];
            await second.WaitForSentAsync(s => s == "PING", "the first PING of the new session");
            second.Push(TradeFrame); // any frame counts as an answer
            await h.NextAsync<TradeEvent>();
            await h.Time.FireAsync(AckTimeout);

            await h.Time.FireAsync(PingInterval);
            await Wait.UntilAsync(() => second.Sent.Count(s => s == "PING") == 2, "the second PING");
            await h.Time.FireAsync(AckTimeout); // nothing arrived: the pong of the first session armed the check

            var disconnected = await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            Assert.IsType<TimeoutException>(disconnected.Error);
            Assert.True(second.Disposed);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
        }

        [Fact]
        public async Task Bot1_an_unanswered_ping_ends_nothing_before_any_pong_was_seen()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];

            await socket.WaitForSentAsync(s => s == "PING", "the first PING");
            await h.Time.FireAsync(AckTimeout);
            await h.Time.FireAsync(PingInterval);
            await Wait.UntilAsync(() => socket.Sent.Count(s => s == "PING") == 2, "the second PING");
            await h.Time.FireAsync(AckTimeout); // nothing at all arrived since that PING
            await Task.Delay(200);

            socket.Push(TradeFrame);
            await h.NextAsync<TradeEvent>();
            Assert.False(socket.Disposed);
            Assert.Single(h.Connector.Sockets);
        }

        [Fact]
        public async Task Plat3_each_failed_attempt_before_the_first_connection_emits_ConnectFailed()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Failure = attempt => attempt < 2 ? FakeConnector.Handshake(503) : null;

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));

            Assert.Equal("connect-failed", ex.Code);
            Assert.Same(ex, (await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed)).Error);
            await h.Time.FireAsync(Second);
            var second = await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            Assert.Equal("connect-failed", Assert.IsType<TossRealtimeException>(second.Error).Code);
            await h.Time.FireAsync(TimeSpan.FromSeconds(2));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
        }

        [Fact]
        public async Task Plat3_a_failed_redeclaration_emits_ConnectFailed_and_the_silent_token_reissue_does_not()
        {
            await using var h = new RealtimeHarness();
            var declarations = 0;
            h.Connector.Respond = d => Interlocked.Increment(ref declarations) == 3 // the loop's and the caller's come first
                ? "{\"type\":\"error\",\"error\":{\"code\":\"too-many-topics\",\"message\":\"too many\"},\"id\":\"" + FakeConnector.IdOf(d) + "\"}"
                : FakeConnector.AckAll(d);
            h.Connector.Failure = attempt => attempt == 1 ? FakeConnector.Handshake(401) : null;
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);

            var failed = await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed); // none for the 401 before it
            Assert.Equal("too-many-topics", Assert.IsType<TossRealtimeException>(failed.Error).Code);
            await h.Time.FireAsync(TimeSpan.FromSeconds(2));
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            Assert.Equal(4, h.Connector.Tokens.Count);
        }

        [Fact]
        public async Task Bot13_a_set_whose_call_failed_with_connect_failed_is_declared_when_a_later_attempt_connects()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Failure = attempt => attempt == 0 ? FakeConnector.Handshake(503) : null;

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));
            Assert.Equal("connect-failed", ex.Code);
            await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            var socket = h.Connector.Sockets[0];
            Assert.Equal("[{\"id\":\"1\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]}]", socket.Declarations.Single());
            socket.Push(TradeFrame);
            await h.NextAsync<TradeEvent>();
        }

        [Fact]
        public async Task Bot12_a_failed_account_lookup_throws_and_the_client_still_connects_and_declares_the_set()
        {
            await using var h = new RealtimeHarness(configureClient: o =>
            {
                o.AccountSeq = null;
                o.MaxRetries = 0;
            });
            var up = false;
            h.Http.OnToken(() => Volatile.Read(ref up) ? FakeHttpHandler.Token("tok") : FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"));
            h.Http.OnResult("/api/v1/accounts", "[{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"}]");

            await Assert.ThrowsAsync<TossTokenException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"), Orders()));

            Assert.Equal("connect-failed", Assert.IsType<TossRealtimeException>((await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed)).Error).Code);
            Volatile.Write(ref up, true);
            h.Time.Advance(TimeSpan.FromSeconds(10)); // past the token manager's failure cooldown
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            Assert.Equal(
                "[{\"id\":\"1\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]},{\"type\":\"personal:order\",\"codes\":[\"7\"]}]",
                h.Connector.Sockets.Single().Declarations.Single());
        }

        [Fact]
        public async Task Bot12_a_failed_account_lookup_inside_the_loop_is_a_failed_attempt()
        {
            await using var h = new RealtimeHarness(configureClient: o =>
            {
                o.AccountSeq = null;
                o.MaxRetries = 0;
            });
            h.Client.Transport.GetPacer("ACCOUNT").Interval = TimeSpan.Zero; // the 1 request per second pacing would need firing
            var up = false;
            h.Http.On("/api/v1/accounts", () => Volatile.Read(ref up)
                ? FakeHttpHandler.Result("[{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"}]")
                : FakeHttpHandler.Error(HttpStatusCode.InternalServerError, "internal-error"));

            var ex = await Assert.ThrowsAsync<TossApiException>(() => h.SubscribeAsync(Orders()));
            Assert.Equal(500, (int)ex.StatusCode);

            var failed = await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            Assert.IsType<TossApiException>(Assert.IsType<TossRealtimeException>(failed.Error).InnerException);
            Assert.True(h.Connector.Sockets[0].Disposed);
            Volatile.Write(ref up, true);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            Assert.Equal("[{\"id\":\"1\"},{\"type\":\"personal:order\",\"codes\":[\"7\"]}]", h.Connector.Sockets[1].Declarations.Single());
        }

        [Fact]
        public async Task Bot12_an_account_that_cannot_be_chosen_stops_the_client_instead_of_reconnecting_forever()
        {
            await using var h = new RealtimeHarness(configureClient: o => o.AccountSeq = null);
            h.Http.OnResult(
                "/api/v1/accounts",
                "[{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"},{\"accountNo\":\"12345678902\",\"accountSeq\":8,\"accountType\":\"BROKERAGE\"}]");

            Assert.False((await Assert.ThrowsAsync<TossNotSentException>(() => h.SubscribeAsync(Orders()))).IsRetryable);

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.NextAsync());
            Assert.Equal("account-failed", ex.Code);
            Assert.IsType<TossNotSentException>(ex.InnerException);
            Assert.Equal("account-failed", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Orders()))).Code);
            Assert.Empty(h.Time.Pending);
        }

        [Fact]
        public async Task Bot13_a_declaration_whose_connection_closes_before_the_ack_is_declared_on_the_next_connection()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];
            h.Connector.Respond = null;

            var task = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA"));
            await socket.WaitForSentAsync(s => s.Contains("TSLA"), "the declaration");
            h.Connector.Respond = FakeConnector.AckAll;
            socket.ServerClose();

            Assert.Equal("connection-closed", (await Assert.ThrowsAsync<TossRealtimeException>(() => task)).Code);
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            Assert.Equal("[{\"id\":\"4\"},{\"type\":\"trade:us\",\"codes\":[\"TSLA\"]}]", h.Connector.Sockets[1].Declarations.Single());
        }

        [Fact]
        public async Task Bot13_a_set_the_server_refuses_as_a_whole_is_not_declared_again_and_the_acknowledged_set_is()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Failure = attempt => attempt == 1 ? FakeConnector.Handshake(503) : null;
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);

            var task = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA")); // waits for the attempt that fails
            await h.Time.FireAsync(Second);
            Assert.Equal("connect-failed", (await Assert.ThrowsAsync<TossRealtimeException>(() => task)).Code);
            await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);

            h.Connector.Respond = d =>
                "{\"type\":\"error\",\"error\":{\"code\":\"too-many-topics\",\"message\":\"too many\"},\"id\":\"" + FakeConnector.IdOf(d) + "\"}";
            await h.Time.FireAsync(TimeSpan.FromSeconds(2));
            var refused = await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            Assert.Equal("too-many-topics", Assert.IsType<TossRealtimeException>(refused.Error).Code);
            Assert.Equal("[{\"id\":\"3\"},{\"type\":\"trade:us\",\"codes\":[\"TSLA\"]}]", h.Connector.Sockets[1].Declarations.Single());

            h.Connector.Respond = FakeConnector.AckAll;
            await h.Time.FireAsync(TimeSpan.FromSeconds(4));
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            Assert.Equal("[{\"id\":\"4\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]}]", h.Connector.Sockets[2].Declarations.Single());
        }

        [Fact]
        public async Task Bot13_when_an_earlier_call_is_answered_late_a_reconnect_declares_the_later_call_set()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];
            h.Connector.Respond = null;

            var first = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA"));
            var declaration = await socket.WaitForSentAsync(s => s.Contains("TSLA"), "the first declaration");
            var second = h.SubscribeAsync(Trades(MarketCountry.Us, "MSFT")); // waits for the first call
            socket.Push(FakeConnector.AckAll(declaration));
            await first;
            await socket.WaitForSentAsync(s => s.Contains("MSFT"), "the second declaration");
            h.Connector.Respond = FakeConnector.AckAll;
            socket.ServerClose();

            Assert.Equal("connection-closed", (await Assert.ThrowsAsync<TossRealtimeException>(() => second)).Code);
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            Assert.Equal("[{\"id\":\"5\"},{\"type\":\"trade:us\",\"codes\":[\"MSFT\"]}]", h.Connector.Sockets[1].Declarations.Single());
        }

        [Fact]
        public async Task Bot15_a_PING_goes_out_right_after_each_handshake()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            await h.Connector.Sockets[0].WaitForSentAsync(s => s == "PING", "the PING of the first session");

            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            await h.Connector.Sockets[1].WaitForSentAsync(s => s == "PING", "the PING of the second session");
            await Wait.UntilAsync(() => h.Time.Pending.Contains(PingInterval), "the usual cadence after it");
        }

        [Fact]
        public async Task Bot15_a_connection_that_freezes_after_the_first_pong_is_ended_at_the_next_PING()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];
            await socket.WaitForSentAsync(s => s == "PING", "the first PING");
            socket.Push(Pong);
            await socket.WaitForIdleAsync();
            await h.Time.FireAsync(AckTimeout);

            await h.Time.FireAsync(PingInterval); // frozen from here on
            await Wait.UntilAsync(() => socket.Sent.Count(s => s == "PING") == 2, "the second PING");
            await h.Time.FireAsync(AckTimeout);

            Assert.IsType<TimeoutException>((await h.NextConnectionAsync(RealtimeConnectionState.Disconnected)).Error);
        }

        [Fact]
        public async Task Bot15_a_reconnected_session_that_freezes_at_once_is_ended_within_the_ack_timeout()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(); // nothing to declare, so nothing but the pong answers the first PING of a session
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var first = h.Connector.Sockets[0];
            await first.WaitForSentAsync(s => s == "PING", "the first PING");
            first.Push(Pong);
            await first.WaitForIdleAsync();
            await h.Time.FireAsync(AckTimeout);
            first.ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            var second = h.Connector.Sockets[1];
            await second.WaitForSentAsync(s => s == "PING", "the first PING of the new session");
            Assert.Empty(second.Declarations);
            await h.Time.FireAsync(AckTimeout);

            Assert.IsType<TimeoutException>((await h.NextConnectionAsync(RealtimeConnectionState.Disconnected)).Error);
        }

        [Fact]
        public void Plat1_the_handshake_status_is_read_from_the_net_core_message()
        {
            var error = new WebSocketException("The server returned status code '403' when status code '101' was expected.");

            Assert.Equal(403, ClientWebSocketConnector.StatusOf(error));
        }

        [Fact]
        public void Plat1_the_handshake_status_is_read_from_the_net_framework_web_response()
        {
            var web = new WebException("The remote server returned an error: (403) Forbidden.", null, WebExceptionStatus.ProtocolError,
                ForbiddenResponse.Create());
            var error = new WebSocketException("Unable to connect to the remote server", web);

            Assert.Equal(403, ClientWebSocketConnector.StatusOf(error));
        }

        [Fact]
        public void Plat1_the_handshake_status_is_null_when_the_runtime_does_not_expose_it()
        {
            Assert.Null(ClientWebSocketConnector.StatusOf(new WebSocketException("Unable to connect to the remote server")));
            Assert.Null(ClientWebSocketConnector.StatusOf(new WebSocketException("x", new WebException("no response"))));
            Assert.Null(ClientWebSocketConnector.StatusOf(new InvalidOperationException("status code '403'")));
        }

        [Fact]
        public async Task Plat8_disposing_the_owner_stops_the_realtime_client_at_its_next_reconnect()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Client.Dispose();
            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.NextAsync());
            Assert.Equal("client-disposed", ex.Code);
            Assert.IsType<ObjectDisposedException>(ex.InnerException);
            Assert.Equal("client-disposed", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")))).Code);
            Assert.Single(h.Connector.Tokens);
            Assert.Empty(h.Time.Pending);
        }

        [Fact]
        public void Plat8_CreateRealtime_on_a_disposed_client_throws()
        {
            var client = new TossInvestClient(new TossInvestOptions { ClientId = "id", ClientSecret = "secret" });
            client.Dispose();

            var ex = Assert.Throws<ObjectDisposedException>(() => client.CreateRealtime());
            Assert.Equal(nameof(TossInvestClient), ex.ObjectName);
        }

        [Fact]
        public void Plat4_events_results_and_errors_can_be_built_by_consumers()
        {
            var trade = new TradeEvent(MarketCountry.Us, "AAPL", new Trade { Price = 1m });
            var book = new OrderbookEvent(MarketCountry.Kr, "005930", new OrderbookResponse());
            var order = new OrderEvent(OrderEventType.Fill, 3, new Order { OrderId = "o-1" });
            var conditional = new ConditionalOrderEvent(ConditionalOrderEventType.Canceled, 3, new ConditionalOrderDetailResponse { ConditionalOrderId = "c-1" });
            var error = new TossRealtimeException("auth-revoked", "revoked");
            var connection = new ConnectionEvent(RealtimeConnectionState.Disconnected, error);
            var unknown = new UnknownEvent("{}");
            var result = new SubscriptionResult(new[] { "trade:us:AAPL" }, new[] { new SubscriptionRejection("trade:us:NOPE", "stock-not-found", "not found") });

            Assert.Equal(1m, trade.Trade.Price);
            Assert.Equal("005930", book.Symbol);
            Assert.Equal("o-1", order.Order.OrderId);
            Assert.Equal("c-1", conditional.ConditionalOrder.ConditionalOrderId);
            Assert.Equal("Realtime error auth-revoked: revoked", error.Message);
            Assert.Same(error, connection.Error);
            Assert.Equal("{}", unknown.Json);
            Assert.Equal("stock-not-found", result.Rejected.Single().Code);
        }

        private sealed class ForbiddenResponse : HttpWebResponse
        {
#pragma warning disable CS0618, SYSLIB0051 // never called: Create skips constructors, the public one is error-level obsolete
            private ForbiddenResponse(System.Runtime.Serialization.SerializationInfo info, System.Runtime.Serialization.StreamingContext context)
                : base(info, context)
            {
            }
#pragma warning restore CS0618, SYSLIB0051

            public override HttpStatusCode StatusCode => HttpStatusCode.Forbidden;

#pragma warning disable SYSLIB0050
            public static ForbiddenResponse Create() =>
                (ForbiddenResponse)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(ForbiddenResponse));
#pragma warning restore SYSLIB0050
        }
    }
}
